import {
  app,
  BrowserWindow,
  MessageChannelMain,
  ipcMain,
  nativeImage,
  screen,
  type WebContents
} from 'electron'
import { join } from 'node:path'
import { isForkBuild } from '../shared/selfUpdatePolicy'
import { detachedPaneQuery, normalizeDetachedPaneRequest, type DetachedPaneRequest } from '../shared/detachedPane'
import { contentFromRequest, normalizePaneWindowContent, normalizeSavedPaneWindows, paneWindowLeaves, placePaneWindow, type PaneWindowContent, type PaneWindowPlacement, type SavedPaneWindow } from '../shared/paneWindows'
import { PaneWindowRegistry } from './pane-windows'
import { PaneWindowSessions, fileSessionStorage, projectSessionKey } from './pane-window-sessions'
import { PaneWindowReplace } from './pane-window-replace'
import { readFileSync } from 'node:fs'
import { BackendProcess } from './backend-process'
import { DesktopCollaborationServices } from './collaboration/DesktopCollaborationServices'
import { WorkspaceWindows } from './workspace-windows'
import { WritingFocusOwner } from './writing-focus'
import { WritingSearchCaptureBroker } from './writing-search'
import { WritingSearchLeaseBroker } from './writing-search-lease'
import { WritingSearchPublicationStore } from './writing-search-publication'
import type { WritingSearchCaptureReply, WritingSearchContext, WritingSearchLeaseReply, WritingSearchLeaseRequest, WritingSearchSharedIntent } from '../shared/writingSearchProtocol'
import type { SceneRef, WritingCommitRequest } from '../renderer/src/views/editor/writingTypes'
import { WindowCloseCoordinator } from './window-close'
import { WindowCloseRequests } from './window-close-request'
import type { WorkspaceEvent } from '../shared/workspaceProtocol'
import { attachLiquidGlass } from './glass'
import { clampWindowToDisplay, createAppWindow, initialWindowGeometry, material, resolveIconPath } from './window-appearance'
import { registerDialogHandlers } from './dialogs'
import { registerSpellCheckHandlers, attachSpellingMenu } from './spellcheck'
import { applyMenuTemplate, installAppMenu, type MenuLabels, type MenuNode } from './menu'
import { registerUpdateHandlers } from './update-handlers'
import { createSplashWindow, setSplashStatus } from './splash'
import { registerProtocolSchemes, registerProtocolHandlers } from './protocols'
import { parseDeepLink, deepLinkFromArgv, type DeepLink } from './deeplink'
import { DEEP_LINK_SCHEME } from '../shared/deepLinkScheme'
import { installFocusWindow } from './focus-window'
import { registerSceneNotesWindow } from './scene-notes-window'
import { linuxPasswordStoreSwitch, sessionBusNames } from './linux-password-store'
import { RestartAfterQuit, UI_DIRECTION_SWITCH, asDirection, launchedDirection, readStoredDirection, relaunchOptions, rememberDirection, restartNeeded, uiDirectionSwitch } from './ui-direction'

// Chosen before anything touches safeStorage: Chromium reads the switch once.
const passwordStore = linuxPasswordStoreSwitch(process.platform, process.env, app.commandLine.hasSwitch('password-store'), sessionBusNames)
if (passwordStore) app.commandLine.appendSwitch('password-store', passwordStore)

// Name the app before anything reads it (menu/About/dock/window title) so the
// UI never shows the default "Electron".
app.setName(isForkBuild ? 'Novalist Fork' : 'Novalist')
if (isForkBuild && process.platform === 'win32') app.setAppUserModelId('com.novalist.fork')

// Menus drawn by Chromium mirror only when its own UI direction is right-to-left,
// and that is read once at startup. So the direction the writer last used is
// remembered in a file and forced here, before ready.
const uiDirectionFile = join(process.env.NOVALIST_SETTINGS_DIR ?? app.getPath('userData'), 'ui-direction')
const explicitUiDirection = app.commandLine.hasSwitch(UI_DIRECTION_SWITCH)
const appliedUiDirection = uiDirectionSwitch(process.platform, explicitUiDirection, readStoredDirection(uiDirectionFile))
if (appliedUiDirection) app.commandLine.appendSwitch(UI_DIRECTION_SWITCH, appliedUiDirection)
let currentUiDirection = appliedUiDirection
const uiDirectionRestart = new RestartAfterQuit()

