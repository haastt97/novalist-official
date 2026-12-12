import { timelinePresentation, type TimelineDto, type Pending } from './timelineModel'
export type { TimelineEventDto } from './timelineModel'
import { TimelineToolbar } from './TimelineControls'
import { TimelineEventGroups, TimelineComparison } from './TimelineEvents'
import { TimelineDialogs } from './TimelineDialogs'

import { useEffect, useRef, useState } from 'react'
import { useContentTransition } from '../../shell/useContentTransition'
import { MotionPresence } from '../../shell/MotionPresence'
import { useTranslation } from 'react-i18next'

import { rpc } from '../../rpc/client'
import { useBookScope, useProjectStore } from '../../stores/projectStore'
import { useWritingEntityNames } from '../editor/useWritingEntityNames'
import { StructurePanel } from './StructurePanel'
import { WorldHistoryTool } from './WorldHistoryPanel'

import { useFilterStore } from '../../stores/filterStore'
import { useIsPhone } from '../../shell/useIsPhone'

import './timeline.css'

export function useTimelineData() {
  const { t } = useTranslation()
  const [data, setData] = useState<TimelineDto | null>(null)
  const [pending, setPending] = useState<Pending | null>(null)
  const isPhone = useIsPhone()
  /** Phone only: whether the timeline's setup controls are showing. */
  const [toolbarOpen, setToolbarOpen] = useState(false)
  const [sourceFilter, setSourceFilter] = useState('all')
  // Filtering hides the threads being compared, which is exactly wrong for
  // "does this POV vanish for eighty pages". Lanes show them side by side.
  const [laneBy, setLaneBy] = useState('none')
  // A flashback sorts by its date like everything else, which is right for
  // chronology and wrong for "what does the reader meet next".
  const [readingOrder, setReadingOrder] = useState(false)
  // Plotlines are stored by id; a lane headed with a GUID says nothing.
  const [plotlineNames, setPlotlineNames] = useState<Record<string, string>>({})
  // The shared model rather than local state: narrowing to one character in the
  // Manuscript and finding the Timeline still showing everyone is the thing
  // this replaces.
  const shared = useFilterStore((s) => s.filter)
  const characterFilter = shared.character
  const locationFilter = shared.location
  const { names: entityNames } = useWritingEntityNames(shared)
  const bookScope = useBookScope()
  const workspaceEpoch = useProjectStore((s) => s.workspaceEpoch)
  const scope = `${bookScope}|${workspaceEpoch}`
  // Naming a new timeline, or renaming the one being shown.
  const [addingTimeline, setAddingTimeline] = useState(false)
  const [renamingTimeline, setRenamingTimeline] = useState(false)
  const [removingTimeline, setRemovingTimeline] = useState(false)
  const [structureOpen, setStructureOpen] = useState(false)
  const [structures, setStructures] = useState<
    { id: string; displayName: string; description: string }[]
  >([])
  const [anchorDate, setAnchorDate] = useState<Date | null>(null)
  const [highlightedKey, setHighlightedKey] = useState<string | null>(null)
  const groupRefs = useRef<Map<string, HTMLDivElement>>(new Map())

  useEffect(() => {
    let active = true
    setPending(null)
    setAddingTimeline(false)
    setRenamingTimeline(false)
    setRemovingTimeline(false)
    let latest = 0
    const refresh = (): void => {
      const request = ++latest
      void rpc.request<TimelineDto>('timeline/get').then((next) => {
        if (active && request === latest) setData(next)
      }).catch(() => { /* A project switch can close the previous timeline. */ })
    }
    const unsubscribe = rpc.onNotification('timeline/changed', refresh)
    refresh()
    void rpc
      .request<{ id: string; displayName: string; description: string }[]>(
        'timeline/structureTemplates'
      )
      .then((next) => {
        if (active) setStructures(next)
      })
      .catch(() => {
        if (active) setStructures([])
      })
    return () => {
      active = false
      unsubscribe()
    }
  }, [scope])

  // Plotlines are stored by id; a lane headed with a GUID says nothing.
  useEffect(() => {
    let active = true
    void rpc
      .request<{ plotlines: { id: string; name: string }[] }>('plot/grid')
      .then((grid) => {
        if (active) setPlotlineNames(Object.fromEntries(grid.plotlines.map((p) => [p.id, p.name])))
      })
      .catch(() => {
        if (active) setPlotlineNames({})
      })
    return () => {
      active = false
    }
  }, [scope])

  return { t, data, setData, pending, setPending, isPhone, toolbarOpen, setToolbarOpen, sourceFilter, setSourceFilter, laneBy, setLaneBy, readingOrder, setReadingOrder, plotlineNames, shared, entityNames, characterFilter, locationFilter, addingTimeline, setAddingTimeline, renamingTimeline, setRenamingTimeline, removingTimeline, setRemovingTimeline, structureOpen, setStructureOpen, structures, setStructures, anchorDate, setAnchorDate, highlightedKey, setHighlightedKey, groupRefs }
}

