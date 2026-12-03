import { test, expect, type Page } from '@playwright/test'
import { dismissTour, launchApp, seedBook, type Harness } from './harness'

/**
 * The span bar says how much of the story an event covers, and it can only say
 * that against a track every card shares. The track took its width from the
 * card's text instead, so a short title got a short track and a long title a
 * long one, and no two bars could be compared (#106).
 */

type Card = {
  title: string
  /** Width of the title's own text, not of the box it sits in. */
  titleText: number
  track: { left: number; right: number; width: number }
  bar: { left: number; right: number; width: number }
  /** Where the card's content box begins and ends, inside border and padding. */
  content: { left: number; right: number }
  /** What the marker dot and its gap take before the text, when it is shown. */
  lead: number
  /** Whether the card is laid out right to left, which puts the dot on the right. */
  rtl: boolean
}

const cards = (page: Page): Promise<Card[]> =>
  page.evaluate(() =>
    [...document.querySelectorAll<HTMLElement>('.timeline-body:not([hidden]) .timeline-event')]
      .filter((card) => card.querySelector('.timeline-span-track'))
      .map((card) => {
        const edges = (node: Element): { left: number; right: number; width: number } => {
          const { left, right, width } = node.getBoundingClientRect()
          return { left, right, width }
        }
        const style = getComputedStyle(card)
        const outer = card.getBoundingClientRect()
        const title = card.querySelector('.timeline-event-title')!
        const text = document.createRange()
        text.selectNodeContents(title)
        const dot = card.querySelector<HTMLElement>('.timeline-event-dot')
        const dotShown = dot !== null && getComputedStyle(dot).display !== 'none'
        return {
          title: title.textContent ?? '',
          titleText: text.getBoundingClientRect().width,
          track: edges(card.querySelector('.timeline-span-track')!),
          bar: edges(card.querySelector('.timeline-span-bar')!),
          content: {
            left: outer.left + parseFloat(style.borderLeftWidth) + parseFloat(style.paddingLeft),
            right: outer.right - parseFloat(style.borderRightWidth) - parseFloat(style.paddingRight)
          },
          lead: dotShown ? dot.getBoundingClientRect().width + parseFloat(style.columnGap) : 0,
          rtl: style.direction === 'rtl'
        }
      })
  )

const SHORT = 'Thaw'
const LONG = 'The winter the harbour froze and nobody could leave the island'

async function seedSpans(h: Harness): Promise<void> {
  await seedBook(h, { Chapter: ['Scene'] })
  await dismissTour(h.page)
  // Two of them in one month, so the horizontal layout has a column holding
  // more than one card to compare.
  for (const [title, start, end] of [
    ['Siege', '1995-05-01', '1995-10-15'],
    [LONG, '1995-11-01', '1996-04-15'],
    [SHORT, '1996-05-01', '1996-05-29'],
    ['Flood', '1996-05-10', '1996-07-20']
  ]) {
    await h.rpc('timeline/saveEvent', [null, title, start, 'Short note', null, null, [], [], end, [], null, null])
  }
}

const setLanguage = async (page: Page, language: string, dir: string): Promise<void> => {
  await page.evaluate(
    (code) => window.novalistStores.settings.getState().update('global', { language: code }),
    language
  )
  await expect(page.locator('html')).toHaveAttribute('dir', dir)
}

/** Finite transitions only: a view fades in, and a picture taken mid-fade shows nothing. */
const settle = (page: Page): Promise<void> =>
  page.evaluate(() =>
    Promise.all(
      document.getAnimations()
        .filter((animation) => animation.effect?.getComputedTiming().iterations !== Infinity)
        .map((animation) => animation.finished.catch(() => undefined))
    ).then(() => undefined)
  )

/** Through the toolbar's own orientation button, the way a writer switches. */
const showOrientation = async (page: Page, viewMode: 'vertical' | 'horizontal'): Promise<void> => {
  const body = page.locator('.timeline-body').first()
  await expect(body).toBeVisible()
  if (!(await body.evaluate((node, mode) => node.classList.contains(mode), viewMode))) {
    await page.locator('.timeline-toolbar button:has(svg.lucide-arrow-left-right)').click()
  }
  await expect(page.locator(`.timeline-body.${viewMode}`)).toBeVisible()
  await expect(page.locator('.timeline-span-track')).toHaveCount(4)
  await settle(page)
}

/** Every card's track fills the card, whatever the card's text happens to be. */
function expectFullWidthTracks(measured: Card[]): void {
  for (const card of measured) {
    // The marker dot leads the card, so it is on the right in a right-to-left one.
    const left = card.content.left + (card.rtl ? 0 : card.lead)
    const right = card.content.right - (card.rtl ? card.lead : 0)
    expect(card.track.left, `${card.title}: track reaches the card's left edge`).toBeCloseTo(left, 0)
    expect(card.track.right, `${card.title}: track reaches the card's right edge`).toBeCloseTo(right, 0)
    expect(card.bar.left, `${card.title}: bar sits inside its track`).toBeGreaterThanOrEqual(card.track.left - 0.5)
    expect(card.bar.right, `${card.title}: bar sits inside its track`).toBeLessThanOrEqual(card.track.right + 0.5)
  }
}

test('timeline span tracks run the full width of every event card', async () => {
  const h = await launchApp('nl-timeline-span-')
  try {
    await h.page.evaluate(() => window.novalistStores.settings.getState().load())
    await seedSpans(h)

    // Every layout is photographed and measured before anything is asserted, so
    // a failure in the first one still leaves the pictures of the others.
    const measured: Record<string, Card[]> = {}
    await h.page.evaluate(() => window.novalistStores.shell.getState().setMainView('timeline'))
    for (const [language, dir] of [['en', 'ltr'], ['ar', 'rtl']]) {
      await setLanguage(h.page, language, dir)
      for (const viewMode of ['vertical', 'horizontal'] as const) {
        await showOrientation(h.page, viewMode)
        await h.page.screenshot({ path: test.info().outputPath(`timeline-${viewMode}-${dir}.png`) })
        measured[`${viewMode}-${dir}`] = await cards(h.page)
      }
    }
    const find = (layout: string, title: string): Card => measured[layout].find((card) => card.title === title)!

    for (const dir of ['ltr', 'rtl']) {
      const short = find(`vertical-${dir}`, SHORT)
      const long = find(`vertical-${dir}`, LONG)
      // The reported symptom: a track only as wide as the card's own title.
      expect(short.track.width, `${dir}: a short title does not shorten its track`).toBeCloseTo(long.track.width, 0)
      expect(short.track.width, `${dir}: the track is wider than the short title`).toBeGreaterThan(short.titleText * 2)
      expectFullWidthTracks(measured[`vertical-${dir}`])

      // Arabic mirrors the card and leaves the time axis alone, as it does for
      // every chart in the app: on the one shared scale a later event's bar
      // starts further along, left to right, in either direction.
      const starts = ['Siege', LONG, SHORT].map((title) => find(`vertical-${dir}`, title).bar.left)
      expect(starts[0], `${dir}: bars share one scale`).toBeLessThan(starts[1])
      expect(starts[1], `${dir}: bars share one scale`).toBeLessThan(starts[2])

      // Horizontal lays the months out as columns. Cards sharing a month share
      // a column, and so share a track width.
      expectFullWidthTracks(measured[`horizontal-${dir}`])
      expect(find(`horizontal-${dir}`, SHORT).track.width, `${dir}: one column, one track width`)
        .toBeCloseTo(find(`horizontal-${dir}`, 'Flood').track.width, 0)
    }
  } finally {
    await h.close()
  }
})