const backend = new BackendProcess()
const collaboration = new DesktopCollaborationServices(join(process.env.NOVALIST_SETTINGS_DIR ?? app.getPath('userData'), 'collaboration', 'credentials'))
const workspaceWindows = new WorkspaceWindows(backend.router, 15_000, (error) => backend.requireResync(error))
const writingFocus = new WritingFocusOwner((method, params) => backend.router.request(method, params),
  () => BrowserWindow.getFocusedWindow()?.webContents.id)
const windowCloses = new WindowCloseCoordinator()
const writingSearch = new WritingSearchCaptureBroker()
const writingPublications = new WritingSearchPublicationStore(join(process.env.NOVALIST_SETTINGS_DIR ?? app.getPath('userData'), 'writing-search'),
  (method, params) => backend.router.request(method, params))
const writingSearchLeases = new WritingSearchLeaseBroker(
  (request, details) => writingPublications.publish(request, details),
  () => backend.requireResync('A writing replacement could not finish recovering.'))
let writingRecoveryPending = false
backend.onNotification((message) => {
  const handled = workspaceWindows.receive(message)
  if (message.method === 'workspace/changed') {
    const payload = (Array.isArray(message.params) ? message.params[0] : message.params) as
      | { state?: { isLoaded?: boolean } }
      | undefined
    if (payload?.state && payload.state.isLoaded === false) {
      leavePaneSessionForProjectClose()
    }
  }
  return handled
})
backend.onRequest((method, params) => collaboration.request(method, params))
backend.onRestart(async () => {
  writingRecoveryPending = writingSearchLeases.hasLease
  await collaboration.reset()
  await workspaceWindows.recover()
})
backend.onResync(() => {
  writingRecoveryPending = writingSearchLeases.hasLease
  return workspaceWindows.resync()
})

function attachBackendPort(sender: WebContents): void {
  const { port1, port2 } = new MessageChannelMain()
  backend.attachPort(sender.id, port1)
  if (sender === mainWindow?.webContents) backend.router.setDialogOwner(sender.id)
  sender.postMessage('novalist:backend-port', null, [port2])
}

registerProtocolSchemes()

/**
 * The main shell owns application dialogs. Its close drains and closes every
 * workspace window; macOS can reopen the shell against the retained backend.
 */
let mainWindow: BrowserWindow | null = null
let setFocusWindow: ((enabled: boolean) => Promise<void>) | null = null
const approvedCloses = new Set<number>()
const closeRequests = new WindowCloseRequests(windowCloses, {
  getMainWindow: () => mainWindow, getWindows: () => BrowserWindow.getAllWindows(), approvedCloses,
  quit: () => { uiDirectionRestart.quitStarting(); app.quit() },
  closingAll: () => closingAllWindows()
})

const paneWindowFile = (): string => join(app.getPath('userData'), 'pane-windows.json')
const paneSessions = new PaneWindowSessions({
  read: () => fileSessionStorage(paneWindowFile()).read(),
  write: (text) => fileSessionStorage(paneWindowFile()).write(text)
})
let paneSessionTimer: ReturnType<typeof setTimeout> | undefined
function recordPaneWindowsNow(): void {
  clearTimeout(paneSessionTimer)
  paneSessionTimer = undefined
  paneSessions.record(paneWindows.list())
}
/** Moves and resizes arrive in bursts; one write after they settle. */
function recordPaneWindows(): void {
  clearTimeout(paneSessionTimer)
  paneSessionTimer = setTimeout(recordPaneWindowsNow, 300)
}
/** The main window or the app is closing every window: remember them as they are. */
function closingAllWindows(): void {
  recordPaneWindowsNow()
  paneSessions.freeze()
}
/**
 * The open project closed: preserve its remembered undocked windows and detach
 * the active session so closing any remaining detached window while on the
 * bookshelf does not erase that project's record. Detached windows stay open
 * to receive global settings updates and render an unloaded placeholder.
 */
function leavePaneSessionForProjectClose(): void {
  recordPaneWindowsNow()
  paneSessions.leave()
}
const paneWindows = new PaneWindowRegistry<BrowserWindow>((bounds) => screen.getDisplayMatching(bounds).workArea, recordPaneWindows)

function prepareWindowClose(win: BrowserWindow, quit: boolean): void {
  void closeRequests.request(win, quit).catch(() => { })
}

