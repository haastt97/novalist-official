import { useEffect, useRef } from 'react'
import { flushSync } from 'react-dom'
import { create } from 'zustand'
import { rpc } from '../../rpc/client'
import { capturePendingWrites, flushPendingWrites } from '../../stores/pendingWrites'
import { useShellStore } from '../../stores/shellStore'
import { useProjectStore } from '../../stores/projectStore'
import type { ProjectStateDto } from '../../stores/projectTypes'
import { useHostedSessionStore } from '../../collaboration/hostedSessionStore'
import { listenForUserActivity } from '../../mobile/userActivity'

export type CloudStorageMode = 'icloud-account' | 'google-drive-account'
export type StorageMode = 'devices' | CloudStorageMode

export interface CloudProviders {
  googleAvailable: boolean
  googleAccount?: { id: string; email: string }
  appleAvailable: boolean
}

export interface CloudProjectChoice { id: string; name: string }
export interface SyncStatus {
  mode: StorageMode | 'paired' | null
  folder?: string
  state: 'folder-unavailable' | 'disabled' | 'ready' | 'setup-pending' | 'current' | 'uploaded' | 'downloaded' | 'conflict'
  versions?: string[]
  sources?: Array<{ id: string; sourceDevice?: string; publishedAt?: string }>
  recoveryPath?: string
}

interface SyncResult { status: SyncStatus; project?: ProjectStateDto }

export const useProjectSync = create<{
  status: SyncStatus | null
  resultPath: string | null
  busy: boolean
  providers: CloudProviders | null
  settingsProvider: CloudStorageMode | null
  error: string | null
}>(() => ({ status: null, resultPath: null, busy: false, providers: null, settingsProvider: null, error: null }))

export async function refreshCloudProviders(): Promise<void> {
  const previous = useProjectSync.getState().providers
  const providers = await rpc.request<CloudProviders>('projectSync/cloudProviders')
    .catch(() => ({ googleAvailable: false, appleAvailable: false }))
  if (useProjectSync.getState().providers === previous) useProjectSync.setState({ providers })
}

export async function refreshProjectSync(): Promise<SyncStatus | null> {
  const path = useProjectStore.getState().projectPath
  if (!path) return null
  const previous = useProjectSync.getState().status
  const status = await rpc.request<SyncStatus>('projectSync/status')
  if (useProjectStore.getState().projectPath !== path) return null
  // A manual sync may finish while this read is in flight.
  const { status: latest, resultPath } = useProjectSync.getState()
  if (latest !== previous) return latest
  // Joining opens a project and schedules a status read *after* the download.
  // The persisted link only says ready. Keep the result for this same copy.
  if (resultPath === path && status.state === 'ready' && latest?.mode === status.mode &&
      (latest.state === 'downloaded' || latest.state === 'uploaded' || latest.state === 'conflict')) return latest
  useProjectSync.setState({ status, resultPath: null })
  return status
}

export async function syncAction<T>(
  action: () => Promise<T>, finished?: (result: T) => void
): Promise<void> {
  if (useProjectSync.getState().busy) return
  useProjectSync.setState({ busy: true, error: null })
  try {
    const result = await action()
    finished?.(result)
    useProjectSync.setState({ error: null })
  } catch (error) {
    useProjectSync.setState({ error: error instanceof Error ? error.message : String(error) })
  } finally {
    useProjectSync.setState({ busy: false })
  }
}

async function withSavedProject<T>(action: () => Promise<T>): Promise<T> {
  capturePendingWrites()
  await flushPendingWrites()
  await useProjectStore.getState().flushPendingSave()
  // Mobile runs the Core in-process without the desktop workspace-window bridge.
  const mobile = window.novalist.isMobile === true
  if (mobile) flushSync(() => useProjectStore.setState({ workspaceBusy: true }))
  try { return await action() }
  finally { if (mobile) useProjectStore.setState({ workspaceBusy: false }) }
}

function applyResult(result: SyncResult): void {
  if (result.project) useProjectStore.getState().applyState(result.project, window.novalist.isMobile === true)
  useProjectSync.setState({ status: result.status, resultPath: useProjectStore.getState().projectPath ?? null })
}

export async function setupProjectSync(
  mode: StorageMode, folder: string | null, address: string | null, accountId: string | null = null
): Promise<void> {
  await syncAction(() => withSavedProject(() => rpc.request<SyncStatus>('projectSync/enable', [mode, folder, address, accountId])), status => useProjectSync.setState({ status }))
  if (mode !== 'devices' && useProjectSync.getState().error) {
    await Promise.all([refreshProjectSync().catch(() => {}), refreshCloudProviders()])
  }
}

