import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import path from 'node:path'
import { runInNewContext } from 'node:vm'
import test from 'node:test'
import { transformWithEsbuild } from 'vite'
import { loadRendererSource } from './renderer-source-loader.mjs'

const plain = (value) => JSON.parse(JSON.stringify(value))

const RENDERER = path.resolve(import.meta.dirname, '../src/renderer/src')

const i18nRoleStub = {
  relationshipRoleKeywords(kind) {
    const sets = {
      parent: new Set(['mother', 'father', 'parent']),
      child: new Set(['son', 'daughter', 'child']),
      partner: new Set(['spouse', 'wife', 'husband']),
      sibling: new Set(['brother', 'sister', 'sibling'])
    }
    return sets[kind] ?? new Set()
  }
}

const entry = (id, name, relationships = [], extra = {}) => ({
  id,
  name,
  displayName: name,
  surname: '',
  group: '',
  role: '',
  isWorldBible: false,
  entityType: 'character',
  relationships,
  ...extra
})

const tie = (role, target, targetIds) => ({ role, target, category: '', targetIds })

// ── Bug 2: Relationships Graph parent/child hierarchy ───────────────

test('graphTopology and layoutGraph place parents above children matching parentMap', () => {
  const layoutTypes = loadRendererSource('src/views/relationships/layoutTypes.ts', {})
  const layoutTopology = loadRendererSource('src/views/relationships/layoutTopology.ts', {
    '../../i18n': i18nRoleStub,
    './layoutTypes': layoutTypes
  })
  const familyPlacement = loadRendererSource('src/views/relationships/familyPlacement.ts', {
    './layoutTypes': layoutTypes
  })
  const layoutEdges = loadRendererSource('src/views/relationships/layoutEdges.ts', {
    './layoutTypes': layoutTypes
  })
  const layout = loadRendererSource('src/views/relationships/layout.ts', {
    '../../i18n': i18nRoleStub,
    './layoutTypes': layoutTypes,
    './layoutTopology': layoutTopology,
    './familyPlacement': familyPlacement,
    './layoutEdges': layoutEdges
  })

  // Convention: on Liam, "mother -> Amy" means Amy is Liam's mother.
  const liam = entry('liam', 'Liam', [tie('mother', 'Amy', ['amy'])])
  const amy = entry('amy', 'Amy', [tie('son', 'Liam', ['liam'])])

  const topo = layoutTopology.graphTopology([liam, amy])
  assert.deepEqual([...(topo.parentOf.get('liam') ?? [])], ['amy'])
  assert.deepEqual([...(topo.childrenOf.get('amy') ?? [])], ['liam'])
  assert.equal(topo.parentOf.get('amy'), undefined)

  const parents = layout.parentMap([liam, amy])
  assert.deepEqual(plain(parents), { liam: ['amy'] })

  const placed = layout.layoutGraph([liam, amy])
  const amyNode = placed.nodes.find((n) => n.id === 'amy')
  const liamNode = placed.nodes.find((n) => n.id === 'liam')
  assert.ok(amyNode && liamNode)
  assert.ok(amyNode.y < liamNode.y, `Expected parent Amy (y=${amyNode.y}) above child Liam (y=${liamNode.y})`)
})

// ── Bug 3: EntityTable columns for Characters & Custom Entities ─────

test('EntityTable columnsFor splits Character firstName/surname and uses actual custom primary field', async () => {
  const source = readFileSync(path.join(RENDERER, 'views/codex/EntityTable.tsx'), 'utf8')
  const { code } = await transformWithEsbuild(source, 'EntityTable.tsx', {
    loader: 'tsx',
    format: 'cjs',
    jsxFactory: 'jsx',
    jsxFragment: 'fragment'
  })
  const mod = { exports: {} }
  runInNewContext(code, { module: mod, exports: mod.exports, require: () => ({}) })
  const { columnsFor } = mod.exports

  const charCols = columnsFor('character')
  assert.deepEqual(
    plain(charCols.map((c) => c.field)),
    ['name', 'surname', 'role', 'group']
  )
  const elena = { id: 'c1', name: 'Elena Vance', firstName: 'Elena', surname: 'Vance', detail: 'Scout', group: 'Watch' }
  const madonna = { id: 'c2', name: 'Madonna', firstName: null, surname: null, detail: 'Bard', group: null }
  assert.equal(charCols[0].read(elena), 'Elena')
  assert.equal(charCols[1].read(elena), 'Vance')
  assert.equal(charCols[0].read(madonna), 'Madonna')
  assert.equal(charCols[1].read(madonna), '')

  // Custom entity with EntityRefList first and Leader second edits 'leader', not 'description'.
  const factionDef = {
    typeKey: 'faction',
    displayName: 'Faction',
    displayNamePlural: 'Factions',
    source: 'user',
    defaultFields: [
      { key: 'members', displayName: 'Members', type: 'EntityRefList', defaultValue: '[]', enumOptions: ['character'], required: false },
      { key: 'leader', displayName: 'Leader', type: 'String', defaultValue: '', enumOptions: null, required: false }
    ],
    features: { includeImages: true, includeRelationships: true, includeSections: true }
  }
  const factionCols = columnsFor('faction', factionDef)
  assert.deepEqual(
    plain(factionCols.map((c) => c.field)),
    ['name', 'leader', 'group']
  )
  assert.equal(factionCols[1].label, 'Leader')

  // Custom entity with no scalar default fields omits the detail column instead of writing 'description'.
  const minimalCols = columnsFor('order', { ...factionDef, typeKey: 'order', defaultFields: [factionDef.defaultFields[0]] })
  assert.deepEqual(
    plain(minimalCols.map((c) => c.field)),
    ['name', 'group']
  )
})