ipcMain.on('novalist:close-handler-ready', (event, ready: boolean) => {
  const win = BrowserWindow.fromWebContents(event.sender)
  if (!win) return
  if (!ready) { windowCloses.remove(event.sender.id); return }
  windowCloses.register(event.sender.id, {
    send: (token, stage) => event.sender.send('novalist:prepare-close', token, stage),
    focus: () => { if (win.isMinimized()) win.restore(); win.show(); win.focus() }
  })
})
ipcMain.on('novalist:close-prepared', (event, token: string, saved: boolean) => {
  windowCloses.acknowledge(event.sender.id, token, saved)
})
ipcMain.on('novalist:workspace-ready', (event, ready: boolean) => {
  if (ready) workspaceWindows.register(event.sender.id, { send: (change) => event.sender.send('novalist:workspace-event', change) })
  else workspaceWindows.remove(event.sender.id)
})
ipcMain.on('novalist:workspace-ack', (event, token: string, phase: WorkspaceEvent['phase'], saved: boolean, error?: string) => {
  workspaceWindows.acknowledge(event.sender.id, token, phase, saved, error)
})
ipcMain.handle('novalist:workspace-snapshot', async (event) => {
  const snapshot = await workspaceWindows.snapshot(event.sender.id)
  const workspaceId = snapshot.state.projectPath
  if (workspaceId && !writingSearchLeases.hasLease) await writingPublications.recover({ workspaceId, workspaceEpoch: snapshot.epoch })
  if (writingRecoveryPending && writingSearchLeases.hasLease && workspaceId) {
    writingRecoveryPending = false
    setTimeout(() => {
      void writingSearchLeases.recover({ workspaceId, workspaceEpoch: snapshot.epoch })
        .catch(() => backend.requireResync('A writing replacement is waiting for recovery.'))
    }, 0)
  }
  return snapshot
})
ipcMain.handle('novalist:workspace-retry', () => backend.retryRecovery())
ipcMain.handle('novalist:claim-writing-focus', (event, sourceId: string, epoch: number) =>
  writingFocus.claim(event.sender.id, sourceId, epoch))
ipcMain.on('novalist:writing-search-ready', (event) => {
  writingSearch.register(event.sender.id, request => event.sender.send('novalist:writing-search-capture', request))
  writingSearchLeases.register(event.sender.id, request => event.sender.send('novalist:writing-search-lease', request))
})
ipcMain.on('novalist:writing-search-captured', (event, reply: WritingSearchCaptureReply) => writingSearch.acknowledge(event.sender.id, reply))
ipcMain.handle('novalist:writing-search-capture', (event, context: WritingSearchContext) => writingSearch.capture(context, event.sender.id))
ipcMain.on('novalist:writing-search-lease-ack', (event, reply: WritingSearchLeaseReply) => writingSearchLeases.acknowledge(event.sender.id, reply))
ipcMain.handle('novalist:writing-search-lease', async (event, context: WritingSearchContext, refs: SceneRef[]) => {
  if (!writingSearchLeases.hasLease) await writingPublications.recover(context)
  return writingSearchLeases.acquire(event.sender.id, context, refs)
})
ipcMain.handle('novalist:writing-search-finish', (event, token: string, changes?: WritingSearchLeaseRequest['changes']) => writingSearchLeases.finish(event.sender.id, token, changes))
ipcMain.handle('novalist:writing-search-publish', (event, token: string, request: WritingCommitRequest, changes: { ref: SceneRef; afterHtml: string }[], shared?: WritingSearchSharedIntent) =>
  writingSearchLeases.publish(event.sender.id, token, request, changes, shared))

function attachWindowLifecycle(win: BrowserWindow): void {
  const owner = win.webContents.id
  win.on('blur', () => { void writingFocus.release(owner).catch((error) => backend.requireResync(error)) })
  win.on('close', (event) => {
    if (approvedCloses.has(win.id)) return
    if (!windowCloses.has(owner) && win !== mainWindow) return
    event.preventDefault()
    prepareWindowClose(win, false)
  })
  const release = (): void => {
    void writingFocus.release(owner).catch((error) => backend.requireResync(error))
    windowCloses.remove(owner)
    writingSearch.remove(owner)
    writingSearchLeases.remove(owner)
    workspaceWindows.remove(owner)
    backend.detachClient(owner)
  }
  win.webContents.on('render-process-gone', release)
  win.on('closed', () => {
    release()
    approvedCloses.delete(win.id)
    if (mainWindow === win) {
      // However the main window went, the undocked windows that outlive it are
      // what this project had open.
      closingAllWindows()
      mainWindow = null
    }
  })
}

