import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import { runInNewContext } from 'node:vm'
import { fileURLToPath } from 'node:url'
import { createRequire } from 'node:module'
import { buildSync } from 'esbuild'
import { transformWithEsbuild } from 'vite'
import { HostCallChannel } from '../src/renderer/src/mobile/hostCalls.ts'
import { loadRendererSource } from './renderer-source-loader.mjs'

const bundled = fileURLToPath(new URL('../out/mobile-wave10-tests/backend.cjs', import.meta.url))
buildSync({
  stdin: {
    contents: "export * from './src/renderer/src/mobile/backend'; export * from './src/main/workspace-windows'; export * from './src/shared/rpcFraming'",
    resolveDir: fileURLToPath(new URL('..', import.meta.url))
  },
  bundle: true, platform: 'node', format: 'cjs', outfile: bundled
})
const { MobileBackend, WorkspaceWindows, encodeRpcFrame, RpcFrameDecoder } = createRequire(import.meta.url)(bundled)
const turn = () => new Promise(resolve => setImmediate(resolve))
const encode = value => Buffer.from(JSON.stringify(value)).toString('base64')

function createShimFixture(t) {
  const sent = []
  const channels = []
  const listeners = new Map()
  const errors = []
  class Port {
    messages = []
    closed = false
    postMessage(value) { this.messages.push(value) }
    close() { this.closed = true }
    start() {}
  }
  class Channel {
    port1 = new Port()
    port2 = new Port()
    constructor() { channels.push(this) }
  }
  const window = {
    HybridWebView: { SendRawMessage: message => sent.push(message) },
    postMessage() {},
    addEventListener: (name, callback) => listeners.set(name, callback)
  }
  const document = { visibilityState: 'visible' }
  loadRendererSource('src/mobile/shim.ts', {
    i18next: { default: { t: key => key } },
    './projectImages': { installProjectImageLoader() {}, clearProjectImageCache() {} },
    './hostCalls': { HostCallChannel },
    './backEvents': { dispatchAndroidBack: () => false },
    './collaboration': { installCollaborationHost: () => () => {} },
    './backend': { MobileBackend }
  }, {
    window, document, navigator: { userAgent: 'Mobile' }, MessageChannel: Channel,
    TextDecoder, Uint8Array, btoa, atob,
    setInterval: () => 1, clearInterval() {}, console: { error: (...args) => errors.push(args) }
  })
  t.after(() => listeners.get('pagehide')())
  const hostRequests = () => sent.filter(m => m.startsWith('{')).map(m => JSON.parse(m))
  const replyHost = (request, { ok = true, result = null, error, errorCode } = {}) =>
    window.__novalistHostResult(encode({ id: request.id, ok, result, error, errorCode }))
  return { window, channels, sent, errors, hostRequests, replyHost }
}

test('Issue #89: mobile closeProject clears closing UI immediately without awaiting slow library scan', async () => {
  const recent = Promise.withResolvers()
  const state = {
    isLoaded: true, closingProject: false, workspaceEpoch: 1, recentProjects: [], libraryStatus: 'ready',
    flushPendingSave: async () => {},
    applyState(next) { Object.assign(this, next) }
  }
  const project = { getState: () => state, setState: patch => Object.assign(state, patch) }
  const rpc = {
    request: async method => {
      if (method === 'project/close') return { isLoaded: false }
      if (method === 'project/recent') return recent.promise
      throw new Error(`Unexpected ${method}`)
    }
  }
  const actions = loadRendererSource('src/stores/projectLibraryActions.ts', {
    '../rpc/client': { rpc },
    './settingsStore': { useSettingsStore: { getState: () => ({ load: async () => {} }) } },
    './pendingWrites': { capturePendingWrites() {}, flushPendingWrites: async () => {} },
    './projectStore': { useProjectStore: project },
    './projectSceneActions': { runSceneContext: action => action() }
  }, { window: { novalist: { platform: 'android', isMobile: true } } })
  Object.assign(state, actions.createProjectLibraryActions(project.setState, project.getState))

  await state.closeProject()
  assert.equal(state.closingProject, false)
  assert.equal(state.isLoaded, false)
  assert.equal(state.libraryStatus, 'loading')
  recent.resolve([{ name: 'Book', path: '/book' }])
  await turn()
  assert.equal(state.libraryStatus, 'ready')
  assert.equal(state.recentProjects.length, 1)
})

