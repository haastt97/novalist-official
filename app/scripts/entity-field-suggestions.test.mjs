import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { runInNewContext } from 'node:vm'
import test from 'node:test'
import { transformWithEsbuild } from 'vite'
import { loadRendererSource } from './renderer-source-loader.mjs'

const turn = () => new Promise(resolve => setImmediate(resolve))
const components = new Map()
for (const name of ['EntityDetailFields', 'EntityListsEditor', 'OverrideRelationships']) {
  const source = readFileSync(new URL(`../src/renderer/src/views/codex/${name}.tsx`, import.meta.url), 'utf8')
  const { code } = await transformWithEsbuild(source, `${name}.tsx`, {
    loader: 'tsx', format: 'cjs', jsxFactory: 'jsx', jsxFragment: 'fragment'
  })
  components.set(name, code)
}

function fixture(entityType = 'character', customDef, component = 'EntityDetailFields', relationships = [{ role: 'Ally', target: 'Saved target', inverseRole: 'Friend' }]) {
  const slots = [], effects = [], calls = [], timers = new Map()
  let writing = null
  // What the other entries hold back, row for row. Asked for apart from the record, so answered apart from it.
  let inverses = () => Promise.resolve(relationships.map(row => row.inverseRole ?? ''))
  let index = 0, project = { projectPath: '/one', activeBookId: 'book', activeDraftId: 'draft', workspaceEpoch: 1 }
  let props = { entityType, customDef, record: { id: 'one', name: 'Saved name', group: 'Saved group', parent: 'Saved parent', fields: { friend: 'Saved friend' }, relationships }, updateField: async () => {} }
  const react = {
    useId: () => 'field',
    useState(initial) {
      const at = index++
      if (!(at in slots)) slots[at] = typeof initial === 'function' ? initial() : initial
      return [slots[at], next => { slots[at] = typeof next === 'function' ? next(slots[at]) : next }]
    },
    useRef(initial) { const at = index++; return slots[at] ??= { current: initial } },
    useCallback(callback, deps) {
      const at = index++, old = slots[at]
      if (old && deps.every((value, i) => value === old.deps[i])) return old.callback
      slots[at] = { deps, callback }; return callback
    },
    useEffect(effect, deps) {
      const at = index++, old = slots[at]
      if (old && deps.every((value, i) => value === old.deps[i])) return
      effects.push(() => { old?.cleanup?.(); slots[at] = { deps, cleanup: effect() } })
    }
  }
  const rpc = { request(method, params, options) {
    if (method === 'sheets/get') return Promise.resolve({ hidden: [], order: [] })
    if (method === 'wiki/generatorAvailable') return Promise.resolve(false)
    if (method === 'entities/relationshipInverses') return inverses()
    return new Promise((resolve, reject) => {
      calls.push({ method, params, signal: options?.signal, resolve, reject })
      options?.signal.addEventListener('abort', () => reject(options.signal.reason), { once: true })
    })
  } }
  const codex = () => ({ entityType: props.entityType, selectedId: props.record.id, selectedRecord: props.record, restoredRevision: 0 })
  const dependencies = { react, '../../rpc/client': { rpc },
    '../../stores/projectStore': { useProjectStore: select => select(project) },
    '../../stores/codexStore': { useCodexStore: Object.assign(select => select(codex()), { getState: codex, setState() {} }),
      RELATIONSHIP_WRITES: 'entity-relationships:', relationshipsWritten: () => Promise.resolve() },
    '../../stores/pendingWrites': { persistPendingWrite: (_key, action) => {
      // As the registry does: at once when nothing is being written, otherwise after the write before it.
      const start = () => {
        const done = action()
        const mine = Promise.resolve(done).catch(() => {}).then(() => { if (writing === mine) writing = null })
        writing = mine
        return done
      }
      return writing ? writing.then(start) : start()
    }, registerPendingWrite: () => () => {} },
    './useEntitySections': { useEntitySections: () => ({ sections: [], setSections() {}, flushSections: async () => {} }) },
    './overrideModel': { apply() {} } }
  const module = { exports: {} }
  runInNewContext(components.get(component), { module, exports: module.exports, AbortController,
    setTimeout: callback => { const timer = {}; timers.set(timer, callback); return timer }, clearTimeout: timer => timers.delete(timer),
    jsx: (type, props, ...children) => typeof type === 'function' ? type({ ...props, children: children[0] }) : ({ type, props, children }), fragment: 'fragment',
    require(name) {
      if (name in dependencies) return dependencies[name]
      if (name === '../../collaboration/sharedMarkdown') return { proseBinding: () => undefined }
      if (name === '../../collaboration/SharedMetadataField') return { metadataBinding: () => undefined, SharedMetadataField: ({ children, value, onChange }) => children({ editable: true, value, change: next => onChange(typeof next === 'function' ? next(value) : next) }) }
      if (name === '../../stores/codexStore') return { useCodexStore: select => select({ selectedRecord: props.record }) }
      if (name === 'react-i18next') return { useTranslation: () => ({ t: key => key }) }
      if (name === './useEntityFieldSuggestions') return loadRendererSource('src/views/codex/useEntityFieldSuggestions.ts', dependencies, { AbortController })
      if (name === '../../shell/contentDirection') return loadRendererSource('src/shell/contentDirection.ts')
      return {}
    }
  })
  return { calls,
    render() {
      index = 0
      const tree = module.exports[component]({ ...props, selectedId: props.record.id,
        scope: { chapter: 'chapter', scene: 'scene' }, baseRelationships: props.record.relationships })
      effects.splice(0).forEach(effect => effect()); return tree
    },
    flushTimers() { const callbacks = [...timers.values()]; timers.clear(); callbacks.forEach(callback => callback()) },
    record(id) { props = { ...props, record: { ...props.record, id } } },
    override(value) { props = { ...props, override: value } },
    inverses(next) { inverses = typeof next === 'function' ? next : () => Promise.resolve(next) },
    project(path) { project = { ...project, projectPath: path } },
    unmount() { slots.forEach(slot => slot?.cleanup?.()) }
  }
}

