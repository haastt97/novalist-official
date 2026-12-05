import { useEffect, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { rpc } from '../../rpc/client'
import { useBookScope, useProjectStore } from '../../stores/projectStore'

interface Status {
  running: boolean
  url: string | null
  book: string | null
  draft: string | null
  writeEnabled: boolean
}

interface Connection {
  url: string
  token: string
}

interface Configuration {
  status: Status
  connection: Connection
  draft: string | null
}

function sameConnection(first: Connection, second: Connection): boolean {
  return first.url === second.url && first.token === second.token
}

function generateConfiguration(connection: Connection): string {
  return JSON.stringify({
    mcpServers: {
      'novalist-manuscript': {
        type: 'http',
        url: connection.url,
        headers: { Authorization: `Bearer ${connection.token}` }
      }
    }
  }, null, 2)
}

export function ManuscriptMcpSettings(): React.JSX.Element {
  const scope = useBookScope()
  const epoch = useProjectStore((state) => state.workspaceEpoch)
  const canStart = useProjectStore((state) => !!(state.projectPath && state.activeBookId && state.activeDraftId))
  return <ManuscriptMcpControls key={JSON.stringify([scope, epoch])} canStart={canStart} />
}

function ManuscriptMcpControls({ canStart }: { canStart: boolean }): React.JSX.Element {
  const { t } = useTranslation()
  const available = !window.novalist.isMas
  const [status, setStatus] = useState<Status | null>(null)
  const [configuration, setConfiguration] = useState<Configuration | null>(null)
  const [busy, setBusy] = useState(false)
  const [copied, setCopied] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const editor = useRef<HTMLTextAreaElement>(null)

  useEffect(() => {
    if (!available) return
    let current = true
    let latest = 0
    const refresh = (): void => {
      const request = ++latest
      void rpc.request<Status>('manuscriptMcp/status').then((result) => {
        if (!current || request !== latest) return
        if (!result.running) {
          setConfiguration(null)
          setCopied(false)
        }
        setStatus(result)
      }).catch((failure: Error) => {
        if (current && request === latest) setError(failure.message)
      })
    }
    refresh()
    const statusChanged = rpc.onNotification('manuscriptMcp/statusChanged', refresh)
    const reconnect = rpc.onReconnected(() => {
      setStatus(null)
      setConfiguration(null)
      setCopied(false)
      setError(null)
      refresh()
    })
    return () => { current = false; reconnect(); statusChanged() }
  }, [available])

  useEffect(() => {
    if (!status?.running || !status.url) return
    let current = true
    void rpc.request<Connection>('manuscriptMcp/connection').then(connection => {
      if (!current || connection.url !== status.url) return
      setConfiguration(previous => ({
        status,
        connection,
        draft: previous && sameConnection(previous.connection, connection) ? previous.draft : null
      }))
      setCopied(false)
    }).catch((failure: Error) => {
      if (current) setError(failure.message)
    })
    return () => { current = false }
  }, [status])

  const activeConfiguration = configuration?.status === status ? configuration : null
  const generated = activeConfiguration ? generateConfiguration(activeConfiguration.connection) : ''
  const text = activeConfiguration?.draft ?? generated

  const toggle = async (): Promise<void> => {
    setBusy(true)
    setError(null)
    setCopied(false)
    try {
      const { projectPath, activeBookId, activeDraftId } = useProjectStore.getState()
      const next = status?.running
        ? await rpc.request<Status>('manuscriptMcp/stop')
        : await rpc.request<Status>('manuscriptMcp/start', [projectPath, activeBookId, activeDraftId])
      if (!next.running) setConfiguration(null)
      setStatus(next)
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure))
    } finally {
      setBusy(false)
    }
  }

  const setWriteAccess = async (enabled: boolean): Promise<void> => {
    if (!status?.url) return
    setBusy(true)
    setError(null)
    try {
      setStatus(await rpc.request<Status>('manuscriptMcp/setWriteAccess', [status.url, enabled]))
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure))
    } finally {
      setBusy(false)
    }
  }

  const copy = async (): Promise<void> => {
    if (!activeConfiguration) return
    setBusy(true)
    setError(null)
    setCopied(false)
    try {
      const connection = await rpc.request<Connection>('manuscriptMcp/connection')
      if (!editor.current || editor.current.value !== text) return
      if (!sameConnection(activeConfiguration.connection, connection)) {
        setConfiguration(previous => {
          if (previous !== activeConfiguration) return previous
          return connection.url === previous.status.url ? { status: previous.status, connection, draft: null } : null
        })
        setError(t('manuscriptMcp.connectionChanged'))
        return
      }
      window.novalist.copyText(text)
      setCopied(true)
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure))
    } finally {
      setBusy(false)
    }
  }

  return (
    <>
      <label className="relationships-toggle">
        <input
          id="set-manuscript-mcp"
          type="checkbox"
          checked={status?.running ?? false}
          disabled={busy || !status || (!canStart && !status.running)}
          aria-describedby="manuscript-mcp-hint"
          onChange={() => void toggle()}
        />
        {t('manuscriptMcp.title')}
      </label>
      <div className="settings-hint" id="manuscript-mcp-hint">
        {t(!available ? 'manuscriptMcp.appStore' : canStart ? 'manuscriptMcp.hint' : 'manuscriptMcp.openDraft')}
      </div>
      <label className="relationships-toggle">
        <input
          id="set-manuscript-mcp-write"
          type="checkbox"
          checked={status?.writeEnabled ?? false}
          disabled={busy || !status?.running}
          aria-describedby="manuscript-mcp-write-hint"
          onChange={(event) => void setWriteAccess(event.target.checked)}
        />
        {t('manuscriptMcp.allowEdits')}
      </label>
      <div className="settings-hint" id="manuscript-mcp-write-hint">{t('manuscriptMcp.writeHint')}</div>
      {status?.running && (
        <>
          <div className="settings-hint">{t('manuscriptMcp.scope', { book: status.book, draft: status.draft })}</div>
          <label className="inspector-label" htmlFor="manuscript-mcp-url">{t('manuscriptMcp.url')}</label>
          <input id="manuscript-mcp-url" className="dialog-input" readOnly value={status.url ?? ''} />
          <label className="inspector-label" htmlFor="manuscript-mcp-configuration">{t('manuscriptMcp.configuration')}</label>
          <textarea
            ref={editor}
            id="manuscript-mcp-configuration"
            className="dialog-input settings-mcp-code"
            dir="ltr"
            rows={12}
            wrap="off"
            autoComplete="off"
            autoCapitalize="off"
            autoCorrect="off"
            spellCheck={false}
            value={text}
            disabled={busy || !activeConfiguration}
            aria-describedby="manuscript-mcp-configuration-hint"
            onChange={event => {
              if (activeConfiguration) setConfiguration({ ...activeConfiguration, draft: event.target.value })
              setCopied(false)
            }}
          />
          <div className="settings-hint" id="manuscript-mcp-configuration-hint">{t('manuscriptMcp.configurationHint')}</div>
          <div className="settings-mcp-actions">
            <button type="button" className="dialog-button" disabled={busy || !activeConfiguration} onClick={() => void copy()}>
              {t('manuscriptMcp.copy')}
            </button>
            {activeConfiguration && text !== generated && (
              <button type="button" className="dialog-button" disabled={busy} onClick={() => {
                setConfiguration({ ...activeConfiguration, draft: null })
                setCopied(false)
              }}>
                {t('manuscriptMcp.resetConfiguration')}
              </button>
            )}
          </div>
          {copied && <div className="settings-hint" role="status">{t('manuscriptMcp.copied')}</div>}
        </>
      )}
      {error && <div className="settings-hint" role="alert">{error}</div>}
    </>
  )
}
