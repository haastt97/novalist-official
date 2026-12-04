import { useEffect, useState } from 'react'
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
  const [busy, setBusy] = useState(false)
  const [copied, setCopied] = useState(false)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    if (!available) return
    let current = true
    const refresh = (): void => {
      void rpc.request<Status>('manuscriptMcp/status').then((result) => {
        if (current) setStatus(result)
      }).catch((failure: Error) => {
        if (current) setError(failure.message)
      })
    }
    refresh()
    const statusChanged = rpc.onNotification('manuscriptMcp/statusChanged', refresh)
    const reconnect = rpc.onReconnected(() => {
      setStatus(null)
      setCopied(false)
      setError(null)
      refresh()
    })
    return () => { current = false; reconnect(); statusChanged() }
  }, [available])

  const toggle = async (): Promise<void> => {
    setBusy(true)
    setError(null)
    setCopied(false)
    try {
      const { projectPath, activeBookId, activeDraftId } = useProjectStore.getState()
      const next = status?.running
        ? await rpc.request<Status>('manuscriptMcp/stop')
        : await rpc.request<Status>('manuscriptMcp/start', [projectPath, activeBookId, activeDraftId])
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
    setBusy(true)
    setError(null)
    setCopied(false)
    try {
      const connection = await rpc.request<Connection>('manuscriptMcp/connection')
      window.novalist.copyText(JSON.stringify({
        mcpServers: {
          'novalist-manuscript': {
            type: 'http',
            url: connection.url,
            headers: { Authorization: `Bearer ${connection.token}` }
          }
        }
      }, null, 2))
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
          <button type="button" className="dialog-button" disabled={busy} onClick={() => void copy()}>
            {t('manuscriptMcp.copy')}
          </button>
          {copied && <div className="settings-hint" role="status">{t('manuscriptMcp.copied')}</div>}
        </>
      )}
      {error && <div className="settings-hint" role="alert">{error}</div>}
    </>
  )
}
