import { createRequire } from 'node:module'
import { isAbsolute, join } from 'node:path'

interface ICloudFolder { path: string; accountId: string }
interface ICloudBridge { getFolder(): Promise<ICloudFolder> }

const loadNative = createRequire(__filename)

export async function resolveICloudFolder(): Promise<ICloudFolder> {
  if (process.platform !== 'darwin') {
    throw new Error('iCloud Drive sync uses the Apple Account on an Apple device.')
  }
  let bridge: ICloudBridge
  try {
    bridge = loadNative(join(__dirname, 'apple-icloud.node')) as ICloudBridge
  } catch {
    throw new Error('iCloud Drive needs a macOS build signed for Novalist’s iCloud container.')
  }
  const folder = await bridge.getFolder()
  if (!isAbsolute(folder?.path ?? '') || !/^[0-9a-f]{64}$/.test(folder.accountId)) {
    throw new Error('Novalist could not verify the current iCloud Drive folder.')
  }
  return folder
}