function nodes(tree) {
  return [tree, ...(tree?.children ?? []).flat(Infinity).filter(child => child && typeof child === 'object').flatMap(nodes)]
}
const input = (tree, label) => nodes(tree).find(node => node.type === 'input' && node.props['aria-label'] === label)

for (const [type, label, value, method, params, customDef] of [
  ['character', 'entityEditor.groupPlaceholder', 'Saved group', 'entities/groups', undefined],
  ['location', 'entityEditor.parentLocation', 'Saved parent', 'entities/list', ['location']],
  ['custom', 'Friend', 'Saved friend', 'entities/list', ['character'], { defaultFields: [{ key: 'friend', displayName: 'Friend', type: 'EntityRef', enumOptions: ['character'] }] }]
]) test(`${type} suggestions wait for focus while the stored field stays visible`, async () => {
  const f = fixture(type, customDef)
  const field = input(f.render(), label)
  assert.equal(field.props.defaultValue, value)
  assert.equal(f.calls.length, 0, 'mounting detail fields must not scan entity lists')
  field.props.onFocus()
  field.props.onFocus()
  assert.equal(f.calls.length, 1, 'repeated focus shares the request')
  assert.equal(f.calls[0].method, method)
  assert.deepEqual(f.calls[0].params && [...f.calls[0].params], params)
  f.calls[0].resolve(method === 'entities/groups' ? ['Other group'] : [{ name: 'Other name' }])
  await turn()
  input(f.render(), label).props.onFocus()
  assert.equal(f.calls.length, 1, 'completed suggestions are reused in the same record')
  assert.equal(input(f.render(), label).props.defaultValue, value)
})

