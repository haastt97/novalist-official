import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { History, X } from 'lucide-react'
import { rpc } from '../../rpc/client'
import { DesktopViewActions } from '../../shell/DesktopViewFrame'
import { watchTheme } from '../../shell/extensionTheme'
import { useUnsavedGuard } from '../../shell/useUnsavedGuard'
import { useProjectStore } from '../../stores/projectStore'
import { useShellStore } from '../../stores/shellStore'
import { walkNodes, type MapDataT, type MapWindow } from '../maps/mapModel'
import { hiddenLayersAt, knowledgeAt, revealAt, valuesAt, type WorldFact, type WorldHistory, type WorldScene } from './worldHistory'
import './world-history.css'

interface KnowledgeSuggestion {
  characterId: string
  observed: boolean
  text: string
}

interface MapContext {
  map?: MapDataT | null
  getWin?: () => MapWindow | null
}

function sceneLabel(s: WorldScene): string {
  return [s.position + '. ' + s.chapterTitle, s.title, s.date].filter(Boolean).join(' · ')
}

export function WorldHistoryTool({ showButton = true, ...props }: MapContext & { showButton?: boolean }): React.JSX.Element {
  const { t } = useTranslation()
  const [show, setShow] = useState(false)
  const button = useRef<HTMLButtonElement>(null)
  const scope = useProjectStore(s => JSON.stringify([s.projectPath, s.activeBookId, s.activeDraftId, s.workspaceEpoch]))
  const close = (): void => useShellStore.getState().guardLeave(() => {
    setShow(false)
    button.current?.focus()
  })
  return <>
    {showButton && <DesktopViewActions>
      <button className="dialog-button world-history-toggle" ref={button} aria-expanded={show}
        onClick={() => show ? close() : setShow(true)}>
        <History size={15} /> {t('worldHistory.title')}
      </button>
    </DesktopViewActions>}
    {show && <HistoryPanel key={scope} {...props} close={close} />}
  </>
}

