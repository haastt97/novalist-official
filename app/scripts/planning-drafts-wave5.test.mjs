import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import {
  buildTimelineFilterOptions,
  computeSpanBar,
  matchesTimelineFilters,
  parseGroupKey,
  parseSortableDate,
  timelineDisplayEvents
} from '../src/renderer/src/views/timeline/timelineHelpers.ts'
import {
  isInteractiveDragTarget,
  resolveDraftTransferSides
} from '../src/renderer/src/views/drafts/draftTransferHelpers.ts'
import {
  duplicateEraStartYears,
  nextUniqueEraStartYear
} from '../src/renderer/src/views/calendar/calendarEraHelpers.ts'
import { createUniqueStepId } from '../src/renderer/src/views/plotgrid/plotlineStepHelpers.ts'

test('reading order includes undated scenes, preserves positions under filtering and leaves date groups alone', () => {
  const arrive = { id: 'arrive', readingIndex: 1, characters: ['Rae'], characterIds: ['rae'] }
  const talk = { id: 'talk', readingIndex: 2, characters: [] }
  const leave = { id: 'leave', readingIndex: 3, characters: [] }
  const back = { id: 'return', readingIndex: 4, characters: [] }
  const event = { id: 'manual', readingIndex: 0 }
  const data = { groups: [{ events: [talk, event] }, { events: [back, leave] }], undatedScenes: [arrive] }
  const reading = timelineDisplayEvents(data, true)
  assert.deepEqual(reading, [arrive, talk, leave, back])
  assert.deepEqual(reading.filter(scene => scene.id === 'return').map(scene => scene.readingIndex), [4])
  assert.deepEqual(buildTimelineFilterOptions(reading, [], 'character'), [{ value: 'rae', label: 'Rae' }])
  assert.deepEqual(timelineDisplayEvents(data, false), [talk, event, back, leave])
  assert.deepEqual(timelineDisplayEvents({ groups: [], undatedScenes: [arrive] }, true), [arrive])
  assert.deepEqual(timelineDisplayEvents({ groups: data.groups }, true), [talk, leave, back])
})

// ── Bug 3: Timeline entity ID filtering + plotline/stage/status ──

test('timeline filter options map Codex entities to entity IDs and keep standalone names', () => {
  const events = [
    {
      id: 'sc-1',
      source: 'scene',
      characters: ['Mira'],
      locations: ['Harbor'],
      characterIds: ['char-mira'],
      locationIds: ['loc-harbor'],
      isManual: false,
      pov: 'Mira',
      plotlineIds: ['pl-1'],
      stage: 'draft',
      chapterStatus: 'FirstDraft'
    },
    {
      id: 'manual-1',
      source: 'manual',
      characters: ['Mira', 'Stranger'],
      locations: ['Harbor'],
      isManual: true,
      pov: '',
      plotlineIds: [],
      stage: '',
      chapterStatus: 'FirstDraft'
    }
  ]
  const links = [
    { name: 'Mira', entityId: 'char-mira', typeKey: 'character' },
    { name: 'Harbor', entityId: 'loc-harbor', typeKey: 'location' }
  ]

  const chars = buildTimelineFilterOptions(events, links, 'character')
  assert.deepEqual(chars, [
    { value: 'char-mira', label: 'Mira' },
    { value: 'Stranger', label: 'Stranger' }
  ])

  const locs = buildTimelineFilterOptions(events, links, 'location')
  assert.deepEqual(locs, [{ value: 'loc-harbor', label: 'Harbor' }])
})