test('Issue #89: focus/visibility recent refresh is skipped while project open or picker is in flight', async t => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const pick = Promise.withResolvers()
  let loadRecentsCalls = 0
  const state = {
    isLoaded: false, workspaceBusy: false, closingProject: false, recentProjects: [],
    workspaceTransitionToken: null, workspaceRecovering: false,
    flushPendingSave: async () => {},
    applyState(next) { Object.assign(this, next) },
    loadRecents: async () => { loadRecentsCalls++ }
  }
  const project = { getState: () => state, setState: patch => Object.assign(state, patch) }
  const windowTarget = new EventTarget()
  windowTarget.novalist = {
    platform: 'android', isMobile: true,
    pickFolder: () => pick.promise,
    beginProjectAccess: async () => true
  }
  const documentTarget = new EventTarget()
  documentTarget.visibilityState = 'visible'

  const libraryActions = loadRendererSource('src/stores/projectLibraryActions.ts', {
    '../rpc/client': {
      rpc: {
        request: async method => {
          if (method === 'project/recent') { loadRecentsCalls++; return [] }
          return { isLoaded: true }
        }
      }
    },
    './settingsStore': { useSettingsStore: { getState: () => ({ load: async () => {} }) } },
    './pendingWrites': { capturePendingWrites() {}, flushPendingWrites: async () => {} },
    './projectStore': { useProjectStore: project },
    './projectSceneActions': { runSceneContext: action => action() }
  }, { window: windowTarget })
  Object.assign(state, libraryActions.createProjectLibraryActions(project.setState, project.getState))

  const lifecycle = loadRendererSource('src/shell/shellLifecycle.ts', {
    react: { useEffect: fn => fn() },
    '../stores/projectStore': { useProjectStore: project },
    '../stores/projectLibraryActions': libraryActions,
    '../stores/shellStore': { bindProjectLoadedReader() {}, useShellStore: select => select({ backendVersion: '1.0' }) },
    '../stores/uiScaleStore': {}, './paneWindowState': {}, '../rpc/client': {}, './bootstrap': {},
    './FirstRunTour': {}, './appUpdateActions': {}, '../stores/externalSceneRefresh': { refreshExternalScenes: async () => {} },
    '../collaboration/steamInvitations': {}, '../stores/hostBridgeStore': {}, './sceneLinks': {}
  }, { window: windowTarget, document: documentTarget, setTimeout, clearTimeout })
  lifecycle.useRecentProjects()

  const picking = state.pickAndOpenProject()
  windowTarget.dispatchEvent(new Event('focus'))
  documentTarget.dispatchEvent(new Event('visibilitychange'))
  t.mock.timers.tick(500)
  await turn()
  assert.equal(loadRecentsCalls, 0)

  pick.resolve(null)
  await picking
  windowTarget.dispatchEvent(new Event('focus'))
  t.mock.timers.tick(300)
  await turn()
  assert.equal(loadRecentsCalls, 1)
})

test('Bug #5: normal notifyHost permission/file errors do not kill the mobile bridge', async t => {
  const f = createShimFixture(t)
  f.window.novalist.requestBackendPort()
  f.replyHost(f.hostRequests()[0])
  await turn()

  // Trigger setProjectRoot and return UnauthorizedAccessException (permission-denied).
  f.window.novalist.setProjectRoot('/external/revoked')
  const setRootReq = f.hostRequests().at(-1)
  assert.equal(setRootReq.method, 'setProjectRoot')
  f.replyHost(setRootReq, { ok: false, error: 'Choose the project folder again.', errorCode: 'permission-denied' })
  await turn()

  // Bridge must still be alive: no backend-recovery-failed control message, and subsequent host calls work!
  assert.equal(f.channels[0].port2.messages.length, 0)
  const savePromise = f.window.novalist.saveFile('novel.epub')
  const saveReq = f.hostRequests().at(-1)
  assert.equal(saveReq.method, 'saveFile')
  f.replyHost(saveReq, { ok: true, result: '/cache/novel.epub' })
  assert.equal(await savePromise, '/cache/novel.epub')
})