// ── Bug 9 & 18: Custom kinds & Family Tree viewport bounds ──────────

test('relationshipsModel discovers custom entity kinds and computes Family Tree fit bounds', () => {
  const familyTree = loadRendererSource('src/views/relationships/familyTree.ts', {})
  const { customKindsFrom, viewportBounds } = loadRendererSource('src/views/relationships/relationshipsModel.ts', {
    react: {},
    'react-i18next': {},
    '../../rpc/client': {},
    '../../stores/shellStore': {},
    '../../stores/wikiStore': {},
    '../../stores/projectStore': {},
    '../../stores/codexStore': {},
    './layout': { NODE_SIZE: { width: 120, height: 36 } },
    './kinshipLabel': {},
    './familyTree': familyTree
  })

  const nodes = [
    entry('c1', 'Mira', [], { entityType: 'character', group: 'House' }),
    entry('l1', 'Keep', [], { entityType: 'location', group: 'Castle' }),
    entry('f1', 'Iron Watch', [], { entityType: 'faction', group: 'Faction' }),
    entry('f2', 'Silver Guild', [], { entityType: 'faction', group: 'Faction' }),
    entry('s1', 'Elves', [], { entityType: 'species', group: 'Species' })
  ]
  assert.deepEqual(plain(customKindsFrom(nodes)), [
    { key: 'faction', label: 'Faction' },
    { key: 'species', label: 'Species' }
  ])

  const graphLayout = {
    nodes: [{ id: 'g1', name: 'G', x: 10, y: 20, entityType: 'character' }],
    edges: [],
    boxes: [],
    width: 600,
    height: 400
  }
  const treeLayout = {
    nodes: [{ id: 't1', name: 'T', generation: 0, x: 500, y: 600 }],
    edges: [],
    width: 800,
    height: 800
  }
  assert.deepEqual(plain(viewportBounds(graphLayout, null)), {
    minX: 10,
    minY: 20,
    maxX: 130,
    maxY: 56
  })
  assert.deepEqual(plain(viewportBounds(graphLayout, treeLayout)), {
    minX: 500,
    minY: 600,
    maxX: 500 + familyTree.TREE_NODE_WIDTH,
    maxY: 600 + familyTree.TREE_NODE_HEIGHT
  })
})

// ── Bug 11: Wiki store awaits pending writes before loading ─────────

test('wikiStore loadIndex and openArticle await pending writes before querying RPC', async () => {
  const order = []
  let resolveFlush
  const flushGate = new Promise((r) => {
    resolveFlush = r
  })
  const state = {}
  const zustand = {
    create(fn) {
      const set = (patch) => Object.assign(state, typeof patch === 'function' ? patch(state) : patch)
      const get = () => state
      Object.assign(state, fn(set, get))
      return { getState: get, setState: set }
    }
  }
  const { useWikiStore } = loadRendererSource('src/stores/wikiStore.ts', {
    zustand,
    '../rpc/client': {
      rpc: {
        request: async (method) => {
          order.push(`rpc:${method}`)
          if (method === 'wiki/index') return { scopes: [] }
          return { id: 'e1', title: 'Mira' }
        }
      }
    },
    './pendingWrites': {
      flushPendingWrites: async () => {
        order.push('flush:start')
        await flushGate
        order.push('flush:done')
      }
    },
    './codexStore': {
      relationshipsWritten: async () => {
        order.push('rel:done')
      }
    },
    './projectStore': {
      useProjectStore: { getState: () => ({ projectPath: '/p', activeBookId: 'b1' }) }
    }
  })

  const indexPromise = useWikiStore.getState().loadIndex(false)
  assert.deepEqual(order, ['flush:start'])
  resolveFlush()
  await indexPromise
  assert.deepEqual(order, ['flush:start', 'flush:done', 'rel:done', 'rpc:wiki/index'])

  order.length = 0
  await useWikiStore.getState().openArticle('character', 'e1')
  assert.deepEqual(order, ['flush:start', 'flush:done', 'rel:done', 'rpc:wiki/article'])
})

// ── Bug 1: codexStore handles locked update rejection cleanly ───────

