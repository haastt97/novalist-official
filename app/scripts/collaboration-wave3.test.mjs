import assert from 'node:assert/strict'
import test from 'node:test'
import { build } from 'esbuild'
import { fileURLToPath } from 'node:url'
import { JSDOM } from 'jsdom'

const bundle = await build({
  stdin: {
    resolveDir: fileURLToPath(new URL('..', import.meta.url)),
    loader: 'tsx',
    contents: `
      import React, { useEffect, useState } from 'react'
      import { createRoot } from 'react-dom/client'
      import { useFocusedField } from './src/renderer/src/collaboration/useFocusedField'
      import { flushPendingWrites } from './src/renderer/src/stores/pendingWrites'
      let root, controller, setExternalValue, setMountedFlag
      function Inner({ value }) {
        const field = useFocusedField({ sessionId: 'session', itemId: 'name' }, value)
        controller = field.controller
        useEffect(() => { window.mounted?.() }, [])
        return <div onFocusCapture={() => void controller.focus()} onBlurCapture={field.blur}>
          <input autoFocus value={field.view.value} readOnly={field.view.phase !== 'editing'}
            onChange={event => controller.change(event.target.value)} />
        </div>
      }
      function Host({ initial }) {
        const [value, setValue] = useState(initial)
        const [mounted, setMounted] = useState(true)
        setExternalValue = setValue
        setMountedFlag = setMounted
        return mounted ? <Inner value={value} /> : null
      }
      export function mount(initial = 'Elena') {
        root = createRoot(document.getElementById('root'))
        root.render(<Host initial={initial} />)
      }
      export function setStored(value) { setExternalValue(value) }
      export function unmountField() { setMountedFlag(false) }
      export function snapshot() { return controller.snapshot }
      export function hasDraft() { return controller.hasDraft }
      export function change(value) { controller.change(value) }
      export function recover() { return controller.recover() }
      export const flush = flushPendingWrites
      export async function dispose() { root.unmount(); await flushPendingWrites() }
    `
  },
  bundle: true,
  write: false,
  platform: 'browser',
  format: 'iife',
  globalName: 'wave3Field',
  jsx: 'automatic',
  define: { 'process.env.NODE_ENV': '"production"' },
  plugins: [{
    name: 'field-services',
    setup(build) {
      build.onResolve({ filter: /\/rpc\/client$/ }, () => ({ path: 'rpc', namespace: 'fixture' }))
      build.onResolve({ filter: /\/SharedItemPresence$/ }, () => ({ path: 'presence', namespace: 'fixture' }))
      build.onLoad({ filter: /.*/, namespace: 'fixture' }, args => ({
        contents: args.path === 'rpc'
          ? 'export const rpc = window.fieldRpc'
          : 'export class SharedItemPresence { close() {} }'
      }))
    }
  }]
})

async function createFixture(t, handlers = {}) {
  const dom = new JSDOM('<div id="root"></div>', { url: 'http://localhost/', runScripts: 'outside-only', pretendToBeVisual: true })
  const calls = []
  let mounted
  const ready = new Promise(resolve => { mounted = resolve })
  dom.window.mounted = mounted
  dom.window.fieldRpc = {
    request(method, params) {
      calls.push({ method, params })
      if (handlers[method]) return handlers[method](params)
      if (method === 'collaboration/acquireField') {
        return Promise.resolve({ value: 'Elena', lease: { acquired: true, deviceId: 'owner', remainingMilliseconds: 30_000 } })
      }
      if (method === 'collaboration/recoverField') return Promise.resolve('Recovered edits/field.json')
      return Promise.resolve(true)
    }
  }
  dom.window.eval(bundle.outputFiles[0].text)
  const app = dom.window.wave3Field
  t.after(async () => { await app.dispose(); dom.window.close() })
  app.mount('Elena')
  await ready
  return { app, calls, dom }
}

