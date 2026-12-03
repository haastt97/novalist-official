import type { BrowserWindow } from 'electron'
import { existsSync, realpathSync, statSync } from 'node:fs'
import { extname, isAbsolute, join, normalize, relative, resolve, sep } from 'node:path'
import { pathToFileURL } from 'node:url'

const EXECUTABLE_EXTENSIONS = new Set([
  '.exe', '.bat', '.cmd', '.com', '.msi', '.msp', '.vbs', '.vbe',
  '.js', '.jse', '.wsf', '.wsh', '.ps1', '.psm1', '.scr', '.pif',
  '.hta', '.cpl', '.lnk', '.reg', '.app', '.command', '.sh',
  '.bash', '.zsh', '.csh', '.ksh', '.desktop', '.jar', '.dll',
  '.url', '.scf'
])

/** Only http: and https: URLs may be handed to the OS browser. */
export function isAllowedExternalUrl(raw: string): boolean {
  try {
    const parsed = new URL(raw)
    return parsed.protocol === 'http:' || parsed.protocol === 'https:'
  } catch {
    return false
  }
}

/** True when a top-level Electron navigation stays inside the bundled renderer. */
export function isAllowedAppNavigation(
  targetUrl: string,
  rendererDirUrl: string,
  devServerUrl?: string
): boolean {
  if (!targetUrl) return false
  if (devServerUrl) {
    try {
      const target = new URL(targetUrl)
      const dev = new URL(devServerUrl)
      if (target.origin === dev.origin) return true
    } catch {
      return false
    }
  }
  const base = rendererDirUrl.endsWith('/') ? rendererDirUrl : `${rendererDirUrl}/`
  return targetUrl.startsWith(base)
}

/** Rejects file extensions that shell.openPath would execute as code/scripts. */
export function isDangerousExecutablePath(filePath: string): boolean {
  const ext = extname(filePath).toLowerCase()
  return ext.length > 0 && EXECUTABLE_EXTENSIONS.has(ext)
}

function isWithinRoot(root: string, candidate: string, caseInsensitive: boolean): boolean {
  const r = caseInsensitive ? root.toLowerCase() : root
  const c = caseInsensitive ? candidate.toLowerCase() : candidate
  if (c === r) return true
  const rel = relative(r, c)
  return rel !== '' && !rel.startsWith('..') && !isAbsolute(rel)
}

function realOrResolved(target: string): string | null {
  try {
    return realpathSync(target)
  } catch {
    return null
  }
}

/**
 * Safely decodes a URL pathname without throwing URIError on malformed escapes.
 */
export function safeDecodeUriPath(pathname: string): string | null {
  try {
    return decodeURIComponent(pathname)
  } catch {
    return null
  }
}

/**
 * Resolves a path strictly inside `root`, verifying BOTH lexical containment
 * and realpath (symlink) containment so symlinks inside a project or extension
 * cannot escape outside `root`.
 */
export function resolveContainedFile(
  root: string,
  relativePath: string,
  options: { requireExists?: boolean; platform?: NodeJS.Platform } = {}
): { ok: true; path: string } | { ok: false; status: 403 | 404 } {
  const platform = options.platform ?? process.platform
  const caseInsensitive = platform === 'win32' || platform === 'darwin'
  const normalizedRoot = resolve(root)
  const stripped = relativePath.replace(/^[/\\]+/, '')
  const lexical = normalize(join(normalizedRoot, stripped))
  if (!isWithinRoot(normalizedRoot, lexical, caseInsensitive)) {
    return { ok: false, status: 403 }
  }

  const realRoot = realOrResolved(normalizedRoot)
  if (!realRoot) return { ok: false, status: 404 }

  if (!existsSync(lexical)) {
    if (options.requireExists !== false) return { ok: false, status: 404 }
    return { ok: true, path: lexical }
  }

  const realTarget = realOrResolved(lexical)
  if (!realTarget) return { ok: false, status: 404 }
  if (!isWithinRoot(realRoot, realTarget, caseInsensitive)) {
    return { ok: false, status: 403 }
  }
  return { ok: true, path: realTarget }
}

/**
 * Resolves a local path for `openExternal` / `revealPath`, requiring it to sit
 * inside either the open project root or an explicitly allowlisted app directory
 * (such as userData logs/themes/extensions or a user-picked backup folder), and
 * refusing symlinks that escape those roots as well as executable files when
 * launching with `shell.openPath`.
 */
export function resolveAllowedLocalPath(
  target: string,
  projectRoot: string | null,
  allowedRoots: string[],
  options: { allowExecutables?: boolean; platform?: NodeJS.Platform } = {}
): string | null {
  if (!target || typeof target !== 'string') return null
  const platform = options.platform ?? process.platform
  const caseInsensitive = platform === 'win32' || platform === 'darwin'

  let candidate: string
  if (isAbsolute(target)) {
    candidate = resolve(target)
  } else {
    if (!projectRoot) return null
    candidate = resolve(projectRoot, target)
  }

  const roots: string[] = []
  if (projectRoot) roots.push(resolve(projectRoot))
  for (const r of allowedRoots) {
    if (r) roots.push(resolve(r))
  }

  const lexicallyAllowed = roots.some((r) => isWithinRoot(r, candidate, caseInsensitive))
  if (!lexicallyAllowed) return null

  const exists = existsSync(candidate)
  const effectivePath = exists ? realOrResolved(candidate) : candidate
  if (!effectivePath) return null

  if (exists) {
    const realMatch = roots.some((r) => {
      const realRoot = realOrResolved(r)
      return realRoot !== null && isWithinRoot(realRoot, effectivePath, caseInsensitive)
    })
    if (!realMatch) return null
  }

  if (!options.allowExecutables) {
    let isDir = false
    if (exists) {
      try {
        isDir = statSync(effectivePath).isDirectory()
      } catch {
        return null
      }
    }
    if (!isDir && isDangerousExecutablePath(effectivePath)) return null
  }

  return effectivePath
}

/**
 * Installs top-level navigation and window-open guards on an Electron window so
 * untrusted Markdown/HTML/extension links cannot navigate a preloaded window or
 * invoke non-HTTP OS URI schemes.
 */
export function installWindowNavigationGuards(
  win: BrowserWindow,
  rendererDir: string,
  openExternal: (url: string) => void
): void {
  const rendererDirUrl = pathToFileURL(rendererDir + sep).href
  const devServerUrl = process.env.ELECTRON_RENDERER_URL

  win.webContents.setWindowOpenHandler(({ url }) => {
    if (isAllowedExternalUrl(url)) openExternal(url)
    return { action: 'deny' }
  })

  win.webContents.on('will-navigate', (event, url) => {
    if (isAllowedAppNavigation(url, rendererDirUrl, devServerUrl)) return
    event.preventDefault()
    if (isAllowedExternalUrl(url)) openExternal(url)
  })
}