export async function joinProjectSync(
  mode: StorageMode, folder: string | null, code: string, destination: string, accountId: string | null = null
): Promise<void> {
  await syncAction(() => withSavedProject(() => rpc.request<SyncResult>('projectSync/join', [mode === 'devices' ? 'paired' : mode, folder, code || null, destination, accountId])), applyResult)
  if (mode !== 'devices' && useProjectSync.getState().error) await refreshCloudProviders()
}

export function runProjectSync(): Promise<void> {
  return syncAction(() => withSavedProject(() => rpc.request<SyncResult>('projectSync/run')), applyResult)
}

export interface SceneReview {
  wholeCopyToken: string
  token: string | null
  blocked: string | null
  missingLocal?: string[] | null
  missingRemote?: string[] | null
  scenes: Array<{
    sceneId: string
    chapter: string
    title: string
    change: 'local' | 'remote' | 'both' | 'same'
    baseline: string
    local: string
    remote: string
  }>
}

export function reviewScenes(versions: string[], show: (review: SceneReview) => void): Promise<void> {
  return syncAction(() => withSavedProject(() => rpc.request<SceneReview>('projectSync/review', [versions])), show)
}

export function reconcileScenes(versions: string[], token: string, choices: Array<{ sceneId: string; keep: string }>): Promise<void> {
  return syncAction(() => withSavedProject(() =>
    rpc.request<SyncResult>('projectSync/reconcile', [versions, token, choices])), applyResult)
}

export function resolveProjectSync(version: string | null, versions: string[], wholeCopyToken: string): Promise<void> {
  return syncAction(() => withSavedProject(() => rpc.request<SyncResult>('projectSync/resolve', [version, versions, wholeCopyToken])), applyResult)
}

export function repairProjectSync(address: string | null, code: string | null): Promise<void> {
  return syncAction(() => rpc.request<SyncStatus>('projectSync/repair', [address, code]), status => useProjectSync.setState({ status }))
}

export function disableProjectSync(): Promise<void> {
  return syncAction(() => rpc.request<SyncStatus>('projectSync/disable'), status => useProjectSync.setState({ status }))
}

export function useProjectSyncSchedule(): void {
  const path = useProjectStore(state => state.projectPath)
  const changing = useProjectStore(state => state.workspaceBusy || state.workspaceSuspended || state.closingProject)
  const mode = useProjectSync(state => state.status?.mode)
  const pendingSetup = useProjectSync(state => state.status?.state === 'setup-pending')
  const lastPath = useRef<string | null>(null)
  useEffect(() => {
    if (changing) return
    if (!path) { lastPath.current = null; useProjectSync.setState({ status: null, resultPath: null, error: null }); return }
    if (lastPath.current === path) return
    let active = true
    const refresh = (): void => {
      if (!active) return
      if (useProjectSync.getState().busy) { timer = window.setTimeout(refresh, 150); return }
      void refreshProjectSync().then(status => { if (active && status) lastPath.current = path }).catch(() => {})
    }
    let timer = window.setTimeout(refresh, 0)
    return () => { active = false; window.clearTimeout(timer) }
  }, [path, changing])

  useEffect(() => {
    if (!path || !mode || pendingSetup) return
    let stopped = false
    let timer = 0

    function schedule(delay: number): void {
      window.clearTimeout(timer)
      if (!stopped) timer = window.setTimeout(() => { void run() }, delay)
    }

    async function run(): Promise<void> {
      const attempt = timer
      const project = useProjectStore.getState()
      if (!document.hidden && !project.workspaceBusy && !project.workspaceSuspended && !project.closingProject
        && !Object.values(useShellStore.getState().unsavedGuards).some(guard => guard.isDirty())
        && !useHostedSessionStore.getState().session && useProjectSync.getState().status?.state !== 'conflict') {
        await runProjectSync()
      }
      // Activity may have restarted the idle period during this attempt.
      if (!stopped && timer === attempt) schedule(90_000)
    }

    const stop = listenForUserActivity(() => schedule(90_000))
    schedule(10_000)
    return () => {
      stopped = true
      stop()
      window.clearTimeout(timer)
    }
  }, [path, mode, pendingSetup])
}