function createWindow(): BrowserWindow {
  const win = createAppWindow(initialWindowGeometry())

  setFocusWindow = installFocusWindow(win)
  if (material === 'glass') {
    win.webContents.once('did-finish-load', () => attachLiquidGlass(win))
  }
  // Right-clicking a misspelling offers corrections and "add to dictionary".
  // The labels come from the renderer so they follow the UI language; English
  // stands in until the renderer has pushed its own.
  attachSpellingMenu(win, () => spellingMenuLabels)

  if (process.env.ELECTRON_RENDERER_URL) {
    void win.loadURL(process.env.ELECTRON_RENDERER_URL)
  } else {
    void win.loadFile(join(__dirname, '../renderer/index.html'))
  }
  mainWindow = win
  win.on('unmaximize', () => clampWindowToDisplay(win))
  attachWindowLifecycle(win)
  return win
}

registerSceneNotesWindow(attachWindowLifecycle, () => mainWindow)

/**
 * The main window, opened if it is gone and brought forward if it is not.
 *
 * Closing the last window on macOS does not quit Novalist - the dock icon and
 * the menu bar stay - so there has to be a way back to it. There was not: the
 * dock-icon path made a window and left it hidden, because the reveal belongs
 * to the startup sequence that waits for the splash, and nothing was doing that
 * afterwards. The app then believed it had a window, so it never made another
 * one, and the only way back was to quit and relaunch. A torn-off pane window
 * counts for even less: it kept the window list non-empty while the project
 * itself had nowhere to be.
 */
function showMainWindow(): void {
  if (mainWindow && !mainWindow.isDestroyed()) {
    if (mainWindow.isMinimized()) mainWindow.restore()
    if (!mainWindow.isVisible()) mainWindow.show()
    mainWindow.focus()
    return
  }
  const win = createWindow()
  win.once('ready-to-show', () => {
    if (win.isDestroyed()) return
    win.maximize()
    win.show()
    win.focus()
  })
}

/**
 * A second window showing one view.
 *
 * The Codex on another monitor while the manuscript stays where it is. It runs
 * the same renderer with the same preload. Its independent RPC channel joins
 * the shared project/book/draft; the workspace coordinator owns transitions.
 *
 * Smaller and without a minimum width, because a torn-off pane is usually
 * narrow on purpose - a column of notes beside a full-screen editor.
 *
 * The project and scene travel with the request. The window used to open
 * whatever project was most recent and no scene at all, so tearing off the
 * editor produced a window saying "open a project" that had no binder to open
 * one with.
 */
function createPaneWindow(request: DetachedPaneRequest, content: PaneWindowContent, saved: PaneWindowPlacement | null = null): void {
  const fallback = screen.getDisplayMatching(mainWindow && !mainWindow.isDestroyed() ? mainWindow.getBounds() : screen.getPrimaryDisplay().bounds).workArea
  const placed = saved ? placePaneWindow(saved, screen.getAllDisplays().map((display) => display.workArea), fallback) : null
  const win = createAppWindow({ ...(placed?.bounds ?? { width: 720, height: 900 }), minWidth: 360, minHeight: 400 })
  const owner = win.webContents.id
  paneSessions.thaw()
  paneWindows.add(owner, win, content, request.restore === true)
  win.once('ready-to-show', () => {
    if (win.isDestroyed()) return
    if (placed?.maximized) win.maximize()
    win.show()
  })
  attachWindowLifecycle(win)
  attachSpellingMenu(win, () => spellingMenuLabels)
  win.on('move', recordPaneWindows)
  win.on('resize', recordPaneWindows)
  win.on('closed', () => {
    // Torn down after the main window is gone, it was not closed by hand.
    if (!mainWindow || mainWindow.isDestroyed()) paneSessions.freeze()
    paneWindows.remove(owner)
  })

  const query = detachedPaneQuery(request)
  if (process.env.ELECTRON_RENDERER_URL) {
    const search = new URLSearchParams(query).toString()
    void win.loadURL(`${process.env.ELECTRON_RENDERER_URL}?${search}`)
  } else {
    void win.loadFile(join(__dirname, '../renderer/index.html'), { query })
  }
}