test('matchesTimelineFilters matches entity IDs, name fallbacks, plotline, stage, and status', () => {
  const empty = { status: '', character: '', location: '', plotline: '', stage: '' }
  const sceneEvent = {
    id: 'sc-1',
    source: 'scene',
    characters: ['Mira'],
    locations: ['Harbor'],
    characterIds: ['char-mira'],
    locationIds: ['loc-harbor'],
    isManual: false,
    pov: 'Mira',
    plotlineIds: ['pl-main'],
    stage: 'revised',
    chapterStatus: 'Revised'
  }
  const manualEvent = {
    id: 'manual-1',
    source: 'manual',
    characters: ['Mira', 'Ghost'],
    locations: ['Harbor'],
    isManual: true,
    pov: '',
    plotlineIds: [],
    stage: '',
    chapterStatus: ''
  }
  const links = [
    { name: 'Mira', entityId: 'char-mira', typeKey: 'character' },
    { name: 'Harbor', entityId: 'loc-harbor', typeKey: 'location' }
  ]

  // Entity ID filter matches BOTH scene event (by characterIds) and manual event (by entityLinks)
  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, character: 'char-mira' }, links), true)
  assert.equal(matchesTimelineFilters(manualEvent, 'all', { ...empty, character: 'char-mira' }, links), true)
  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, character: 'char-other' }, links), false)

  // Standalone name fallback matches manual event
  assert.equal(matchesTimelineFilters(manualEvent, 'all', { ...empty, character: 'Ghost' }, links), true)

  // Location entity ID filter
  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, location: 'loc-harbor' }, links), true)
  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, location: 'loc-other' }, links), false)

  // Plotline, Stage, and Status filters
  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, plotline: 'pl-main' }, links), true)
  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, plotline: 'pl-other' }, links), false)
  assert.equal(matchesTimelineFilters(manualEvent, 'all', { ...empty, plotline: 'pl-main' }, links), false)

  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, stage: 'revised' }, links), true)
  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, stage: 'draft' }, links), false)

  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, status: 'Revised' }, links), true)
  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, status: 'Final' }, links), false)
  assert.equal(matchesTimelineFilters(sceneEvent, 'all', { ...empty, status: 'All' }, links), true)
})

// ── Bug 11: Timeline parseGroupKey, custom ordinal dates, and span bar clamping ──

test('parseGroupKey handles negative years, year 0, 2-digit years, and undated buckets', () => {
  assert.equal(parseGroupKey('no-date'), null)
  assert.equal(parseGroupKey('?'), null)

  const neg = parseGroupKey('-500-01-01')
  assert.notEqual(neg, null)
  assert.equal(new Date(neg).getFullYear(), -500)

  const negYearOnly = parseGroupKey('-500')
  assert.notEqual(negYearOnly, null)
  assert.equal(new Date(negYearOnly).getFullYear(), -500)

  const twoDigit = parseGroupKey('42-05-01')
  assert.notEqual(twoDigit, null)
  assert.equal(new Date(twoDigit).getFullYear(), 42)
  assert.equal(new Date(twoDigit).getMonth(), 4)

  const yearZero = parseGroupKey('0-01-01')
  assert.notEqual(yearZero, null)
  assert.equal(new Date(yearZero).getFullYear(), 0)
})

test('parseSortableDate supports custom calendar ordinals and ISO dates', () => {
  assert.equal(parseSortableDate('ord:-70000'), -70000)
  assert.equal(parseSortableDate('ord:42'), 42)
  assert.equal(parseSortableDate('ord:notanumber'), null)
  assert.equal(parseSortableDate(null), null)
  assert.ok(Number.isFinite(parseSortableDate('2024-03-10')))
})

test('computeSpanBar clamps offset so offset + width never exceeds 100%', () => {
  // Tiny span at the very end of the book gets minimum width 1.5% and clamped offset 98.5%
  const endSliver = computeSpanBar(9999, 10000, 0, 10000)
  assert.deepEqual(endSliver, { offset: 98.5, width: 1.5 })
  assert.ok(endSliver.offset + endSliver.width <= 100)

  // Normal span in the middle
  const mid = computeSpanBar(250, 750, 0, 1000)
  assert.deepEqual(mid, { offset: 25, width: 50 })

  // Invalid / instantaneous span
  assert.equal(computeSpanBar(100, 100, 0, 1000), null)
})