function HistoryPanel({ map, getWin, close }: MapContext & { close(): void }): React.JSX.Element {
  const { t } = useTranslation()
  const [data, setData] = useState<WorldHistory>()
  const [error, setError] = useState('')
  const [atId, setAtId] = useState(() => useProjectStore.getState().openSceneId)
  const [filter, setFilter] = useState('')
  const [editing, setEditing] = useState<WorldFact>()
  const [removing, setRemoving] = useState<string>()
  const [busy, setBusy] = useState(false)
  const [refresh, setRefresh] = useState(0)
  const heading = useRef<HTMLHeadingElement>(null)
  const guardId = useId()
  const inFlight = useRef<Promise<void> | null>(null)
  useEffect(() => {
    let active = true
    heading.current?.focus()
    setError('')
    void rpc.request<WorldHistory>('timeline/worldHistory')
      .then(next => { if (active) setData(next) })
      .catch(e => { if (active) setError(String(e)) })
    return () => { active = false }
  }, [refresh])

  const scenes = useMemo(() => new Map(data?.scenes.map(s => [s.id, s])), [data])
  const entities = useMemo(() => new Map(data?.entities.map(e => [e.id, e])), [data])
  const at = scenes.get(atId ?? '') ?? data?.scenes[0]
  const values = useMemo(() => valuesAt(data?.facts ?? [], at, scenes), [data, at, scenes])
  // The map is a separate document. Resolve the host's theme tokens for its
  // badges on mount and when the writer changes the theme, not on every pan.
  useEffect(() => {
    const frame = getWin?.()
    if (!frame?.setWorldHistory) return
    const applyTheme = (): void => {
      const host = getComputedStyle(document.documentElement)
      const style = frame.document.documentElement.style
      for (const token of ['--nl-space-tighter', '--nl-space-tightest', '--nl-space-sm', '--nl-field-width-sm',
        '--nl-font-caption', '--nl-accent', '--nl-accent-ink', '--nl-radius-sm']) {
        style.setProperty(token, host.getPropertyValue(token))
      }
    }
    applyTheme()
    const unwatch = watchTheme(applyTheme)
    return () => {
      unwatch()
      // Clear the previous map on close or replacement. Clearing between
      // scenes would rebuild every floor twice, even for the same filter.
      frame.setWorldHistory?.([])
    }
  }, [getWin, map?.id])
  const unknown = t('worldHistory.unknown')
  const missing = t('worldHistory.missing')
  useEffect(() => {
    const win = getWin?.()
    if (!win?.setWorldHistory) return
    const labels: [string, string][] = []
    for (const pin of map?.pins ?? []) {
      if (!pin.entityId || !entities.has(pin.entityId)) continue
      const properties = values.filter(v => v.entityId === pin.entityId)
      if (properties.length) labels.push([pin.id, properties.map(v => v.property + ' · ' + (v.value ?? unknown)).join(' / ')])
    }
    win.setWorldHistory(labels, map ? hiddenLayersAt(values, map.id) : [])
  }, [getWin, map, entities, values, unknown])

  const change = (fact: WorldFact, remove = false): Promise<void> => {
    if (inFlight.current) return inFlight.current
    setBusy(true)
    setError('')
    inFlight.current = rpc.request<WorldHistory>('timeline/changeWorldFact', [data?.revision, fact, remove])
      .then(next => {
        setData(next)
        setEditing(undefined)
        setRemoving(undefined)
        if (filter && filter !== fact.entityId) setFilter(fact.entityId)
      }).catch(e => { setError(String(e)); throw e })
      .finally(() => { inFlight.current = null; setBusy(false) })
    return inFlight.current
  }
  // Keep proposals and confirmations explicit, including on navigation.
  useUnsavedGuard(guardId, t('worldHistory.title'), !!editing, async () => {
    if (editing) await change(editing)
  }, t('worldHistory.finishEdit'))
  const open = (id: string | null): React.JSX.Element | string => {
    if (!id) return unknown
    const s = scenes.get(id)
    return s ? <button className="wh-link" onClick={() => void useProjectStore.getState().openScene(s.chapterGuid, s.id)}>
      {sceneLabel(s)}
    </button> : missing
  }
  const available = data?.entities.filter(e => !e.locked) ?? []
  const add = (suggestion?: KnowledgeSuggestion): void => {
    if (!at || !available.length) return
    setRemoving(undefined)
    setEditing({
      id: '', entityId: available.find(e => e.id === (filter || suggestion?.characterId))?.id ?? available[0].id,
      property: '', before: '', after: suggestion?.text ?? '', confirmed: false,
      eventSceneId: suggestion ? '' : at.id, revealSceneId: null,
      learners: suggestion ? [{ characterId: suggestion.characterId, sceneId: at.id }] : []
    })
  }
  const visible = (f: { entityId: string }): boolean => !filter || f.entityId === filter
  return <aside className="world-history" aria-label={t('worldHistory.title')}
    onKeyDown={e => { if (e.key === 'Escape') { e.stopPropagation(); close() } }}>
    <header className="wh-row">
      <h2 tabIndex={-1} ref={heading}>{t('worldHistory.title')}</h2>
      {!editing && <button className="dialog-button" disabled={busy} onClick={() => { setData(undefined); setRemoving(undefined); setRefresh(n => n + 1) }}>
        {t('worldHistory.reload')}
      </button>}
      <button className="dialog-button" aria-label={t('dialog.close')} disabled={busy} onClick={close}><X size={16} /></button>
    </header>
    {error && <p className="wh-warning" role="alert">{t('worldHistory.error')} {error}</p>}
    {data && !editing && <>
      {data.readOnly && <p>{t('worldHistory.readOnly')}</p>}
      {!at ? <p>{t('worldHistory.needScene')}</p> : <>
        <label>{t('worldHistory.at')}
          <select className="dialog-input" value={at.id} onChange={e => setAtId(e.target.value)}>
            {data.scenes.map(s => <option key={s.id} value={s.id}>{sceneLabel(s)}
              {s.narrativeMode && ' · ' + t('timeline.mode_' + s.narrativeMode)}</option>)}
          </select>
        </label>
        <div className="wh-row">
          <select className="dialog-input" aria-label={t('worldHistory.filter')} value={filter} onChange={e => setFilter(e.target.value)}>
            <option value="">{t('worldHistory.filter')}</option>
            {data.entities.map(e => <option key={e.id} value={e.id}>{e.name}</option>)}
          </select>
          <button className="dialog-button primary" disabled={!available.length || busy || data.readOnly} onClick={() => add()}>
            {t('worldHistory.add')}
          </button>
        </div>
        {!available.length && <p>{t('worldHistory.needEntity')}</p>}
        <h3>{t('worldHistory.world')}</h3>
        {values.filter(visible).length === 0 && <p>{t('worldHistory.noConfirmed')}</p>}
        {values.filter(visible).map(v => {
          const pin = map?.pins.find(p => p.entityId === v.entityId)
          return <div key={v.evidence[0].id} className="wh-value">
            <div className="wh-row"><span>{entities.get(v.entityId)?.name ?? missing} · {v.property}</span>
              {pin && <button className="dialog-button" onClick={() => getWin?.()?.focusOnPin(pin.id)}>{t('worldHistory.pin')}</button>}
            </div>
            <strong>{v.value ?? unknown}</strong>
            {v.conflict && <p className="wh-warning">{t('worldHistory.conflict')}</p>}
          </div>
        })}
        {getWin && <p>{t('worldHistory.mapHint')}</p>}
        {!data.readOnly && !!available.length && <KnowledgeSuggestions
          key={JSON.stringify([data.revision, at.id])} data={data} sceneId={at.id} disabled={busy} add={add} />}
        <h3>{t('worldHistory.changes')}</h3>
        <p>{t('worldHistory.hint')}</p>
        {data.facts.filter(visible).map(f => {
          const entity = entities.get(f.entityId)
          const reveal = f.revealSceneId ? scenes.get(f.revealSceneId) : undefined
          return <article className="wh-fact" key={f.id}>
            <div className="wh-row"><strong>{entity?.name ?? missing} · {f.property}</strong>
              <span className="wh-status">{t(f.confirmed ? 'worldHistory.confirmed' : 'worldHistory.proposed')}</span>
            </div>
            <div>{f.before || unknown} → {f.after}</div>
            <div>{t('worldHistory.event')} · {open(f.eventSceneId)}</div>
            <div>{t('worldHistory.reader')} · {f.confirmed && reveal && t('worldHistory.' + revealAt(reveal, at))} {open(f.revealSceneId)}</div>
            {!f.learners.length && <div>{t('worldHistory.knowledge')} · {unknown}</div>}
            {f.learners.map(k => <div key={k.characterId}>{entities.get(k.characterId)?.name ?? missing} ·{' '}
              {f.confirmed && t('worldHistory.' + knowledgeAt(scenes.get(k.sceneId), at))} {open(k.sceneId)}
            </div>)}
            {!data.readOnly && !entity?.locked && <div className="wh-row">
              {removing === f.id ? <>
                <button className="dialog-button danger" disabled={busy} onClick={() => void change(f, true).catch(() => {})}>
                  {t('worldHistory.confirmDelete')}
                </button>
                <button className="dialog-button" disabled={busy} onClick={() => setRemoving(undefined)}>{t('dialog.cancel')}</button>
              </> : <>
                <button className="dialog-button" disabled={busy} onClick={() => { setRemoving(undefined); setEditing(f) }}>
                  {t('timeline.actions.edit')}
                </button>
                <button className="dialog-button" disabled={busy} onClick={() => setRemoving(f.id)}>{t('explorer.contextDelete')}</button>
              </>}
            </div>}
          </article>
        })}
      </>}
    </>}
    {data && editing && <FactEditor map={map} data={data} fact={editing} update={setEditing} busy={busy}
      cancel={() => { setError(''); setEditing(undefined) }}
      save={() => void change(editing).catch(() => {})} />}
  </aside>
}

