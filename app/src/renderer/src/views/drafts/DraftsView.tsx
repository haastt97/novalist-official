import { MotionPresence } from '../../shell/MotionPresence'
import { DesktopViewActions } from '../../shell/DesktopViewFrame'
import { useEffect, useRef, useState } from 'react'
import { useContentTransition } from '../../shell/useContentTransition'
import { useTranslation } from 'react-i18next'
import { ArrowRight, Check, Copy, GripVertical, Plus, Trash2 } from 'lucide-react'
import { rpc } from '../../rpc/client'
import { useBookScope, useProjectStore, type ProjectStateDto } from '../../stores/projectStore'
import { flushPendingWrites } from '../../stores/pendingWrites'
import { useManuscriptStore } from '../../stores/manuscriptStore'
import { refreshWritingOwners } from '../../stores/writingExternalRefresh'
import { ConfirmDialog } from '../../shell/ConfirmDialog'
import { InputDialog } from '../../shell/InputDialog'
import { isInteractiveDragTarget, resolveDraftTransferSides } from './draftTransferHelpers'
import './drafts.css'

interface DraftRow {
  id: string
  name: string
  isActive: boolean
  notes: string
  createdAt: string
  parentDraftId: string
  chapters: number
  scenes: number
}

interface DraftStructure {
  draftId: string
  name: string
  chapters: { guid: string; title: string; scenes: { id: string; title: string }[] }[]
}

type Pending =
  | { kind: 'new' }
  | { kind: 'duplicate'; id: string; name: string }
  | { kind: 'delete'; id: string; name: string }
  | { kind: 'transfer'; move: boolean; replaced: number }

/**
 * The drafts of a book, as things rather than as entries in a dropdown.
 *
 * A draft could be made, switched to, compared and deleted, and nothing else:
 * it could not be renamed after the moment it was created - the backend could,
 * and nothing called it - it could not be reordered, it could not say what it
 * was for, and content could not cross between two of them except one scene at
 * a time through the compare dialog. A writer with four drafts had four rows
 * called "Draft 1" through "Draft 4" in creation order and no way to fix any of
 * that.
 */