test('record switches, project switches and unmount abort pending picker reads', async () => {
  const f = fixture()
  const focus = () => input(f.render(), 'entityEditor.groupPlaceholder').props.onFocus()
  focus()
  f.record('two')
  f.render()
  assert.equal(f.calls[0].signal.aborted, true)
  focus()
  f.project('/two')
  f.render()
  assert.equal(f.calls[1].signal.aborted, true)
  focus()
  f.unmount()
  assert.equal(f.calls[2].signal.aborted, true)
  await turn()
})

for (const component of ['EntityListsEditor', 'OverrideRelationships']) {
  const targetInput = tree => nodes(tree).find(node => node.type === 'input' && node.props.placeholder === 'entityEditor.targetNames')
  test(`${component} loads relationship suggestions only on focus and preserves row autosave`, async () => {
    const f = fixture('character', undefined, component)
    f.render()
    const target = targetInput(f.render())
    assert.equal(target.props.value, 'Saved target')
    assert.equal(f.calls.length, 0, 'stored relationship rows need no suggestion scan')
    target.props.onFocus()
    target.props.onFocus()
    assert.equal(f.calls.length, 1)
    assert.equal(f.calls[0].method, 'entities/relationshipSuggestions')
    f.calls[0].resolve({ characterNames: ['Other target'], roles: ['Other role'] })
    await turn()
    targetInput(f.render()).props.onFocus()
    assert.equal(f.calls.length, 1)
    targetInput(f.render()).props.onChange({ target: { value: 'Edited target' } })
    targetInput(f.render()).props.onBlur()
    f.flushTimers()
    const save = f.calls[1]
    assert.equal(save.method, component === 'EntityListsEditor' ? 'entities/setRelationships' : 'entities/setOverrideRelationships')
    assert.equal(save.params[component === 'EntityListsEditor' ? 1 : 3][0].target, 'Edited target')
  })
  test(`${component} cancels suggestion reads when its entry changes or unmounts`, async () => {
    const f = fixture('character', undefined, component)
    f.render()
    targetInput(f.render()).props.onFocus()
    f.record('two')
    f.render()
    assert.equal(f.calls[0].signal.aborted, true)
    targetInput(f.render()).props.onFocus()
    f.unmount()
    assert.equal(f.calls[1].signal.aborted, true)
    await turn()
  })
}

test('EntityListsEditor writes a row that was typed and never left when its entry goes away', async () => {
  const targetInput = tree => nodes(tree).find(node => node.type === 'input' && node.props.placeholder === 'entityEditor.targetNames')
  const f = fixture('character', undefined, 'EntityListsEditor')
  f.render()
  targetInput(f.render()).props.onChange({ target: { value: 'Typed target' } })
  f.render()
  f.flushTimers()
  assert.equal(f.calls.length, 0, 'typing alone does not write: a half-typed name is not a relationship yet')
  f.unmount()
  const save = f.calls.find(call => call.method === 'entities/setRelationships')
  assert.ok(save, 'the row still in the box is written when the editor goes away')
  assert.deepEqual([...save.params].slice(0, 1).concat(save.params[2]), ['one', 'character'])
  assert.equal(save.params[1][0].target, 'Typed target')
  await turn()
})

const relationshipRows = tree => nodes(tree).filter(node => node.props?.className === 'entity-rel-row')
const rowBoxes = row => nodes(row).filter(node => node.type === 'input').map(node => node.props.value)
const rowInput = (row, at) => nodes(row).filter(node => node.type === 'input')[at]
const ROLE = 0, TARGET = 1, INVERSE = 2
const inverseLookup = f => f.calls.find(call => call.method === 'entities/inverseRole')

/** A new row whose role has just been typed and left, with the suggestion for it still on its way. */
function awaitingSuggestion(rows = [{ role: '', target: '' }], at = rows.length - 1) {
  const f = fixture('character', undefined, 'EntityListsEditor', rows)
  f.render()
  const row = () => relationshipRows(f.render())[at]
  rowInput(row(), ROLE).props.onChange({ target: { value: 'Mentor' } })
  rowInput(row(), ROLE).props.onBlur()
  assert.deepEqual([...inverseLookup(f).params], ['Mentor'])
  return f
}