/** Opens recorded windows. Their content waits in the registry for each to collect. */
function openSavedPaneWindows(windows: SavedPaneWindow[]): void {
  for (const saved of windows) {
    const view = paneWindowLeaves(saved.content.panes)[saved.content.activePane]?.view ?? 'write'
    createPaneWindow({ view, projectPath: null, chapterGuid: null, sceneId: null, restore: true }, saved.content, saved.placement)
  }
}

ipcMain.handle('novalist:open-pane-window', (_event, input: unknown) => {
  const request = { ...normalizeDetachedPaneRequest(input), restore: false }
  createPaneWindow(request, contentFromRequest(request))
})
ipcMain.on('novalist:pane-window-state', (event, content: unknown) => paneWindows.report(event.sender.id, content))
ipcMain.handle('novalist:pane-window-content', (event) => paneWindows.take(event.sender.id))
ipcMain.handle('novalist:list-pane-windows', (event) =>
  event.sender === mainWindow?.webContents ? paneWindows.list() : [])

/**
 * A saved layout's windows replace the open ones. The open ones close through
 * the ordinary save-and-close transaction, so one refusal keeps every window
 * open and nothing new is opened.
 */
const paneWindowReplace = new PaneWindowReplace<BrowserWindow>({
  open: () => paneWindows.windows(),
  close: (windows) => closeRequests.requestOwn(windows),
  closingAll: () => paneSessions.isFrozen,
  openSaved: openSavedPaneWindows
})
ipcMain.handle('novalist:restore-pane-windows', (event, input: unknown) => {
  const sender = event.sender
  if (sender !== mainWindow?.webContents) throw new Error('Only the main window applies layouts.')
  return paneWindowReplace.replace(normalizeSavedPaneWindows(input),
    () => !!mainWindow && !mainWindow.isDestroyed() && mainWindow.webContents === sender)
})

/**
 * The main window's own split, per project. The main window reports it as it
 * changes (null when it is not split) and asks for it when a project loads.
 */
ipcMain.on('novalist:main-panes-state', (event, projectPath: unknown, content: unknown) => {
  if (event.sender !== mainWindow?.webContents || typeof projectPath !== 'string' || projectPath.length === 0) return
  paneSessions.recordMain(projectSessionKey(projectPath), content === null ? null : normalizePaneWindowContent(content))
})
ipcMain.handle('novalist:main-panes-session', (event, projectPath: unknown) =>
  event.sender === mainWindow?.webContents && typeof projectPath === 'string' && projectPath.length > 0
    ? paneSessions.mainFor(projectSessionKey(projectPath)) : null)

/**
 * The project in the main window has loaded: its remembered undocked windows
 * come back, unless undocked windows are already open - they followed the
 * workspace here and now belong to this project instead.
 */
ipcMain.handle('novalist:restore-pane-window-session', (event, projectPath: unknown) => {
  if (event.sender !== mainWindow?.webContents || typeof projectPath !== 'string' || projectPath.length === 0) return 0
  const remembered = paneSessions.enter(projectSessionKey(projectPath), paneWindows.size > 0)
  if (paneWindows.size > 0) {
    recordPaneWindowsNow()
    return 0
  }
  openSavedPaneWindows(remembered)
  return remembered.length
})

let spellingMenuLabels = {
  addToDictionary: 'Add to dictionary',
  noSuggestions: 'No suggestions'
}
ipcMain.on('novalist:spellcheck-menu-labels', (_event, labels: typeof spellingMenuLabels) => {
  spellingMenuLabels = labels
})

// The renderer asks for a fresh backend channel on boot (and after backend restarts).
ipcMain.on('novalist:request-backend-port', (event) => {
  attachBackendPort(event.sender)
})

ipcMain.handle('novalist:set-focus-window', (event, enabled: boolean) => {
  if (event.sender === mainWindow?.webContents && typeof enabled === 'boolean') {
    return setFocusWindow?.(enabled)
  }
})

registerUpdateHandlers(() => mainWindow, windowCloses, approvedCloses, closingAllWindows)

