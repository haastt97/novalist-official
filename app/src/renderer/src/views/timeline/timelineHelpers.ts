import type { ProjectFilter } from '../../stores/filterStore'

export interface TimelineEventFilterable {
  id: string
  source: 'act' | 'chapter' | 'scene' | 'manual'
  characters: string[]
  locations: string[]
  characterIds?: string[]
  locationIds?: string[]
  isManual: boolean
  pov: string
  plotlineIds: string[]
  stage?: string
  chapterStatus?: string
}

export interface TimelineEntityLinkRef {
  name: string
  entityId: string
  typeKey: string
}

export interface TimelineFilterOption {
  value: string
  label: string
}

export function timelineDisplayEvents<T extends { readingIndex: number }>(
  data: { groups: { events: T[] }[]; undatedScenes?: T[] },
  readingOrder: boolean
): T[] {
  const events = data.groups.flatMap(group => group.events)
  if (!readingOrder) return events
  // Collect unanchored scenes only for manuscript order. Preserve the book's
  // positions when filtering and never sort the cached date groups in place.
  return events.concat(data.undatedScenes ?? [])
    .filter(event => event.readingIndex > 0)
    .sort((a, b) => a.readingIndex - b.readingIndex)
}

// Group key back to a comparable timestamp; null for the undated buckets.
export const parseGroupKey = (key: string): number | null => {
  if (key === 'no-date' || key === '?') return null
  const match = /^(-?\d+)(?:-(\d{1,2})(?:-(\d{1,2}))?)?$/.exec(key.trim())
  if (!match) return null
  const y = Number(match[1])
  const mo = match[2] ? Number(match[2]) : 1
  const day = match[3] ? Number(match[3]) : 1
  const d = new Date(0)
  d.setFullYear(y, mo - 1, day)
  d.setHours(0, 0, 0, 0)
  return d.getTime()
}

export const parseSortableDate = (raw: string | null | undefined): number | null => {
  if (!raw) return null
  if (raw.startsWith('ord:')) {
    const ordinal = Number(raw.slice(4))
    return Number.isFinite(ordinal) ? ordinal : null
  }
  const timestamp = Date.parse(raw)
  return Number.isNaN(timestamp) ? null : timestamp
}

export const computeSpanBar = (
  start: number,
  end: number,
  bookStart: number,
  bookEnd: number
): { offset: number; width: number } | null => {
  const total = bookEnd - bookStart
  if (total <= 0 || end <= start) return null
  const width = Math.max(1.5, Math.min(100, ((end - start) / total) * 100))
  const rawOffset = Math.max(0, ((start - bookStart) / total) * 100)
  return {
    offset: Math.min(rawOffset, 100 - width),
    width
  }
}

export function buildTimelineFilterOptions(
  events: readonly TimelineEventFilterable[],
  entityLinks: readonly TimelineEntityLinkRef[],
  kind: 'character' | 'location'
): TimelineFilterOption[] {
  const linkByName = new Map<string, string>()
  for (const link of entityLinks) {
    if (link.typeKey === kind) {
      linkByName.set(link.name.trim().toLowerCase(), link.entityId)
    }
  }
  const options = new Map<string, string>()
  for (const event of events) {
    const names = kind === 'character' ? event.characters : event.locations
    const ids = kind === 'character' ? event.characterIds : event.locationIds
    for (let i = 0; i < names.length; i++) {
      const name = names[i]
      const normalized = name.trim().toLowerCase()
      const entityId = (!event.isManual ? ids?.[i] : undefined) ?? linkByName.get(normalized)
      const value = entityId ?? name
      if (!options.has(value)) options.set(value, name)
    }
  }
  return [...options.entries()]
    .map(([value, label]) => ({ value, label }))
    .sort((a, b) => a.label.localeCompare(b.label))
}

function matchesEntityDimension(
  filterValue: string,
  eventIds: readonly string[] | undefined,
  eventNames: readonly string[],
  linkByName: ReadonlyMap<string, string>,
  entityNames?: Readonly<Record<string, string>>,
  pov?: string
): boolean {
  if (!filterValue) return true
  if (eventIds?.includes(filterValue)) return true
  const needleLower = filterValue.trim().toLowerCase()
  const resolvedName = entityNames?.[filterValue]?.trim().toLowerCase()
  for (const raw of eventNames) {
    const lower = raw.trim().toLowerCase()
    if (lower === needleLower) return true
    if (linkByName.get(lower) === filterValue) return true
    if (resolvedName && lower === resolvedName) return true
  }
  if (pov) {
    const povLower = pov.trim().toLowerCase()
    if (povLower === needleLower) return true
    if (resolvedName && povLower === resolvedName) return true
  }
  return false
}

export function matchesTimelineFilters(
  event: TimelineEventFilterable,
  sourceFilter: string,
  filter: ProjectFilter,
  entityLinks: readonly TimelineEntityLinkRef[],
  entityNames?: Readonly<Record<string, string>>
): boolean {
  if (sourceFilter !== 'all' && event.source !== sourceFilter) return false

  const charLinks = new Map<string, string>()
  const locLinks = new Map<string, string>()
  for (const link of entityLinks) {
    const key = link.name.trim().toLowerCase()
    if (link.typeKey === 'character') charLinks.set(key, link.entityId)
    else if (link.typeKey === 'location') locLinks.set(key, link.entityId)
  }

  if (!matchesEntityDimension(filter.character, event.characterIds, event.characters, charLinks, entityNames, event.pov)) {
    return false
  }
  if (!matchesEntityDimension(filter.location, event.locationIds, event.locations, locLinks, entityNames)) {
    return false
  }
  if (filter.plotline && !event.plotlineIds.includes(filter.plotline)) {
    return false
  }
  if (filter.stage && (event.stage ?? '').toLowerCase() !== filter.stage.toLowerCase()) {
    return false
  }
  if (
    filter.status &&
    filter.status !== 'All' &&
    (event.chapterStatus ?? '').toLowerCase() !== filter.status.toLowerCase()
  ) {
    return false
  }
  return true
}
