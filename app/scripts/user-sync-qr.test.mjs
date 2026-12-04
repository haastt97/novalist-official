import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import test from 'node:test'
import { MessageChannel } from 'node:worker_threads'
import { build } from 'esbuild'
import { JSDOM } from 'jsdom'
import qrcode from 'qrcode-generator'

const pairingCode = 'novalist-sync:example-local-pairing-code'
const directory = fileURLToPath(new URL('..', import.meta.url))
const bundle = await build({
  stdin: { resolveDir: directory, loader: 'tsx', contents: `
    import React, { act, useState } from 'react'
    import { createRoot } from 'react-dom/client'
    import { createInstance } from 'i18next'
    import { I18nextProvider } from 'react-i18next'
    import en from './src/renderer/src/locales/en.json'
    import { PairingCode, PairingCodeInput } from './src/renderer/src/views/user-sync/PairingCode'
    let root
    function Pairing({ code }) {
      const [value, setValue] = useState('')
      return <><PairingCode value={code} /><PairingCodeInput value={value} onChange={setValue} /></>
    }
    export async function mount(code) {
      const i18n = createInstance()
      await i18n.init({ lng: 'en', resources: { en: { translation: en } } })
      root = createRoot(document.getElementById('host'))
      await act(async () => root.render(<I18nextProvider i18n={i18n}><Pairing code={code} /></I18nextProvider>))
    }
    export async function unmount() {
      if (!root) return
      await act(async () => root.unmount())
      root = null
    }
    export async function click(button) { await act(async () => button.click()) }
    export async function run(callback) { await act(callback) }
  ` },
  bundle: true, write: false, platform: 'browser', format: 'iife', globalName: 'pairingFixture',
  jsx: 'automatic', define: { 'process.env.NODE_ENV': '"development"' }, loader: { '.css': 'empty' }
})

function qrPixels(value) {
  const code = qrcode(0, 'M')
  code.addData(value)
  code.make()
  const modules = code.getModuleCount()
  const size = (modules + 8) * 6
  const pixels = new Uint8ClampedArray(size * size * 4).fill(255)
  for (let y = 0; y < modules; ++y) {
    for (let x = 0; x < modules; ++x) {
      if (!code.isDark(y, x)) continue
      for (let dy = 0; dy < 6; ++dy) {
        for (let dx = 0; dx < 6; ++dx) {
          const offset = (((y + 4) * 6 + dy) * size + (x + 4) * 6 + dx) * 4
          pixels.fill(0, offset, offset + 3)
        }
      }
    }
  }
  return { pixels, size }
}

async function fixture(t, options) {
  const dom = new JSDOM('<div id="host"></div>', {
    url: 'http://localhost', runScripts: 'outside-only', pretendToBeVisual: true
  })
  const { window } = dom
  const copied = []
  const channels = []
  window.MessageChannel = class extends MessageChannel {
    constructor() { super(); channels.push(this) }
  }
  window.IS_REACT_ACT_ENVIRONMENT = true
  window.novalist = { copyText: value => copied.push(value), capturePairingCodeImage: options?.capture }
  if (options?.getUserMedia) {
    Object.defineProperty(window.navigator, 'mediaDevices', { value: { getUserMedia: options.getUserMedia } })
  }
  if (options?.frame) {
    const { pixels, size } = options.frame
    Object.defineProperties(window.HTMLVideoElement.prototype, {
      videoWidth: { value: size },
      videoHeight: { value: size },
      play: { value: () => Promise.resolve() }
    })
    Object.defineProperties(window.HTMLImageElement.prototype, {
      naturalWidth: { value: size },
      naturalHeight: { value: size },
      decode: { value: () => Promise.resolve() }
    })
    window.HTMLCanvasElement.prototype.getContext = function () {
      return { canvas: this, drawImage() {}, getImageData: () => ({ data: pixels }) }
    }
  }
  window.eval(bundle.outputFiles[0].text)
  const app = window.pairingFixture
  t.after(async () => {
    await app.unmount()
    window.close()
    for (const channel of channels) { channel.port1.close(); channel.port2.close() }
  })
  await app.mount(pairingCode)
  return {
    app,
    window,
    copied,
    button: label => [...window.document.querySelectorAll('button')].find(button => button.textContent.trim() === label)
  }
}

test('displays a local QR image and offers a copy and paste fallback without a camera', async t => {
  const f = await fixture(t)
  const image = f.window.document.querySelector('img[alt="Device pairing QR code"]')
  assert.match(image.src, /^data:image\/gif;base64,/)
  await f.app.click(f.button('Copy pairing code'))
  assert.deepEqual(f.copied, [pairingCode])
  assert.equal(f.window.document.querySelector('textarea').value, '')
  assert.equal(f.button('Scan QR code'), undefined)
})

test('decodes the native camera image locally into the pairing field', async t => {
  const f = await fixture(t, {
    capture: async () => 'data:image/jpeg;base64,YWJj',
    frame: qrPixels(pairingCode)
  })
  await f.app.click(f.button('Scan QR code'))
  assert.equal(f.window.document.querySelector('textarea').value, pairingCode)
  assert.equal(f.window.document.querySelector('[role="alert"]'), null)
})

test('leaves other QR contents out of the pairing field', async t => {
  const f = await fixture(t, {
    capture: async () => 'data:image/jpeg;base64,YWJj',
    frame: qrPixels('https://example.test/')
  })
  await f.app.click(f.button('Scan QR code'))
  assert.equal(f.window.document.querySelector('textarea').value, '')
  assert.match(f.window.document.querySelector('[role="alert"]').textContent, /No Novalist pairing code/)
})

test('stops a camera granted after the setup was closed', async t => {
  let captureStarted
  const started = new Promise(resolve => { captureStarted = resolve })
  let grant
  const capture = new Promise(resolve => { grant = resolve })
  const f = await fixture(t, { getUserMedia: () => { captureStarted(); return capture }, frame: qrPixels(pairingCode) })
  await f.app.click(f.button('Scan QR code'))
  await started
  await f.app.unmount()
  const track = new f.window.EventTarget()
  let stopped = 0
  track.stop = () => { ++stopped }
  await f.app.run(async () => grant({ getTracks: () => [track] }))
  assert.equal(stopped, 1)
})

test('stops the live camera once a pairing code has been read', { timeout: 2000 }, async t => {
  const track = new EventTarget()
  track.readyState = 'live'
  let finish
  const stopped = new Promise(resolve => { finish = resolve })
  track.stop = finish
  const f = await fixture(t, {
    getUserMedia: async () => ({ getTracks: () => [track] }),
    frame: qrPixels(pairingCode)
  })
  await f.app.click(f.button('Scan QR code'))
  await f.app.run(() => stopped)
  assert.equal(f.window.document.querySelector('textarea').value, pairingCode)
  assert.equal(f.window.document.querySelector('video').srcObject, null)
})