test('codexStore updateField bumps restoredRevision and pushes locked toast on entity-locked', async () => {
  const toasts = []
  const state = {}
  const zustand = {
    create(fn) {
      const set = (patch) => Object.assign(state, typeof patch === 'function' ? patch(state) : patch)
      const get = () => state
      Object.assign(state, fn(set, get))
      return { getState: get, setState: set }
    }
  }
  const { useCodexStore } = loadRendererSource('src/stores/codexStore.ts', {
    zustand,
    '../rpc/client': {
      rpc: {
        request: async () => {
          throw new Error('entity-locked')
        }
      }
    },
    '../i18n': {
      default: { t: (key) => `t:${key}` }
    },
    './projectStore': {
      useProjectStore: { getState: () => ({ projectPath: '/p', activeBookId: 'b1' }) }
    },
    './hostBridgeStore': {
      useHostBridgeStore: { getState: () => ({ pushToast: (msg) => toasts.push(msg) }) }
    },
    './pendingWrites': { flushPendingWrites: async () => {} }
  })

  useCodexStore.setState({ selectedId: 'c1', selectedRecord: { id: 'c1', name: 'Mira', locked: true } })
  await useCodexStore.getState().updateField('name', 'Changed')

  assert.equal(useCodexStore.getState().restoredRevision, 1)
  assert.deepEqual(toasts, ['t:codexHub.lockedNotice'])
})

// ── Static wiring checks for UI bugs (4, 8, 10, 12, 13, 15, 17) ─────

test('Wave 4 Codex/Wiki/Relationships/Languages UI fixes are wired', () => {
  const codexView = readFileSync(path.join(RENDERER, 'views/codex/CodexView.tsx'), 'utf8')
  const customProps = readFileSync(path.join(RENDERER, 'views/codex/CustomPropsEditor.tsx'), 'utf8')
  const listsEditor = readFileSync(path.join(RENDERER, 'views/codex/EntityListsEditor.tsx'), 'utf8')
  const arrangeDialog = readFileSync(path.join(RENDERER, 'views/codex/ArrangeFieldsDialog.tsx'), 'utf8')
  const stateOverrides = readFileSync(path.join(RENDERER, 'views/codex/StateOverridesEditor.tsx'), 'utf8')
  const phoneSections = readFileSync(path.join(RENDERER, 'views/codex/PhoneEntitySections.tsx'), 'utf8')
  const wikiPages = readFileSync(path.join(RENDERER, 'views/wiki/WikiPages.tsx'), 'utf8')
  const wikiView = readFileSync(path.join(RENDERER, 'views/wiki/WikiView.tsx'), 'utf8')
  const languagesView = readFileSync(path.join(RENDERER, 'views/languages/LanguagesView.tsx'), 'utf8')
  const relModel = readFileSync(path.join(RENDERER, 'views/relationships/relationshipsModel.ts'), 'utf8')

  // Bug 4: CustomPropsEditor keyed by selectedId+restoredRevision and cancellation guard.
  assert.match(codexView, /<CustomPropsEditor key=\{`\$\{entityType\}:\$\{selectedId\}:\$\{restoredRevision\}`\}/)
  assert.match(customProps, /let active = true/)
  assert.match(customProps, /key=\{`\$\{selectedId\}:\$\{prop\.key\}`\}/)

  // Bug 8: WikiPageArticle registers pending write & WikiView selects newly created ID.
  assert.match(wikiPages, /registerPendingWrite\(flush/)
  assert.match(wikiView, /!existingIds\.has\(p\.id\)/)
  assert.match(wikiView, /clearArticle\(\)/)

  // Bug 10: EntityListsEditor reads fresh rowsRef and re-persists after inverseRole resolves.
  assert.match(listsEditor, /const freshRows = sharedRows \? displayed : rowsRef\.current/)
  assert.match(listsEditor, /if \(!sharedRows\) persistRelationships\(\)/)

  // Bug 12: ArrangeFieldsDialog saves on move and updates sheetVersion.
  assert.match(arrangeDialog, /save\(hidden, next\)/)
  assert.match(codexView, /onSaved=\{\(\) => setSheetVersion/)

  // Bug 13: StateOverridesEditor saves on chapter/scene change and resets scene to null.
  assert.match(stateOverrides, /chapter: next, scene: null/)
  assert.match(stateOverrides, /scene: next/)

  // Bug 15: includeImages and includeSections gated.
  assert.match(codexView, /\{includeImages && <EntityImages \/>\}/)
  assert.match(listsEditor, /const includeSections =/)
  assert.match(phoneSections, /customDef\?\.features\.includeImages/)

  // Bug 17: WikiView, relationshipsModel, LanguagesView subscribe to useBookScope.
  assert.match(wikiView, /useBookScope\(\)/)
  assert.match(relModel, /useBookScope\(\)/)
  assert.match(languagesView, /useBookScope\(\)/)
})
