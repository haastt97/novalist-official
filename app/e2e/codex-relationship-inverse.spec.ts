import { expect, test, type Locator, type Page } from '@playwright/test'
import { readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { dismissTour, launchApp, seedBook, selectCodexTab, type Harness } from './harness'

type Tie = { role: string; target: string }

/**
 * The inverse role box, and what reaches the entry it names.
 *
 * Leaving the role box asks the backend what the other side of that role is
 * usually called. The answer was applied to the rows as they stood when the
 * question was asked, so anything typed while it was on its way was replaced
 * by what had been there before: a target, an inverse the writer chose
 * themselves, even a row that had since been removed.
 *
 * The box itself is the other entry's role, and is read from the other entry:
 * it is there again on coming back, and changing it changes that row. Which
 * entries a target names is one rule, shared with the graph, so a first name
 * or a list reaches the same entries the lines are drawn to.
 */

type Entry = { id: string; name: string }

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

async function openEntry(page: Page, entry: Entry): Promise<void> {
  if (await page.locator('.codex-row').count() === 0) {
    await page.locator('.mode-rail-item[data-mode="world"]').click()
  }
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

/** Each row's boxes in the order they are drawn: role, target, inverse role. */
const rows = (page: Page): Promise<string[][]> =>
  page.locator('.entity-rel-row').evaluateAll((all) => all.map((row) =>
    [...row.querySelectorAll('input')].map((input) => input.value)))

type HeldLookups = { count: number; delivered: number; release(): void }

/**
 * Holds every answer to "what is the inverse of this role" until released.
 *
 * The answer normally takes a few milliseconds, which is why what it does to
 * a row typed in the meantime was only ever seen on a busy backend. Holding it
 * is that same order of events, without the luck.
 */
async function holdInverseLookups(page: Page): Promise<void> {
  await page.evaluate(() => {
    const rpc = window.novalistRpc
    const request = rpc.request.bind(rpc)
    const held: (() => void)[] = []
    const lookups: HeldLookups = {
      count: 0,
      delivered: 0,
      release: () => held.splice(0).forEach((open) => open())
    }
    ;(window as unknown as { inverseLookups: HeldLookups }).inverseLookups = lookups
    rpc.request = ((method: string, params?: unknown[], options?: never) => {
      if (method !== 'entities/inverseRole') return request(method, params, options)
      lookups.count += 1
      const answer = new Promise<void>((open) => held.push(open)).then(() => request(method, params, options))
      // Counted a turn after the editor has been handed the answer, so a test
      // can tell "it arrived and changed nothing" from "it has not arrived".
      void answer.then(() => undefined).then(() => { lookups.delivered += 1 })
      return answer
    }) as typeof rpc.request
  })
}

const lookups = (page: Page): Promise<{ count: number; delivered: number }> =>
  page.evaluate(() => {
    const held = (window as unknown as { inverseLookups: HeldLookups }).inverseLookups
    return { count: held.count, delivered: held.delivered }
  })

/** Lets the held answers through and waits until the editor has drawn what it made of them. */
async function releaseInverseLookups(page: Page): Promise<void> {
  const asked = (await lookups(page)).count
  await page.evaluate(() => (window as unknown as { inverseLookups: HeldLookups }).inverseLookups.release())
  await expect.poll(async () => (await lookups(page)).delivered).toBe(asked)
  await page.evaluate(() => new Promise<void>((drawn) =>
    requestAnimationFrame(() => requestAnimationFrame(() => drawn()))))
}

/** Mentor and Student, taught the way the app learns any pair: by one being written. */
async function teachPair(h: Harness, from: Entry, to: Entry): Promise<void> {
  await h.rpc('entities/setRelationships', [
    from.id, [{ role: 'Mentor', target: to.name, inverseRole: 'Student' }], 'character'
  ])
}

test('a suggested inverse role that arrives late keeps the target typed in the meantime', async () => {
  const h = await launchApp('nl-relationship-inverse-')
  try {
    const [anna, bram, cole, dana] = await cast(h, 'Anna', 'Bram', 'Cole', 'Dana')
    await teachPair(h, cole, dana)
    const page = h.page
    await openEntry(page, anna)
    await holdInverseLookups(page)

    await page.locator('.codex-add-relationship').click()
    const row = page.locator('.entity-rel-row')
    await typeInto(page, row.locator('input').nth(0), 'Mentor')
    await typeInto(page, row.locator('input').nth(1), bram.name)
    expect((await lookups(page)).count).toBe(1)
    expect(await rows(page)).toEqual([['Mentor', bram.name, '']])

    await releaseInverseLookups(page)
    expect(await rows(page)).toEqual([['Mentor', bram.name, 'Student']])
  } finally {
    await h.close()
  }
})

test('a suggested inverse role that arrives late does not replace one typed in the meantime', async () => {
  const h = await launchApp('nl-relationship-inverse-')
  try {
    const [anna, , cole, dana] = await cast(h, 'Anna', 'Bram', 'Cole', 'Dana')
    await teachPair(h, cole, dana)
    const page = h.page
    await openEntry(page, anna)
    await holdInverseLookups(page)

    await page.locator('.codex-add-relationship').click()
    const row = page.locator('.entity-rel-row')
    await typeInto(page, row.locator('input').nth(0), 'Mentor')
    await typeInto(page, row.locator('.codex-rel-inverse'), 'Pupil')
    expect((await lookups(page)).count).toBe(1)

    await releaseInverseLookups(page)
    expect(await rows(page)).toEqual([['Mentor', '', 'Pupil']])
  } finally {
    await h.close()
  }
})

test('a suggested inverse role is dropped when a row was removed while it was on its way', async () => {
  const h = await launchApp('nl-relationship-inverse-')
  try {
    const [anna, bram, cole, dana] = await cast(h, 'Anna', 'Bram', 'Cole', 'Dana')
    await teachPair(h, cole, dana)
    await h.rpc('entities/setRelationships', [
      anna.id, [{ role: 'Friend', target: bram.name, inverseRole: '' }], 'character'
    ])
    const page = h.page
    await openEntry(page, anna)
    await holdInverseLookups(page)

    await page.locator('.codex-add-relationship').click()
    const row = page.locator('.entity-rel-row')
    await typeInto(page, row.nth(1).locator('input').nth(0), 'Mentor')
    // Removing the row above moves this one up into its place.
    await row.nth(0).locator('button').click()
    expect((await lookups(page)).count).toBe(1)
    expect(await rows(page)).toEqual([['Mentor', '', '']])

    await releaseInverseLookups(page)
    expect(await rows(page)).toEqual([['Mentor', '', '']])
  } finally {
    await h.close()
  }
})

/** The entry's own rows as the backend holds them. */
async function ties(h: Harness, entry: Entry): Promise<string[]> {
  const stored = await h.rpc<{ relationships: Tie[] }>('entities/get', ['character', entry.id])
  return stored.relationships.map((tie) => `${tie.role} -> ${tie.target}`)
}

/** The entry's rows as its file on disk holds them, and whether the file names an inverse at all. */
function storedFile(h: Harness, entry: Entry): { ties: string[]; mentionsInverse: boolean } {
  const project = join(h.workDir, 'Spec')
  const file = readdirSync(project, { recursive: true, encoding: 'utf8' })
    .find((path) => path.endsWith(`${entry.id}.json`) && !path.includes('.novalist'))
  if (!file) return { ties: [], mentionsInverse: false }
  const text = readFileSync(join(project, file), 'utf8')
  const stored = JSON.parse(text) as { relationships?: Tie[] }
  return {
    ties: (stored.relationships ?? []).map((tie) => `${tie.role} -> ${tie.target}`),
    mentionsInverse: /inverse/i.test(text)
  }
}

async function retype(page: Page, field: Locator, text: string): Promise<void> {
  await field.click()
  await field.press('ControlOrMeta+a')
  await page.keyboard.type(text)
}

test('changing the inverse box changes the row on the other entry instead of adding one', async () => {
  const h = await launchApp('nl-relationship-inverse-')
  try {
    const [anna, bram] = await cast(h, 'Anna', 'Bram')
    const page = h.page
    await openEntry(page, anna)

    // Typed with a slip, left, noticed, corrected - without leaving the entry.
    await page.locator('.codex-add-relationship').click()
    const row = page.locator('.entity-rel-row')
    await typeInto(page, row.locator('input').nth(0), 'Mentor')
    await typeInto(page, row.locator('input').nth(1), bram.name)
    await typeInto(page, row.locator('.codex-rel-inverse'), 'Sudent')
    await page.keyboard.press('Tab')
    await expect.poll(() => ties(h, bram)).toEqual([`Sudent -> ${anna.name}`])
    await retype(page, row.locator('.codex-rel-inverse'), 'Student')
    await page.keyboard.press('Tab')
    await expect.poll(() => ties(h, bram)).toEqual([`Student -> ${anna.name}`])

    // And on coming back to it later, from what the box shows by then.
    await openEntry(page, bram)
    await expect.poll(() => rows(page)).toEqual([['Student', anna.name, 'Mentor']])
    await openEntry(page, anna)
    await expect.poll(() => rows(page)).toEqual([['Mentor', bram.name, 'Student']])
    await retype(page, row.locator('.codex-rel-inverse'), 'Apprentice')
    await openEntry(page, bram)
    await expect.poll(() => rows(page)).toEqual([['Apprentice', anna.name, 'Mentor']])
    expect(await ties(h, anna)).toEqual([`Mentor -> ${bram.name}`])

    // Emptying the box takes nothing away from the other entry.
    await openEntry(page, anna)
    await expect.poll(() => rows(page)).toEqual([['Mentor', bram.name, 'Apprentice']])
    await row.locator('.codex-rel-inverse').click()
    await row.locator('.codex-rel-inverse').press('ControlOrMeta+a')
    await page.keyboard.press('Delete')
    await expect(row.locator('.codex-rel-inverse')).toHaveValue('')
    await openEntry(page, bram)
    await expect.poll(() => rows(page)).toEqual([['Apprentice', anna.name, 'Mentor']])
    expect(await ties(h, bram)).toEqual([`Apprentice -> ${anna.name}`])
  } finally {
    await h.close()
  }
})

test('a first name and a list reach the entries the graph draws them to, and a shared name reaches nobody', async () => {
  const h = await launchApp('nl-relationship-inverse-')
  try {
    const [anna, bram, cole, dana, eveHart, eveLane] = await cast(h, 'Anna', 'Bram', 'Cole', 'Dana', 'Eve', 'Eve')
    await h.rpc('entities/update', ['character', bram.id, { surname: 'Stone' }])
    await h.rpc('entities/update', ['character', eveHart.id, { surname: 'Hart' }])
    await h.rpc('entities/update', ['character', eveLane.id, { surname: 'Lane' }])
    const page = h.page
    await openEntry(page, anna)

    const row = page.locator('.entity-rel-row')
    const fill = async (at: number, role: string, target: string, inverse: string): Promise<void> => {
      await page.locator('.codex-add-relationship').click()
      await typeInto(page, row.nth(at).locator('input').nth(0), role)
      await typeInto(page, row.nth(at).locator('input').nth(1), target)
      await typeInto(page, row.nth(at).locator('.codex-rel-inverse'), inverse)
    }
    await fill(0, 'Mentor', 'Bram', 'Student')
    await fill(1, 'Captain', 'Cole, Dana', 'Crew')
    await fill(2, 'Rival', 'Eve', 'Nemesis')

    await page.locator('.mode-rail-item[data-mode="plan"]').click()
    await page.locator('.mode-panel-row[data-view="relationships"]').click()
    const drawn = (): Promise<string[]> =>
      page.locator('.relationships-edgelabel').allTextContents()
        .then((labels) => labels.map((label) => label.split(' / ').sort().join(' / ')).sort())
    await expect.poll(drawn).toEqual(['Mentor / Student'])
    // A role three entries share is drawn as a box around them rather than as
    // lines. "Crew" is only shared because both entries in the list got it.
    const boxed = (): Promise<string[]> =>
      page.locator('.relationships-familylabel').allTextContents().then((labels) => labels.sort())
    await expect.poll(boxed).toEqual(['Captain', 'Crew'])

    expect(await ties(h, bram)).toEqual([`Student -> ${anna.name}`])
    expect(await ties(h, cole)).toEqual([`Crew -> ${anna.name}`])
    expect(await ties(h, dana)).toEqual([`Crew -> ${anna.name}`])
    // Two people are called Eve. Writing it on one of them would be a guess.
    expect(await ties(h, eveHart)).toEqual([])
    expect(await ties(h, eveLane)).toEqual([])

    await page.locator('.mode-rail-item[data-mode="world"]').click()
    await openEntry(page, { id: bram.id, name: 'Bram Stone' })
    await expect.poll(() => rows(page)).toEqual([['Student', anna.name, 'Mentor']])
    await openEntry(page, anna)
    await expect.poll(() => rows(page)).toEqual([
      ['Mentor', 'Bram', 'Student'],
      ['Captain', 'Cole, Dana', 'Crew'],
      ['Rival', 'Eve', '']
    ])
  } finally {
    await h.close()
  }
})

test('the reporter\'s steps: three boxes filled, the entry left, and the inverse is there on coming back', async () => {
  const h = await launchApp('nl-relationship-inverse-')
  try {
    const [anna, bram] = await cast(h, 'Anna', 'Bram')
    const page = h.page
    await openEntry(page, anna)

    await page.locator('.codex-add-relationship').click()
    const row = page.locator('.entity-rel-row')
    await typeInto(page, row.locator('input').nth(0), 'Father')
    await typeInto(page, row.locator('input').nth(1), bram.name)
    await typeInto(page, row.locator('.codex-rel-inverse'), 'Son')
    // Left with the caret still in the third box, as the Go menu leaves it.
    await h.app.evaluate(({ BrowserWindow }) => {
      BrowserWindow.getAllWindows()[0].webContents.send('novalist:menu-command', 'nav.relationships')
    })
    await expect(page.locator('.relationships-viewport')).toBeVisible()
    // A parent and child are drawn as a family, joined by lines with no label.
    await expect(page.locator('.relationships-node-group')).toHaveCount(2)
    await expect.poll(() => page.locator('.relationships-edge').count()).toBeGreaterThan(0)
    await page.screenshot({ path: test.info().outputPath('graph.png') })

    await openEntry(page, bram)
    await expect.poll(() => rows(page)).toEqual([['Son', anna.name, 'Father']])
    await openEntry(page, anna)
    await expect.poll(() => rows(page)).toEqual([['Father', bram.name, 'Son']])
    await row.screenshot({ path: test.info().outputPath('anna-row.png') })
    expect(await ties(h, anna)).toEqual([`Father -> ${bram.name}`])
    expect(await ties(h, bram)).toEqual([`Son -> ${anna.name}`])
    // The files hold exactly the two rows, and Anna's carries no inverse of its own.
    expect(storedFile(h, anna)).toEqual({ ties: [`Father -> ${bram.name}`], mentionsInverse: false })
    expect(storedFile(h, bram)).toEqual({ ties: [`Son -> ${anna.name}`], mentionsInverse: false })
  } finally {
    await h.close()
  }
})

test('a role or target changed after the box was filled leaves the first entry\'s row as it was', async () => {
  const h = await launchApp('nl-relationship-inverse-')
  try {
    const [anna, bram, cole] = await cast(h, 'Anna', 'Bram', 'Cole')
    await h.rpc('entities/setRelationships', [
      anna.id, [{ role: 'Mentor', target: bram.name, inverseRole: 'Student' }], 'character'
    ])
    const page = h.page
    await openEntry(page, anna)
    await expect.poll(() => rows(page)).toEqual([['Mentor', bram.name, 'Student']])
    const row = page.locator('.entity-rel-row')

    // A new role with the box untouched asks nothing new of Bram.
    await retype(page, row.locator('input').nth(0), 'Teacher')
    await page.keyboard.press('Tab')
    await expect.poll(() => ties(h, anna)).toEqual([`Teacher -> ${bram.name}`])
    expect(await ties(h, bram)).toEqual([`Student -> ${anna.name}`])

    // Aimed at Cole, the row writes what its box says on Cole, and Bram keeps
    // his own row: nothing is taken away from an entry for being left.
    await retype(page, row.locator('input').nth(1), cole.name)
    await page.keyboard.press('Tab')
    await expect.poll(() => ties(h, cole)).toEqual([`Student -> ${anna.name}`])
    expect(await ties(h, bram)).toEqual([`Student -> ${anna.name}`])
    expect(await ties(h, anna)).toEqual([`Teacher -> ${cole.name}`])
    await expect.poll(() => rows(page)).toEqual([['Teacher', cole.name, 'Student']])
  } finally {
    await h.close()
  }
})

test('the inverse box is filled again when the Codex comes back to an entry another edit has saved since', async () => {
  const h = await launchApp('nl-relationship-inverse-')
  try {
    const [anna, bram] = await cast(h, 'Anna', 'Bram')
    await h.rpc('entities/setRelationships', [
      anna.id, [{ role: 'Mentor', target: bram.name, inverseRole: 'Student' }], 'character'
    ])
    const page = h.page
    await openEntry(page, anna)
    await expect.poll(() => rows(page)).toEqual([['Mentor', bram.name, 'Student']])

    // Any other save replaces the record the Codex holds, and that record is
    // what it has when the view is opened again. What the other entry holds
    // back is not in it, and never was: it is asked for each time.
    await page.evaluate(() => window.novalistStores.codex.getState().updateField('age', '41'))
    await page.locator('.mode-rail-item[data-mode="plan"]').click()
    await expect(page.locator('.entity-rel-row')).toHaveCount(0)
    await page.locator('.mode-rail-item[data-mode="world"]').click()
    await selectCodexTab(page, 'relationships')
    await expect.poll(() => rows(page)).toEqual([['Mentor', bram.name, 'Student']])
  } finally {
    await h.close()
  }
})
