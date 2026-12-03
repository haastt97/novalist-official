import test from 'node:test'
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import vm from 'node:vm'
import { fileURLToPath } from 'node:url'
import { loadRendererSource } from './renderer-source-loader.mjs'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const appDir = path.resolve(__dirname, '..')
const rendererDir = path.join(appDir, 'src', 'renderer')
const read = (rel) => fs.readFileSync(path.join(rendererDir, rel), 'utf8')
const turn = () => new Promise((resolve) => setImmediate(resolve))

function reactHarness() {
  const state = []
  const refs = []
  const cleanups = []
  const timers = new Map()
  let stateIndex = 0
  let refIndex = 0
  const react = {
    useState(initial) {
      const idx = stateIndex++
      if (idx >= state.length) state.push(typeof initial === 'function' ? initial() : initial)
      const setter = (next) => {
        state[idx] = typeof next === 'function' ? next(state[idx]) : next
      }
      return [state[idx], setter]
    },
    useRef(initial) {
      const idx = refIndex++
      if (idx >= refs.length) refs.push({ current: initial })
      return refs[idx]
    },
    useCallback: (fn) => fn,
    useEffect(fn) {
      const cleanup = fn()
      if (typeof cleanup === 'function') cleanups.push(cleanup)
    }
  }
  return {
    react,
    state,
    timers,
    unmount() {
      while (cleanups.length) cleanups.pop()()
    },
    globals: {
      setTimeout: (fn) => {
        const id = Symbol('timer')
        timers.set(id, fn)
        return id
      },
      clearTimeout: (id) => {
        timers.delete(id)
      }
    }
  }
}

// ── Bug 1: Research CSP & per-segment URL encoding ──

