export interface DraftOptionRef {
  id: string
  isActive: boolean
}

export function resolveDraftTransferSides(
  drafts: readonly DraftOptionRef[],
  currentFromId: string,
  currentToId: string
): { fromId: string; toId: string } {
  if (drafts.length === 0) return { fromId: '', toId: '' }
  const ids = new Set(drafts.map((d) => d.id))
  const active = drafts.find((d) => d.isActive) ?? drafts[0]
  const fromId = ids.has(currentFromId) ? currentFromId : active.id
  const toId =
    ids.has(currentToId) && currentToId !== fromId
      ? currentToId
      : (drafts.find((d) => d.id !== fromId)?.id ?? '')
  return { fromId, toId }
}

export function isInteractiveDragTarget(target: EventTarget | null): boolean {
  if (!target || typeof target !== 'object') return false
  const node = target as {
    nodeType?: number
    parentElement?: unknown
    tagName?: string
    isContentEditable?: boolean
    closest?: (selector: string) => unknown
  }
  const el = (node.nodeType === 3 ? node.parentElement : node) as
    | {
        tagName?: string
        isContentEditable?: boolean
        closest?: (selector: string) => unknown
      }
    | null
    | undefined
  if (!el || typeof el !== 'object') return false
  if (el.isContentEditable) return true
  const tag = el.tagName?.toUpperCase()
  if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || tag === 'BUTTON') return true
  if (typeof el.closest === 'function') {
    return Boolean(
      el.closest('input, textarea, select, button, [contenteditable=""], [contenteditable="true"]')
    )
  }
  return false
}
