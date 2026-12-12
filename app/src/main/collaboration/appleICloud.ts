import { createRequire } from 'node:module'
import { isAbsolute, join } from 'node:path'

interface ICloudFolder { path: string; accountId: string }
interface ICloudBridge {
  getFolder(): Promise<ICloudFolder>
  list(accountId: string, projectFolder: string | null): Promise<string>
  prepareRead(accountId: string, projectFolder: string, revisionName: string): Promise<boolean>
  commit(accountId: string, projectFolder: string, revisionName: string, stagedPath: string): Promise<null>
}

const loadNative = createRequire(__filename)

function nativeBridge(): ICloudBridge {
  if (process.platform !== 'darwin') {
    throw new Error('iCloud Drive sync uses the Apple Account on an Apple device.')
  }
  try {
    return loadNative(join(__dirname, 'apple-icloud.node')) as ICloudBridge
  } catch {
    throw new Error('iCloud Drive needs a macOS build signed for Novalist’s iCloud container.')
  }
}

export async function resolveICloudFolder(): Promise<ICloudFolder> {
  const folder = await nativeBridge().getFolder()
  if (!isAbsolute(folder?.path ?? '') || !/^[0-9a-f]{64}$/.test(folder.accountId)) {
    throw new Error('Novalist could not verify the current iCloud Drive folder.')
  }
  return folder
}

function argument(params: object, key: string): string {
  const value = (params as Record<string, unknown>)[key]
  if (typeof value !== 'string' || !value || value.length > 4096) throw new Error('A required iCloud sync parameter is invalid.')
  return value
}

export async function requestICloudRevisions(method: string, params: object): Promise<string[] | boolean | null> {
  const bridge = nativeBridge()
  const account = argument(params, 'accountId')
  if (method === 'collaboration/icloudList') {
    const folder = (params as Record<string, unknown>).projectFolder === null ? null : argument(params, 'projectFolder')
    const result: unknown = JSON.parse(await bridge.list(account, folder))
    if (!Array.isArray(result) || !result.every(name => typeof name === 'string')) throw new Error('iCloud Drive returned an invalid revision list.')
    return result
  }
  const project = argument(params, 'projectFolder')
  const revision = argument(params, 'revisionName')
  if (method === 'collaboration/icloudPrepareRead')
    return bridge.prepareRead(account, project, revision)
  return bridge.commit(account, project, revision, argument(params, 'stagedPath'))
}
