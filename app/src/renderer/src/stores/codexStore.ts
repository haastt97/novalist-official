import { create } from 'zustand'
import { rpc } from '../rpc/client'
import i18n from '../i18n'
import { useProjectStore } from './projectStore'
import { useHostBridgeStore } from './hostBridgeStore'
import { flushPendingWrites } from './pendingWrites'
import type { SharedEntityFields } from '../collaboration/FocusedField'
import type { SharedEntityProse } from '../collaboration/sharedMarkdown'

export type EntityType = string

export interface EntitySummary {
  id: string
  name: string
  detail: string
  isWorldBible: boolean
  imagePath: string | null
  group: string | null
  gender: string | null
  parent: string | null
  firstName?: string | null
  surname?: string | null
  /** True for a place that is a world: top of the tree, never inside anything. */
  isWorld?: boolean
  /** True when the entry is settled: the save path refuses writes to it. */
  locked?: boolean
  sharedFields?: SharedEntityFields
  sharedProse?: SharedEntityProse
}

interface CodexState {
  entityType: EntityType
  entities: EntitySummary[]
  selectedId: string | null
  selectedRecord: Record<string, unknown> | null
  restoredRevision: number
  setType(type: EntityType): Promise<void>
  refresh(): Promise<void>
  select(id: string): Promise<void>
  updateField(key: string, value: string): Promise<void>
  create(name: string, templateId?: string | null): Promise<void>
  remove(id: string, isWorldBible: boolean): Promise<void>
  moveWorldBible(id: string, toWorldBible: boolean): Promise<void>
}

let listRevision = 0
let selectionRevision = 0

/** Every relationship write is keyed under this, followed by the entry's type and id. */
export const RELATIONSHIP_WRITES = 'entity-relationships:'

/**
 * Resolves once the relationship rows the Codex still holds have been written.
 *
 * A row is written a moment after the writer leaves it, and writing it also
 * authors the other half on the entry it names. Anything that reads entries
 * back in that moment - the entry opened next, the graph - was answered from
 * before the write and never asked again, so the other entry showed no
 * reciprocal row and its own next save erased the one that had just arrived.
 *
 * A write that fails stays with the registry that retries it. The reader goes
 * ahead regardless: waiting is for ordering, and an entry whose save failed
 * still has to be something the writer can leave.
 */
export function relationshipsWritten(): Promise<void> {
  return flushPendingWrites(RELATIONSHIP_WRITES).catch(() => {})
}

export function applySharedCodexField(change: { sessionId: string; itemId: string; value: string }): void {
  useCodexStore.setState(state => {
    const record = state.selectedRecord
    const shared = record?.sharedFields as SharedEntityFields | undefined
    if (!record || shared?.sessionId !== change.sessionId) return {}
    const entry = Object.entries(shared.fields).find(([, item]) => item === change.itemId)
    if (!entry) return {}
    const [key] = entry
    const custom = !['character', 'location', 'item', 'lore'].includes(state.entityType) && key !== 'name'
    return { selectedRecord: custom
      ? { ...record, fields: { ...(record.fields as Record<string, string> | undefined), [key]: change.value } }
      : { ...record, [key]: change.value } }
  })
  void useCodexStore.getState().refresh().catch(() => {})
}

function bookScope(): string {
  const { projectPath, activeBookId } = useProjectStore.getState()
  return `${projectPath ?? ''}|${activeBookId ?? ''}`
}

export const useCodexStore = create<CodexState>((set, get) => ({
  entityType: 'character',
  entities: [],
  selectedId: null,
  selectedRecord: null,
  restoredRevision: 0,

  setType: async (entityType) => {
    selectionRevision++
    set({ entityType, selectedId: null, selectedRecord: null })
    await get().refresh()
  },

  refresh: async () => {
    const revision = ++listRevision
    const entityType = get().entityType
    const scope = bookScope()
    const entities = await rpc.request<EntitySummary[]>('entities/list', [entityType])
    if (revision === listRevision && get().entityType === entityType && bookScope() === scope) {
      set({ entities })
    }
  },

  select: async (id) => {
    const revision = ++selectionRevision
    const entityType = get().entityType
    const scope = bookScope()
    await relationshipsWritten()
    // Something else was picked while the entry being left was still writing.
    if (revision !== selectionRevision) return
    const record = await rpc.request<Record<string, unknown>>('entities/get', [
      entityType,
      id
    ])
    if (revision === selectionRevision && get().entityType === entityType && bookScope() === scope) {
      set({ selectedId: id, selectedRecord: record })
    }
  },

  updateField: async (key, value) => {
    const { entityType, selectedId } = get()
    if (!selectedId) return
    const scope = bookScope()
    try {
      const record = await rpc.request<Record<string, unknown>>('entities/update', [
        entityType,
        selectedId,
        { [key]: value }
      ])
      if (get().entityType === entityType && get().selectedId === selectedId && bookScope() === scope) {
        set({ selectedRecord: record })
      }
      await get().refresh()
    } catch (error) {
      if (get().entityType === entityType && get().selectedId === selectedId && bookScope() === scope) {
        set((state) => ({ restoredRevision: state.restoredRevision + 1 }))
      }
      const message = String(error)
      useHostBridgeStore.getState().pushToast(
        message.includes('entity-locked') ? i18n.t('codexHub.lockedNotice') : message
      )
    }
  },

  create: async (name, templateId = null) => {
    const revision = ++selectionRevision
    const entityType = get().entityType
    const scope = bookScope()
    const record = await rpc.request<Record<string, unknown>>('entities/create', [
      entityType,
      name,
      templateId
    ])
    await get().refresh()
    if (revision === selectionRevision && get().entityType === entityType && bookScope() === scope) {
      set({ selectedId: String(record.id), selectedRecord: record })
    }
  },

  remove: async (id, isWorldBible) => {
    try {
      await rpc.request('entities/delete', [get().entityType, id, isWorldBible])
      if (get().selectedId === id) set({ selectedId: null, selectedRecord: null })
      await get().refresh()
    } catch (error) {
      const message = String(error)
      useHostBridgeStore.getState().pushToast(
        message.includes('entity-locked') ? i18n.t('codexHub.lockedNotice') : message
      )
    }
  },

  moveWorldBible: async (id, toWorldBible) => {
    await rpc.request(toWorldBible ? 'entities/moveToWorldBible' : 'entities/moveToBook', [
      get().entityType,
      id
    ])
    await get().refresh()
    if (get().selectedId === id) await get().select(id)
  }
}))