test('Bugs #4 & #5: WorkspaceWindows resumeTimeout protects slow mobile resumes and recovery retry resyncs cleanly', async t => {
  const outgoing = []
  const decoder = new RpcFrameDecoder()
  const failures = []
  const backend = new MobileBackend(
    frame => outgoing.push(...decoder.push(frame)),
    error => failures.push(error),
    20,
    80
  )
  const messages = []
  const port = { postMessage: msg => messages.push(msg), close() {} }
  backend.attach(port)
  let releaseResumed
  backend.subscribe(async event => {
    if (event.phase === 'resumed') await new Promise(resolve => { releaseResumed = resolve })
  })
  const receive = (method, params) => backend.receive(encodeRpcFrame({ jsonrpc: '2.0', method, params: [params] }))

  // Resume timeout (80ms) > base timeout (20ms): waiting 35ms before acknowledging resumed must succeed!
  receive('workspace/changed', { token: 'slow', epoch: 1, state: { isLoaded: false }, draftId: null })
  await turn()
  const appliedReq = outgoing.find(m => m.method === 'workspace/applied')
  backend.receive(encodeRpcFrame({ jsonrpc: '2.0', id: appliedReq.id, result: null }))
  await new Promise(resolve => setTimeout(resolve, 35))
  assert.equal(failures.length, 0)
  releaseResumed()
  await turn()
  assert.equal(failures.length, 0)

  // Now simulate a resume timeout past 80ms: pauses for resync instead of killing the bridge.
  receive('workspace/changed', { token: 'timeout', epoch: 2, state: { isLoaded: false }, draftId: null })
  await turn()
  const applied2 = outgoing.filter(m => m.method === 'workspace/applied').at(-1)
  backend.receive(encodeRpcFrame({ jsonrpc: '2.0', id: applied2.id, result: null }))
  await new Promise(resolve => setTimeout(resolve, 110))
  assert.equal(failures.length, 1)
  assert.equal(messages.at(-1)?.novalistControl, 'backend-recovery-failed')

  // Retry recovery calls workspace/snapshot and emits backend-restarted!
  const retrying = backend.retryRecovery()
  await turn()
  const snapReq = outgoing.filter(m => m.method === 'workspace/snapshot').at(-1)
  assert.ok(snapReq)
  backend.receive(encodeRpcFrame({ jsonrpc: '2.0', id: snapReq.id, result: { epoch: 2, state: { isLoaded: false }, draftId: null } }))
  await retrying
  assert.equal(messages.at(-1)?.novalistControl, 'backend-restarted')
  backend.dispose()
})

test('Bug #4: mobile shim retryWorkspaceRecovery rejects cleanly when bridge failed and WorkspaceRecoveryDialog never hangs', async t => {
  const f = createShimFixture(t)
  f.window.novalist.requestBackendPort()
  f.replyHost(f.hostRequests()[0])
  f.window.__novalistBridgeFailed()
  await assert.rejects(f.window.novalist.retryWorkspaceRecovery(), /connection stopped/)

  const source = readFileSync(new URL('../src/renderer/src/shell/WorkspaceRecoveryDialog.tsx', import.meta.url), 'utf8')
  const { code } = await transformWithEsbuild(source, 'WorkspaceRecoveryDialog.tsx', {
    loader: 'tsx', format: 'cjs', jsxFactory: 'jsx', jsxFragment: 'fragment'
  })
  const state = { workspaceRecovering: true, workspaceRecoveryError: 'Initial failure' }
  const projectStore = Object.assign(selector => selector(state), {
    setState: patch => Object.assign(state, patch)
  })
  const dialogWindow = { novalist: {} } // retryWorkspaceRecovery unavailable
  const mod = { exports: {} }
  runInNewContext(code, {
    module: mod, exports: mod.exports, window: dialogWindow, document: { body: {} },
    jsx: (type, props, ...children) => ({ type, props, children }), fragment: 'fragment',
    require(name) {
      if (name === 'react-dom') return { createPortal: node => node }
      if (name === 'react-i18next') return { useTranslation: () => ({ t: key => key }) }
      if (name === '../stores/projectStore') return { useProjectStore: projectStore }
      if (name === './MotionPresence') return { MotionPresence: ({ children }) => children }
      throw new Error(`Unexpected ${name}`)
    }
  })
  const tree = mod.exports.WorkspaceRecoveryDialog()
  const findButton = node => {
    if (!node || typeof node !== 'object') return null
    if (node.type === 'button') return node
    for (const child of (node.children ?? []).flat(Infinity)) {
      const found = findButton(child)
      if (found) return found
    }
    return null
  }
  const button = findButton(tree)
  assert.ok(button)
  button.props.onClick()
  await turn()
  assert.equal(state.workspaceRecoveryError, 'shell.backendConnecting')
})

