import { useEffect, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { rpc } from '../rpc/client'
import { useBookScope, useProjectStore } from '../stores/projectStore'
import './manuscriptProposals.css'

interface Proposal {
  id: string
  batchId: string
  chapterTitle: string
  sceneTitle: string
  edit: {
    chapterId: string
    sceneId: string
    originalText: string
    replacementText: string
    reason: string
  }
}

export function ManuscriptProposals(): React.JSX.Element | null {
  const book = useBookScope()
  const epoch = useProjectStore(state => state.workspaceEpoch)
  const ready = useProjectStore(state => state.isLoaded && !state.closingProject && !state.workspaceSuspended && !state.workspaceBusy)
  if (!ready || window.novalist.isMobile || window.novalist.isMas) return null
  return <ProposalInbox key={JSON.stringify([book, epoch])} />
}

function ProposalInbox(): React.JSX.Element | null {
  const { t } = useTranslation()
  const [items, setItems] = useState<Proposal[]>([])
  const [failed, setFailed] = useState(false)
  const [refresh, setRefresh] = useState(0)
  const reload = (): void => setRefresh(value => value + 1)

  useEffect(() => rpc.onNotification('proposals/changed', reload), [])
  useEffect(() => {
    let current = true
    void rpc.request<Proposal[]>('proposals/inbox').then(rows => {
      if (current) { setItems(rows); setFailed(false) }
    }, () => { if (current) setFailed(true) })
    return () => { current = false }
  }, [refresh])

  if (failed) return <div role="alert">{t('proposals.failed')} <button className="dialog-button" onClick={reload}>{t('proposals.retry')}</button></div>
  if (items.length === 0) return null

  return (
    <div className="inbox manuscript-proposals">
      <div className="inspector-label">{t('proposals.title', { count: items.length })}</div>
      <div className="settings-hint">{t('proposals.lifetime')}</div>
      {[...new Set(items.map(item => item.batchId))].map(batchId => (
        <section key={batchId}>
          <div className="inbox-author">{t('proposals.batch', { id: batchId.slice(0, 8) })}</div>
          {items.filter(item => item.batchId === batchId).map(item => (
            <ProposalRow key={item.id} item={item} reload={reload} />
          ))}
        </section>
      ))}
    </div>
  )
}

function ProposalRow({ item, reload }: { item: Proposal; reload: () => void }): React.JSX.Element {
  const { t } = useTranslation()
  const { edit } = item
  const chapters = useProjectStore(state => state.chapters)
  const chapter = chapters.find(c => c.guid === edit.chapterId)
  const scene = chapter?.scenes.find(s => s.id === edit.sceneId)
  const duplicateChapter = chapter && chapters.some(c => c !== chapter && c.title === chapter.title)
  const duplicateScene = scene && chapter?.scenes.some(s => s !== scene && s.title === scene.title)
  const [replacement, setReplacement] = useState<string | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  const decide = async (action: 'accept' | 'reject'): Promise<void> => {
    setBusy(true)
    try {
      const result = await rpc.request<string>('proposals/decide', [item.id, action, action === 'accept' ? replacement : null])
      if (result === 'ok' || result === 'missing') reload()
      else setError(result)
    } catch {
      setError('failed')
    } finally { setBusy(false) }
  }

  return (
    <article className="inbox-item">
      <button className="inbox-where" onClick={() => void useProjectStore.getState().openScene(edit.chapterId, edit.sceneId)}>
        {duplicateChapter && (chapters.indexOf(chapter) + 1) + '. '}{chapter?.title || item.chapterTitle}
        {' · '}{duplicateScene && chapter && (chapter.scenes.indexOf(scene) + 1) + '. '}{scene?.title || item.sceneTitle}
      </button>
      <div className="inbox-author" dir="auto">{edit.reason}</div>
      <div className="suggestion-meta">{t('proposals.before')}</div>
      <div className="proposal-before" dir="auto">{edit.originalText || t('proposals.empty')}</div>
      <div className="suggestion-meta">{t('proposals.after')}</div>
      {replacement === null
        ? <div className="proposal-after" dir="auto">{edit.replacementText || t('proposals.delete')}</div>
        : <input className="inspector-input" aria-label={t('proposals.after')} dir="auto" value={replacement}
            disabled={busy} maxLength={4000} onChange={event => setReplacement(event.target.value)} />}
      {error && <div role="alert">{t(`proposals.${error}`)}</div>}
      <div className="inbox-actions">
        <button className="dialog-button primary" disabled={busy} onClick={() => void decide('accept')}>
          {t('suggestions.accept')}
        </button>
        <button className="dialog-button" disabled={busy} onClick={() => {
          setReplacement(replacement === null ? edit.replacementText : null)
          setError('')
        }}>{t(replacement === null ? 'wizard.edit' : 'wizard.cancel')}</button>
        <button className="dialog-button" disabled={busy} onClick={() => void decide('reject')}>
          {t('suggestions.reject')}
        </button>
      </div>
    </article>
  )
}
