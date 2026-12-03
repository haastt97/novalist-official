import { useEffect, useState } from 'react'

/** The faces that ship with the app, so they are present on every machine. */
export const BUNDLED_FONTS: readonly string[] = ['Newsreader', 'Fraunces', 'Courier Prime']

/**
 * What the font fields suggest when the installed fonts cannot be read (the
 * mobile web view, a refused permission, a failed read). Common typefaces and
 * faces chosen for readability; any of them may be absent from the machine.
 */
export const FALLBACK_FONT_CHOICES: readonly string[] = [
  ...BUNDLED_FONTS,
  'Inter',
  'Times New Roman',
  'Georgia',
  'Garamond',
  'Baskerville',
  'Palatino',
  'Book Antiqua',
  'Cambria',
  'Merriweather',
  'Lora',
  'Arial',
  'Helvetica',
  'Verdana',
  'Calibri',
  'Trebuchet MS',
  'Courier New',
  'Consolas',
  'OpenDyslexic',
  'Atkinson Hyperlegible',
  'Lexend',
  'Comic Sans MS',
  'Tahoma'
]

const byName = new Intl.Collator(undefined, { sensitivity: 'base', numeric: true })

/**
 * A family the fields can hand to the editor. The editor and the book-width
 * preview quote the name into CSS, so one holding a quote, a backslash or a
 * control character would not be applied; a leading dot marks a face the
 * system keeps for itself.
 */
const USABLE_NAME = /^[^.'"\\\p{Cc}][^'"\\\p{Cc}]*$/u

/** Weight and slope words, the ways one family is reported as several. */
const STYLE_WORDS = /^(?:(?:semi|demi|extra|ultra)?(?:thin|light|bold|black|heavy)|regular|medium|italic|oblique)+$/

/** "Example Bold Italic" beside "Example": a style of a listed family, not a family. */
function isStyleOf(family: string, known: ReadonlySet<string>): boolean {
  const words = family.toLowerCase().split(/\s+/)
  for (let cut = words.length - 1; cut > 0; cut--) {
    if (known.has(words.slice(0, cut).join(' ')) && STYLE_WORDS.test(words.slice(cut).join('').replaceAll('-', ''))) {
      return true
    }
  }
  return false
}

/**
 * The installed families a font field offers after the bundled faces: one
 * entry per family whatever its case, without style variants, in the order a
 * person looks a name up.
 */
export function installedFontChoices(reported: readonly string[]): string[] {
  const known = new Set(BUNDLED_FONTS.map((family) => family.toLowerCase()))
  const families: string[] = []
  for (const name of reported) {
    const family = name.trim()
    if (!USABLE_NAME.test(family) || known.has(family.toLowerCase())) continue
    known.add(family.toLowerCase())
    families.push(family)
  }
  return families.filter((family) => !isStyleOf(family, known)).sort(byName.compare)
}

/**
 * Representative samples across writing scripts so installed fonts that only
 * cover non-Latin scripts (Cyrillic, Arabic, Hebrew, CJK, Devanagari) measure
 * distinctly against generic fallbacks instead of being silently dropped.
 */
export const FONT_PROBES: readonly string[] = [
  'mmmm iiii WQ@ 0123',
  'ЖжЩщ ДдФф',
  'ممتاز شسعغ',
  'אבגדהוזח',
  '永漢あいう한글',
  'कखगघनम'
]
const GENERIC_FAMILIES = ['monospace', 'serif']

function nextIdlePeriod(): Promise<IdleDeadline> {
  return new Promise((resolve) => requestIdleCallback(resolve, { timeout: 200 }))
}

/** Whether a font family changes rendered width for at least one script probe. */
export function isRenderableFamily(
  measure: (family: string, text: string) => number,
  family: string,
  fallbacks: readonly { generic: string; widths: readonly number[] }[]
): boolean {
  for (let i = 0; i < FONT_PROBES.length; i++) {
    const probe = FONT_PROBES[i]
    if (fallbacks.some((fallback) => measure(`"${family}", ${fallback.generic}`, probe) !== fallback.widths[i])) {
      return true
    }
  }
  return false
}

/**
 * Keeps the families the page can set text in.
 *
 * Being listed is not enough: Windows reports a family for faces that only
 * exist in one heavy weight, and Chromium then falls back when asked for it by
 * that name. A family is real when it changes the width of a line against a
 * generic fallback - two of them, since it may itself be one. Measuring loads
 * each font once, so it runs in the gaps the page leaves idle.
 */
async function renderableFamilies(families: readonly string[]): Promise<string[]> {
  const context = document.createElement('canvas').getContext('2d')
  if (!context) throw new Error('No 2D canvas to measure fonts with')
  const measure = (family: string, text: string): number => {
    context.font = `72px ${family}`
    return context.measureText(text).width
  }
  const fallbacks = GENERIC_FAMILIES.map((generic) => ({
    generic,
    widths: FONT_PROBES.map((probe) => measure(generic, probe))
  }))
  const kept: string[] = []
  let idle = await nextIdlePeriod()
  for (const family of families) {
    if (isRenderableFamily(measure, family, fallbacks)) kept.push(family)
    if (idle.timeRemaining() < 1) idle = await nextIdlePeriod()
  }
  return kept
}

/**
 * The font fields' suggestions for this machine, or null where the installed
 * fonts cannot be listed: no Local Font Access (the mobile web view), or a
 * refused permission, which reports no fonts at all.
 */
async function readFontChoices(): Promise<string[] | null> {
  if (typeof window.queryLocalFonts !== 'function') return null
  const faces = await window.queryLocalFonts()
  const installed = await renderableFamilies(installedFontChoices(faces.map((face) => face.family)))
  return installed.length > 0 ? [...BUNDLED_FONTS, ...installed] : null
}

let choices: string[] | null = null
let reading: Promise<string[] | null> | null = null

/** The suggestions already read this session, for a view that mounts later. */
export function knownFontChoices(): string[] | null {
  return choices
}

/**
 * Reads the installed fonts once and keeps the result for the session: every
 * later Settings visit starts from it. A read that found nothing is not kept,
 * so the next visit asks again.
 */
export function loadFontChoices(): Promise<string[] | null> {
  if (choices) return Promise.resolve(choices)
  reading ??= readFontChoices()
    .then((read) => (choices = read))
    .finally(() => (reading = null))
  return reading
}

/**
 * The font fields' suggestions: the installed fonts once they are read, the
 * fixed ones until then and wherever they cannot be. `installed` says which.
 */
export function useFontChoices(): { choices: readonly string[]; installed: boolean } {
  const [read, setRead] = useState<string[] | null>(knownFontChoices)
  useEffect(() => {
    if (read) return
    let current = true
    loadFontChoices().then(
      (loaded) => { if (current) setRead(loaded) },
      () => undefined
    )
    return () => { current = false }
  }, [read])
  return { choices: read ?? FALLBACK_FONT_CHOICES, installed: read !== null }
}
