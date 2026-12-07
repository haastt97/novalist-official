import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import qrcode from 'qrcode-generator'
import './pairing-code.css'

const maxCodeLength = 2048

export function PairingCode({ value }: { value: string }): React.JSX.Element {
  const { t } = useTranslation()
  const id = useId()
  const [copiedValue, setCopiedValue] = useState('')
  const image = useMemo(() => {
    if (!value || value.length > maxCodeLength) return null
    try {
      const code = qrcode(0, 'M')
      code.addData(value)
      code.make()
      return code.createDataURL(5, 20)
    } catch {
      return null
    }
  }, [value])

  return <div className="user-sync-pairing">
    {image && <img className="user-sync-pairing-qr" src={image} alt={t('userSync.qr.label')} />}
    <label className="inspector-label" htmlFor={id}>{t('userSync.qr.code')}</label>
    <textarea className="dialog-input" id={id} dir="ltr" readOnly value={value} />
    <button type="button" className="dialog-button" disabled={!value} onClick={() => {
      window.novalist.copyText(value)
      setCopiedValue(value)
    }}>{t('userSync.qr.copy')}</button>
    {copiedValue === value && value && <p role="status">{t('userSync.qr.copied')}</p>}
  </div>
}

export function PairingCodeInput({ value, onChange, disabled }: {
  value: string; onChange: (value: string) => void; disabled?: boolean
}): React.JSX.Element {
  const { t } = useTranslation()
  const id = useId()
  const operation = useRef<AbortController | null>(null)
  const [active, setActive] = useState(false)
  const [error, setError] = useState('')
  const scanCode = window.novalist.isMobile ? window.novalist.scanPairingCode : undefined

  useEffect(() => () => {
    operation.current?.abort()
    operation.current = null
  }, [])
  useEffect(() => {
    if (disabled) operation.current?.abort()
  }, [disabled])

  async function scan(): Promise<void> {
    if (!scanCode || operation.current || disabled) return
    const controller = new AbortController()
    operation.current = controller
    setActive(true)
    setError('')
    try {
      const result = await scanCode(controller.signal)
      if (!result || controller.signal.aborted) return
      const value = result.value
      if (value?.startsWith('novalist-sync:') && value.length <= maxCodeLength) onChange(value)
      else setError(t('userSync.qr.noCode'))
    } catch {
      if (!controller.signal.aborted) setError(t('userSync.qr.cameraError'))
    } finally {
      if (operation.current === controller) {
        operation.current = null
        setActive(false)
      }
    }
  }

  return <div className="user-sync-pairing">
    <label className="inspector-label" htmlFor={id}>{t('userSync.qr.input')}</label>
    <textarea className="dialog-input" id={id} dir="ltr" autoComplete="off" spellCheck={false}
      disabled={disabled} maxLength={maxCodeLength} value={value}
      onChange={event => { operation.current?.abort(); setError(''); onChange(event.target.value) }} />
    {scanCode && <button type="button" className="dialog-button" disabled={disabled || active}
      onClick={() => { void scan() }}>
      {t('userSync.qr.scan')}
    </button>}
    {error && <p role="alert">{error}</p>}
  </div>
}