test('Bug #10: Android Back on MobileWelcome navigates Settings detail -> Settings list -> Bookshelf -> app minimize', async () => {
  const windowTarget = new EventTarget()
  windowTarget.novalist = { platform: 'android', isMobile: true }
  const shell = { mainView: 'settings', setMainView(v) { this.mainView = v }, guardLeave: fn => fn() }
  const project = { closingProject: false }
  const hooks = loadRendererSource('src/mobile/useAndroidBack.ts', {
    react: { useEffect: fn => fn() },
    '../stores/hostBridgeStore': { useHostBridgeStore: { getState: () => ({ pushToast() {} }) } },
    '../stores/shellStore': { useShellStore: { getState: () => shell } },
    '../stores/projectStore': { useProjectStore: { getState: () => project } },
    './backNavigation': { handleMobileBack: async () => {} }
  }, { window: windowTarget, Event })

  const welcomeSource = readFileSync(new URL('../src/renderer/src/shell/MobileWelcome.tsx', import.meta.url), 'utf8')
  const { code } = await transformWithEsbuild(welcomeSource, 'MobileWelcome.tsx', {
    loader: 'tsx', format: 'cjs', jsxFactory: 'jsx', jsxFragment: 'fragment'
  })
  const mod = { exports: {} }
  runInNewContext(code, {
    module: mod, exports: mod.exports, window: windowTarget,
    jsx: (type, props, ...children) => ({ type, props, children }), fragment: 'fragment',
    require(name) {
      if (name === '../mobile/useAndroidBack') return hooks
      if (name === '../stores/shellStore') return { useShellStore: selector => selector(shell) }
      if (name === './MainArea') return { MainArea: 'MainArea' }
      if (name === './ProjectLibrary') return { StartScreen: 'StartScreen' }
      if (name === './mobile.css') return {}
      throw new Error(`Unexpected ${name}`)
    }
  })
  mod.exports.MobileWelcome({ recentProjects: [], onOpenPath: async () => {}, suspended: false })

  // 1. Settings detail intercepts novalist-mobile-nav-back -> Back is consumed, stays in settings.
  let detailOpen = true
  windowTarget.addEventListener('novalist-mobile-nav-back', e => {
    if (!detailOpen) return
    e.preventDefault()
    detailOpen = false
  })
  const back1 = new Event('novalist-android-back', { cancelable: true })
  windowTarget.dispatchEvent(back1)
  assert.equal(back1.defaultPrevented, true)
  assert.equal(detailOpen, false)
  assert.equal(shell.mainView, 'settings')

  // 2. Settings list -> Back returns to Bookshelf (dashboard).
  const back2 = new Event('novalist-android-back', { cancelable: true })
  windowTarget.dispatchEvent(back2)
  assert.equal(back2.defaultPrevented, true)
  assert.equal(shell.mainView, 'dashboard')

  // 3. On Bookshelf -> Back is NOT consumed so Android minimizes the app.
  const back3 = new Event('novalist-android-back', { cancelable: true })
  windowTarget.dispatchEvent(back3)
  assert.equal(back3.defaultPrevented, false)
})

