import assert from 'node:assert/strict'
import test from 'node:test'
import { EventEmitter } from 'node:events'
import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { buildSync } from 'esbuild'
import { create } from 'zustand'
import { encodeRpcFrame, RpcFrameDecoder } from '../src/shared/rpcFraming.ts'
import { loadRendererSource } from './renderer-source-loader.mjs'
import { loadPaneSources } from './pane-source-loader.mjs'
import { clampNotesBounds, selectNotesContext } from '../src/shared/sceneNotesProtocol.ts'

const appDir = fileURLToPath(new URL('..', import.meta.url))

function compileNodeBundle(entry) {
  const text = buildSync({
    stdin: { contents: entry, resolveDir: appDir },
    bundle: true,
    platform: 'node',
    format: 'esm',
    write: false
  }).outputFiles[0].text
  return import(`data:text/javascript;base64,${Buffer.from(text).toString('base64')}`)
}

const mainModules = await compileNodeBundle(`
  export * from './src/main/window-close';
  export * from './src/main/pane-window-sessions';
  export * from './src/main/backend-router';
  export * from './src/shared/paneWindows';
`)
const {
  WindowCloseCoordinator,
  PaneWindowSessions,
  projectSessionKey,
  contentFromRequest,
  BackendRouter,
  settingsChangedNotification,
  isSettingsMutation
} = mainModules

// ── Bug 3: Scene Information toggle persisted stably across restarts, splits, layouts & detached windows ──

test('Scene Information toggle uses stable pane keys that survive reidentify and never collide across detached windows', () => {
  const store = new Map()
  const storage = {
    getItem: (key) => store.get(key) ?? null,
    setItem: (key, value) => store.set(key, value)
  }
  const { panes } = loadPaneSources({ localStorage: storage })

  // Main initial leaf carries stable key "main"; a split sibling and a detached leaf get distinct keys.
  const mainLeaf = panes.initialPanes
  assert.equal(panes.panePreferenceKey(mainLeaf.id), 'main')

  const detachedLeaf = panes.newLeaf('write')
  assert.notEqual(panes.panePreferenceKey(detachedLeaf.id), 'main')

  const split = panes.splitPane(mainLeaf, mainLeaf.id, 'row')
  const rightLeaf = panes.findPane(split.root, split.created)
  assert.notEqual(panes.panePreferenceKey(rightLeaf.id), 'main')
  assert.notEqual(panes.panePreferenceKey(rightLeaf.id), panes.panePreferenceKey(detachedLeaf.id))

  // Hide Scene Info in main leaf only; keep right split and detached window visible.
  panes.writeSceneInformationVisible(storage, '/book', mainLeaf.id, false)
  panes.writeSceneInformationVisible(storage, '/book', detachedLeaf.id, true)

  // Applying a saved layout or restoring docked Scene Notes calls reidentify(), issuing fresh runtime IDs.
  const reidentified = panes.reidentify(split.root)
  const leaves = panes.paneLeaves(reidentified)
  assert.notEqual(leaves[0].id, mainLeaf.id)
  assert.equal(panes.panePreferenceKey(leaves[0].id), 'main')
  assert.equal(panes.readSceneInformationVisible(storage, '/book', leaves[0].id), false)
  assert.equal(panes.readSceneInformationVisible(storage, '/book', leaves[1].id), true)
  assert.equal(panes.readSceneInformationVisible(storage, '/book', detachedLeaf.id), true)

  // Backward compatibility: legacy main-window preference under "pane-1" is honored when new key is absent.
  const legacyStore = new Map([[panes.sceneInformationStorageKey('/legacy', 'pane-1'), 'false']])
  const legacyStorage = { getItem: (key) => legacyStore.get(key) ?? null, setItem: (k, v) => legacyStore.set(k, v) }
  assert.equal(panes.readSceneInformationVisible(legacyStorage, '/legacy', mainLeaf.id), false)
  assert.equal(panes.readSceneInformationVisible(legacyStorage, '/legacy', detachedLeaf.id), true)
})

// ── Bug 6: Close backup timeout is best-effort & installAppUpdate avoids duplicate close backups ──