test('Bug 1: index.html CSP allows novalist-project: in media-src and object-src', () => {
  const html = read('index.html')
  assert.match(html, /media-src[^;"]*novalist-project:/)
  assert.match(html, /object-src[^;"]*novalist-project:/)
})

test('Bug 1: ResearchEditor and GalleryView encode URL segments individually instead of encodeURI', () => {
  const research = read('src/views/library/ResearchEditor.tsx')
  const gallery = read('src/views/library/GalleryView.tsx')
  assert.doesNotMatch(research, /encodeURI\(/)
  assert.doesNotMatch(gallery, /encodeURI\(/)
  assert.match(research, /split\('\/'\)\.map\(encodeURIComponent\)\.join\('\/'\)/)
  assert.match(gallery, /split\('\/'\)\.map\(encodeURIComponent\)\.join\('\/'\)/)
})

// ── Bug 2: Gallery replaces window.prompt with in-app modal dialog ──

test('Bug 2: GalleryView removes window.prompt and uses an accessible modal with dismissOnAndroidBack', () => {
  const gallery = read('src/views/library/GalleryView.tsx')
  assert.doesNotMatch(gallery, /window\.prompt/)
  assert.match(gallery, /dialog-overlay/)
  assert.match(gallery, /dialog-card/)
  assert.match(gallery, /dismissOnAndroidBack/)
})

// ── Bug 3: World Bible & ./ images resolve against project root in 2D and 3D maps ──

test('Bug 3: 2D and 3D map image URL resolvers handle book, World Bible, ./, and #/? paths', () => {
  const src2d = read('public/map/image-rendering.js')
  const src3d = read('public/map/map3d/map-content.js')

  const extractResolver = (source, name) => {
    const helperMatch = source.match(/function projectRootOf[\s\S]*?\n\}/)
    const resolverMatch = source.match(new RegExp(`export (function ${name}[\\s\\S]*?\\n\\})`))
    assert.ok(helperMatch && resolverMatch, `Could not extract ${name}`)
    return vm.runInNewContext(`${helperMatch[0]}\n${resolverMatch[1]}\n${name}`)
  }

  for (const [label, resolve] of [
    ['2D', extractResolver(src2d, 'resolveMapImageUrl')],
    ['3D', extractResolver(src3d, 'resolveMap3DImageUrl')]
  ]) {
    const bookBase = 'novalist-project://nl/Book%201/'
    assert.equal(
      resolve(bookBase, 'Images/map #1?.png'),
      'novalist-project://nl/Book%201/Images/map%20%231%3F.png',
      `${label} book-relative image`
    )
    assert.equal(
      resolve(bookBase, 'World Bible/Images/realm.png'),
      'novalist-project://nl/World%20Bible/Images/realm.png',
      `${label} World Bible image with space`
    )
    assert.equal(
      resolve(bookBase, 'WorldBible\\Images\\crest.png'),
      'novalist-project://nl/WorldBible/Images/crest.png',
      `${label} Windows backslash WorldBible image`
    )
    assert.equal(
      resolve(bookBase, './Book2/Images/shared#2.png'),
      'novalist-project://nl/Book2/Images/shared%232.png',
      `${label} explicit ./ project-relative image`
    )
  }
})

// ── Bug 6: RpcClient multi-subscriber notifications & ExtensionWebView cleanup ──

test('Bug 6: RpcClient.onNotification supports multiple subscribers, isolates errors, and unsubscribes', () => {
  const framing = loadRendererSource('../shared/rpcFraming.ts', {}, { TextEncoder, TextDecoder })
  const rpcMod = loadRendererSource('src/rpc/client.ts', {
    '../../../shared/rpcFraming': framing
  }, {
    window: { addEventListener: () => {}, novalist: { requestBackendPort: () => {} } }
  })

  const client = new rpcMod.RpcClient()
  const receivedA = []
  const receivedB = []
  const unsubA = client.onNotification('extensions/webviewPosted', (p) => receivedA.push(p))
  const unsubThrow = client.onNotification('extensions/webviewPosted', () => { throw new Error('boom') })
  const unsubB = client.onNotification('extensions/webviewPosted', (p) => receivedB.push(p))

  const fakePort = { postMessage: () => {}, close: () => {}, onmessage: null }
  client.attach(fakePort)

  const originalError = console.error
  console.error = () => {}
  try {
    fakePort.onmessage({ data: framing.encodeRpcFrame({ jsonrpc: '2.0', method: 'extensions/webviewPosted', params: ['extA', 'v1', '{}'] }) })
    assert.equal(receivedA.length, 1)
    assert.equal(receivedB.length, 1)

    unsubA()
    unsubThrow()
    fakePort.onmessage({ data: framing.encodeRpcFrame({ jsonrpc: '2.0', method: 'extensions/webviewPosted', params: ['extB', 'v2', '{}'] }) })
    assert.equal(receivedA.length, 1)
    assert.equal(receivedB.length, 2)

    unsubB()
    fakePort.onmessage({ data: framing.encodeRpcFrame({ jsonrpc: '2.0', method: 'extensions/webviewPosted', params: ['extB', 'v2', '{}'] }) })
    assert.equal(receivedB.length, 2)
  } finally {
    console.error = originalError
  }

  const webviewSrc = read('src/views/extensions/ExtensionWebView.tsx')
  assert.match(webviewSrc, /const stopNotifications = rpc\.onNotification/)
  assert.match(webviewSrc, /stopNotifications\(\)/)
})

// ── Bug 7: Extensions reload renderer plugins + cleanup scene listeners + cache bust ──

test('Bug 7: extensionsStore reloads renderer plugins on mutations and pluginHost cleans listeners & busts cache', () => {
  const storeSrc = read('src/stores/extensionsStore.ts')
  for (const method of ['setEnabled:', 'install:', 'uninstall:', 'refreshInstalled:']) {
    const idx = storeSrc.indexOf(method)
    assert.ok(idx >= 0, `Missing ${method}`)
    const slice = storeSrc.slice(idx, idx + 450)
    assert.match(slice, /await reloadPlugins\(\)/, `${method} must reload renderer plugins`)
  }

  const hostSrc = read('src/shell/pluginHost.ts')
  assert.match(hostSrc, /sceneUnsubscribers\.add\(unsubscribe\)/)
  assert.match(hostSrc, /for \(const unsubscribe of \[\.\.\.sceneUnsubscribers\]\) unsubscribe\(\)/)
  assert.match(hostSrc, /reloadGeneration\+\+/)
  assert.match(hostSrc, /v=\$\{reloadGeneration\}/)
})

// ── Bug 8: MapsView ownership guard & book/draft reload for Maps/Style/Dialogue/Gallery ──

test('Bug 8: useMapPersistence refuses to write Book A map after switching to Book B', async () => {
  const saved = []
  let scope = { projectPath: '/proj', activeBookId: 'book-a', activeDraftId: 'draft-1', workspaceEpoch: 1 }
  const h = reactHarness()
  const pending = loadRendererSource('src/stores/pendingWrites.ts')
  const mapPersistence = loadRendererSource('src/views/maps/mapPersistence.ts', {
    react: h.react,
    '../../rpc/client': {
      rpc: {
        request: async (method, args) => {
          saved.push({ method, args, scope: { ...scope } })
        }
      }
    },
    '../../stores/pendingWrites': pending,
    './mapViewTypes': { MAP_WRITE_KEY: 'maps:document' }
  }, h.globals)

  const owned = { ...scope }
  const ownsScope = () =>
    scope.projectPath === owned.projectPath &&
    scope.activeBookId === owned.activeBookId &&
    scope.activeDraftId === owned.activeDraftId &&
    scope.workspaceEpoch === owned.workspaceEpoch

  const iframeRef = { current: { contentWindow: { getMapData: () => '{"id":"map-a"}', setMapData: () => {} } } }
  const hook = mapPersistence.useMapPersistence({
    iframeRef,
    saveTimer: { current: null },
    readyRef: { current: true },
    setMapModel: () => {},
    ownsScope
  })

  // Switch to Book B BEFORE unmount / retain / flush.
  scope = { projectPath: '/proj', activeBookId: 'book-b', activeDraftId: 'draft-1', workspaceEpoch: 2 }
  await hook.persist('{"id":"map-a"}')
  hook.retain('{"id":"map-a"}')
  await hook.flushPendingMapSave()
  h.unmount()
  await pending.flushPendingWrites()

  assert.equal(saved.length, 0, 'Book A map must never be written after switching to Book B')

  // Verify views subscribe to projectPath, activeBookId, activeDraftId, workspaceEpoch.
  for (const rel of [
    'src/views/maps/MapsView.tsx',
    'src/views/style/StyleView.tsx',
    'src/views/dialogue/DialogueView.tsx',
    'src/views/library/GalleryView.tsx'
  ]) {
    const src = read(rel)
    assert.match(src, /activeBookId/, `${rel} must track activeBookId`)
    assert.match(src, /activeDraftId/, `${rel} must track activeDraftId`)
    assert.match(src, /workspaceEpoch/, `${rel} must track workspaceEpoch`)
  }
})

// ── Bug 9: Research discardDraft and deleted-item save recovery ──

test('Bug 9: discardDraft cancels pending save and deleted-item save failure drops stale draft', async () => {
  const note = (id) => ({
    id, title: id, type: 'Note', content: 'base', tags: [], entityRefs: [],
    status: 'None', rating: 0, relatedIds: [], fileSize: '', modified: ''
  })

  // Case 1: discardDraft before delete cancels debounce timer & clears pendingWrites
  {
    const h = reactHarness()
    const calls = []
    const pending = loadRendererSource('src/stores/pendingWrites.ts')
    const mod = loadRendererSource('src/views/library/useResearchDrafts.ts', {
      react: h.react,
      '../../rpc/client': { rpc: { request: async (m, a) => { calls.push([m, a]); return [] } } },
      '../../stores/pendingWrites': pending,
      '../../stores/projectStore': { useProjectStore: { getState: () => ({ projectPath: '/p' }) } },
      '../../mobile/recovery': { mobileRecoveryScope: () => null, registerResearchRecovery: () => () => {} },
      '../../mobile/recoveryJournal': { researchValue: (x) => x }
    }, h.globals)

    const hook = mod.useResearchDrafts()
    hook.setItems([note('n1')])
    hook.patchItem('n1', { content: 'unsaved edit' })
    assert.equal(h.timers.size, 1)

    hook.discardDraft('n1')
    assert.equal(h.timers.size, 0, 'debounce timer should be cancelled')
    await pending.flushPendingWrites()
    assert.equal(calls.length, 0, 'discarded draft should not trigger research/save')
    h.unmount()
  }

  // Case 2: save fails with deleted-item error -> stale draft is dropped, flushPendingWrites does NOT hang/reject
  {
    const h = reactHarness()
    const pending = loadRendererSource('src/stores/pendingWrites.ts')
    const mod = loadRendererSource('src/views/library/useResearchDrafts.ts', {
      react: h.react,
      '../../rpc/client': {
        rpc: {
          request: async () => {
            throw new Error('This research item was deleted. Keep your draft before creating a new note.')
          }
        }
      },
      '../../stores/pendingWrites': pending,
      '../../stores/projectStore': { useProjectStore: { getState: () => ({ projectPath: '/p' }) } },
      '../../mobile/recovery': { mobileRecoveryScope: () => null, registerResearchRecovery: () => () => {} },
      '../../mobile/recoveryJournal': { researchValue: (x) => x }
    }, h.globals)

    const hook = mod.useResearchDrafts()
    hook.setItems([note('n2')])
    hook.patchItem('n2', { content: 'stale edit' })
    await hook.save(h.state[0][0])
    assert.match(String(h.state[1]), /was deleted/)
    // Subsequent flushPendingWrites must succeed cleanly without retrying the deleted note.
    await pending.flushPendingWrites()
    h.unmount()
  }
})

// ── Bug 10: dialogue/clearSpeaker wired in dialogueStore & DialogueView ──

test('Bug 10: dialogueStore.clearSpeaker calls dialogue/clearSpeaker and reloads, and scope change resets selection', async () => {
  const calls = []
  const zustand = {
    create(initializer) {
      let state
      const set = (partial) => {
        state = { ...state, ...(typeof partial === 'function' ? partial(state) : partial) }
      }
      const get = () => state
      state = initializer(set, get)
      return { getState: get, setState: set }
    }
  }
  const mod = loadRendererSource('src/stores/dialogueStore.ts', {
    zustand,
    '../rpc/client': {
      rpc: {
        request: async (method, params) => {
          calls.push({ method, params })
          if (method === 'dialogue/index') {
            return {
              speakers: [{ characterId: 'c1', name: 'Alice', lineCount: 2 }],
              characters: [{ id: 'c1', name: 'Alice' }],
              unassignedCount: 0,
              selectedId: params[0] ?? 'c1',
              groups: []
            }
          }
          return true
        }
      }
    }
  })

  const store = mod.useDialogueStore.getState()
  await store.load(undefined, 'proj|book1|draft1|1')
  assert.equal(mod.useDialogueStore.getState().selectedId, 'c1')

  await store.clearSpeaker('ch-1', 'sc-1', 'line-key-1')
  assert.ok(calls.some((c) => c.method === 'dialogue/clearSpeaker' && c.params[2] === 'line-key-1'))

  // Changing workspace scope clears stale selectedId before querying dialogue/index
  calls.length = 0
  await mod.useDialogueStore.getState().load(undefined, 'proj|book2|draft1|2')
  assert.equal(calls[0].method, 'dialogue/index')
  assert.equal(calls[0].params.length, 1)
  assert.equal(calls[0].params[0], null)

  const viewSrc = read('src/views/dialogue/DialogueView.tsx')
  assert.match(viewSrc, /clearSpeaker/)
  assert.match(viewSrc, /line\.confidence === 'Manual'/)
})

// ── Bug 12: Dictation fallback in Unified Writing mode ──

test('Bug 12: dictation-bridge falls back to end of active/first mounted scene in Unified Writing', () => {
  const bridgeSrc = read('public/editor/dictation-bridge.js')

  const makeParagraph = (text) => {
    const p = {
      nodeName: 'P',
      childNodes: text ? [{ nodeType: 3, textContent: text }] : [{ nodeName: 'BR' }],
      get firstChild() { return this.childNodes[0] },
      isConnected: true
    }
    return p
  }
  const p1 = makeParagraph('Hello world.')
  const sceneRoot = {
    nodeName: 'SECTION',
    isConnected: true,
    lastElementChild: p1,
    contains: (node) => node === sceneRoot || node === p1
  }
  const editor = {
    contains: (node) => sceneRoot.contains(node),
    focus: () => {}
  }
  const addedRanges = []
  const fakeWindow = {
    NovalistEditorState: { editor },
    NovalistWritingDocument: {
      enabled: true,
      order: ['scene-1'],
      scenes: new Map([['scene-1', { root: sceneRoot }]])
    },
    getWritingSceneRoot: () => sceneRoot,
    writingSceneOf: (n) => (sceneRoot.contains(n) ? sceneRoot : null),
    getSelection: () => ({
      get rangeCount() { return addedRanges.length },
      getRangeAt: (i) => addedRanges[i],
      removeAllRanges: () => { addedRanges.length = 0 },
      addRange: (r) => addedRanges.push(r),
      collapseToEnd: () => {}
    })
  }
  const fakeDocument = {
    createRange: () => ({
      startContainer: null,
      startOffset: 0,
      selectNodeContents(node) {
        this.startContainer = node
        this.startOffset = node.childNodes ? node.childNodes.length : 0
      },
      setStart(node, offset) {
        this.startContainer = node
        this.startOffset = offset
      },
      collapse() {},
      cloneRange() { return { ...this } }
    })
  }

  vm.runInNewContext(bridgeSrc, { window: fakeWindow, document: fakeDocument, console })

  assert.equal(fakeWindow.captureDictationAnchor('sess-1'), false)
  assert.equal(fakeWindow.focusDictationCaret(), true)
  assert.equal(addedRanges.length, 1)
  assert.equal(addedRanges[0].startContainer, p1)
  assert.equal(fakeWindow.captureDictationAnchor('sess-1'), true)
  assert.equal(fakeWindow.NovalistEditorState.dictationAnchor.root, sceneRoot)
  assert.equal(fakeWindow.NovalistEditorState.dictationAnchor.node, p1)
})

// ── Bug 13: 3D Map worker disposal, 3D button disable, and rebuild on map switch ──

test('Bug 13: 3D map disposes DRACO/KTX2 loaders, guards loading3D toggle, and rebuilds on map switch', () => {
  const treeAssets = read('public/map/map3d/tree-assets.js')
  const lifecycle = read('public/map/map3d/lifecycle.js')
  const mapDoc = read('public/map/map-document.js')
  const map3dBootstrap = read('public/map/map3d-bootstrap.js')
  const mapsView = read('src/views/maps/MapsView.tsx')

  assert.match(treeAssets, /export function disposeTreeLoaders/)
  assert.match(treeAssets, /disposeLoader\(draco\)/)
  assert.match(treeAssets, /disposeLoader\(ktx2\)/)
  assert.match(lifecycle, /disposeTreeLoaders\(\)/)
  assert.match(mapDoc, /window\.Map3D\.rebuild\(prevId !== mapState\.mapData\.id\)/)
  assert.match(map3dBootstrap, /if \(entering3D \|\| sceneState\.active\) return/)
  assert.match(mapsView, /disabled=\{!hasMap \|\| !!loading3D\}/)
})

// ── Bug 14: ExposeView flushes limits on book switch / close without blur ──

test('Bug 14: ExposeView tracks draft limits in refs and commits them in registerPendingWrite', () => {
  const exposeSrc = read('src/views/expose/ExposeView.tsx')
  assert.match(exposeSrc, /const draftLimitsRef = useRef/)
  assert.match(exposeSrc, /const savedLimitsRef = useRef/)
  assert.match(exposeSrc, /registerPendingWrite\(async \(\) => \{[\s\S]*await commitLimits\(\)/)
  assert.match(exposeSrc, /EXPOSE_LIMITS_WRITE_KEY/)
})

// ── Bug 15: Mac App Store disables extension update checks in appUpdateActions ──

test('Bug 15: runUpdateCheck skips store/checkUpdates when running in Mac App Store build', async () => {
  let extChecked = 0
  let appChecked = 0
  const mod = loadRendererSource('src/shell/appUpdateActions.ts', {
    '../stores/extensionsStore': {
      useExtensionsStore: {
        getState: () => ({
          checkStoreUpdates: async () => { extChecked++ },
          storeUpdates: []
        })
      }
    },
    '../stores/settingsStore': {
      useSettingsStore: { getState: () => ({ view: { global: { checkForUpdates: true, checkForExtensionUpdates: true } } }) }
    },
    '../views/extensions/ExtensionsUnavailable': {
      extensionsAvailable: () => false
    },
    './useWorkspaceWindow': { flushWindowWrites: async () => {} }
  }, {
    window: {
      novalist: {
        isMas: true,
        selfUpdateDisabled: true,
        checkAppUpdate: async () => { appChecked++; return null }
      }
    }
  })

  await mod.runUpdateCheck({
    setAppUpdate: () => {},
    setExtUpdates: () => {},
    setUpdateOpen: () => {},
    installingRef: { current: false },
    transferRef: { current: false },
    launchTokenRef: { current: null },
    checkingRef: { current: false },
    setManualInstall: () => {},
    setChecking: () => {},
    setUpdateNotice: () => {},
    setUpdateError: () => {}
  }, true)

  assert.equal(extChecked, 0)
  assert.equal(appChecked, 0)
})