test('Bug #11: iOS native tab bar and iPad Codex sidebar honor unsavedGuards before navigating or clearing selection', async () => {
  const source = readFileSync(new URL('../src/renderer/src/shell/MobileShell.tsx', import.meta.url), 'utf8')
  const { code } = await transformWithEsbuild(source, 'MobileShell.tsx', {
    loader: 'tsx', format: 'cjs', jsxFactory: 'jsx', jsxFragment: 'fragment'
  })

  function mountShell(layout) {
    const nativeSync = { tab: null, sidebar: null }
    const w = {
      novalist: {
        platform: 'darwin', isMobile: true, isTablet: layout === 'tablet',
        setSelectedTab: idx => { nativeSync.tab = idx },
        setSidebarSelection: key => { nativeSync.sidebar = key },
        setNavVisible() {}, setTabTitles() {}, setSidebarTitles() {},
        setPlanningMenuOpen() {}, requestLayout() {}
      }
    }
    const codex = { selectedId: 'char-1', selectedRecord: { name: 'Hero' } }
    let dirty = true
    const shell = {
      mobileLayout: layout, mobileTab: 'codex', mainView: 'codex', pendingLeave: null,
      setMobileLayout: l => { shell.mobileLayout = l },
      setMobileTab: tab => { shell.mobileTab = tab },
      setMainView: view => { shell.mainView = view },
      openExport: () => { shell.mainView = 'export' },
      setFindReplaceOpen() {},
      guardLeave(proceed) {
        if (dirty) { shell.pendingLeave = { proceed }; return }
        proceed()
      }
    }
    const project = { closingProject: false, openSceneId: null, openChapterGuid: null, closeTab: async () => {} }
    const useShellStore = Object.assign(selector => selector(shell), { getState: () => shell })
    const useProjectStore = Object.assign(selector => selector(project), { getState: () => project })
    const useCodexStore = Object.assign(selector => selector(codex), {
      getState: () => codex,
      setState: patch => Object.assign(codex, patch)
    })
    const mod = { exports: {} }
    runInNewContext(code, {
      module: mod, exports: mod.exports, window: w, document: { documentElement: { dataset: {} } },
      jsx: (type, props, ...children) => ({ type, props, children }), fragment: 'fragment',
      require(name) {
        if (name === 'react') return {
          useEffect: fn => fn(),
          useRef: initial => ({ current: initial }),
          useState: initial => [typeof initial === 'function' ? initial() : initial, () => {}]
        }
        if (name === 'react-i18next') return { useTranslation: () => ({ t: k => k, i18n: { on() {}, off() {} } }) }
        if (name === '../stores/shellStore') return { useShellStore }
        if (name === '../stores/projectStore') return { useProjectStore }
        if (name === '../stores/codexStore') return { useCodexStore }
        if (name === '../mobile/useAndroidBack') return { useAndroidBack() {} }
        return new Proxy({}, { get: (_t, key) => key })
      }
    })
    mod.exports.MobileShell()
    return { w, codex, shell, nativeSync, setDirty: value => { dirty = value } }
  }

  // iPhone (iOS): tapping Dashboard while dirty holds navigation in pendingLeave and re-syncs native tab highlight.
  const phone = mountShell('phone')
  phone.w.__novalistTab('dashboard')
  assert.ok(phone.shell.pendingLeave)
  assert.equal(phone.shell.mobileTab, 'codex')
  assert.equal(phone.nativeSync.tab, 2) // codex index in NATIVE_TAB_ORDER
  // Proceeding after save/discard switches tab.
  phone.shell.pendingLeave.proceed()
  assert.equal(phone.shell.mobileTab, 'dashboard')

  // iPad (iOS): tapping Codex sidebar while dirty holds navigation BEFORE clearing selectedId/selectedRecord!
  const tablet = mountShell('tablet')
  tablet.w.__novalistTab('codex')
  assert.ok(tablet.shell.pendingLeave)
  assert.equal(tablet.codex.selectedId, 'char-1')
  assert.deepEqual(tablet.codex.selectedRecord, { name: 'Hero' })
  assert.equal(tablet.nativeSync.sidebar, 'codex')
  // Once guard allows proceeding, selection clears.
  tablet.shell.pendingLeave.proceed()
  assert.equal(tablet.codex.selectedId, null)
  assert.equal(tablet.codex.selectedRecord, null)
})
