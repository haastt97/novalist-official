




export const PAGE_FORMATS: { code: string; name: string; width?: number; height?: number }[] = [
  { code: 'USTrade6x9', width: 6, height: 9, name: 'US Trade (6x9)' },
  { code: 'Digest5_5x8_5', width: 5.5, height: 8.5, name: 'Digest (5.5x8.5)' },
  { code: 'A5', width: 5.83, height: 8.27, name: 'A5 (5.83x8.27)' },
  { code: 'MassMarket', width: 4.25, height: 6.87, name: 'Mass Market (4.25x6.87)' },
  { code: 'Custom', name: 'Custom' }
]



// Mirrors Novalist.Desktop BookWidthCalculator so the live preview matches.
export const PAGE_FORMAT_WIDTHS: Record<string, number> = {
  USTrade6x9: 4.75,
  Digest5_5x8_5: 4.3,
  A5: 4.63,
  MassMarket: 3.35
}


export const MEASURE_SAMPLE =
  'abcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ ,.;:!?\'-"'



export function estimateCharsPerLine(
  format: string,
  customWidth: number | null,
  fontFamily: string,
  fontSize: number
): number {
  const inches =
    format === 'Custom'
      ? customWidth && customWidth > 0
        ? customWidth
        : 4.75
      : (PAGE_FORMAT_WIDTHS[format] ?? 4.75)
  const px = inches * 96
  const ctx = document.createElement('canvas').getContext('2d')
  if (!ctx) return 65
  ctx.font = `${fontSize}px "${fontFamily}"`
  const avg = ctx.measureText(MEASURE_SAMPLE).width / MEASURE_SAMPLE.length
  return avg > 0 ? Math.round(px / avg) : 65
}
