import { useCallback, useEffect, useState } from 'react'
import { Cloud, X } from 'lucide-react'
import { useTranslation } from 'react-i18next'
import { useProjectStore } from '../../stores/projectStore'
import { useShellStore } from '../../stores/shellStore'
import { rpc } from '../../rpc/client'
import { useDialogKeyboard } from '../../shell/useDialogKeyboard'
import { CollaborationDestination, type CollaborationDestinationValue } from '../settings/CollaborationDestination'
import { PairingCode, PairingCodeInput } from './PairingCode'
import { disableProjectSync, joinProjectSync, repairProjectSync, resolveProjectSync, runProjectSync, setupProjectSync,
  syncAction, useProjectSync, type StorageMode } from './projectSyncActions'
import './projectSync.css'

const modeLabels: Record<StorageMode, string> = {
  devices: 'userSync.devices', icloud: 'userSync.icloud', 'google-drive': 'userSync.googleDrive'
}

const statusLabels = {
  disabled: 'userSync.disabled', ready: 'userSync.ready', current: 'userSync.current',
  uploaded: 'userSync.uploaded', downloaded: 'userSync.downloaded', conflict: 'userSync.conflict'
}

export function ProjectSyncToolbar(): React.JSX.Element {
  const { t } = useTranslation()
  const [open, setOpen] = useState(false)
  const ready = useShellStore(state => state.backendVersion)
  const busy = useProjectSync(state => state.busy)
  const label = t(busy ? 'userSync.syncing' : 'userSync.title')
  const close = useCallback(() => { if (!useProjectSync.getState().busy) setOpen(false) }, [])
  return <div className="collaboration-toolbar project-sync-toolbar">
    <button className="toolbar-button toolbar-action" type="button" disabled={!ready}
      aria-expanded={open} aria-haspopup="dialog" aria-label={t('userSync.title')} title={label}
      onClick={() => open ? close() : setOpen(true)}>
      <Cloud size={16} strokeWidth={1.75}/><span>{label}</span>
    </button>
    {open && <ProjectSyncPanel close={close}/>}
  </div>
}