for (const reason of [
  'Editing shared fields requires an active connection.',
  'This shared Codex field is no longer active.'
]) {
  test(`unmodified focused field does not block flush or unmount when release fails (${reason})`, async t => {
    let failRelease = false
    const f = await createFixture(t, {
      'collaboration/releaseField': () => failRelease ? Promise.reject(new Error(reason)) : Promise.resolve(true)
    })
    assert.equal(f.app.snapshot().phase, 'editing')
    assert.equal(f.app.hasDraft(), false)

    failRelease = true
    f.app.unmountField()
    await f.app.flush()

    assert.equal(f.app.snapshot().phase, 'idle')
    assert.equal(f.app.hasDraft(), false)
    assert.deepEqual(f.calls.map(c => c.method), ['collaboration/acquireField', 'collaboration/releaseField'])
  })
}

test('saved edits do not stay stuck if release fails right after writeField succeeds', async t => {
  const f = await createFixture(t, {
    'collaboration/writeField': () => Promise.resolve(),
    'collaboration/releaseField': () => Promise.reject(new Error('Editing shared fields requires an active connection.'))
  })
  assert.equal(f.app.snapshot().phase, 'editing')
  f.app.change('Helena')
  assert.equal(f.app.hasDraft(), true)

  await f.app.flush()

  assert.equal(f.app.snapshot().phase, 'idle')
  assert.equal(f.app.snapshot().value, 'Helena')
  assert.equal(f.app.hasDraft(), false)
  assert.deepEqual(f.calls.map(c => c.method), [
    'collaboration/acquireField',
    'collaboration/writeField',
    'collaboration/releaseField'
  ])
})

async function waitFor(predicate, timeoutMs = 1000) {
  const deadline = Date.now() + timeoutMs
  while (!predicate()) {
    if (Date.now() >= deadline) break
    await new Promise(resolve => setTimeout(resolve, 10))
  }
}

test('expired unmodified field skips releaseField, accepts remote updates, and flushes cleanly', async t => {
  const f = await createFixture(t, {
    'collaboration/acquireField': () => Promise.resolve({
      value: 'Elena',
      lease: { acquired: true, deviceId: 'owner', remainingMilliseconds: 15 }
    }),
    'collaboration/releaseField': () => Promise.reject(new Error('Should not release an expired lease'))
  })
  await waitFor(() => f.app.snapshot().phase === 'expired')
  assert.equal(f.app.snapshot().phase, 'expired')

  f.app.setStored('Miriam')
  await waitFor(() => f.app.snapshot().value === 'Miriam')
  assert.equal(f.app.snapshot().value, 'Miriam')

  await f.app.flush()
  assert.equal(f.app.snapshot().phase, 'idle')
  assert.deepEqual(f.calls.map(c => c.method), ['collaboration/acquireField'])
})

test('expired dirty field preserves draft across remote updates, blocks flush until recovered, and recovers cleanly', async t => {
  const f = await createFixture(t, {
    'collaboration/acquireField': () => Promise.resolve({
      value: 'Elena',
      lease: { acquired: true, deviceId: 'owner', remainingMilliseconds: 30 }
    }),
    'collaboration/writeField': () => Promise.reject(new Error('The field editing lease is not held.')),
    'collaboration/releaseField': () => Promise.reject(new Error('Should not release an expired lease'))
  })
  f.app.change('Unsaved draft')
  await waitFor(() => f.app.snapshot().phase === 'expired')
  assert.equal(f.app.snapshot().phase, 'expired')

  f.app.setStored('Remote update')
  await new Promise(resolve => setTimeout(resolve, 30))
  assert.equal(f.app.snapshot().value, 'Unsaved draft')
  assert.equal(f.app.hasDraft(), true)

  await assert.rejects(() => f.app.flush(), /lease is not held/)
  assert.equal(f.app.snapshot().phase, 'failed')
  assert.equal(f.app.hasDraft(), true)

  await f.app.recover()
  assert.equal(f.app.snapshot().phase, 'idle')
  assert.equal(f.app.snapshot().recoveryPath, 'Recovered edits/field.json')
  assert.equal(f.app.snapshot().error, '')
  await f.app.flush()
  const methods = f.calls.map(c => c.method)
  assert.ok(methods.includes('collaboration/writeField'))
  assert.ok(methods.includes('collaboration/recoverField'))
  assert.equal(methods.includes('collaboration/releaseField'), false)
})