test('WindowCloseCoordinator continues closing on backup timeout instead of trapping the user', async () => {
  const timeouts = []
  const stages = []
  const close = new WindowCloseCoordinator(25, undefined, () => timeouts.push('backup-timeout'))
  close.register(1, {
    send(token, stage) {
      stages.push(stage)
      if (stage === 'backup') return // Simulate a >15s backup archive hang.
      queueMicrotask(() => close.acknowledge(1, token, true))
    },
    focus() {}
  })

  const prepared = await close.prepare([1], 1)
  await prepared.commit()
  assert.deepEqual(timeouts, ['backup-timeout'])
  assert.deepEqual(stages, ['flush', 'backup', 'release', 'commit'])
})

test('installAppUpdate relies on launchAppUpdate close preflight instead of running a duplicate close backup', async () => {
  const calls = []
  const actions = loadRendererSource('src/shell/appUpdateActions.ts', {
    '../stores/extensionsStore': { useExtensionsStore: { getState: () => ({ checkStoreUpdates: async () => {}, storeUpdates: [] }) } },
    '../views/extensions/ExtensionsUnavailable': { extensionsAvailable: () => true },
    '../stores/settingsStore': { useSettingsStore: { getState: () => ({ view: { global: {} } }) } },
    './useWorkspaceWindow': { flushWindowWrites: async () => { calls.push('flush') } }
  }, {
    window: {
      novalist: {
        selfUpdateDisabled: false,
        launchAppUpdate: async (token) => { calls.push(`launch:${token}`) }
      }
    }
  })

  const state = {
    installingRef: { current: false },
    launchTokenRef: { current: 'tok-1' },
    setInstalling: () => {},
    setReady: () => {},
    setUpdateError: () => {}
  }
  await actions.installAppUpdate(state)
  assert.deepEqual(calls, ['flush', 'launch:tok-1'])
})

// ── Bug 7: Closing a project preserves remembered detached windows and clears active session ──

test('PaneWindowSessions.leave preserves closed project windows and lets the next project restore its own', () => {
  let saved = null
  const store = { read: () => saved, write: (text) => { saved = text } }
  const sessions = new PaneWindowSessions(store)
  const a = projectSessionKey('/books/a', 'linux')
  const b = projectSessionKey('/books/b', 'linux')
  const winOf = (view) => ({
    content: contentFromRequest({ view, projectPath: null, chapterGuid: null, sceneId: null }),
    placement: { bounds: { x: 10, y: 20, width: 700, height: 800 }, maximized: false, workArea: null }
  })

  sessions.enter(b)
  sessions.record([winOf('maps')])
  sessions.enter(a)
  sessions.record([winOf('codex')])

  // Closing project A leaves the session; tearing down detached windows records nothing against A.
  sessions.leave()
  sessions.record([])

  const reopened = new PaneWindowSessions({ read: () => saved, write: () => {} })
  assert.deepEqual(reopened.enter(a).map((w) => w.content.panes.view), ['codex'])
  assert.deepEqual(reopened.enter(b).map((w) => w.content.panes.view), ['maps'])
})

// ── Bug 8: Startup update checks honor checkForUpdates and checkForExtensionUpdates settings ──

test('runUpdateCheck respects startup settings toggles while manual checks always run both', async () => {
  let appChecks = 0
  let extChecks = 0
  let globalSettings = { checkForUpdates: false, checkForExtensionUpdates: false }

  const actions = loadRendererSource('src/shell/appUpdateActions.ts', {
    '../stores/extensionsStore': {
      useExtensionsStore: {
        getState: () => ({
          checkStoreUpdates: async () => { extChecks++ },
          storeUpdates: []
        })
      }
    },
    '../views/extensions/ExtensionsUnavailable': { extensionsAvailable: () => true },
    '../stores/settingsStore': { useSettingsStore: { getState: () => ({ view: { global: globalSettings } }) } },
    './useWorkspaceWindow': { flushWindowWrites: async () => {} }
  }, {
    window: {
      novalist: {
        selfUpdateDisabled: false,
        checkAppUpdate: async () => { appChecks++; return null }
      }
    }
  })

  const makeState = () => ({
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
  })

  await actions.runUpdateCheck(makeState(), false)
  assert.deepEqual([appChecks, extChecks], [0, 0])

  globalSettings = { checkForUpdates: true, checkForExtensionUpdates: false }
  await actions.runUpdateCheck(makeState(), false)
  assert.deepEqual([appChecks, extChecks], [1, 0])

  globalSettings = { checkForUpdates: false, checkForExtensionUpdates: true }
  await actions.runUpdateCheck(makeState(), false)
  assert.deepEqual([appChecks, extChecks], [1, 1])

  // Manual check runs both even when automatic startup checks are disabled.
  globalSettings = { checkForUpdates: false, checkForExtensionUpdates: false }
  await actions.runUpdateCheck(makeState(), true)
  assert.deepEqual([appChecks, extChecks], [2, 2])
})