function ProjectSyncPanel({ close }: { close(): void }): React.JSX.Element {
  const { t } = useTranslation()
  const keyboard = useDialogKeyboard(close)
  const project = useProjectStore(state => state.projectPath)
  const status = useProjectSync(state => state.status)
  const busy = useProjectSync(state => state.busy)
  const error = useProjectSync(state => state.error)
  const [join, setJoin] = useState(!project)
  const [mode, setMode] = useState<StorageMode>('devices')
  const [folder, setFolder] = useState<string | null>(null)
  const [code, setCode] = useState('')
  const [address, setAddress] = useState('')
  const [addresses, setAddresses] = useState<string[]>([])
  const [destination, setDestination] = useState<CollaborationDestinationValue>({ path: '', valid: false, existing: false })
  const [confirmDisable, setConfirmDisable] = useState(false)
  const [repair, setRepair] = useState(false)
  const configuring = !status?.mode || join || !project

  useEffect(() => {
    if (!(configuring && !join && mode === 'devices') && !(repair && status?.mode === 'devices')) return
    let current = true
    void rpc.request<string[]>('projectSync/addresses').then(items => {
      if (!current) return
      setAddresses(items)
      setAddress(previous => items.includes(previous) ? previous : (items[0] ?? ''))
    }).catch(() => { if (current) setAddresses([]) })
    return () => { current = false }
  }, [configuring, join, mode, repair, status?.mode])

  function chooseFolder(): void {
    void syncAction(() => window.novalist.pickFolder(t(join ? 'userSync.chooseExisting' : 'userSync.chooseProvider')), picked => {
      if (picked) setFolder(picked)
    })
  }

  function chooseJoin(next: boolean): void {
    setJoin(next)
    setRepair(false)
    setCode('')
    setFolder(null)
    useProjectSync.setState({ error: null })
  }

  function submit(): void {
    if (join) {
      void joinProjectSync(mode, folder, code, destination.path).then(() => {
        if (!useProjectSync.getState().error) chooseJoin(false)
      })
    } else void setupProjectSync(mode, folder, address || null)
  }

  const versions = status?.versions ?? []
  const validStorage = mode === 'devices' ? (join ? code.trim().length > 0 : Boolean(address)) : Boolean(folder)
  return <div className="collaboration-panel project-sync-panel" role="dialog" aria-label={t('userSync.title')} {...keyboard}>
    <div className="collaboration-panel-heading">
      <h2>{t('userSync.title')}</h2>
      <button type="button" className="toolbar-button" disabled={busy} aria-label={t('dialog.close')} onClick={close}><X size={16}/></button>
    </div>
    {project && <div className="project-sync-actions">
      <button type="button" className="dialog-button" aria-pressed={!join} disabled={busy} onClick={() => chooseJoin(false)}>{t('userSync.thisProject')}</button>
      <button type="button" className="dialog-button" aria-pressed={join} disabled={busy} onClick={() => chooseJoin(true)}>{t('userSync.openSynced')}</button>
    </div>}
    {configuring || !status ? <>
      <label className="inspector-label" htmlFor="project-sync-storage">{t('userSync.storage')}</label>
      <select id="project-sync-storage" className="dialog-input" disabled={busy} value={mode} onChange={event => {
        const value = event.target.value as StorageMode
        setMode(value)
        setFolder(null)
        setCode('')
      }}>
        {Object.entries(modeLabels).map(([value, label]) => <option key={value} value={value}>{t(label)}</option>)}
      </select>
      {mode === 'devices' ? join ? <PairingCodeInput value={code} onChange={setCode} disabled={busy}/> : <>
        <p className="settings-hint">{t('userSync.deviceHint')}</p>
        {addresses.length > 1 && <>
          <label className="inspector-label" htmlFor="project-sync-address">{t('userSync.address')}</label>
          <select id="project-sync-address" className="dialog-input" value={address} disabled={busy}
            onChange={event => setAddress(event.target.value)}>
            {addresses.map(item => <option key={item}>{item}</option>)}
          </select>
        </>}
        {addresses.length === 0 && <p className="settings-hint">{t('userSync.noAddress')}</p>}
      </> : <>
        <p className="settings-hint">{t(mode === 'icloud' ? 'userSync.icloudHint' : 'userSync.googleHint')}</p>
        <button type="button" className="dialog-button" disabled={busy} onClick={chooseFolder}>
          {t(join ? 'userSync.chooseExisting' : 'userSync.chooseProvider')}
        </button>
        {folder && <p className="settings-hint project-sync-path">{folder}</p>}
      </>}
      {join && <CollaborationDestination id="project-sync-copy" busy={busy} allowExisting={false} onChange={setDestination}/>}
      <button type="button" className="dialog-button primary" disabled={busy || !validStorage || (join && !destination.valid)}
        onClick={submit}>{t(join ? 'userSync.openSynced' : 'userSync.enable')}</button>
    </> : <>
      {!busy && <p role="status">{t(statusLabels[status.state])}</p>}
      {status.folder && <>
        <p className="settings-hint project-sync-path">{status.folder}</p>
        <p className="settings-hint">{t('userSync.providerPending')}</p>
      </>}
      {status.recoveryPath && <p className="settings-hint project-sync-path">{t('userSync.recovered', { path: status.recoveryPath })}</p>}
      <div className="project-sync-actions">
        <button type="button" className="dialog-button primary" disabled={busy} onClick={() => void runProjectSync()}>{t('userSync.syncNow')}</button>
        {status.mode === 'devices' && <button type="button" className="dialog-button" disabled={busy}
          onClick={() => void syncAction(() => rpc.request<string>('projectSync/pairingCode'), setCode)}>{t('userSync.addDevice')}</button>}
      </div>
      {status.mode === 'devices' && code && !repair && <>
        <p className="settings-hint">{t('userSync.pairingHint')}</p>
        <PairingCode value={code}/>
      </>}
      {(status.mode === 'devices' || status.mode === 'paired') && <button type="button" className="dialog-button" disabled={busy}
        aria-expanded={repair} onClick={() => { setRepair(!repair); setCode('') }}>{t('userSync.repair')}</button>}
      {repair && <>
        {status.mode === 'devices' ? <>
          <label className="inspector-label" htmlFor="project-sync-repair-address">{t('userSync.address')}</label>
          <select id="project-sync-repair-address" className="dialog-input" value={address} disabled={busy}
            onChange={event => setAddress(event.target.value)}>
            {addresses.map(item => <option key={item}>{item}</option>)}
          </select>
        </> : <PairingCodeInput value={code} onChange={setCode} disabled={busy}/>}
        <button type="button" className="dialog-button" disabled={busy || !(status.mode === 'devices' ? address : code.trim())}
          onClick={() => void repairProjectSync(address || null, code || null).then(() => {
            if (!useProjectSync.getState().error) { setRepair(false); setCode('') }
          })}>{t('userSync.applyConnection')}</button>
      </>}
      {versions.length > 0 && <div className="project-sync-actions">
        <button type="button" className="dialog-button" disabled={busy}
          onClick={() => void resolveProjectSync(null, versions)}>{t('userSync.keepThisDevice')}</button>
        {versions.map((version, index) => <button key={version} type="button" className="dialog-button" disabled={busy}
          onClick={() => void resolveProjectSync(version, versions)}>
          {versions.length === 1 ? t('userSync.useOtherVersion') : t('userSync.useVersion', { number: index + 1 })}
        </button>)}
      </div>}
      {confirmDisable ? <div className="project-sync-actions">
        <p className="settings-hint">{t('userSync.disableHint')}</p>
        <button type="button" className="dialog-button" disabled={busy}
          onClick={() => void disableProjectSync().then(() => { setConfirmDisable(false); setCode('') })}>{t('userSync.turnOff')}</button>
        <button type="button" className="dialog-button" disabled={busy}
          onClick={() => setConfirmDisable(false)}>{t('dialog.cancel')}</button>
      </div> : <button type="button" className="dialog-button" disabled={busy} onClick={() => setConfirmDisable(true)}>{t('userSync.turnOff')}</button>}
    </>}
    {busy && <p role="status">{t('userSync.syncing')}</p>}
    {error && <p className="collaboration-error" role="alert">{error}</p>}
  </div>
}
