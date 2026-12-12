import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, realpathSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import type { Plugin } from 'vite'

/** Build against the stable Node-API, so the desktop native bridge needs no runtime dependency. */
export function appleICloudBridge(appDirectory: string): Plugin {
  return {
    name: 'novalist-apple-icloud',
    writeBundle(options) {
      if (process.platform !== 'darwin' || process.env.VITE_NOVALIST_FORK !== '1') return
      const nodeHeaders = resolve(dirname(realpathSync(process.execPath)), '../include/node')
      if (!existsSync(join(nodeHeaders, 'node_api.h'))) {
        throw new Error('The Novalist iCloud bridge requires a Node.js installation with Node-API headers.')
      }
      const directory = resolve(appDirectory, options.dir ?? 'out/main')
      mkdirSync(directory, { recursive: true })
      execFileSync('xcrun', ['clang', '-arch', process.arch === 'arm64' ? 'arm64' : 'x86_64',
        '-mmacosx-version-min=12.0', '-fobjc-arc', '-bundle', '-undefined', 'dynamic_lookup',
        '-framework', 'Foundation', '-framework', 'Security',
        '-I', nodeHeaders, resolve(appDirectory, '../native/AppleICloud/NovalistICloud.m'),
        '-o', join(directory, 'apple-icloud.node')], { stdio: 'inherit' })
    }
  }
}