// The menu bar's contents come from the renderer's command registry, because
// that registry is what decides an application-scoped command exists at all. A
// template written here beside it would be a second list, and second lists
// drift.
ipcMain.on('novalist:main-command', (event, command: string) => {
  if (!BrowserWindow.fromWebContents(event.sender) || typeof command !== 'string') return
  showMainWindow()
  mainWindow?.webContents.send('novalist:menu-command', command)
})
ipcMain.on('novalist:set-menu', (event, nodes: MenuNode[], labels: MenuLabels) => {
  if (event.sender !== mainWindow?.webContents) return
  try {
    applyMenuTemplate(nodes, labels)
  } catch (error) {
    // Electron refuses a template it cannot parse - an accelerator in a form it
    // does not know is the likely cause. Losing the new menu is bad; taking the
    // main process down with it, while the writer has a scene open, is worse.
    console.error('[menu] the renderer described a menu Electron refused:', error)
  }
})

// The interface direction the renderer is showing. Remembered for the next
// launch; the answer says whether the menus this process drew now disagree with
// it, which only a restart can fix. The locale is read here, after ready, as
// the process's natural direction is not reliable earlier.
ipcMain.handle('novalist:set-ui-direction', (event, requested: unknown): boolean => {
  const direction = asDirection(requested)
  if (event.sender !== mainWindow?.webContents || !direction) return false
  currentUiDirection = direction
  rememberDirection(uiDirectionFile, direction)
  return restartNeeded(launchedDirection(process.platform, explicitUiDirection, appliedUiDirection, () => app.getLocale()), direction)
})

// Restarts through the ordinary quit path, so unsaved work and every close
// guard still run. The relaunch is armed only once the quit is approved.
ipcMain.handle('novalist:restart-for-ui-direction', async (event) => {
  const win = mainWindow
  if (event.sender !== win?.webContents || win.isDestroyed()) return
  const launched = launchedDirection(process.platform, explicitUiDirection, appliedUiDirection, () => app.getLocale())
  if (!currentUiDirection || !restartNeeded(launched, currentUiDirection)) return
  await uiDirectionRestart.request(() => closeRequests.request(win, true)).catch(() => { })
})

// The window controls are the system's own again now that Windows and Linux
// keep their native title bar, so there is nothing here to repaint. Kept as a
// no-op rather than removed from the preload, so an older renderer talking to a
// newer main process does not throw on a channel that has gone.
ipcMain.on('novalist:set-titlebar-colors', () => { })

/**
 * One explicit whole-interface scale. Native menu shortcuts, Settings and
 * detached panes all call this bridge instead of accumulating hidden Chromium
 * page zoom independently.
 */
ipcMain.handle('novalist:set-ui-scale', (event, requested: number) => {
  const factor = Math.max(0.75, Math.min(1.5, Number.isFinite(requested) ? requested : 1))
  event.sender.setZoomFactor(factor)
  return factor
})

/** Content-free display facts for Settings -> Diagnostics and regression tests. */
ipcMain.handle('novalist:display-diagnostics', (event) => {
  const win = BrowserWindow.fromWebContents(event.sender)
  if (!win || win.isDestroyed()) return null
  const display = screen.getDisplayMatching(win.getBounds())
  return {
    zoomFactor: event.sender.getZoomFactor(),
    scaleFactor: display.scaleFactor,
    windowBounds: win.getBounds(),
    contentBounds: win.getContentBounds(),
    workArea: display.workArea
  }
})

/**
 * The installed app version.
 *
 * The renderer only ever knew the core process's version - the one the status
 * bar shows - so About had no way to name the application itself.
 *
 * Read from the manifest rather than through app.getVersion(), which is only
 * right in a packaged build: started as `electron out/main/index.js` the app
 * path is the folder of that script, there is no manifest in it, and Electron
 * answers with its own version - which is why the app has to name itself above
 * as well. `../../package.json` is the manifest in both layouts: beside `out/`
 * in a checkout, and at the root of the asar in a package.
 */
function installedVersion(): string {
  try {
    const manifest = JSON.parse(
      readFileSync(join(__dirname, '../../package.json'), 'utf8')
    ) as { version?: string }
    if (manifest.version) return manifest.version
  } catch {
    /* No readable manifest - fall back to whatever Electron believes. */
  }
  return app.getVersion()
}

ipcMain.handle('novalist:app-version', () => installedVersion())

/**
 * A novalist:// link that arrived before the renderer could take it.
 *
 * A link is usually what starts the app, so it lands well before anything is
 * listening. Holding it and handing it over on request is the difference
 * between a link that works cold and one that only works when Novalist is
 * already open.
 */