function KnowledgeSuggestions({ data, sceneId, disabled, add }: {
  data: WorldHistory; sceneId: string; disabled: boolean; add(s: KnowledgeSuggestion): void
}): React.JSX.Element {
  const { t } = useTranslation()
  const [results, setResults] = useState<KnowledgeSuggestion[]>()
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const load = async (): Promise<void> => {
    setError('')
    setLoading(true)
    try {
      setResults(await rpc.request<KnowledgeSuggestion[]>('timeline/worldSuggestions', [data.revision, sceneId]))
    } catch (e) { setError(String(e)) }
    finally { setLoading(false) }
  }
  return <section>
    <button type="button" className="dialog-button" disabled={loading || disabled}
      onClick={() => results ? setResults(undefined) : void load()} aria-expanded={!!results}>
      {t('worldHistory.suggestions')}
    </button>
    {error && <p className="wh-warning" role="alert">{error}</p>}
    {results && <p>{t(results.length ? 'worldHistory.suggestionHint' : 'worldHistory.noSuggestions')}</p>}
    {results?.map((item, i) => <div className="wh-value" key={i}>
      <strong>{data.entities.find(e => e.id === item.characterId)?.name} · {t(item.observed ? 'worldHistory.observed' : 'worldHistory.heard')}</strong>
      <p>{item.text}</p>
      <button className="dialog-button" disabled={disabled} onClick={() => add(item)}>{t('worldHistory.use')}</button>
    </div>)}
  </section>
}

