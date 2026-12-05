import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import qrcode from 'qrcode-generator'
import './pairing-code.css'

const maxCodeLength = 2048
const maxImageDimension = 960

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

async function decodePairingCode(photo: string): Promise<string | null> {
  const image = new Image()
  image.src = photo
  await image.decode()
  const scale = Math.min(1, maxImageDimension / Math.max(image.naturalWidth, image.naturalHeight))
  const canvas = document.createElement('canvas')
  canvas.width = Math.max(1, Math.round(image.naturalWidth * scale))
  canvas.height = Math.max(1, Math.round(image.naturalHeight * scale))
  const context = canvas.getContext('2d')
  if (!context) throw new Error('Image decoding is unavailable.')
  context.drawImage(image, 0, 0, canvas.width, canvas.height)
  const pixels = context.getImageData(0, 0, canvas.width, canvas.height)
  const { default: decode } = await import('jsqr')
  const value = decode(pixels.data, canvas.width, canvas.height, { inversionAttempts: 'dontInvert' })?.data
  return value?.startsWith('novalist-sync:') && value.length <= maxCodeLength ? value : null
}

export function PairingCodeInput({ value, onChange, disabled }: {
  value: string; onChange: (value: string) => void; disabled?: boolean
}): React.JSX.Element {
  const { t } = useTranslation()
  const id = useId()
  const operation = useRef<AbortController | null>(null)
  const [active, setActive] = useState(false)
  const [error, setError] = useState('')
  const capture = window.novalist.isMobile ? window.novalist.capturePairingCodeImage : undefined

  useEffect(() => () => {
    operation.current?.abort()
    operation.current = null
  }, [])
  useEffect(() => {
    if (disabled) operation.current?.abort()
  }, [disabled])

  async function scan(): Promise<void> {
    if (!capture || operation.current || disabled) return
    const controller = new AbortController()
    operation.current = controller
    setActive(true)
    setError('')
    try {
      const photo = await capture()
      if (!photo || controller.signal.aborted) return
      const scanned = await decodePairingCode(photo)
      if (controller.signal.aborted) return
      if (scanned) onChange(scanned)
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
    {capture && <button type="button" className="dialog-button" disabled={disabled || active}
      onClick={() => { void scan() }}>
      {t('userSync.qr.scan')}
    </button>}
    {error && <p role="alert">{error}</p>}
  </div>
}
