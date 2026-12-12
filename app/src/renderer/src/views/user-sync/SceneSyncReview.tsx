import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { reconcileScenes, resolveProjectSync, reviewScenes, type SceneReview, type SyncStatus } from './projectSyncActions'

export function SceneSyncReview({ versions, sources, busy }: { versions: string[]; sources?: SyncStatus['sources']; busy: boolean }): React.JSX.Element {
  const { t } = useTranslation()
  const [review, setReview] = useState<SceneReview | null>(null)
  const [choices, setChoices] = useState(new Map<string, 'local' | 'remote'>())
  const [confirmed, setConfirmed] = useState(false)
  const overlaps = review?.scenes.filter(scene => scene.change === 'both') ?? []
  const ready = overlaps.every(scene => choices.has(scene.sceneId))

  function origin(version: string): string {
    const source = sources?.find(item => item.id === version)
    if (!source?.sourceDevice || !source.publishedAt) return t('userSync.noSource')
    return t('userSync.source', { device: source.sourceDevice.slice(0, 8), time: new Date(source.publishedAt).toLocaleString() })
  }

  function refresh(): void {
    setConfirmed(false)
    setReview(null)
    setChoices(new Map())
    void reviewScenes(versions, setReview)
  }

  function chooseWhole(version: string | null): void {
    if (!review?.wholeCopyToken || !confirmed) return
    setConfirmed(false)
    setReview(null)
    void resolveProjectSync(version, versions, review.wholeCopyToken)
  }

  return <div className="scene-sync-review">
    {versions.map(version => <p key={version} className="settings-hint">
      {version.slice(0, 8)} · {origin(version)}
    </p>)}
    <button className="dialog-button" type="button" disabled={busy} onClick={refresh}>
      {t('userSync.review')}
    </button>
    {review?.blocked === 'deletion' ? <div role="alert">
      <p>{t('userSync.deletionWarning')}</p>
      {(['missingLocal', 'missingRemote'] as const).map(side => {
        const items = review[side]
        return items?.length ? <div key={side}>
          <strong>{t('userSync.' + side)}</strong>
          <ul>{items.map((item, i) => <li key={i} dir="auto">{item}</li>)}</ul>
        </div> : null
      })}
    </div> : review?.blocked && <p role="alert">{t(review.blocked === 'size'
      ? 'userSync.tooLarge' : review.blocked === 'history' ? 'userSync.ambiguous' : 'userSync.unsupported')}</p>}
    {review?.token && <>
      <p className="settings-hint">{t('userSync.reviewHint')}</p>
      {review.scenes.map(scene => (
        <fieldset className="scene-sync-change" key={scene.sceneId}>
          <legend>{scene.chapter} · {scene.title}</legend>
          <p className="settings-hint">{t({
            local: 'userSync.localOnly', remote: 'userSync.remoteOnly',
            same: 'userSync.identical', both: 'userSync.both'
          }[scene.change])}</p>
          {scene.change === 'both' && scene.local === scene.remote &&
            <p role="note">{t('userSync.sameExcerpt')}</p>}
          <details>
            <summary>{t('userSync.before')}</summary>
            <p dir="auto">{scene.baseline || t('userSync.empty')}</p>
          </details>
          {(['local', 'remote'] as const).map(side => {
            if (scene.change !== 'both' && scene.change !== side && !(side === 'local' && scene.change === 'same')) return null
            return <div key={side} className="scene-sync-version">
              {scene.change === 'both' && <label>
                <input type="radio" name={scene.sceneId} disabled={busy} checked={choices.get(scene.sceneId) === side}
                  onChange={() => setChoices(previous => new Map(previous).set(scene.sceneId, side))}/>
                {t(side === 'local' ? 'userSync.pickLocal' : 'userSync.pickRemote')}
              </label>}
              <p dir="auto">{scene[side] || t('userSync.empty')}</p>
            </div>
          })}
        </fieldset>
      ))}
      <button type="button" className="dialog-button primary" disabled={busy || !ready}
        onClick={() => void reconcileScenes(versions, review.token!, overlaps.map(({ sceneId }) => ({
          sceneId, keep: choices.get(sceneId)!
        })))}>
        {t('userSync.applyScenes')}
      </button>
    </>}
    {review?.wholeCopyToken && <details>
      <summary>{t('userSync.wholeCopy')}</summary>
      <p className="settings-hint">{t('userSync.wholeHint')}</p>
      <label>
        <input type="checkbox" checked={confirmed} disabled={busy} onChange={event => setConfirmed(event.target.checked)} />
        {t('userSync.confirmWhole')}
      </label>
      <div className="project-sync-actions">
        <button type="button" className="dialog-button" disabled={busy || !confirmed}
          onClick={() => chooseWhole(null)}>{t('userSync.keepThisDevice')}</button>
        {versions.map(version => <button key={version} type="button" className="dialog-button" disabled={busy || !confirmed}
          onClick={() => chooseWhole(version)}>
          {versions.length === 1 ? t('userSync.useOtherVersion') : t('userSync.useVersion', { number: version.slice(0, 8) }) + ' · ' + origin(version)}
        </button>)}
      </div>
    </details>}
  </div>
}