function useDraftsView() {
  const { t } = useTranslation()
  const [drafts, setDrafts] = useState<DraftRow[] | null>(null)
  const [pending, setPending] = useState<Pending | null>(null)
  const [dragId, setDragId] = useState<string | null>(null)
  const [dropId, setDropId] = useState<string | null>(null)

  // The transfer picker: which draft is being read, which is being written, and
  // what of it the writer ticked.
  const [fromId, setFromId] = useState('')
  const [toId, setToId] = useState('')
  const [from, setFrom] = useState<DraftStructure | null>(null)
  const [to, setTo] = useState<DraftStructure | null>(null)
  const [chapterPicks, setChapterPicks] = useState<string[]>([])
  const [scenePicks, setScenePicks] = useState<string[]>([])
  const [sent, setSent] = useState<string | null>(null)

  const syncDraftRows = (rows: DraftRow[]): void => {
    setDrafts(rows)
    setFromId((prevFrom) => {
      const resolved = resolveDraftTransferSides(rows, prevFrom, toIdRef.current)
      toIdRef.current = resolved.toId
      setToId(resolved.toId)
      return resolved.fromId
    })
  }

  const toIdRef = useRef(toId)
  toIdRef.current = toId

  const load = (): void => {
    void rpc.request<DraftRow[]>('drafts/list', []).then(syncDraftRows)
  }

  // Which draft is open is the shell's answer, not this view's. Reading it from
  // the store means "You are here" follows a switch made anywhere - this view's
  // Open button, the toolbar picker, the palette - rather than describing the
  // draft that was open when the list was last fetched.
  const activeDraftId = useProjectStore((s) => s.drafts.find((d) => d.isActive)?.id ?? '')
  const bookScope = useBookScope()
  const workspaceEpoch = useProjectStore((s) => s.workspaceEpoch)
  const scope = `${bookScope}|${workspaceEpoch}`
  const prevScopeRef = useRef(scope)

  useEffect(() => {
    let active = true
    if (prevScopeRef.current !== scope) {
      prevScopeRef.current = scope
      setPending(null)
      setChapterPicks([])
      setScenePicks([])
      setFrom(null)
      setTo(null)
    }
    void rpc.request<DraftRow[]>('drafts/list', []).then((rows) => {
      if (active) syncDraftRows(rows)
    })
    return () => {
      active = false
    }
  }, [activeDraftId, scope])

  useEffect(() => {
    if (!fromId) {
      setFrom(null)
      return
    }
    let active = true
    void rpc.request<DraftStructure | null>('drafts/structure', [fromId]).then((next) => {
      if (active) setFrom(next)
    })
    return () => {
      active = false
    }
  }, [fromId, sent, activeDraftId, scope])

  useEffect(() => {
    if (!toId) {
      setTo(null)
      return
    }
    let active = true
    void rpc.request<DraftStructure | null>('drafts/structure', [toId]).then((next) => {
      if (active) setTo(next)
    })
    return () => {
      active = false
    }
  }, [toId, sent, activeDraftId, scope])

  if (!drafts) return {ready: false as const, t}

  const selectFromId = (nextFromId: string): void => {
    const resolved = resolveDraftTransferSides(drafts, nextFromId, toId)
    setFromId(resolved.fromId)
    setToId(resolved.toId)
    setChapterPicks([])
    setScenePicks([])
  }

  const rename = (id: string, name: string): void => {
    if (!name.trim()) return
    void rpc.request<DraftRow[]>('drafts/rename', [id, name.trim()]).then((rows) => {
      syncDraftRows(rows)
      void syncDraftShell(false)
    })
  }

  const setNotes = (id: string, notes: string): void => {
    void rpc.request<DraftRow[]>('drafts/setNotes', [id, notes]).then(syncDraftRows)
  }

  const reorder = (draggedId: string, targetId: string): void => {
    void rpc.request<DraftRow[]>('drafts/reorder', [reorderedDraftIds(drafts, draggedId, targetId)]).then((rows) => {
      syncDraftRows(rows)
      void syncDraftShell(false)
    })
  }

  const {pickedScenes, replaced, preview} = previewDraftTransfer(from, to, chapterPicks, scenePicks)

  const duplicateDraft = async (id: string, name: string): Promise<void> => {
    await flushBeforeDraftMutation()
    const rows = await rpc.request<DraftRow[]>('drafts/duplicate', [id, name])
    syncDraftRows(rows)
    await syncDraftShell(false)
  }

  const transfer = async (move: boolean): Promise<void> => {
    await flushBeforeDraftMutation()
    const result = await rpc.request<{ chapters: number; scenes: number; replaced: number }>(
      'drafts/transfer',
      [fromId, toId, chapterPicks, scenePicks, move]
    )
    setChapterPicks([])
    setScenePicks([])
    setSent(`${result.scenes}:${Date.now()}`)
    load()
    // The writer may be standing in one of the two drafts, so the binder and
    // open editors have to be told what they hold now.
    await syncDraftShell(true)
  }

  return {ready: true as const, t, setPending, drafts, dropId, setDragId, setDropId, dragId, reorder, rename, setNotes, fromId, selectFromId, setChapterPicks, setScenePicks, toId, setToId, from, chapterPicks, scenePicks, to, preview, pickedScenes, replaced, transfer, duplicateDraft, pending, load}
}

function reorderedDraftIds(drafts: DraftRow[], draggedId: string, targetId: string): string[] {
  const ids = drafts.map((draft) => draft.id).filter((id) => id !== draggedId)
  const at = ids.indexOf(targetId)
  ids.splice(at < 0 ? ids.length : at, 0, draggedId)
  return ids
}