function FactEditor({ map, data, fact, update, cancel, save, busy }: {
  map?: MapDataT | null
  data: WorldHistory; fact: WorldFact; update(f: WorldFact): void; cancel(): void; save(): void; busy: boolean
}): React.JSX.Element {
  const { t } = useTranslation()
  const characters = data.entities.filter(e => e.type === 'character')
  const scenePicker = (value: string | null, onChange: (id: string) => void, optional = false) =>
    <select required={!optional} className="dialog-input" value={value ?? ''} onChange={e => onChange(e.target.value)}>
      {(optional || !value) && <option value="">{t(optional ? 'worldHistory.unknown' : 'worldHistory.chooseEvent')}</option>}
      {value && !data.scenes.some(s => s.id === value) && <option disabled value={value}>{t('worldHistory.missing')}</option>}
      {data.scenes.map(s => <option key={s.id} value={s.id}>{sceneLabel(s)}</option>)}
    </select>
  const patch = (changes: Partial<WorldFact>): void => update({ ...fact, ...changes })
  const choices = data.entities.filter(e => !e.locked)
  const next = characters.find(e => !fact.learners.some(k => k.characterId === e.id))
  return <form onSubmit={e => { e.preventDefault(); save() }}>
    <fieldset disabled={busy}>
      <label>{t('worldHistory.subject')}
        <select className="dialog-input" value={fact.entityId} onChange={e => patch({ entityId: e.target.value })}>
          {!choices.some(e => e.id === fact.entityId) && <option disabled value={fact.entityId}>{t('worldHistory.missing')}</option>}
          {choices.map(e => <option key={e.id} value={e.id}>{e.name} · {e.type}</option>)}
        </select>
      </label>
      <label>{t('worldHistory.property')}<input className="dialog-input" required maxLength={100}
        value={fact.property} onChange={e => patch({ property: e.target.value })} /></label>
      <div className="wh-row">
        <label>{t('worldHistory.before')}<input className="dialog-input" maxLength={500} placeholder={t('worldHistory.unknown')}
          value={fact.before} onChange={e => patch({ before: e.target.value })} /></label>
        <label>{t('worldHistory.after')}<input className="dialog-input" required maxLength={500}
          value={fact.after} onChange={e => patch({ after: e.target.value })} /></label>
      </div>
      <label>{t('worldHistory.event')}{scenePicker(fact.eventSceneId, eventSceneId => patch({ eventSceneId }))}</label>
      <label>{t('worldHistory.reader')}{scenePicker(fact.revealSceneId, id => patch({ revealSceneId: id || null }), true)}</label>
      <h3>{t('worldHistory.knowledge')}</h3>
      {fact.learners.map((k, index) => {
        const edit = (values: Partial<typeof k>): void => patch({
          learners: fact.learners.map((row, i) => i === index ? { ...row, ...values } : row)
        })
        return <div key={k.characterId} className="wh-learner">
          <div className="wh-row">
            <select className="dialog-input" aria-label={t('worldHistory.character')} value={k.characterId}
              onChange={e => edit({ characterId: e.target.value })}>
              {!characters.some(e => e.id === k.characterId) && <option disabled value={k.characterId}>{t('worldHistory.missing')}</option>}
              {characters.map(c => <option key={c.id} value={c.id}
                disabled={fact.learners.some(other => other !== k && other.characterId === c.id)}>{c.name}</option>)}
            </select>
            <button type="button" className="dialog-button" aria-label={t('explorer.contextDelete')}
              onClick={() => patch({ learners: fact.learners.filter(row => row !== k) })}><X size={14} /></button>
          </div>
          <label>{t('worldHistory.learned')}{scenePicker(k.sceneId, sceneId => edit({ sceneId }))}</label>
        </div>
      })}
      {next && <button className="dialog-button" type="button" onClick={() => patch({
        learners: [...fact.learners, { characterId: next.id, sceneId: fact.eventSceneId }]
      })}>{t('worldHistory.addCharacter')}</button>}
      {map && <LayerPickers map={map} fact={fact} change={layers => patch({ layers })} />}
      <label className="wh-confirm"><input type="checkbox" checked={fact.confirmed} onChange={e => patch({ confirmed: e.target.checked })} />
        {t('worldHistory.canon')}</label>
      <div className="wh-row">
        <button className="dialog-button primary" type="submit">{t('dialog.save')}</button>
        <button className="dialog-button" type="button" onClick={cancel}>{t('dialog.cancel')}</button>
      </div>
    </fieldset>
  </form>
}

