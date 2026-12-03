import { expect, test, type Locator, type Page } from '@playwright/test'
import { readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { dismissTour, launchApp, seedBook, selectCodexTab, type Harness } from './harness'

/**
 * A relationship row is written by the time anything reads it back.
 *
 * The row was queued for saving when a field lost focus and written a moment
 * later. Whatever the writer opened next - the entry the row names, or the
 * graph - asked the backend first and was answered from before the write, and
 * never asked again: the other entry showed no reciprocal row, and saving
 * anything on it then erased the one that had just been written. A box that
 * never lost focus, because a shortcut or the Go menu took the screen away
 * with the caret still in it, was not queued at all.
 */

type Entry = { id: string; name: string }
type Tie = { role: string; target: string }

/** The entry's relationships as its file holds them, not as any screen does. */
function storedTies(h: Harness, id: string): string[] {
  const project = join(h.workDir, 'Spec')
  const file = readdirSync(project, { recursive: true, encoding: 'utf8' })
    .find((path) => path.endsWith(`${id}.json`) && !path.includes('.novalist'))
  if (!file) return []
  const entry = JSON.parse(readFileSync(join(project, file), 'utf8')) as { relationships?: Tie[] }
  return (entry.relationships ?? []).map((tie) => `${tie.role} -> ${tie.target}`)
}

async function cast(h: Harness, ...names: string[]): Promise<Entry[]> {
  await seedBook(h, {})
  await dismissTour(h.page)
  const entries: Entry[] = []
  for (const name of names) {
    const created = await h.rpc<{ id: string }>('entities/create', ['character', name])
    entries.push({ id: created.id, name })
  }
  return entries
}

/** World is the Codex's mode, and the Codex is the first view in it. */
async function openCodex(page: Page): Promise<void> {
  await page.locator('.mode-rail-item[data-mode="world"]').click()
  await expect(page.locator('.codex-row').first()).toBeVisible({ timeout: 15_000 })
}

async function openEntry(page: Page, entry: Entry): Promise<void> {
  await page.locator('.codex-row', { hasText: entry.name }).click()
  await expect
    .poll(() => page.evaluate(() => window.novalistStores.codex.getState().selectedId))
    .toBe(entry.id)
  await selectCodexTab(page, 'relationships')
}

async function typeInto(page: Page, field: Locator, text: string): Promise<void> {
  await field.click()
  await page.keyboard.type(text)
}

/** The row's boxes in the order they are drawn: role, target, inverse role. */
const boxes = (row: Locator): Promise<string[]> =>
  row.locator('input').evaluateAll((inputs) => inputs.map((input) => (input as HTMLInputElement).value))

/** Every labelled line on the graph, with the roles it combines in a fixed order. */
const drawnTies = (page: Page): Promise<string[]> =>
  page.locator('.relationships-edgelabel').allTextContents()
    .then((labels) => labels.map((label) => label.split(' / ').sort().join(' / ')).sort())

test('the entry a relationship names shows its half when opened straight afterwards', async () => {
  const h = await launchApp('nl-relationship-leave-')
  try {
    const [anna, bram, cole] = await cast(h, 'Anna', 'Bram', 'Cole')
    const page = h.page
    await openCodex(page)
    await openEntry(page, anna)

    await page.locator('.codex-add-relationship').click()
    const row = page.locator('.entity-rel-row')
    await typeInto(page, row.locator('input').nth(0), 'Mentor')
    await typeInto(page, row.locator('input').nth(1), bram.name)
    await typeInto(page, row.locator('.codex-rel-inverse'), 'Student')

    // Straight to the other entry, the way anybody checks that it worked.
    await openEntry(page, bram)
    await expect(row).toHaveCount(1)
    // The third box is the other side's role, read from the other side.
    await expect.poll(() => boxes(row)).toEqual(['Student', anna.name, 'Mentor'])
    expect(storedTies(h, anna.id)).toEqual([`Mentor -> ${bram.name}`])
    expect(storedTies(h, bram.id)).toEqual([`Student -> ${anna.name}`])

    // A row of the entry's own is added to what the reciprocal put there. The
    // editor used to hold the list from before it, and wrote that list back.
    await page.locator('.codex-add-relationship').click()
    await typeInto(page, row.nth(1).locator('input').nth(0), 'Friend')
    await typeInto(page, row.nth(1).locator('input').nth(1), cole.name)
    await page.keyboard.press('Tab')
    await expect
      .poll(() => storedTies(h, bram.id))
      .toEqual([`Student -> ${anna.name}`, `Friend -> ${cole.name}`])

    // Back where the three boxes were filled in: the inverse role is still
    // there, which is the first thing anybody looks for.
    await openEntry(page, anna)
    await expect(row).toHaveCount(1)
    await expect.poll(() => boxes(row)).toEqual(['Mentor', bram.name, 'Student'])

    await page.locator('.mode-rail-item[data-mode="plan"]').click()
    await page.locator('.mode-panel-row[data-view="relationships"]').click()
    await expect.poll(() => drawnTies(page)).toEqual(['Friend', 'Mentor / Student'])
  } finally {
    await h.close()
  }
})

test('an inverse role still being typed is written when the Go menu takes the screen away', async () => {
  const h = await launchApp('nl-relationship-leave-')
  try {
    const [anna, bram] = await cast(h, 'Anna', 'Bram')
    const page = h.page
    await openCodex(page)
    await openEntry(page, anna)

    await page.locator('.codex-add-relationship').click()
    const row = page.locator('.entity-rel-row')
    await typeInto(page, row.locator('input').nth(0), 'Mentor')
    await typeInto(page, row.locator('input').nth(1), bram.name)
    await typeInto(page, row.locator('.codex-rel-inverse'), 'Student')
    await expect(row.locator('.codex-rel-inverse')).toBeFocused()

    // What Go > Relationships sends. Neither the menu nor the shortcut printed
    // beside it moves focus, so the box never hears that it was left.
    await h.app.evaluate(({ BrowserWindow }) => {
      BrowserWindow.getAllWindows()[0].webContents.send('novalist:menu-command', 'nav.relationships')
    })

    await expect.poll(() => storedTies(h, bram.id)).toEqual([`Student -> ${anna.name}`])
    expect(storedTies(h, anna.id)).toEqual([`Mentor -> ${bram.name}`])
    await expect.poll(() => drawnTies(page)).toEqual(['Mentor / Student'])

    await openCodex(page)
    await openEntry(page, bram)
    await expect(row).toHaveCount(1)
    await expect.poll(() => boxes(row)).toEqual(['Student', anna.name, 'Mentor'])
    await openEntry(page, anna)
    await expect.poll(() => boxes(row)).toEqual(['Mentor', bram.name, 'Student'])
  } finally {
    await h.close()
  }
})

test('the graph draws a relationship written on the way to it', async () => {
  const h = await launchApp('nl-relationship-leave-')
  try {
    const [anna, bram] = await cast(h, 'Anna', 'Bram')
    const page = h.page
    // Plan remembers the view it was last on, so one click on it from the
    // Codex replaces the entry with the graph in a single step.
    await page.locator('.mode-rail-item[data-mode="plan"]').click()
    await page.locator('.mode-panel-row[data-view="relationships"]').click()
    await expect(page.locator('.relationships-node')).toHaveCount(2)
    await openCodex(page)
    await openEntry(page, anna)

    await page.locator('.codex-add-relationship').click()
    const row = page.locator('.entity-rel-row')
    await typeInto(page, row.locator('input').nth(0), 'Mentor')
    await typeInto(page, row.locator('input').nth(1), bram.name)
    await typeInto(page, row.locator('.codex-rel-inverse'), 'Student')

    await page.locator('.mode-rail-item[data-mode="plan"]').click()
    await expect(page.locator('.relationships-viewport')).toBeVisible()
    await expect.poll(() => drawnTies(page)).toEqual(['Mentor / Student'])
    expect(storedTies(h, bram.id)).toEqual([`Student -> ${anna.name}`])

    // And back to the screen the row was typed on, with the entry still open:
    // all three boxes are as they were left.
    await page.locator('.mode-rail-item[data-mode="world"]').click()
    await selectCodexTab(page, 'relationships')
    await expect.poll(() => boxes(row)).toEqual(['Mentor', bram.name, 'Student'])
  } finally {
    await h.close()
  }
})

test('a chapter override relationship still being typed is written when the Go menu takes the screen away', async () => {
  const h = await launchApp('nl-relationship-leave-')
  try {
    const book = await seedBook(h, { One: ['Scene'] })
    await dismissTour(h.page)
    const page = h.page
    const chapter = book.chapters[0].guid
    const anna = await h.rpc<{ id: string }>('entities/create', ['character', 'Anna'])
    await h.rpc('entities/create', ['character', 'Bram'])
    await h.rpc('entities/setOverride', [anna.id, chapter, null, { eyeColor: 'grey' }, {}])
    const overridden = async (): Promise<string[]> => {
      const entry = await h.rpc<{ chapterOverrides: { relationships?: Tie[] | null }[] }>(
        'entities/get', ['character', anna.id])
      return (entry.chapterOverrides[0].relationships ?? []).map((tie) => `${tie.role} -> ${tie.target}`)
    }
    const openOverride = async (): Promise<Locator> => {
      await openCodex(page)
      await page.locator('.codex-row', { hasText: 'Anna' }).click()
      await selectCodexTab(page, 'story')
      if (await page.locator('.overrides-inline').count() === 0) await page.locator('.overrides-scope').click()
      return page.locator('.overrides-media').filter({ has: page.locator('#codex-override-rel-names') })
    }

    const relationships = await openOverride()
    await relationships.locator('.binder-rail-item').click()
    const row = relationships.locator('.entity-rel-row')
    await typeInto(page, row.locator('input').nth(0), 'Rival')
    await typeInto(page, row.locator('input').nth(1), 'Bram')
    await expect(row.locator('input').nth(1)).toBeFocused()
    // The save the role box made on being left has answered by now, and the
    // answer - a row with no target yet - used to replace the one being typed.
    expect(await boxes(row)).toEqual(['Rival', 'Bram'])

    await h.app.evaluate(({ BrowserWindow }) => {
      BrowserWindow.getAllWindows()[0].webContents.send('novalist:menu-command', 'nav.relationships')
    })
    await expect(page.locator('.relationships-viewport')).toBeVisible()
    await expect.poll(overridden).toEqual(['Rival -> Bram'])

    expect(await boxes((await openOverride()).locator('.entity-rel-row'))).toEqual(['Rival', 'Bram'])
  } finally {
    await h.close()
  }
})