export function DraftsView(): React.JSX.Element {
  const model = useDraftsView()
  if (!model.ready) return <div className="main-placeholder">{model.t('shell.backendConnecting')}</div>
  const { t, setPending, drafts, dropId, setDragId, setDropId, dragId, reorder, rename, setNotes, fromId, selectFromId, setChapterPicks, setScenePicks, toId, setToId, from, chapterPicks, scenePicks, to, preview, pickedScenes, replaced, transfer, duplicateDraft, pending, load } = model
  return (
    <div className="drafts">
      <div className="drafts-toolbar">
        <span className="drafts-title">{t('drafts.title')}</span>
        <DesktopViewActions>
          {' '}
          <button className="dialog-button primary" onClick={() => setPending({ kind: 'new' })}>
            <Plus size={14} strokeWidth={2} />
            {t('drafts.new')}
          </button>
        </DesktopViewActions>
      </div>

      {/* What the view is for is said once, by the guidance strip above it. */}
      <div className="drafts-scroll">
        <DraftList drafts={drafts} dropId={dropId} setDragId={setDragId} setDropId={setDropId} dragId={dragId} reorder={reorder} t={t} rename={rename} setNotes={setNotes} setPending={setPending} />

        {/* Sending content the other way is the half of "reorganize" the
            dropdown could never do. */}
        <DraftTransfer t={t} fromId={fromId} selectFromId={selectFromId} setChapterPicks={setChapterPicks} setScenePicks={setScenePicks} drafts={drafts} toId={toId} setToId={setToId} from={from} chapterPicks={chapterPicks} scenePicks={scenePicks} to={to} preview={preview} pickedScenes={pickedScenes} replaced={replaced} setPending={setPending} transfer={transfer} />
      </div>

      <MotionPresence>{pending?.kind === 'new' && (
        <InputDialog
          title={t('drafts.new')}
          placeholder={t('draft.newPrompt')}
          onCancel={() => setPending(null)}
          onSubmit={(name) => {
            setPending(null)
            void rpc.request('project/createDraft', [name, null]).then(() => {
              load()
              void syncDraftShell(false)
            })
          }}
        />
      )}</MotionPresence>
      <MotionPresence>{pending?.kind === 'duplicate' && (
        <InputDialog
          title={t('drafts.duplicate')}
          placeholder={t('drafts.duplicateOf', { name: pending.name })}
          onCancel={() => setPending(null)}
          onSubmit={(name) => {
            const id = pending.id
            setPending(null)
            void duplicateDraft(id, name)
          }}
        />
      )}</MotionPresence>
      <MotionPresence>{pending?.kind === 'delete' && (
        <ConfirmDialog
          title={t('drafts.deleteTitle')}
          message={t('drafts.deleteMessage', { name: pending.name })}
          onCancel={() => setPending(null)}
          onConfirm={() => {
            const id = pending.id
            setPending(null)
            void useProjectStore
              .getState()
              .deleteDraft(id)
              .then(() => load())
          }}
        />
      )}</MotionPresence>
      <MotionPresence>{pending?.kind === 'transfer' && (
        <ConfirmDialog
          title={pending.move ? t('drafts.moveTitle') : t('drafts.copyTitle')}
          message={
            pending.move
              ? t('drafts.moveMessage', { count: pickedScenes.size, replaced: pending.replaced })
              : t('drafts.replaceMessage', { count: pending.replaced })
          }
          confirmLabel={pending.move ? t('drafts.moveTo') : t('drafts.copyTo')}
          onCancel={() => setPending(null)}
          onConfirm={() => {
            const move = pending.move
            setPending(null)
            void transfer(move)
          }}
        />
      )}</MotionPresence>
    </div>
  )
}

async function flushBeforeDraftMutation(): Promise<void> {
  await flushPendingWrites()
  await useProjectStore.getState().flushPendingSave()
  await useManuscriptStore.getState().flushPendingSave()
}

  /** The toolbar's draft picker and the open book, after something moved. */
async function syncDraftShell(reloadBook: boolean): Promise<void> {
  await useProjectStore.getState().loadDrafts()
  if (reloadBook) {
    const state = useProjectStore.getState()
    if (!window.novalist.isMobile && state.projectPath) {
      await refreshWritingOwners({
        workspaceId: state.projectPath,
        workspaceEpoch: state.workspaceEpoch
      })
    }
    await state.refreshWorkspaceEditors()
    state.applyState(await rpc.request<ProjectStateDto>('project/getState'), false, true, true)
  }
}


