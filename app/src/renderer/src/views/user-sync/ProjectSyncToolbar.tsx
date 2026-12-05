import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { Cloud, X } from 'lucide-react'
import { useTranslation } from 'react-i18next'
import { useProjectStore } from '../../stores/projectStore'
import { useShellStore } from '../../stores/shellStore'
import { rpc } from '../../rpc/client'
import { useDialogKeyboard } from '../../shell/useDialogKeyboard'
import { CollaborationDestination, type CollaborationDestinationValue } from '../settings/CollaborationDestination'
import { PairingCode, PairingCodeInput } from './PairingCode'
import { disableProjectSync, joinProjectSync, refreshCloudProviders, repairProjectSync, resolveProjectSync, runProjectSync, setupProjectSync,
  syncAction, useProjectSync, type CloudProjectChoice, type CloudProviders, type CloudStorageMode, type StorageMode } from './projectSyncActions'
import './projectSync.css'

const modeLabels: Record<StorageMode, string> = {
  devices: 'userSync.devices', folder: 'userSync.folder', 'google-drive-account': 'userSync.googleDrive'
}

const statusLabels = {
  disabled: 'userSync.disabled', ready: 'userSync.ready', unavailable: 'userSync.unavailable', current: 'userSync.current',
  uploaded: 'userSync.uploaded', downloaded: 'userSync.downloaded', conflict: 'userSync.conflict',
  'setup-pending': 'userSync.setupPending'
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

export function CloudProjectSyncSettings(): React.JSX.Element {
  const { t } = useTranslation()
  const provider = useProjectSync(state => state.settingsProvider)
  const busy = useProjectSync(state => state.busy)
  const setProvider = (settingsProvider: CloudStorageMode | null): void => useProjectSync.setState({ settingsProvider })
  return <section className="project-sync-settings">
    <h3>{t('userSync.cloudSettings')}</h3>
    <div className="project-sync-actions">
      <button type="button" id="set-backup-google-drive" className="dialog-button" disabled={busy}
        aria-expanded={provider === 'google-drive-account'}
        onClick={() => setProvider(provider === 'google-drive-account' ? null : 'google-drive-account')}>
        {t('userSync.googleDrive')}
      </button>
    </div>
    {provider && <ProjectSyncPanel key={provider} initialMode={provider} close={() => setProvider(null)} />}
  </section>
}

function ProjectSyncPanel({ close, initialMode }: { close(): void; initialMode?: CloudStorageMode }): React.JSX.Element {
  const { t } = useTranslation()
  const keyboard = useDialogKeyboard(close)
  const panelId = useId()
  const project = useProjectStore(state => state.projectPath)
  const status = useProjectSync(state => state.status)
  const busy = useProjectSync(state => state.busy)
  const error = useProjectSync(state => state.error)
  const providers = useProjectSync(state => state.providers)
  const accountId = providers?.googleAccount?.id ?? null
  const [join, setJoin] = useState(!project)
  const [mode, setMode] = useState<StorageMode>(initialMode ?? 'devices')
  const [remoteId, setRemoteId] = useState('')
  const [folder, setFolder] = useState<string | null>(null)
  const [cloudProjects, setCloudProjects] = useState<CloudProjectChoice[] | null>(null)
  const [signingIn, setSigningIn] = useState(false)
  const signIn = useRef<AbortController | null>(null)
  const [code, setCode] = useState('')
  const [address, setAddress] = useState('')
  const [addresses, setAddresses] = useState<string[]>([])
  const [destination, setDestination] = useState<CollaborationDestinationValue>({ path: '', valid: false, existing: false })
  const [confirmDisable, setConfirmDisable] = useState(false)
  const [repair, setRepair] = useState(false)
  const configuring = (!status?.mode && status?.state !== 'unavailable') || join || !project

  useEffect(() => {
    void refreshCloudProviders()
    return () => signIn.current?.abort()
  }, [])

  useEffect(() => {
    setRemoteId('')
    setCloudProjects(null)
  }, [accountId])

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

  function resetCloudSelection(): void {
    setRemoteId('')
    setCloudProjects(null)
  }

  function findCloudProjects(): void {
    resetCloudSelection()
    void syncAction(() => rpc.request<CloudProjectChoice[]>('projectSync/cloudProjects', [mode, accountId]), setCloudProjects)
      .then(() => { if (useProjectSync.getState().error) void refreshCloudProviders() })
  }

  async function connectGoogle(): Promise<void> {
    if (useProjectSync.getState().busy) return
    const controller = new AbortController()
    signIn.current = controller
    setSigningIn(true)
    resetCloudSelection()
    await syncAction(async () => {
      try {
        return await rpc.request<CloudProviders['googleAccount']>('projectSync/connectGoogle', [], { signal: controller.signal })
      } catch (error) {
        if (controller.signal.aborted) return undefined
        throw error
      }
    }, account => {
      if (account) useProjectSync.setState({ providers: { googleAvailable: true, googleAccount: account } })
    })
    if (signIn.current === controller) {
      signIn.current = null
      setSigningIn(false)
    }
  }

  function disconnectGoogle(): void {
    resetCloudSelection()
    void syncAction(() => rpc.request('projectSync/disconnectGoogle'), () => {
      useProjectSync.setState({ providers: { googleAvailable: true } })
    })
  }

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
    resetCloudSelection()
    useProjectSync.setState({ error: null })
  }

  function submit(): void {
    const expectedAccount = mode === 'google-drive-account' ? accountId : null
    if (join) {
      void joinProjectSync(mode, mode === 'folder' ? folder : remoteId || null, code, destination.path, expectedAccount).then(() => {
        if (!useProjectSync.getState().error) chooseJoin(false)
      })
    } else void setupProjectSync(mode, mode === 'folder' ? folder : null, address || null, expectedAccount)
  }

  const versions = status?.versions ?? []
  const cloudReady = Boolean(providers?.googleAccount)
  const validStorage = { devices: join ? code.trim().length > 0 : Boolean(address),
    folder: Boolean(folder), 'google-drive-account': cloudReady && (!join || Boolean(remoteId)) }[mode]
  const switching = initialMode && !configuring && status?.mode && status.mode !== initialMode
  const showGoogle = mode === 'google-drive-account' || (!configuring && status?.mode === 'google-drive-account')
  return <div className={initialMode ? 'project-sync-panel project-sync-panel-inline' : 'collaboration-panel project-sync-panel'}
    role={initialMode ? 'group' : 'dialog'} aria-label={t('userSync.title')} {...(initialMode ? {} : keyboard)}>
    {!initialMode && <div className="collaboration-panel-heading">
      <h2>{t('userSync.title')}</h2>
      <button type="button" className="toolbar-button" disabled={busy} aria-label={t('dialog.close')} onClick={close}><X size={16}/></button>
    </div>}
    {showGoogle && <>
      {providers && (!providers.googleAvailable ? <p className="settings-hint">{t(window.novalist.isMobile ? 'userSync.googleDesktop' : 'userSync.googleUnavailable')}</p> : <>
        <p className="settings-hint">{providers.googleAccount ? t('userSync.connectedAs', { email: providers.googleAccount.email }) : t('userSync.googleDisclosure')}</p>
        <div className="project-sync-actions">
          {signingIn ? <button type="button" className="dialog-button" onClick={() => signIn.current?.abort()}>
            {t('dialog.cancel')}
          </button> : <button type="button" className="dialog-button" disabled={busy} onClick={() => void connectGoogle()}>
            {t(providers.googleAccount ? 'userSync.reconnectGoogle' : 'userSync.connectGoogle')}
          </button>}
          {providers.googleAccount && <button type="button" className="dialog-button" disabled={busy} onClick={disconnectGoogle}>
            {t('userSync.disconnectGoogle')}
          </button>}
        </div>
      </>)}
    </>}
    {switching && <p className="settings-hint">{t('userSync.switchCloudHint')}</p>}
    {project && <div className="project-sync-actions">
      <button type="button" className="dialog-button" aria-pressed={!join} disabled={busy} onClick={() => chooseJoin(false)}>{t('userSync.thisProject')}</button>
      <button type="button" className="dialog-button" aria-pressed={join} disabled={busy} onClick={() => chooseJoin(true)}>{t('userSync.openSynced')}</button>
    </div>}
    {configuring || !status ? <>
      <label className="inspector-label" htmlFor={`${panelId}-storage`}>{t('userSync.storage')}</label>
      <select id={`${panelId}-storage`} className="dialog-input" disabled={busy} value={mode} onChange={event => {
        const value = event.target.value as StorageMode
        setMode(value)
        setFolder(null)
        resetCloudSelection()
        setCode('')
      }}>
        {Object.entries(modeLabels).map(([value, label]) => <option key={value} value={value}>{t(label)}</option>)}
      </select>
      {mode === 'devices' ? join ? <PairingCodeInput value={code} onChange={setCode} disabled={busy}/> : <>
        <p className="settings-hint">{t('userSync.deviceHint')}</p>
        {addresses.length > 1 && <>
          <label className="inspector-label" htmlFor={`${panelId}-address`}>{t('userSync.address')}</label>
          <select id={`${panelId}-address`} className="dialog-input" value={address} disabled={busy}
            onChange={event => setAddress(event.target.value)}>
            {addresses.map(item => <option key={item}>{item}</option>)}
          </select>
        </>}
        {addresses.length === 0 && <p className="settings-hint">{t('userSync.noAddress')}</p>}
      </> : mode === 'folder' ? <>
        <p className="settings-hint">{t('userSync.folderHint')}</p>
        <button type="button" className="dialog-button" disabled={busy} onClick={chooseFolder}>
          {t(join ? 'userSync.chooseExisting' : 'userSync.chooseProvider')}
        </button>
        {folder && <p className="settings-hint project-sync-path">{folder}</p>}
      </> : <>
        {!join && providers?.googleAccount && <p className="settings-hint">{t('userSync.googleAccountHint')}</p>}
        {join && <>
          <button type="button" className="dialog-button" disabled={busy || !cloudReady} onClick={findCloudProjects}>
            {t('userSync.findCloudProjects')}
          </button>
          {cloudProjects?.length === 0 && <p className="settings-hint">{t('userSync.noCloudProjects')}</p>}
          {Boolean(cloudProjects?.length) && <label className="settings-field">
            {t('userSync.cloudProject')}
            <select className="dialog-input" disabled={busy} value={remoteId} onChange={event => setRemoteId(event.target.value)}>
              <option value="">{t('userSync.chooseCloudProject')}</option>
              {cloudProjects?.map(project => <option key={project.id} value={project.id}>{project.name}</option>)}
            </select>
          </label>}
        </>}
      </>}
      {join && <CollaborationDestination id={`${panelId}-copy`} busy={busy} allowExisting={false} onChange={setDestination}/>}
      <button type="button" className="dialog-button primary" disabled={busy || !validStorage || (join && !destination.valid)}
        onClick={submit}>{t(join ? 'userSync.openSynced' : 'userSync.enable')}</button>
    </> : <>
      {!busy && <p role="status">{t(statusLabels[status.state])}</p>}
      {status.folder && <>
        <p className="settings-hint project-sync-path">{status.folder}</p>
        {status.mode === 'folder' && <p className="settings-hint">{t('userSync.providerPending')}</p>}
      </>}
      {status.recoveryPath && <p className="settings-hint project-sync-path">{t('userSync.recovered', { path: status.recoveryPath })}</p>}
      {status.state !== 'unavailable' && <div className="project-sync-actions">
        {status.state === 'setup-pending' && status.mode === 'google-drive-account' ?
          <button type="button" className="dialog-button primary" disabled={busy}
            onClick={() => void setupProjectSync('google-drive-account', null, null, accountId)}>{t('userSync.retrySetup')}</button> :
          <button type="button" className="dialog-button primary" disabled={busy} onClick={() => void runProjectSync()}>{t('userSync.syncNow')}</button>}
        {status.mode === 'devices' && <button type="button" className="dialog-button" disabled={busy}
          onClick={() => void syncAction(() => rpc.request<string>('projectSync/pairingCode'), setCode)}>{t('userSync.addDevice')}</button>}
      </div>}
      {status.mode === 'devices' && code && !repair && <>
        <p className="settings-hint">{t('userSync.pairingHint')}</p>
        <PairingCode value={code}/>
      </>}
      {(status.mode === 'devices' || status.mode === 'paired') && <button type="button" className="dialog-button" disabled={busy}
        aria-expanded={repair} onClick={() => { setRepair(!repair); setCode('') }}>{t('userSync.repair')}</button>}
      {repair && <>
        {status.mode === 'devices' ? <>
          <label className="inspector-label" htmlFor={`${panelId}-repair-address`}>{t('userSync.address')}</label>
          <select id={`${panelId}-repair-address`} className="dialog-input" value={address} disabled={busy}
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
      </div> : <button type="button" className="dialog-button" disabled={busy} onClick={() => setConfirmDisable(true)}>{t(status.state === 'setup-pending' ? 'userSync.cancelSetup' : 'userSync.turnOff')}</button>}
    </>}
    {busy && <p role="status">{t(signingIn ? 'collaboration.browserPending' : 'userSync.syncing')}</p>}
    {error && <p className="collaboration-error" role="alert">{error}</p>}
  </div>
}
