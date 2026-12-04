import { app, ipcMain, net, protocol, session } from 'electron'
import { pathToFileURL } from 'node:url'
import { join } from 'node:path'
import { THEME_SHIM, isThemeShim } from './extension-shim'
import { resolveContainedFile, safeDecodeUriPath } from './window-security'

let projectRoot: string | null = null
const extensionRoots = new Map<string, string>()

/**
 * Where the backend writes rendered speech.
 *
 * The same folder the backend was pointed at, so a run with a settings
 * directory of its own - a test, a second install - serves its own clips rather
 * than the ones beside the real app.
 */
function narrationCacheRoot(): string {
  return join(process.env.NOVALIST_SETTINGS_DIR ?? app.getPath('userData'), 'narration-cache')
}

/** A clip name the cache could have written: hex, a dot, an extension. Anything
 *  else is somebody else's idea of a path, and is refused rather than joined. */
function isClipName(name: string): boolean {
  return /^[0-9a-f]+\.[a-z0-9]+$/i.test(name)
}

/** CORS headers for module requests from the renderer. The request filter below
 * also checks the requesting frame: custom-scheme fetches can arrive without
 * an Origin header, so that header alone cannot protect local resources. */
function withRendererCors(request: Request, response: Response): Response {
  const rendererOrigin = process.env.ELECTRON_RENDERER_URL
    ? new URL(process.env.ELECTRON_RENDERER_URL).origin
    : 'file://'
  if (request.headers.get('Origin') !== rendererOrigin) return response
  const headers = new Headers(response.headers)
  headers.set('Access-Control-Allow-Origin', rendererOrigin)
  headers.append('Vary', 'Origin')
  return new Response(response.body, {
    status: response.status,
    statusText: response.statusText,
    headers
  })
}

function isRendererFrame(url: string): boolean {
  if (url.startsWith(pathToFileURL(join(__dirname, '../renderer/')).href)) return true
  if (!process.env.ELECTRON_RENDERER_URL) return false
  try {
    return new URL(url).origin === new URL(process.env.ELECTRON_RENDERER_URL).origin
  } catch {
    return false
  }
}

/**
 * novalist-project:// serves read-only files from the active project folder so
 * project images (and later map assets) load from a real origin on every OS.
 * The renderer announces the root after project/open succeeds.
 */
export function registerProtocolSchemes(): void {
  protocol.registerSchemesAsPrivileged([
    {
      scheme: 'novalist-project',
      privileges: { standard: true, secure: true, supportFetchAPI: true, stream: true }
    },
    {
      scheme: 'novalist-ext',
      privileges: { standard: true, secure: true, supportFetchAPI: true, stream: true, corsEnabled: true }
    },
    // Rendered speech. Streaming matters here and nowhere else: a clip is
    // fetched by an <audio> element, which wants ranges rather than one blob.
    {
      scheme: 'novalist-audio',
      privileges: { standard: true, secure: true, supportFetchAPI: true, stream: true, corsEnabled: true }
    }
  ])
}

function registerResourceAccess(): void {
  // Only the app may read narration clips or import renderer plugins. An
  // extension panel may load its own resources, including sandboxed panels
  // whose serialized Origin is null, but cannot read another extension's files.
  session.defaultSession.webRequest.onBeforeRequest(
    { urls: ['novalist-ext://*/*', 'novalist-audio://*/*', 'novalist-project://*/*'] },
    (details, callback) => {
      let allowed = false
      try {
        const frame = details.frame
        allowed = isRendererFrame(frame?.url ?? '')
        if (!allowed && details.url.startsWith('novalist-ext://')) {
          const target = new URL(details.url)
          const source = new URL(frame?.url || 'about:blank')
          allowed = source.protocol === target.protocol && source.host === target.host
          // A new panel starts with an empty frame URL. Its app parent may
          // navigate it; subsequent reads use the panel's own URL.
          if (!allowed && details.resourceType === 'subFrame') {
            allowed = isRendererFrame(frame?.parent?.url ?? '')
          }
        }
      } catch {
        // A frame can disappear while a request is pending.
      }
      callback({ cancel: !allowed })
    }
  )

  ipcMain.on('novalist:set-project-root', (_event, root: string | null) => {
    projectRoot = root
  })

  ipcMain.handle(
    'novalist:register-ext-roots',
    (_event, roots: Record<string, string>) => {
      // Merged rather than replaced. Two callers register their own subset -
      // the views and the renderer plugins - and clearing meant whichever ran
      // second silently unregistered the other's extensions.
      for (const [id, root] of Object.entries(roots)) extensionRoots.set(id, root)
    }
  )

}