function previewDraftTransfer(from: DraftStructure | null, to: DraftStructure | null, chapterPicks: string[], scenePicks: string[]) {
  // Everything selected, including the scenes a ticked chapter carries with it.
  const pickedScenes = new Set(scenePicks)
  for (const chapter of from?.chapters ?? [])
    if (chapterPicks.includes(chapter.guid))
      for (const scene of chapter.scenes) pickedScenes.add(scene.id)

  // What the target already has under the same identity. Sending it again
  // rewrites its prose, and that is worth saying before it happens rather than
  // after.
  const inTarget = new Set((to?.chapters ?? []).flatMap((c) => c.scenes.map((s) => s.id)))
  const replaced = [...pickedScenes].filter((id) => inTarget.has(id)).length

  /**
   * The target draft as this transfer would leave it.
   *
   * Ticking things on one side and being told a number was not an answer to
   * "what will this do to the other draft" - the writer could not see whether
   * a chapter was arriving whole, landing beside scenes already there, or
   * writing over the version they meant to keep. The right-hand column is that
   * draft after the copy, with every row that changes saying how.
   */
  const preview: {
    guid: string
    title: string
    state: 'keeps' | 'new'
    scenes: { id: string; title: string; state: 'keeps' | 'new' | 'rewritten' }[]
  }[] = []
  const sourceByGuid = new Map((from?.chapters ?? []).map((c) => [c.guid, c] as const))
  const seenChapters = new Set<string>()

  for (const chapter of to?.chapters ?? []) {
    seenChapters.add(chapter.guid)
    const arriving = (sourceByGuid.get(chapter.guid)?.scenes ?? []).filter((s) =>
      pickedScenes.has(s.id)
    )
    const here = new Set(chapter.scenes.map((s) => s.id))
    preview.push({
      guid: chapter.guid,
      title: chapter.title,
      state: 'keeps',
      scenes: [
        ...chapter.scenes.map((s) => ({
          id: s.id,
          title: s.title,
          state: pickedScenes.has(s.id) ? ('rewritten' as const) : ('keeps' as const)
        })),
        ...arriving
          .filter((s) => !here.has(s.id))
          .map((s) => ({ id: s.id, title: s.title, state: 'new' as const }))
      ]
    })
  }

  // Chapters the target does not have yet arrive at the end, which is where the
  // transfer puts them.
  for (const chapter of from?.chapters ?? []) {
    if (seenChapters.has(chapter.guid)) continue
    const arriving = chapter.scenes.filter((s) => pickedScenes.has(s.id))
    if (arriving.length === 0) continue
    preview.push({
      guid: chapter.guid,
      title: chapter.title,
      state: 'new',
      scenes: arriving.map((s) => ({ id: s.id, title: s.title, state: 'new' as const }))
    })
  }

  return {pickedScenes, replaced, preview}
}

type DraftsViewState = Extract<ReturnType<typeof useDraftsView>, {ready: true}>