test('a suggested inverse that arrives late keeps the target typed in the meantime', async () => {
  const f = awaitingSuggestion()
  rowInput(relationshipRows(f.render())[0], TARGET).props.onChange({ target: { value: 'Bram' } })
  inverseLookup(f).resolve('Student')
  await turn()
  assert.deepEqual(rowBoxes(relationshipRows(f.render())[0]), ['Mentor', 'Bram', 'Student'])
})

test('a suggested inverse that arrives late does not replace one typed in the meantime', async () => {
  const f = awaitingSuggestion()
  rowInput(relationshipRows(f.render())[0], INVERSE).props.onChange({ target: { value: 'Pupil' } })
  inverseLookup(f).resolve('Student')
  await turn()
  assert.deepEqual(rowBoxes(relationshipRows(f.render())[0]), ['Mentor', '', 'Pupil'])
})

test('a suggested inverse is dropped when its row now holds another role', async () => {
  const f = awaitingSuggestion()
  rowInput(relationshipRows(f.render())[0], ROLE).props.onChange({ target: { value: 'Rival' } })
  inverseLookup(f).resolve('Student')
  await turn()
  assert.deepEqual(rowBoxes(relationshipRows(f.render())[0]), ['Rival', '', ''])
})

test('a suggested inverse is dropped when a row was removed while it was on its way', async () => {
  const f = awaitingSuggestion([{ role: 'Ally', target: 'Saved target' }, { role: '', target: '' }])
  nodes(relationshipRows(f.render())[0]).find(node => node.type === 'button').props.onClick()
  inverseLookup(f).resolve('Student')
  await turn()
  assert.deepEqual(relationshipRows(f.render()).map(rowBoxes), [['Mentor', '', '']])
})

test('a suggested inverse for the entry that was left does not land on the one now open', async () => {
  const f = awaitingSuggestion()
  f.record('two')
  f.render()
  inverseLookup(f).resolve('Student')
  await turn()
  assert.deepEqual(relationshipRows(f.render()).map(rowBoxes), [['', '', '']])
  f.unmount()
  assert.deepEqual(
    f.calls.filter(call => call.method === 'entities/setRelationships').map(call => call.params[0]),
    ['one'],
    'only the entry that was typed into is written')
})

test('OverrideRelationships writes a row that was typed and never left when its scope goes away', async () => {
  const f = fixture('character', undefined, 'OverrideRelationships')
  f.render()
  rowInput(relationshipRows(f.render())[0], TARGET).props.onChange({ target: { value: 'Typed target' } })
  f.render()
  assert.equal(f.calls.length, 0, 'typing alone does not write')
  f.unmount()
  const save = f.calls.find(call => call.method === 'entities/setOverrideRelationships')
  assert.ok(save, 'the row still in the box is written when the editor goes away')
  assert.deepEqual([...save.params].slice(0, 3), ['one', 'chapter', 'scene'])
  assert.equal(save.params[3][0].target, 'Typed target')
  await turn()
})

test('OverrideRelationships keeps what is being typed when the echo of an earlier save arrives', async () => {
  const f = fixture('character', undefined, 'OverrideRelationships')
  f.render()
  rowInput(relationshipRows(f.render())[0], ROLE).props.onChange({ target: { value: 'Rival' } })
  rowInput(relationshipRows(f.render())[0], ROLE).props.onBlur()
  const saved = f.calls.find(call => call.method === 'entities/setOverrideRelationships').params[3]
  rowInput(relationshipRows(f.render())[0], TARGET).props.onChange({ target: { value: 'Bram' } })
  // The record as that save left it reaches the editor while the target is still being typed.
  f.override({ chapter: 'chapter', scene: 'scene', relationships: saved.map(row => ({ ...row })) })
  assert.deepEqual(rowBoxes(relationshipRows(f.render())[0]), ['Rival', 'Bram'])
  assert.deepEqual(rowBoxes(relationshipRows(f.render())[0]), ['Rival', 'Bram'])
})