test('timeline.css clips span track overflow', () => {
  const css = readFileSync(new URL('../src/renderer/src/views/timeline/timeline.css', import.meta.url), 'utf8')
  const match = /\.timeline-span-track\s*\{[^}]*\}/s.exec(css)
  assert.ok(match)
  assert.match(match[0], /overflow:\s*hidden/)
})

// ── Bug 9: DraftsView transfer side resolution & interactive drag guard ──

test('resolveDraftTransferSides keeps valid distinct sides across duplicate, delete, and switch', () => {
  // Single draft -> toId is empty
  assert.deepEqual(resolveDraftTransferSides([{ id: 'd1', isActive: true }], '', ''), {
    fromId: 'd1',
    toId: ''
  })

  // Duplicating 1st draft populates toId automatically
  assert.deepEqual(
    resolveDraftTransferSides(
      [
        { id: 'd1', isActive: true },
        { id: 'd2', isActive: false }
      ],
      'd1',
      ''
    ),
    { fromId: 'd1', toId: 'd2' }
  )

  // Changing fromId to equal toId automatically picks another valid toId
  assert.deepEqual(
    resolveDraftTransferSides(
      [
        { id: 'd1', isActive: true },
        { id: 'd2', isActive: false },
        { id: 'd3', isActive: false }
      ],
      'd2',
      'd2'
    ),
    { fromId: 'd2', toId: 'd1' }
  )

  // Deleting current toId falls back to another existing draft
  assert.deepEqual(
    resolveDraftTransferSides(
      [
        { id: 'd1', isActive: true },
        { id: 'd3', isActive: false }
      ],
      'd1',
      'd2'
    ),
    { fromId: 'd1', toId: 'd3' }
  )

  // Deleting down to 1 draft clears toId
  assert.deepEqual(resolveDraftTransferSides([{ id: 'd1', isActive: true }], 'd1', 'd2'), {
    fromId: 'd1',
    toId: ''
  })
})

test('isInteractiveDragTarget blocks drag from form controls and contentEditable targets', () => {
  assert.equal(isInteractiveDragTarget({ tagName: 'INPUT' }), true)
  assert.equal(isInteractiveDragTarget({ tagName: 'TEXTAREA' }), true)
  assert.equal(isInteractiveDragTarget({ tagName: 'SELECT' }), true)
  assert.equal(isInteractiveDragTarget({ tagName: 'BUTTON' }), true)
  assert.equal(isInteractiveDragTarget({ tagName: 'DIV', isContentEditable: true }), true)
  assert.equal(isInteractiveDragTarget({ nodeType: 3, parentElement: { tagName: 'INPUT' } }), true)
  assert.equal(
    isInteractiveDragTarget({ tagName: 'SPAN', closest: (sel) => (sel.includes('button') ? {} : null) }),
    true
  )
  assert.equal(isInteractiveDragTarget({ tagName: 'DIV', closest: () => null }), false)
  assert.equal(isInteractiveDragTarget(null), false)
})

// ── Bug 12: CalendarConfigPanel unique era start years & duplicate detection ──

test('nextUniqueEraStartYear picks unique startYear and duplicateEraStartYears flags collisions', () => {
  assert.equal(nextUniqueEraStartYear([]), 0)
  assert.equal(nextUniqueEraStartYear([{ startYear: 0 }]), 1)
  assert.equal(nextUniqueEraStartYear([{ startYear: -500 }, { startYear: 300 }]), 301)

  assert.deepEqual([...duplicateEraStartYears([{ startYear: 0 }, { startYear: 100 }])], [])
  assert.deepEqual(
    [...duplicateEraStartYears([{ startYear: 0 }, { startYear: 0 }, { startYear: 100 }])],
    [0]
  )
})

// ── Bug 14: PlotlineDetailScreen unique step IDs ──

test('createUniqueStepId never collides after add/delete/add cycles', () => {
  const existing = ['step-1', 'step-2']
  const a = createUniqueStepId(existing)
  const b = createUniqueStepId([...existing, a])
  assert.ok(a.length > 0)
  assert.notEqual(a, b)
  assert.ok(!existing.includes(a))
  assert.ok(!existing.includes(b))
})