function DraftList({ drafts, dropId, setDragId, setDropId, dragId, reorder, t, rename, setNotes, setPending }: { drafts: DraftsViewState['drafts']; dropId: DraftsViewState['dropId']; setDragId: DraftsViewState['setDragId']; setDropId: DraftsViewState['setDropId']; dragId: DraftsViewState['dragId']; reorder: DraftsViewState['reorder']; t: DraftsViewState['t']; rename: DraftsViewState['rename']; setNotes: DraftsViewState['setNotes']; setPending: DraftsViewState['setPending'] }): React.JSX.Element {
  return (
    <div className="drafts-list">
      {drafts.map((draft) => (
        <div
          key={draft.id}
          className={`drafts-row${draft.isActive ? ' active' : ''}${
            dropId === draft.id ? ' drop' : ''
          }`}
          draggable
          onDragStart={(e) => {
            if (isInteractiveDragTarget(e.target)) {
              e.preventDefault()
              return
            }
            setDragId(draft.id)
            e.dataTransfer.effectAllowed = 'move'
          }}
          onDragEnd={() => {
            setDragId(null)
            setDropId(null)
          }}
          onDragOver={(e) => {
            e.preventDefault()
            if (dragId && dragId !== draft.id) setDropId(draft.id)
          }}
          onDrop={() => {
            if (dragId && dragId !== draft.id) reorder(dragId, draft.id)
            setDragId(null)
            setDropId(null)
          }}
        >
          <span className="drafts-grip" title={t('drafts.reorder')}>
            <GripVertical size={14} strokeWidth={2} />
          </span>

          <div className="drafts-fields">
            <input
              className="inspector-input drafts-name"
              defaultValue={draft.name}
              aria-label={t('drafts.name')}
              onBlur={(e) => e.target.value !== draft.name && rename(draft.id, e.target.value)}
              onKeyDown={(e) => e.key === 'Enter' && e.currentTarget.blur()}
            />
            <input
              className="inspector-input drafts-notes"
              defaultValue={draft.notes}
              placeholder={t('drafts.notesPlaceholder')}
              aria-label={t('drafts.notes')}
              onBlur={(e) =>
                e.target.value !== draft.notes && setNotes(draft.id, e.target.value)
              }
              onKeyDown={(e) => e.key === 'Enter' && e.currentTarget.blur()}
            />
          </div>

          <span className="drafts-counts">
            {t('drafts.counts', { chapters: draft.chapters, scenes: draft.scenes })}
          </span>

          {draft.isActive ? (
            <span className="drafts-current">
              <Check size={12} strokeWidth={2} />
              {t('drafts.current')}
            </span>
          ) : (
            <button
              className="dialog-button"
              onClick={() => void useProjectStore.getState().switchDraft(draft.id)}
            >
              {t('drafts.switchTo')}
            </button>
          )}
          <button
            className="dialog-button"
            title={t('drafts.duplicate')}
            onClick={() => setPending({ kind: 'duplicate', id: draft.id, name: draft.name })}
          >
            <Copy size={12} strokeWidth={2} />
          </button>
          <button
            className="dialog-button"
            title={t('drafts.delete')}
            disabled={drafts.length <= 1}
            onClick={() => setPending({ kind: 'delete', id: draft.id, name: draft.name })}
          >
            <Trash2 size={12} strokeWidth={2} />
          </button>
        </div>
      ))}
    </div>
  )
}

