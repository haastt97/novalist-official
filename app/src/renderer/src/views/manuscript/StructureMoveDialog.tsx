import { rpc } from '../../rpc/client'
import { useProjectStore } from '../../stores/projectStore'
import { SceneMovePreview, type MovePreview } from './SceneMovePreview'
import { useEffect, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useDialogKeyboard } from '../../shell/useDialogKeyboard'
import { useWorkspaceDialogGuard } from '../../shell/useWorkspaceDialogGuard'
import type { PlanningStateDto } from '../../stores/planningTypes'
import type { StructureCommand } from '../editor/writingStructureTypes'
import { buildStructureMove, type StructureItem, type StructurePosition, type StructureTarget } from './structureMoves'

export function StructureMoveDialog({ state, item, onSubmit, onCancel }: {
  state: PlanningStateDto; item: StructureItem; onSubmit(command: StructureCommand): void; onCancel(): void
}): React.JSX.Element {
  const { t } = useTranslation()
  useWorkspaceDialogGuard()
  const keyboard = useDialogKeyboard(onCancel)
  const [selected, setSelected] = useState('')
  const [position, setPosition] = useState<StructurePosition>('before')
  const destinations: { key: string; label: string; target: StructureTarget }[] = []
  if (item.kind !== 'scenes') for (const act of state.acts) {
    if (item.kind === 'act' && (!act.name || act.name === item.name)) continue
    destinations.push({ key: `act:${act.name ?? ''}:${act.chapterGuids[0] ?? ''}`, label: act.name ?? t('structure.unassigned'),
      target: { kind: 'act', name: act.name, firstChapterGuid: act.chapterGuids[0] } })
  }
  if (item.kind !== 'act') for (const chapter of [...state.chapters].sort((a, b) => a.order - b.order)) {
    if (item.kind === 'chapters' && item.ids.includes(chapter.guid)) continue
    destinations.push({ key: `chapter:${chapter.guid}`, label: chapter.title, target: { kind: 'chapter', chapterGuid: chapter.guid } })
    if (item.kind === 'scenes') for (const scene of [...chapter.scenes].sort((a, b) => a.order - b.order)) {
      if (!item.ids.includes(scene.id)) destinations.push({ key: `scene:${scene.id}`, label: `${chapter.title} / ${scene.title}`,
        target: { kind: 'scene', chapterGuid: chapter.guid, sceneId: scene.id } })
    }
  }
  const counts = new Map<string, number>()
  for (const { label } of destinations) counts.set(label, (counts.get(label) ?? 0) + 1)
  const target = destinations.find(destination => destination.key === selected)?.target
  const inside = target && (item.kind === 'chapters' && target.kind === 'act' || item.kind === 'scenes' && target.kind === 'chapter')
  const command = target ? buildStructureMove(state, item, target, inside ? 'inside' : position) : null
  const [preview, setPreview] = useState<MovePreview | null>(null)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const active = useRef(true)
  useEffect(() => { active.current = true; return () => { active.current = false } }, [])
  const reset = (): void => { setPreview(null); setMessage('') }
  const review = async (apply: boolean): Promise<void> => {
    if (command?.kind !== 'moveScenes' || command.sceneIds.length !== 1 || busy) return
    setBusy(true)
    setMessage('')
    const owner = useProjectStore.getState()
    try {
      const { sceneIds, targetChapterGuid, beforeSceneId } = command
      const next = await rpc.request<MovePreview>('writing/previewMove', [
        state.bookId, state.draftId, owner.workspaceEpoch, { sceneIds, targetChapterGuid, beforeSceneId }
      ])
      const current = useProjectStore.getState()
      if (!active.current || current.workspaceEpoch !== owner.workspaceEpoch || current.projectPath !== owner.projectPath) return
      if (apply && preview?.token === next.token) onSubmit({ ...command, previewToken: next.token })
      else {
        setPreview(next)
        if (apply) setMessage(t('structure.refreshed'))
      }
    } catch (reason) { setMessage(String(reason)) }
    finally { setBusy(false) }
  }
  const submit = (): void => {
    if (!command) return
    if (preview) void review(true)
    else onSubmit(command)
  }
  return <div className="dialog-overlay"><div className={preview ? 'dialog-card dialog-card-wide' : 'dialog-card'} role="dialog" aria-modal="true" aria-label={t('structure.move')} {...keyboard}>
    <h2>{t('structure.move')}</h2>
    <label>{t('structure.destination')}<select className="dialog-input" disabled={busy} value={selected} onChange={event => { reset(); setSelected(event.target.value) }}>
      <option value="">{t('structure.chooseDestination')}</option>
      {destinations.map((destination, index) => <option key={destination.key} value={destination.key}>
        {counts.get(destination.label) === 1 ? destination.label : (index + 1) + ' · ' + destination.label}
      </option>)}
    </select></label>
    {inside ? <p>{t('structure.inside')}</p> : <label>{t('structure.position')}
      <select className="dialog-input" disabled={busy} value={position} onChange={event => { reset(); setPosition(event.target.value as StructurePosition) }}>
        <option value="before">{t('structure.before')}</option><option value="after">{t('structure.after')}</option>
      </select></label>}
    {message && <p role="alert">{message}</p>}
    {preview && <SceneMovePreview key={preview.token} preview={preview} />}
    <div className="dialog-actions"><button className="dialog-button" onClick={onCancel}>{t('dialog.cancel')}</button>
      {item.kind === 'scenes' && item.ids.length === 1 && !preview &&
        <button className="dialog-button" disabled={!command || busy} onClick={() => void review(false)}>{t('structure.previewMove')}</button>}
      <button className="dialog-button primary" disabled={!command || busy || (!!message && !preview)} onClick={submit}>{t('structure.move')}</button></div>
  </div></div>
}
