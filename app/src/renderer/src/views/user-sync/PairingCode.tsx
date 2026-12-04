import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import qrcode from 'qrcode-generator'
import './pairing-code.css'

const maxCodeLength = 2048
const cameraFrameSize = 960

export function PairingCode({ value }: { value: string }): React.JSX.Element {
  const { t } = useTranslation()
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
    <button type="button" className="dialog-button" disabled={!value} onClick={() => {
      window.novalist.copyText(value)
      setCopiedValue(value)
    }}>{t('userSync.qr.copy')}</button>
    {copiedValue === value && value && <p role="status">{t('userSync.qr.copied')}</p>}
  </div>
}

function decodeFrame(
  decode: typeof import('jsqr').default, source: CanvasImageSource, width: number, height: number,
  context: CanvasRenderingContext2D
): string | null {
  if (width === 0 || height === 0) return null
  const ratio = Math.min(1, cameraFrameSize / Math.max(width, height))
  const frameWidth = Math.round(width * ratio)
  const frameHeight = Math.round(height * ratio)
  if (context.canvas.width !== frameWidth) context.canvas.width = frameWidth
  if (context.canvas.height !== frameHeight) context.canvas.height = frameHeight
  context.drawImage(source, 0, 0, frameWidth, frameHeight)
  const pixels = context.getImageData(0, 0, frameWidth, frameHeight)
  const value = decode(pixels.data, frameWidth, frameHeight, { inversionAttempts: 'dontInvert' })?.data
  return value?.startsWith('novalist-sync:') && value.length <= maxCodeLength ? value : null
}

async function scanCamera(
  video: HTMLVideoElement, signal: AbortSignal,
  readFrame: (source: CanvasImageSource, width: number, height: number) => string | null
): Promise<string | null> {
  const stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: { ideal: 'environment' } }, audio: false })
  const tracks = stream.getTracks()
  let released = false
  const release = (): void => {
    if (released) return
    released = true
    tracks.forEach(track => track.stop())
    if (video.srcObject === stream) video.srcObject = null
  }
  signal.addEventListener('abort', release, { once: true })
  try {
    if (signal.aborted) return null
    video.srcObject = stream
    await video.play()
    if (signal.aborted) return null

    return await new Promise<string | null>((resolve, reject) => {
      const cleanup = (): void => {
        clearInterval(interval)
        signal.removeEventListener('abort', abort)
        tracks.forEach(track => track.removeEventListener('ended', ended))
      }
      const abort = (): void => { cleanup(); resolve(null) }
      const ended = (): void => { cleanup(); reject(new Error('The camera stopped.')) }
      const interval = setInterval(() => {
        try {
          const value = readFrame(video, video.videoWidth, video.videoHeight)
          if (value) { cleanup(); resolve(value) }
        } catch (error) { cleanup(); reject(error) }
      }, 150)
      signal.addEventListener('abort', abort, { once: true })
      tracks.forEach(track => track.addEventListener('ended', ended, { once: true }))
      if (tracks.some(track => track.readyState === 'ended')) ended()
    })
  } finally {
    signal.removeEventListener('abort', release)
    release()
  }
}

export function PairingCodeInput({ value, onChange, disabled }: {
  value: string; onChange: (value: string) => void; disabled?: boolean
}): React.JSX.Element {
  const { t } = useTranslation()
  const id = useId()
  const preview = useRef<HTMLVideoElement>(null)
  const operation = useRef<AbortController | null>(null)
  const [active, setActive] = useState(false)
  const [error, setError] = useState('')
  const capture = window.novalist.capturePairingCodeImage
  const canScan = Boolean(capture || navigator.mediaDevices?.getUserMedia)

  useEffect(() => () => {
    operation.current?.abort()
    operation.current = null
  }, [])
  useEffect(() => {
    if (disabled) operation.current?.abort()
  }, [disabled])

  async function scan(): Promise<void> {
    if (operation.current || disabled) return
    const controller = new AbortController()
    operation.current = controller
    setActive(true)
    setError('')
    try {
      const { default: decode } = await import('jsqr')
      const ctx = document.createElement('canvas').getContext('2d', { willReadFrequently: true })
      if (!ctx) throw new Error('Image decoding is unavailable.')
      if (controller.signal.aborted) return

      const readFrame = (source: CanvasImageSource, width: number, height: number): string | null =>
        decodeFrame(decode, source, width, height, ctx)
      if (capture) {
        const photo = await capture()
        if (!photo || controller.signal.aborted) return
        const image = new Image()
        image.src = photo
        await image.decode()
        const scanned = readFrame(image, image.naturalWidth, image.naturalHeight)
        if (controller.signal.aborted) return
        if (scanned) onChange(scanned)
        else setError(t('userSync.qr.noCode'))
      } else if (preview.current) {
        const scanned = await scanCamera(preview.current, controller.signal, readFrame)
        if (scanned && !controller.signal.aborted) onChange(scanned)
      }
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
    {canScan && <button type="button" className="dialog-button" disabled={disabled || (active && Boolean(capture))}
      onClick={() => { if (active) operation.current?.abort(); else void scan() }}>
      {t(active && !capture ? 'userSync.qr.stop' : 'userSync.qr.scan')}
    </button>}
    <video ref={preview} className="user-sync-pairing-preview" hidden={!active || Boolean(capture)}
      aria-label={t('userSync.qr.preview')} autoPlay muted playsInline />
    {error && <p role="alert">{error}</p>}
  </div>
}