export function TimelineView(): React.JSX.Element {
  const base = useTimelineData()
  const timelineRef = useRef<HTMLDivElement>(null)
  useContentTransition(timelineRef, `${base.data?.activeTimelineId}:${base.data?.viewMode}:${base.laneBy}:${base.readingOrder}`)
  if (!base.data) return <div className="main-placeholder">{base.t('shell.backendConnecting')}</div>
  const state = timelinePresentation({ ...base, data: base.data })
  const { setPending, t, isPhone, toolbarOpen, setToolbarOpen, setData, structures, structureOpen, setStructureOpen, availableCharacters, characterFilter, availableLocations, locationFilter, readingOrder, setReadingOrder, laneBy, setLaneBy, sourceFilter, setSourceFilter, data, chooseTimeline, setRenamingTimeline, setRemovingTimeline, setAddingTimeline, setView, pan, scrollToDate, anchorDate, setStructures, lanes, openLinkedChapter, matchesFilters, highlightedKey, groupRefs, spanOf, renderChip, addingTimeline, renamingTimeline, removingTimeline, pending, save, manualId } = state
  return (
    <div className="timeline" ref={timelineRef}>
      <WorldHistoryTool showButton={!isPhone || toolbarOpen} />
      <TimelineToolbar setPending={setPending} t={t} isPhone={isPhone} toolbarOpen={toolbarOpen} setToolbarOpen={setToolbarOpen} setData={setData} structures={structures} structureOpen={structureOpen} setStructureOpen={setStructureOpen} availableCharacters={availableCharacters} characterFilter={characterFilter} availableLocations={availableLocations} locationFilter={locationFilter} readingOrder={readingOrder} setReadingOrder={setReadingOrder} laneBy={laneBy} setLaneBy={setLaneBy} sourceFilter={sourceFilter} setSourceFilter={setSourceFilter} data={data} chooseTimeline={chooseTimeline} setRenamingTimeline={setRenamingTimeline} setRemovingTimeline={setRemovingTimeline} setAddingTimeline={setAddingTimeline} setView={setView} pan={pan} scrollToDate={scrollToDate} anchorDate={anchorDate} />

      {/* A sub-view of the Timeline rather than its own place: structure is
          what the timeline is about, and it has no meaning without one. */}
      <MotionPresence collapse>{structureOpen && <StructurePanel onTemplatesChanged={setStructures} />}</MotionPresence>
          <TimelineComparison laneBy={laneBy} lanes={lanes} setPending={setPending} openLinkedChapter={openLinkedChapter} readingOrder={readingOrder} displayEvents={state.displayEvents} matchesFilters={matchesFilters} t={t} />

          <TimelineEventGroups data={data} laneBy={laneBy} readingOrder={readingOrder} highlightedKey={highlightedKey} groupRefs={groupRefs} matchesFilters={matchesFilters} setPending={setPending} openLinkedChapter={openLinkedChapter} t={t} spanOf={spanOf} renderChip={renderChip} />

          <TimelineDialogs addingTimeline={addingTimeline} t={t} setAddingTimeline={setAddingTimeline} setData={setData} renamingTimeline={renamingTimeline} data={data} setRenamingTimeline={setRenamingTimeline} removingTimeline={removingTimeline} setRemovingTimeline={setRemovingTimeline} pending={pending} setPending={setPending} save={save} manualId={manualId} />

    </div>
  )
}