let pendingDeepLink: DeepLink | null = deepLinkFromArgv(process.argv)

function deliverDeepLink(link: DeepLink | null): void {
  if (!link) return
  const win = mainWindow
  if (!win || win.isDestroyed()) {
    pendingDeepLink = link
    if (app.isReady()) showMainWindow()
    return
  }
  if (win.webContents.isLoadingMainFrame()) {
    pendingDeepLink = link
    return
  }
  if (win.isMinimized()) win.restore()
  if (!win.isVisible()) win.show()
  win.focus()
  win.webContents.send('novalist:deep-link', link)
}

// The renderer asks once it is ready, which is how a cold start gets its link.
ipcMain.handle('novalist:take-deep-link', (event) => {
  if (mainWindow && event.sender !== mainWindow.webContents) return null
  const link = pendingDeepLink
  pendingDeepLink = null
  return link
})

// One window owns the project, so a second launch hands its link over rather
// than starting a rival instance on the same folder.
if (!app.requestSingleInstanceLock()) {
  app.quit()
} else {
  app.on('second-instance', (_event, argv) => deliverDeepLink(deepLinkFromArgv(argv)))
  // macOS delivers links as an event rather than as arguments.
  app.on('open-url', (event, url) => {
    event.preventDefault()
    deliverDeepLink(parseDeepLink(url))
  })
}

void app.whenReady().then(() => {
  installAppMenu(showMainWindow)
  // Registered on every start: an install, a move or a reinstall all leave the
  // registration pointing somewhere else or nowhere.
  if (app.isPackaged) app.setAsDefaultProtocolClient(DEEP_LINK_SCHEME)
  // Dock icon for the dev run (packaged builds get it from the app bundle).
  if (process.platform === 'darwin' && !app.isPackaged) {
    const iconPath = resolveIconPath()
    if (iconPath) app.dock?.setIcon(nativeImage.createFromPath(iconPath))
  }
  registerDialogHandlers()
  registerSpellCheckHandlers()
  registerProtocolHandlers()
  backend.start()

  // Create the main window first (kept hidden), then show a splash over it while
  // the renderer runs the startup update check - mirroring the Avalonia splash.
  // Skipped under NOVALIST_NO_SPLASH so e2e's app.firstWindow() deterministically
  // hits the renderer and startup is not gated on a network check.
  const win = createWindow()
  const reclampOpenWindows = (): void => {
    for (const open of BrowserWindow.getAllWindows()) clampWindowToDisplay(open)
  }
  screen.on('display-metrics-changed', reclampOpenWindows)
  screen.on('display-added', reclampOpenWindows)
  screen.on('display-removed', reclampOpenWindows)
  const splash = process.env.NOVALIST_NO_SPLASH ? null : createSplashWindow(resolveIconPath())
  setSplashStatus(splash, 'Checking for updates…')

  // Open maximised. maximize() also shows the window, so it has to wait until
  // the splash is out of the way - calling it at construction would reveal the
  // main window behind the splash. The constructor's width/height stay as the
  // restore-down size, so un-maximising gives a sensible window rather than one
  // still filling the screen.
  const reveal = (): void => {
    if (win.isDestroyed()) return
    if (splash && !splash.isDestroyed()) splash.close()
    if (!win.isVisible()) {
      win.maximize()
      win.show()
    }
  }
  if (splash) {
    // The renderer signals when the app+extension update check has finished;
    // a safety timeout reveals anyway so startup never hangs on the network.
    ipcMain.once('novalist:updates-checked', reveal)
    setTimeout(reveal, 15000)
  } else {
    win.once('ready-to-show', reveal)
  }

  app.on('activate', () => showMainWindow())
})

app.on('window-all-closed', () => {
  if (process.platform !== 'darwin') app.quit()
})

app.on('before-quit', (event) => {
  const win = mainWindow ?? BrowserWindow.getAllWindows().find((candidate) => windowCloses.has(candidate.webContents.id))
  if (!win || win.isDestroyed() || approvedCloses.has(win.id)) return
  event.preventDefault()
  prepareWindowClose(win, true)
})

app.on('will-quit', () => {
  if (paneSessionTimer) recordPaneWindowsNow()
  uiDirectionRestart.willQuit(() => app.relaunch(relaunchOptions(process.env, process.argv)))
  backend.dispose()
  void collaboration.reset()
})