test('a changed inverse is sent with what its box showed, and what the write left there is what the next change is a change of', async () => {
  const f = fixture('character', undefined, 'EntityListsEditor')
  f.render()
  await turn()
  const edit = value => {
    rowInput(relationshipRows(f.render())[0], INVERSE).props.onChange({ target: { value } })
    rowInput(relationshipRows(f.render())[0], INVERSE).props.onBlur()
    f.flushTimers()
    return f.calls.filter(call => call.method === 'entities/setRelationships').at(-1)
  }

  // The other entry calls this "Friend": that is the row there this edit renames.
  const first = edit('Pal')
  assert.deepEqual({ ...first.params[1][0] },
    { role: 'Ally', target: 'Saved target', inverseRole: 'Pal', category: '', loadedInverseRole: 'Friend' })

  f.inverses(['Pal'])
  first.resolve({ id: 'one', relationships: [{ role: 'Ally', target: 'Saved target' }] })
  await turn()
  assert.equal(edit('Chum').params[1][0].loadedInverseRole, 'Pal')
  assert.deepEqual(rowBoxes(relationshipRows(f.render())[0]), ['Ally', 'Saved target', 'Chum'])
})

test('the inverse boxes are filled from what the other entries hold back, and a box typed in meanwhile keeps what was typed', async () => {
  let answer
  const f = fixture('character', undefined, 'EntityListsEditor', [{ role: 'Ally', target: 'Saved target' }, { role: 'Foe', target: 'Other' }])
  f.inverses(() => new Promise(resolve => { answer = resolve }))
  f.render()
  await turn()
  assert.deepEqual(relationshipRows(f.render()).map(rowBoxes), [['Ally', 'Saved target', ''], ['Foe', 'Other', '']])
  rowInput(relationshipRows(f.render())[1], INVERSE).props.onChange({ target: { value: 'Enemy' } })
  answer(['Friend', 'Rival'])
  await turn()
  assert.deepEqual(relationshipRows(f.render()).map(rowBoxes), [['Ally', 'Saved target', 'Friend'], ['Foe', 'Other', 'Enemy']])

  rowInput(relationshipRows(f.render())[1], INVERSE).props.onBlur()
  f.flushTimers()
  const save = f.calls.find(call => call.method === 'entities/setRelationships')
  assert.deepEqual(save.params[1].map(row => [row.inverseRole, row.loadedInverseRole]), [['Friend', 'Friend'], ['Enemy', 'Rival']])
})

test('a correction made while the save before it is still on its way knows what that save wrote', async () => {
  const f = fixture('character', undefined, 'EntityListsEditor', [{ role: 'Ally', target: 'Saved target', inverseRole: '' }])
  f.render()
  const edit = value => {
    rowInput(relationshipRows(f.render())[0], INVERSE).props.onChange({ target: { value } })
    rowInput(relationshipRows(f.render())[0], INVERSE).props.onBlur()
    f.flushTimers()
  }
  const saves = () => f.calls.filter(call => call.method === 'entities/setRelationships')

  edit('Frend')
  assert.equal(saves()[0].params[1][0].loadedInverseRole, '')
  // Corrected and left again before the first save has been answered.
  edit('Friend')
  assert.equal(saves().length, 1, 'the second write waits for the first, as it does in the registry')
  f.inverses(['Frend'])
  saves()[0].resolve({ id: 'one', relationships: [{ role: 'Ally', target: 'Saved target' }] })
  await turn()
  assert.deepEqual([saves()[1].params[1][0].inverseRole, saves()[1].params[1][0].loadedInverseRole], ['Friend', 'Frend'])
})