// ── Bug 10: Settings Back button records Welcome when !isLoaded and clears origin on leave ──

test('Settings origin uses Welcome when no project is loaded and clears on leaving via other navigation', () => {
  const globals = {
    localStorage: { getItem: () => null },
    window: { novalist: { isMobile: false } },
    document: { activeElement: null },
    HTMLElement: class {}
  }
  const modes = {
    HOME_VIEW: 'dashboard',
    MODE_VIEWS: { write: ['write'], plan: ['timeline'], world: ['codex'] },
    modeOf: (view) => ({ write: 'write', timeline: 'plan', codex: 'world' })[view] ?? null
  }
  const registry = { isSettingsSectionKey: (value) => ['appearance', 'editor'].includes(value) }
  const navigation = loadRendererSource('src/views/settings/settingsNavigation.ts',
    { zustand: { create }, './settingsRegistry': registry }, globals)
  const migration = loadRendererSource('src/stores/writingLayoutMigration.ts', { '../shell/modes': modes })
  const panes = loadRendererSource('src/stores/shellPanes.ts', { './writingLayoutMigration': migration }, globals)
  const shellModule = loadRendererSource('src/stores/shellStore.ts', {
    zustand: { create }, './shellPanes': panes, './writingLayoutMigration': migration,
    '../views/settings/settingsNavigation': navigation, '../views/settings/settingsRegistry': registry,
    '../shell/modes': modes,
    './shellPanels': { storedPanels: {}, initialPanelSize: () => 200, shellCapacityForWidth: () => 'wide', screenW: 1200 }
  }, globals, readFileSync(new URL('../src/renderer/src/stores/shellStore.ts', import.meta.url), 'utf8')
    .replace(/^export \{[^}]+\} from '[^']+'$/gm, ''))

  let loaded = false
  shellModule.bindProjectLoadedReader(() => loaded)
  const shell = shellModule.useShellStore

  // Opening Settings from Welcome/Bookshelf records Welcome rather than Editor.
  shell.getState().openSettings()
  assert.equal(navigation.useSettingsNavigation.getState().destination.origin.view, 'dashboard')
  assert.equal(navigation.useSettingsNavigation.getState().destination.origin.labelKey, 'shell.welcome')

  // Leaving Settings via goHome() clears origin so later direct visits do not show a stale Back button.
  shell.getState().goHome()
  assert.equal(navigation.useSettingsNavigation.getState().destination.origin, undefined)

  // Opening Settings from Extensions while unloaded preserves Extensions as the origin.
  shell.getState().setMainView('extensions')
  shell.getState().openSettings()
  assert.equal(navigation.useSettingsNavigation.getState().destination.origin.view, 'extensions')
  shell.getState().setMainView('about')
  assert.equal(navigation.useSettingsNavigation.getState().destination.origin, undefined)

  // With a project loaded, leaving Settings via ModeRail (setMode) clears origin.
  loaded = true
  shell.getState().setMainView('codex')
  shell.getState().openSettings()
  assert.equal(navigation.useSettingsNavigation.getState().destination.origin.view, 'codex')
  shell.getState().setMode('plan')
  assert.equal(navigation.useSettingsNavigation.getState().destination.origin, undefined)
})

// ── Bug 11: Non-Latin-only fonts are kept by multi-script probes ──

