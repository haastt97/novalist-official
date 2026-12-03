import { test, expect, type Page } from '@playwright/test'
import { dismissTour, launchApp, seedBook } from './harness'

/**
 * A place inside another place is shown indented under it. The indent was
 * written on the left side of the row, so in a right-to-left interface, where
 * a row starts at the right, every place sat on the same level and the tree
 * read as a flat list (#106).
 */

/** How far each row's thumbnail sits from the edge the row starts at. */
const insets = (page: Page): Promise<Record<string, number>> =>
  page.evaluate(() => {
    const rtl = getComputedStyle(document.documentElement).direction === 'rtl'
    return Object.fromEntries(
      [...document.querySelectorAll<HTMLElement>('.codex-list .codex-row')].map((row) => {
        const outer = row.getBoundingClientRect()
        const thumb = row.querySelector('.codex-thumb')!.getBoundingClientRect()
        const name = row.querySelector('.codex-row-name')!.textContent ?? ''
        return [name, rtl ? outer.right - thumb.right : thumb.left - outer.left]
      })
    )
  })

test('nested Codex places stay indented under their parent in a right-to-left interface', async () => {
  const h = await launchApp('nl-codex-rtl-indent-')
  try {
    await h.page.evaluate(() => window.novalistStores.settings.getState().load())
    await seedBook(h, { Chapter: ['Scene'] })
    await dismissTour(h.page)
    const ids: Record<string, string> = {}
    for (const name of ['Norland', 'Ashmonde', 'Harbour', 'Belaris']) {
      ids[name] = (await h.rpc<{ id: string }>('entities/create', ['location', name])).id
    }
    expect(await h.rpc('entities/setParent', [ids.Ashmonde, 'Norland'])).toBe(true)
    expect(await h.rpc('entities/setParent', [ids.Harbour, 'Ashmonde'])).toBe(true)

    await h.page.evaluate(async () => {
      window.novalistStores.shell.getState().setMainView('codex')
      await window.novalistStores.codex.getState().setType('location')
    })
    const rows = h.page.locator('.codex-list .codex-row')
    await expect(rows).toHaveCount(4)

    for (const [language, dir] of [['en', 'ltr'], ['ar', 'rtl']]) {
      await h.page.evaluate(
        (code) => window.novalistStores.settings.getState().update('global', { language: code }),
        language
      )
      await expect(h.page.locator('html')).toHaveAttribute('dir', dir)
      await expect(rows).toHaveCount(4)
      await h.page.locator('.codex-list').screenshot({ path: test.info().outputPath(`codex-places-${dir}.png`) })
      await h.page.screenshot({ path: test.info().outputPath(`codex-view-${dir}.png`) })

      const inset = await insets(h.page)
      expect(inset.Belaris, `${dir}: top-level places share one edge`).toBeCloseTo(inset.Norland, 0)
      expect(inset.Ashmonde, `${dir}: a place inside another is indented under it`).toBeGreaterThan(inset.Norland + 4)
      expect(inset.Harbour, `${dir}: each level is indented further`).toBeGreaterThan(inset.Ashmonde + 4)
    }
  } finally {
    await h.close()
  }
})