function DraftTransfer({ t, fromId, selectFromId, setChapterPicks, setScenePicks, drafts, toId, setToId, from, chapterPicks, scenePicks, to, preview, pickedScenes, replaced, setPending, transfer }: { t: DraftsViewState['t']; fromId: DraftsViewState['fromId']; selectFromId: DraftsViewState['selectFromId']; setChapterPicks: DraftsViewState['setChapterPicks']; setScenePicks: DraftsViewState['setScenePicks']; drafts: DraftsViewState['drafts']; toId: DraftsViewState['toId']; setToId: DraftsViewState['setToId']; from: DraftsViewState['from']; chapterPicks: DraftsViewState['chapterPicks']; scenePicks: DraftsViewState['scenePicks']; to: DraftsViewState['to']; preview: DraftsViewState['preview']; pickedScenes: DraftsViewState['pickedScenes']; replaced: DraftsViewState['replaced']; setPending: DraftsViewState['setPending']; transfer: DraftsViewState['transfer'] }): React.JSX.Element {
  const sourceRef = useRef<HTMLDivElement>(null)
  const targetRef = useRef<HTMLDivElement>(null)
  useContentTransition(sourceRef, from?.draftId ?? '')
  useContentTransition(targetRef, `${from?.draftId ?? ''}:${to?.draftId ?? ''}`)
  return (
    <div className="drafts-transfer">
      <div className="inspector-label">{t('drafts.sendTitle')}</div>
      <p className="inspector-meta">{t('drafts.sendHint')}</p>

      <div className="drafts-sides">
        <label className="drafts-side">
          {t('drafts.sendFrom')}
          <select
            className="inspector-input"
            value={fromId}
            onChange={(e) => selectFromId(e.target.value)}
          >
            {drafts.map((d) => (
              <option key={d.id} value={d.id}>
                {d.name}
              </option>
            ))}
          </select>
        </label>
        <ArrowRight size={14} strokeWidth={2} className="icon-directional drafts-arrow" />
        <label className="drafts-side">
          {t('drafts.sendTo')}
          <select
            className="inspector-input"
            value={toId}
            onChange={(e) => setToId(e.target.value)}
          >
            {drafts
              .filter((d) => d.id !== fromId)
              .map((d) => (
                <option key={d.id} value={d.id}>
                  {d.name}
                </option>
              ))}
          </select>
        </label>
      </div>

      {from && from.chapters.length === 0 && (
        <p className="codex-empty">{t('drafts.sourceEmpty')}</p>
      )}

      <div className="drafts-panes">
        <div className="drafts-pane" ref={sourceRef}>
          <div className="drafts-pane-head">
            {t('drafts.paneSource', { name: from?.name ?? '' })}
          </div>
          <div className="drafts-tree">
            {from?.chapters.map((chapter) => {
              const whole = chapterPicks.includes(chapter.guid)
              return (
                <div key={chapter.guid} className="drafts-chapter">
                  <label className="drafts-pick">
                    <input
                      type="checkbox"
                      checked={whole}
                      onChange={(e) =>
                        setChapterPicks(
                          e.target.checked
                            ? [...chapterPicks, chapter.guid]
                            : chapterPicks.filter((g) => g !== chapter.guid)
                        )
                      }
                    />
                    <span className="drafts-chapter-title">{chapter.title}</span>
                  </label>
                  {chapter.scenes.map((scene) => (
                    <label key={scene.id} className="drafts-pick drafts-scene">
                      <input
                        type="checkbox"
                        // A ticked chapter carries its scenes, so their own
                        // ticks are shown and not asked for again.
                        checked={whole || scenePicks.includes(scene.id)}
                        disabled={whole}
                        onChange={(e) =>
                          setScenePicks(
                            e.target.checked
                              ? [...scenePicks, scene.id]
                              : scenePicks.filter((id) => id !== scene.id)
                          )
                        }
                      />
                      <span>{scene.title}</span>
                    </label>
                  ))}
                </div>
              )
            })}
          </div>
        </div>

        <div className="drafts-pane" ref={targetRef}>
          <div className="drafts-pane-head">
            {t('drafts.paneTarget', { name: to?.name ?? '' })}
          </div>
          <div className="drafts-tree">
            {preview.length === 0 && (
              <p className="inspector-meta">{t('drafts.targetEmpty')}</p>
            )}
            {preview.map((chapter) => (
              <div key={chapter.guid} className="drafts-chapter">
                <div
                  className={`drafts-preview-row${chapter.state === 'new' ? ' arriving' : ''}`}
                >
                  <span className="drafts-chapter-title">{chapter.title}</span>
                  {chapter.state === 'new' && (
                    <span className="drafts-mark new">{t('drafts.markNew')}</span>
                  )}
                </div>
                {chapter.scenes.map((scene) => (
                  <div
                    key={scene.id}
                    className={`drafts-preview-row drafts-scene${
                      scene.state === 'keeps' ? '' : ' arriving'
                    }`}
                  >
                    <span>{scene.title}</span>
                    {scene.state === 'new' && (
                      <span className="drafts-mark new">{t('drafts.markNew')}</span>
                    )}
                    {scene.state === 'rewritten' && (
                      <span className="drafts-mark rewritten">{t('drafts.markRewritten')}</span>
                    )}
                  </div>
                ))}
              </div>
            ))}
          </div>
        </div>
      </div>

      <div className="drafts-send-actions">
        <span className="inspector-meta">
          {t('drafts.selected', { count: pickedScenes.size })}
          {replaced > 0 && ` - ${t('drafts.willReplace', { count: replaced })}`}
        </span>
        <button
          className="dialog-button primary"
          disabled={pickedScenes.size === 0 || !toId}
          onClick={() =>
            replaced > 0
              ? setPending({ kind: 'transfer', move: false, replaced })
              : void transfer(false)
          }
        >
          {t('drafts.copyTo')}
        </button>
        <button
          className="dialog-button"
          disabled={pickedScenes.size === 0 || !toId}
          onClick={() => setPending({ kind: 'transfer', move: true, replaced })}
        >
          {t('drafts.moveTo')}
        </button>
      </div>
    </div>
  )
}
