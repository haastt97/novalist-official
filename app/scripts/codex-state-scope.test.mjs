import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import { runInNewContext } from 'node:vm'
import { transform } from 'esbuild'
import { JSDOM } from 'jsdom'
import React, { act } from 'react'
import { createRoot } from 'react-dom/client'
import * as jsx from 'react/jsx-runtime'

test('Codex distinguishes repeated titles and follows a selected scene across chapters', async (t) => {
  const { window } = new JSDOM('<div id="host"></div>')
  globalThis.window = window
  globalThis.IS_REACT_ACT_ENVIRONMENT = true
  const root = createRoot(window.document.getElementById('host'))
  t.after(async () => {
    await act(() => root.unmount())
    window.close()
    delete globalThis.window
    delete globalThis.IS_REACT_ACT_ENVIRONMENT
  })
  const chapters = [
    { guid: 'one', title: 'A', scenes: [{ id: 'first', title: 'Return' }, { id: 'last', title: 'Return' }] },
    { guid: 'two', title: 'B', scenes: [] }
  ]
  const store = { entityType: 'character', selectedRecord: {
    id: 'mira', stateOverrides: [{ id: 'state', chapter: 'one', scene: 'Return', gone: true }]
  } }
  const calls = []
  const dependencies = {
    react: React, 'react/jsx-runtime': jsx,
    'react-i18next': { useTranslation: () => ({ t: key => key }) },
    'lucide-react': { Plus: () => null, Trash2: () => null },
    '../../shell/MarkdownEditor': { MarkdownEditor: ({ placeholder }) => React.createElement('textarea', { placeholder }) },
    '../../stores/projectStore': { useProjectStore: select => select({ chapters }) },
    '../../stores/codexStore': { useCodexStore: Object.assign(select => select(store),
      { setState: change => Object.assign(store, change(store)) }) },
    '../../collaboration/sharedMarkdown': { proseBinding: () => undefined },
    '../../collaboration/SharedMetadataField': { metadataBinding: () => undefined,
      SharedMetadataField: ({ children, value, onChange }) => children({ value, editable: true, change: onChange }) },
    '../../rpc/client': { rpc: { request: async (method, params) => {
      assert.equal(method, 'entities/setStateOverrides')
      calls.push(params[2][0])
      return params[2]
    } } }
  }
  const source = readFileSync(new URL('../src/renderer/src/views/codex/StateOverridesEditor.tsx', import.meta.url), 'utf8')
  const { code } = await transform(source, { loader: 'tsx', jsx: 'automatic', format: 'cjs' })
  const module = { exports: {} }
  runInNewContext(code, { module, require: name => dependencies[name] })
  const render = () => act(async () => root.render(React.createElement(module.exports.StateOverridesEditor,
    { entityId: 'mira', entityType: 'character' })))
  const change = (select, value) => act(async () => {
    select.value = value
    select.dispatchEvent(new window.Event('change', { bubbles: true }))
  })
  await render()
  const [chapter, scene] = window.document.querySelectorAll('select')
  assert.equal(scene.selectedOptions[0].disabled, true, 'ambiguous title needs an explicit selection')
  assert.equal(calls.length, 0)
  assert.deepEqual([...scene.options].slice(-2).map(item => item.textContent), ['1. Return', '2. Return'])
  await change(scene, 'last')
  assert.equal(calls.at(-1).scene, 'last')
  assert.equal(calls.at(-1).gone, true)
  chapters[1].scenes.push({ ...chapters[0].scenes.pop(), title: 'Renamed' })
  await render()
  assert.equal(chapter.value, 'two')
  assert.equal(scene.value, 'last')
  assert.equal(scene.selectedOptions[0].textContent, '1. Renamed')
  await change(chapter, 'one')
  assert.equal(calls.at(-1).chapter, 'one')
  assert.equal(calls.at(-1).scene, null)
  assert.equal(store.selectedRecord.stateOverrides[0].scene, null, 'the selection survives remounting the editor')
  assert.equal(window.document.querySelector('input[type=text]'), null)
  assert.equal(window.document.querySelectorAll('textarea').length, 1, 'only a departure note belongs here')
  await act(async () => window.document.querySelector('input[type=checkbox]').click())
  assert.equal(window.document.querySelectorAll('textarea').length, 0, 'a note alone would not survive a save')
  store.selectedRecord = { id: 'mira', stateOverrides: [{ ...calls.at(-1), gone: true, note: 'Last appearance' }] }
  await render()
  assert.equal(window.document.querySelector('input[type=checkbox]').disabled, true, 'clearing departure must not drop a note')
})
