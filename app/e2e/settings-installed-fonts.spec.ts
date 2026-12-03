import { expect, test, type Page } from '@playwright/test'
import { dismissTour, enterWriting, launchApp, seedBook, type Harness } from './harness'

const BUNDLED = ['Newsreader', 'Fraunces', 'Courier Prime']

/** What the fields suggest when the installed fonts cannot be read. */
const FIXED = [
  ...BUNDLED, 'Inter', 'Times New Roman', 'Georgia', 'Garamond', 'Baskerville', 'Palatino',
  'Book Antiqua', 'Cambria', 'Merriweather', 'Lora', 'Arial', 'Helvetica', 'Verdana', 'Calibri',
  'Trebuchet MS', 'Courier New', 'Consolas', 'OpenDyslexic', 'Atkinson Hyperlegible', 'Lexend',
  'Comic Sans MS', 'Tahoma'
]

const INSTALLED_HINT =
  'The list holds every font installed on this computer. Clear the field, then type part of a name to narrow it.'
const FALLBACK_HINT =
  'The list suggests common typefaces, which may not all be installed. You can type the name of any font this device has.'

const lower = (name: string): string => name.toLowerCase()

/** The suggestions a font field is attached to, or null when it has no list at all. */
function offered(page: Page, id: string): Promise<string[] | null> {
  return page.evaluate((inputId) => {
    const input = document.getElementById(inputId) as HTMLInputElement | null
    return input?.list ? [...input.list.options].map((option) => option.value) : null
  }, id)
}

async function openSettings(page: Page, section: 'editor' | 'accessibility', fieldId: string): Promise<void> {
  await page.evaluate((key) => window.novalistStores.shell.getState().openSettings(key), section)
  await expect(page.locator('.settings-section-surface')).toHaveAttribute('data-settings-section', section)
  await expect(page.locator(`#${fieldId}`)).toBeVisible()
}

/**
 * The families this machine reports, and the ones among them that a page can
 * actually set text in. Laid out in the DOM and quoted the way the editor
 * quotes a family, so it does not lean on how the app decides the same thing.
 */