test('isRenderableFamily retains Arabic, CJK, Cyrillic, Hebrew and Devanagari fonts while dropping phantoms', () => {
  const fonts = loadRendererSource('src/views/settings/settingsFonts.ts', {
    react: { useEffect() {}, useState: (v) => [typeof v === 'function' ? v() : v, () => {}] }
  })
  const fallbacks = ['monospace', 'serif'].map((generic) => ({
    generic,
    widths: fonts.FONT_PROBES.map((probe) => probe.length * 10)
  }))
  const measure = (font, text) => {
    const base = text.length * 10
    if (font.includes('"ArabicOnly"') && /[\u0600-\u06ff]/.test(text)) return base + 7
    if (font.includes('"CjkOnly"') && /[\u4e00-\u9fff]/.test(text)) return base + 9
    if (font.includes('"CyrillicOnly"') && /[\u0400-\u04ff]/.test(text)) return base + 5
    if (font.includes('"HebrewOnly"') && /[\u0590-\u05ff]/.test(text)) return base + 4
    if (font.includes('"DevanagariOnly"') && /[\u0900-\u097f]/.test(text)) return base + 6
    return base
  }

  for (const family of ['ArabicOnly', 'CjkOnly', 'CyrillicOnly', 'HebrewOnly', 'DevanagariOnly']) {
    assert.equal(fonts.isRenderableFamily(measure, family, fallbacks), true, family)
  }
  assert.equal(fonts.isRenderableFamily(measure, 'PhantomWeightOnly', fallbacks), false)
})

// ── Bug 13: Applying a saved workspace layout with docked Scene Notes hidden keeps it hidden ──

test('scene-notes-window supports docking hidden and hiding floating notes from main window', async () => {
  const ipcMain = new EventEmitter()
  const handlers = new Map()
  ipcMain.handle = (name, handler) => handlers.set(name, handler)
  const windows = []
  const makeWindow = (_geo, opts = {}) => {
    const win = Object.assign(new EventEmitter(), {
      destroyed: false, visible: false, focused: false, parent: opts.parent,
      bounds: { x: 100, y: 100, width: 420, height: 560 },
      isDestroyed: () => win.destroyed, isFocused: () => win.focused, isVisible: () => win.visible,
      getBounds: () => win.bounds, getNormalBounds: () => win.bounds, setBounds: (b) => { win.bounds = b },
      show: () => { win.visible = true; win.emit('show') },
      hide: () => { win.visible = false; win.emit('hide') },
      focus: () => { win.focused = true },
      getParentWindow: () => win.parent, setParentWindow: (v) => { win.parent = v },
      setMenuBarVisibility: () => {}, loadFile: async () => {}, loadURL: async () => {}
    })
    win.webContents = Object.assign(new EventEmitter(), {
      id: windows.length + 1, destroyed: false, isDestroyed: () => win.webContents.destroyed,
      send: () => {}, setWindowOpenHandler: () => {}
    })
    windows.push(win)
    return win
  }
  const main = makeWindow()
  const { registerSceneNotesWindow } = loadRendererSource('../main/scene-notes-window.ts', {
    electron: {
      app: { getPath: () => '/settings', whenReady: () => Promise.resolve() },
      ipcMain,
      screen: Object.assign(new EventEmitter(), { getDisplayMatching: () => ({ workArea: { x: 0, y: 0, width: 1000, height: 700 } }) }),
      BrowserWindow: { getAllWindows: () => windows, fromWebContents: (sender) => windows.find((w) => w.webContents === sender) }
    },
    'node:fs': { readFileSync: () => '{}', writeFileSync: () => {} },
    'node:path': { join: (...parts) => parts.join('/') },
    '../shared/sceneNotesProtocol': { clampNotesBounds, selectNotesContext },
    './window-appearance': { createAppWindow: makeWindow, material: 'opaque' },
    './glass': { attachLiquidGlass: () => {} }
  }, { __dirname: '/app', process: { env: {} } })
  registerSceneNotesWindow(() => {}, () => main)
  const invoke = (name, ...args) => handlers.get(`novalist:notes-${name}`)({ sender: main.webContents }, ...args)

  // Floating window can be hidden directly by mainWindow (e.g. applying a layout with notes hidden).
  invoke('toggle')
  windows[1].emit('ready-to-show')
  assert.equal(windows[1].visible, true)
  invoke('hide')
  assert.equal(windows[1].visible, false)

  // Docking with visible=false keeps docked notes hidden.
  windows[1].destroyed = true
  await invoke('dock', false)
  assert.equal(invoke('state').docked, true)
  assert.equal(invoke('state').visible, false)
})

