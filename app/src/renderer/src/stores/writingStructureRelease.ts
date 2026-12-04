import { rpc } from '../rpc/client'
import { useProjectStore } from './projectStore'

const discarded = new Map<string, string>()
let scheduled = false

function schedule(delay: number): void {
  if (scheduled) return
  scheduled = true
  setTimeout(() => { void releaseDiscarded() }, delay)
}

async function releaseDiscarded(): Promise<void> {
  let retryDelay = 1000
  for (const [transactionId, projectPath] of discarded) {
    const state = useProjectStore.getState()
    if (state.workspaceTransitionToken || state.workspaceRecovering) break
    try {
      await rpc.request<void>('writing/releaseStructure', [projectPath, transactionId])
      discarded.delete(transactionId)
    } catch {
      // The window retains the ID until this deferred cleanup succeeds or the owner closes.
      retryDelay = 30_000
    }
  }
  scheduled = false
  if (discarded.size) schedule(retryDelay)
}

export function discardWritingStructure(projectPath: string, transactionId: string): void {
  discarded.set(transactionId, projectPath)
  schedule(0)
}