export function registerProtocolHandlers(): void {
  registerResourceAccess()

  // Keep camera and microphone access in the app window, outside extension frames.
  session.defaultSession.setPermissionCheckHandler((contents, permission, _origin, details) =>
    permission !== 'media' || Boolean(contents && details.isMainFrame &&
      isRendererFrame(details.requestingUrl ?? contents.getURL())))
  session.defaultSession.setPermissionRequestHandler((contents, permission, callback, details) =>
    callback(permission !== 'media' || (details.isMainFrame && isRendererFrame(details.requestingUrl) &&
      isRendererFrame(contents.getURL()))))

  protocol.handle('novalist-ext', async (request) => {
    const url = new URL(request.url)
    const relative = safeDecodeUriPath(url.pathname)
    if (relative === null) return new Response('bad request', { status: 400 })

    // Served for every extension, ahead of the root lookup, so a panel gets it
    // with one script tag and nobody has to copy a file into their extension.
    //
    // Matched at any depth, not just at the root: a panel's entry is normally
    // web/panel.html, so the obvious relative src resolves to
    // /web/__novalist/theme.js. Accepting only the root path meant the guide's
    // own snippet 404'd in every extension laid out the usual way.
    if (isThemeShim(relative)) {
      return withRendererCors(request, new Response(THEME_SHIM, {
        headers: { 'content-type': 'text/javascript; charset=utf-8' }
      }))
    }

    // novalist-ext://{extensionId}/{path}: host carries the extension id.
    const root = extensionRoots.get(url.hostname)
    if (!root) return new Response('unknown extension', { status: 404 })
    const contained = resolveContainedFile(root, relative)
    if (!contained.ok) {
      return new Response(contained.status === 403 ? 'forbidden' : 'not found', { status: contained.status })
    }
    return withRendererCors(request, await net.fetch(pathToFileURL(contained.path).toString()))
  })

  /**
   * novalist-audio://clip/<name> serves one rendered clip.
   *
   * Audio does not belong in a JSON message: base64 inflates every clip by a
   * third and puts the whole reading through a parser. The backend writes the
   * bytes and hands over a name; this is where the name is turned back into
   * sound.
   */
  protocol.handle('novalist-audio', async (request) => {
    const decoded = safeDecodeUriPath(new URL(request.url).pathname)
    if (decoded === null) return new Response('bad request', { status: 400 })
    const name = decoded.replace(/^\/+/, '')
    if (!isClipName(name)) return new Response('forbidden', { status: 403 })
    const contained = resolveContainedFile(narrationCacheRoot(), name)
    if (!contained.ok) {
      return new Response(contained.status === 403 ? 'forbidden' : 'not found', { status: contained.status })
    }
    return withRendererCors(request, await net.fetch(pathToFileURL(contained.path).toString()))
  })

  protocol.handle('novalist-project', (request) => {
    if (!projectRoot) return new Response('no project open', { status: 404 })
    const url = new URL(request.url)
    const relative = safeDecodeUriPath(url.pathname)
    if (relative === null) return new Response('bad request', { status: 400 })
    const contained = resolveContainedFile(projectRoot, relative)
    if (!contained.ok) {
      return new Response(contained.status === 403 ? 'forbidden' : 'not found', { status: contained.status })
    }
    return net.fetch(pathToFileURL(contained.path).toString())
  })
}

export function currentProjectRoot(): string | null {
  return projectRoot
}

export { isClipName, narrationCacheRoot }