function LayerPickers({ map, fact, change }: {
  map: MapDataT; fact: WorldFact; change(layers: WorldFact['layers']): void
}): React.JSX.Element {
  const { t } = useTranslation()
  const choices: { id: string; name: string }[] = []
  walkNodes(map.layers, (layer, depth) => choices.push({ id: layer.id, name: '› '.repeat(depth) + layer.name }))
  const rule = fact.layers?.find(l => l.mapId === map.id) ?? {
    mapId: map.id, beforeLayerId: null, afterLayerId: null
  }
  const picker = (key: 'beforeLayerId' | 'afterLayerId', other: string | null) =>
    <select className="dialog-input" value={rule[key] ?? ''} onChange={event => {
      const updated = { ...rule, [key]: event.target.value || null }
      const layers = fact.layers?.filter(l => l.mapId !== map.id) ?? []
      if (updated.beforeLayerId || updated.afterLayerId) layers.push(updated)
      change(layers)
    }}>
      <option value="">{t('worldHistory.noLayer')}</option>
      {rule[key] && !choices.some(l => l.id === rule[key]) &&
        <option disabled value={rule[key]}>{t('worldHistory.missing')}</option>}
      {choices.map(l => <option key={l.id} disabled={l.id === other} value={l.id}>{l.name}</option>)}
    </select>
  return <>
    <h3>{map.name}</h3>
    <p>{t('worldHistory.layerHint')}</p>
    <label>{t('worldHistory.beforeLayer')}{picker('beforeLayerId', rule.afterLayerId)}</label>
    <label>{t('worldHistory.afterLayer')}{picker('afterLayerId', rule.beforeLayerId)}</label>
  </>
}
