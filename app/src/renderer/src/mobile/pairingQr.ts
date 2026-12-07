const maxImageDimension = 960

export async function scanPairingCode(
  capture: () => Promise<string | null>, signal: AbortSignal
): Promise<{ value: string | null } | null> {
  const photo = await capture()
  if (!photo || signal.aborted) return null
  const image = new Image()
  image.src = photo
  await image.decode()
  if (signal.aborted) return null
  const scale = Math.min(1, maxImageDimension / Math.max(image.naturalWidth, image.naturalHeight))
  const canvas = document.createElement('canvas')
  canvas.width = Math.max(1, Math.round(image.naturalWidth * scale))
  canvas.height = Math.max(1, Math.round(image.naturalHeight * scale))
  const context = canvas.getContext('2d')
  if (!context) throw new Error('Image decoding is unavailable.')
  context.drawImage(image, 0, 0, canvas.width, canvas.height)
  const pixels = context.getImageData(0, 0, canvas.width, canvas.height)
  const { default: decode } = await import('jsqr')
  return { value: decode(pixels.data, canvas.width, canvas.height, { inversionAttempts: 'dontInvert' })?.data ?? null }
}