function machineFonts(page: Page): Promise<{ reported: string[]; renderable: string[] }> {
  return page.evaluate(async () => {
    const faces = await window.queryLocalFonts!()
    const reported = [...new Set(faces.map((face) => face.family))]
    const probe = document.createElement('span')
    probe.textContent = 'mmmm iiii WQ@ 0123'
    probe.style.cssText = 'position:absolute;visibility:hidden;white-space:pre;font-size:72px'
    document.body.appendChild(probe)
    const width = (family: string): number => {
      probe.style.fontFamily = family
      return probe.getBoundingClientRect().width
    }
    const generic = { monospace: width('monospace'), serif: width('serif') }
    const renderable = reported.filter((family) =>
      !/^\.|['"\\]/.test(family) &&
      (width(`'${family}', monospace`) !== generic.monospace || width(`'${family}', serif`) !== generic.serif))
    probe.remove()
    return { reported, renderable }
  })
}

async function start(prefix: string): Promise<Harness> {
  const h = await launchApp(prefix)
  await seedBook(h, { One: ['A'] })
  await dismissTour(h.page)
  return h
}

test('font fields offer the fonts installed on this machine, bundled faces first', async () => {
  const h = await start('nl-fonts-installed-')
  try {
    const machine = await machineFonts(h.page)
    expect(machine.renderable.length, 'this machine reports installed fonts').toBeGreaterThan(0)

    const surface = h.page.locator('.settings-section-surface')
    const fixed = FIXED.map(lower)
    await openSettings(h.page, 'editor', 'set-font')
    // The point of the change: a font outside the old fixed list can be found.
    // The installed fonts arrive a moment after Settings opens.
    await expect.poll(
      async () => ((await offered(h.page, 'set-font')) ?? []).some((family) => !fixed.includes(lower(family))),
      { message: 'the field offers an installed font outside the fixed list' }
    ).toBe(true)
    await expect(surface.getByText(INSTALLED_HINT)).toBeVisible()
    const list = (await offered(h.page, 'set-font')) ?? []
    const installed = list.slice(BUNDLED.length)

    expect(list.slice(0, BUNDLED.length)).toEqual(BUNDLED)
    expect(new Set(list.map(lower)).size, 'no family is offered twice').toBe(list.length)
    // Nothing is offered that this machine cannot set text in, which is what
    // drops the curated names that are not installed here.
    expect(installed.filter((family) => !machine.renderable.includes(family))).toEqual([])
    const sorted = await h.page.evaluate(
      (names) => [...names].sort(new Intl.Collator(undefined, { sensitivity: 'base', numeric: true }).compare),
      installed
    )
    expect(installed).toEqual(sorted)
    // An installed family is missing only as a style of one that is offered.
    const names = list.map(lower)
    expect(machine.renderable.filter((family) =>
      !names.includes(lower(family)) && !names.some((name) => lower(family).startsWith(`${name} `))
    )).toEqual([])

    // Chosen through the field, it is what the editor sets the prose in.
    const pick = installed.find((family) => !fixed.includes(lower(family)))
    const field = h.page.locator('#set-font')
    await field.fill(pick!)
    await field.blur()
    await expect.poll(() => h.page.evaluate(() =>
      window.novalistStores.settings.getState().view?.effective.editorFontFamily
    )).toBe(pick)
    await enterWriting(h.page)
    const scene = h.page.frameLocator('.editor-frame').locator('[data-writing-scene]').first()
    await expect(scene).toBeVisible({ timeout: 30_000 })
    await expect.poll(() => scene.evaluate((element) => getComputedStyle(element).fontFamily)).toContain(pick!)
    expect(await scene.evaluate((element, family) => {
      const probe = element.ownerDocument.createElement('span')
      probe.textContent = 'mmmm iiii WQ@ 0123'
      probe.style.cssText = 'position:absolute;visibility:hidden;white-space:pre;font-size:72px'
      element.ownerDocument.body.appendChild(probe)
      const width = (font: string): number => {
        probe.style.fontFamily = font
        return probe.getBoundingClientRect().width
      }
      const resolved = width(`'${family}', monospace`) !== width('monospace') ||
        width(`'${family}', serif`) !== width('serif')
      probe.remove()
      return resolved
    }, pick!), 'the editor document resolves the chosen family').toBe(true)

    // The book font and the Accessibility field read the same list.
    await openSettings(h.page, 'editor', 'set-font')
    await h.page.locator('#set-book-width').click()
    await expect(h.page.locator('#set-bookfont')).toBeVisible()
    expect(await offered(h.page, 'set-bookfont')).toEqual(list)
    await expect(surface.getByText(INSTALLED_HINT)).toHaveCount(2)
    await openSettings(h.page, 'accessibility', 'set-a11y-font')
    expect(await offered(h.page, 'set-a11y-font')).toEqual(list)
    await expect(surface.getByText(INSTALLED_HINT)).toHaveCount(1)
  } finally {
    await h.close()
  }
})

test('a reported list is read once, deduplicated, ordered and stripped of names that do not render', async () => {
  const h = await start('nl-fonts-reported-')
  try {
    const machine = await machineFonts(h.page)
    const real = (await h.page.evaluate(
      (names) => [...names].sort(new Intl.Collator(undefined, { sensitivity: 'base', numeric: true }).compare),
      machine.renderable.filter((family) => !BUNDLED.map(lower).includes(lower(family)) && family === family.trim())
    )).slice(0, 2)
    expect(real.length, 'two installed families to report').toBe(2)
    const [first, second] = real
    await h.page.evaluate((families) => {
      const state = window as typeof window & { fontQueries: number }
      state.fontQueries = 0
      window.queryLocalFonts = () => {
        state.fontQueries++
        return Promise.resolve(families.map((family) => ({ family })))
      }
    }, [second, first, first.toUpperCase(), first, 'newsreader', 'Zz No Such Family 9471', ` ${second} `])

    const surface = h.page.locator('.settings-section-surface')
    await openSettings(h.page, 'editor', 'set-font')
    await expect.poll(() => offered(h.page, 'set-font')).toEqual([...BUNDLED, first, second])
    await expect(surface.getByText(INSTALLED_HINT)).toBeVisible()

    // Leaving, coming back and changing a setting all redraw the section.
    await openSettings(h.page, 'accessibility', 'set-a11y-font')
    await openSettings(h.page, 'editor', 'set-font')
    await h.page.locator('#set-book-width').click()
    await expect(h.page.locator('#set-bookfont')).toBeVisible()
    expect(await offered(h.page, 'set-bookfont')).toEqual([...BUNDLED, first, second])
    expect(await h.page.evaluate(() => (window as typeof window & { fontQueries: number }).fontQueries)).toBe(1)
  } finally {
    await h.close()
  }
})

for (const [reason, block] of [
  ['the permission is denied', (h: Harness) => h.app.evaluate(({ session }) => {
    session.defaultSession.setPermissionCheckHandler((_contents, permission) => (permission as string) !== 'local-fonts')
  })],
  ['the platform cannot list fonts', (h: Harness) => h.page.evaluate(() => {
    window.queryLocalFonts = undefined
  })],
  ['reading the fonts fails', (h: Harness) => h.page.evaluate(() => {
    window.queryLocalFonts = () => Promise.reject(new DOMException('blocked', 'SecurityError'))
  })]
] as const) {
  test(`font fields keep the fixed suggestions when ${reason}`, async () => {
    const h = await start('nl-fonts-fixed-')
    try {
      await block(h)
      const surface = h.page.locator('.settings-section-surface')
      await openSettings(h.page, 'editor', 'set-font')
      // The fixed list is also what shows while a read is under way, so let
      // the one Settings started finish and be drawn before looking.
      await h.page.evaluate(async () => {
        await window.queryLocalFonts?.().catch(() => undefined)
        await new Promise<void>((resolve) => requestAnimationFrame(() => requestAnimationFrame(() => resolve())))
      })
      expect(await offered(h.page, 'set-font')).toEqual(FIXED)
      await expect(surface.getByText(FALLBACK_HINT)).toBeVisible()
      await openSettings(h.page, 'accessibility', 'set-a11y-font')
      expect(await offered(h.page, 'set-a11y-font')).toEqual(FIXED)
      await expect(surface.getByText(FALLBACK_HINT)).toBeVisible()
      await expect(surface.getByText(INSTALLED_HINT)).toHaveCount(0)

      // A name outside the suggestions is still accepted as typed.
      const field = h.page.locator('#set-a11y-font')
      await field.fill('Zz No Such Family 9471')
      await field.blur()
      await expect.poll(() => h.page.evaluate(() =>
        window.novalistStores.settings.getState().view?.effective.editorFontFamily
      )).toBe('Zz No Such Family 9471')
    } finally {
      await h.close()
    }
  })
}
