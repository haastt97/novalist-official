import { useTranslation } from 'react-i18next'

interface Difference {
  rule: string
  status: 'added' | 'resolved' | 'changed'
  sceneId: string
  subject: string
  before: string | null
  after: string | null
  previousSource: string | null
  nextSource: string | null
}
export interface MovePreview {
  token: string
  changes: Difference[]
  evidence: { sceneId: string; chapter: string; title: string; text: string }[]
}

export function SceneMovePreview({ preview }: { preview: MovePreview }): React.JSX.Element {
  const { t } = useTranslation()
  const scenes = new Map(preview.evidence.map(scene => [scene.sceneId, scene]))
  const counts = new Map<string, number>()
  for (const { title } of preview.evidence) counts.set(title, (counts.get(title) ?? 0) + 1)
  const labels = new Map(preview.evidence.map(({ sceneId, title, chapter }, index) =>
    [sceneId, counts.get(title) === 1 ? title : (index + 1) + ' · ' + chapter + ' / ' + title]))
  const label = (id: string): string => labels.get(id) || id
  return <section className="scene-move-preview" aria-label={t('structure.previewMove')}>
    {!preview.changes.length && <p role="status">{t('structure.noChanges')}</p>}
    {preview.changes.map((change, index) => {
      const rule = change.rule === 'payoff' || change.rule === 'date' || change.rule === 'linkOrder'
        ? t('structure.' + change.rule) : t('style.continuityRule.' + change.rule)
      const sources = [...new Set([change.sceneId, change.previousSource, change.nextSource])]
      const values = (value: string | null, source: string | null): string => {
        const detail = change.rule === 'linkOrder' && value ? t('structure.' + value) : value
        return [detail || (change.rule === 'date' ? t('structure.undated') : ''), source ? label(source) : ''].filter(Boolean).join(' · ')
      }
      return <details key={index} data-change={change.status}>
        <summary>
          <strong>{t('structure.' + change.status)}</strong> · {rule}
          <span>{[label(change.sceneId), change.subject].filter(Boolean).join(' · ')}</span>
          <span>{[values(change.before, change.previousSource), values(change.after, change.nextSource)].filter(Boolean).join(' → ')}</span>
        </summary>
        {sources.map(id => {
          const scene = id && scenes.get(id)
          return scene ? <article key={scene.sceneId}>
            <b>{counts.get(scene.title) === 1 ? scene.chapter + ' / ' + scene.title : label(scene.sceneId)}</b>
            <p dir="auto">{scene.text || t('structure.emptyScene')}</p>
          </article> : null
        })}
      </details>
    })}
  </section>
}