// ── Bug 15: BackendRouter broadcasts settings/changed to peer windows ──

test('BackendRouter broadcasts settings/changed to sibling windows on successful settings mutations only', () => {
  const requests = []
  const decoder = new RpcFrameDecoder()
  const router = new BackendRouter((frame) => requests.push(...decoder.push(frame)))
  const makePort = () => ({
    received: [],
    postMessage(msg) { this.received.push(msg) },
    close() {},
    messages() {
      const dec = new RpcFrameDecoder()
      return this.received.filter((v) => v instanceof Uint8Array).flatMap((v) => dec.push(v))
    }
  })
  const main = makePort()
  const detached = makePort()
  const notes = makePort()
  router.attach(1, main)
  router.attach(2, detached)
  router.attach(3, notes)

  assert.equal(isSettingsMutation('settings/updateGlobal'), true)
  assert.equal(isSettingsMutation('settings/pinSection'), true)
  assert.equal(isSettingsMutation('appearance/setTokens'), true)
  assert.equal(isSettingsMutation('settings/get'), false)

  router.receive(1, main, encodeRpcFrame({ jsonrpc: '2.0', id: 1, method: 'settings/updateGlobal', params: [{ theme: 'Dark' }] }))
  router.receiveBackend(encodeRpcFrame({ jsonrpc: '2.0', id: requests[0].id, result: { effective: { theme: 'Dark' } } }))

  assert.deepEqual(main.messages(), [{ jsonrpc: '2.0', id: 1, result: { effective: { theme: 'Dark' } } }])
  assert.deepEqual(detached.messages(), [{ jsonrpc: '2.0', method: settingsChangedNotification, params: { method: 'settings/updateGlobal' } }])
  assert.deepEqual(notes.messages(), [{ jsonrpc: '2.0', method: settingsChangedNotification, params: { method: 'settings/updateGlobal' } }])

  // Failed settings writes do not broadcast.
  router.receive(1, main, encodeRpcFrame({ jsonrpc: '2.0', id: 2, method: 'settings/updateProject', params: [{}] }))
  router.receiveBackend(encodeRpcFrame({ jsonrpc: '2.0', id: requests[1].id, error: { code: -1, message: 'No project' } }))
  assert.equal(detached.messages().length, 1)
})

// ── Bug 17: Bookshelf World Bible / Series shortcut precedence over remembered split ──

test('paneWindowState explicit open-view requests are scoped to the matching project and consumed once', () => {
  const { panes, migration, environment } = loadPaneSources()
  const state = loadRendererSource('src/shell/paneWindowState.ts', {
    react: { useEffect() {}, useRef: (v) => ({ current: v }), useState: (v) => [v, () => {}] },
    '../stores/shellPanes': panes,
    '../stores/writingLayoutMigration': migration,
    '../stores/shellStore': { useShellStore: { getState: () => ({}), subscribe: () => () => {} } },
    '../stores/projectStore': { useProjectStore: { getState: () => ({}), subscribe: () => () => {} }, editorPane: () => ({}) },
    '../stores/manuscriptStore': { useManuscriptStore: { getState: () => ({}), subscribe: () => () => {} } },
    '../stores/pendingWrites': { registerPendingWrite: () => () => {} },
    '../stores/extensionsStore': { useExtensionsStore: { getState: () => ({ views: [] }) } }
  }, environment)

  state.requestProjectOpenView('/books/trilogy', 'series')
  assert.equal(state.peekProjectOpenView('/books/other'), null)
  assert.equal(state.peekProjectOpenView('/books/trilogy'), 'series')
  assert.equal(state.consumeProjectOpenView('/books/trilogy'), 'series')
  assert.equal(state.consumeProjectOpenView('/books/trilogy'), null)

  state.requestProjectOpenView('/books/trilogy', 'codex')
  state.clearProjectOpenView('/books/other')
  assert.equal(state.peekProjectOpenView('/books/trilogy'), 'codex')
  state.clearProjectOpenView('/books/trilogy')
  assert.equal(state.peekProjectOpenView('/books/trilogy'), null)
})
