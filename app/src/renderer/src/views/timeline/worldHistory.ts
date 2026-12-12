export interface WorldScene {
  id: string
  chapterGuid: string
  chapterTitle: string
  title: string
  position: number
  date: string
  day: number | null
  minute: number | null
  narrativeMode: string | null
}

export interface WorldLayer {
  mapId: string
  beforeLayerId: string | null
  afterLayerId: string | null
}

export interface WorldFact {
  layers?: WorldLayer[] | null
  id: string
  entityId: string
  property: string
  before: string
  after: string
  eventSceneId: string
  revealSceneId: string | null
  learners: { characterId: string; sceneId: string }[]
  confirmed: boolean
}

export interface WorldHistory {
  revision: string
  scenes: WorldScene[]
  entities: { id: string; name: string; type: string; locked: boolean }[]
  facts: WorldFact[]
  readOnly: boolean
}

type Status = 'known' | 'later' | 'unknown'

// Only the same scene provides a definite boundary on an undated or tied day.
// A missing hour is not midnight. Do not substitute manuscript order for time.
function compare(a?: WorldScene, b?: WorldScene): number | null {
  if (!a || !b) return null
  if (a.id === b.id) return 0
  if (a.day == null || b.day == null) return null
  if (a.day !== b.day) return a.day - b.day
  if (a.minute == null || b.minute == null || a.minute === b.minute) return null
  return a.minute - b.minute
}

export function knowledgeAt(learned: WorldScene | undefined, at?: WorldScene): Status {
  const delta = compare(learned, at)
  return delta == null ? 'unknown' : delta <= 0 ? 'known' : 'later'
}

export function revealAt(reveal: WorldScene | undefined, at?: WorldScene): Status {
  if (!reveal || !at) return 'unknown'
  return reveal.position <= at.position ? 'known' : 'later'
}

interface WorldValue {
  entityId: string
  property: string
  value: string | null
  conflict: boolean
  evidence: WorldFact[]
}

export function valuesAt(facts: WorldFact[], at: WorldScene | undefined, scenes: Map<string, WorldScene>): WorldValue[] {
  const groups = new Map<string, WorldFact[]>()
  for (const fact of facts) {
    if (!fact.confirmed) continue
    const key = JSON.stringify([fact.entityId, fact.property.toUpperCase()])
    if (!groups.has(key)) groups.set(key, [])
    groups.get(key)!.push(fact)
  }
  return Array.from(groups.values(), evidence => {
    const { entityId, property } = evidence[0]
    const event = (f: WorldFact) => scenes.get(f.eventSceneId)
    const unresolved = { entityId, property, value: null, conflict: false, evidence }
    if (evidence.some(f => compare(event(f), at) == null)) return unresolved
    evidence.sort((a, b) => compare(event(a), event(b)) ?? 0)
    // Dates with unknown hours and conflicting simultaneous changes do not have
    // a reliable order. Never declare a contradiction on that basis.
    if (evidence.some((f, i) => i > 0 && !compare(event(evidence[i - 1]), event(f)))) return unresolved
    const conflict = evidence.some((f, i) => i > 0 && !!f.before && f.before !== evidence[i - 1].after)
    const previous = evidence.findLast(f => knowledgeAt(event(f), at) === 'known')
    return { entityId, property, value: (previous?.after ?? evidence[0].before) || null, conflict, evidence }
  })
}

// Filter the displayed layers only. Missing evidence leaves manual visibility in control.
export function hiddenLayersAt(values: WorldValue[], mapId: string): string[] {
  const hidden = new Set<string>()
  for (const { value, evidence, conflict } of values) {
    if (value === null || conflict) continue
    for (const fact of evidence) {
      const rule = fact.layers?.find(l => l.mapId === mapId)
      if (!rule) continue
      if (rule.beforeLayerId && fact.before !== value) hidden.add(rule.beforeLayerId)
      if (rule.afterLayerId && fact.after !== value) hidden.add(rule.afterLayerId)
    }
  }
  return [...hidden]
}
