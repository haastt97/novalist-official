import { expect, test } from '@playwright/test'
import { dismissTour, launchApp, resizeWindow, seedBook, shapeOf, state } from './harness'

test('preview a payoff move, cancel, refresh after an edit, apply and undo', async () => {
  const h = await launchApp('nl-preview-move-')
  try {
    const { page } = h
    const original = { Voyage: ['May 6', 'The sealed letter', 'The crossing', 'Port'] }
    const { chapters: [{ guid, scenes: [first, setup, payoff, last] }] } = await seedBook(h, original)
    await dismissTour(page)
    await resizeWindow(h, 1440, 900)
    await h.rpc('project/setSceneDateRange', [guid, first.id, '2030-05-06', '', ''])
    await h.rpc('project/setSceneDateRange', [guid, setup.id, '2030-05-10', '', ''])
    await h.rpc('scenes/setRelativeTime', [guid, payoff.id, 2, 'Days'])
    await h.rpc('scenes/setCast', [guid, last.id, Array.from({ length: 10 }, (_, i) => 'missing-' + i), null])
    await h.rpc('promises/save', [setup.id, null, 'Lost letter', payoff.id])
    // Undo starts asynchronously. Wait for the renderer to install the new
    // manuscript order before requesting a report tied to its workspace epoch.
    const waitForOrder = async (second: string): Promise<void> => {
      await page.waitForFunction(id => {
        const project = window.novalistStores.project.getState()
        return project.chapters[0]?.scenes[1]?.id === id && !project.changingSceneStructure && !project.workspaceBusy
      }, second)
    }
    const report = async () => (await h.rpc<{ state: string }[]>('promises/report'))[0].state
    await page.evaluate(() => window.novalistStores.shell.getState().setMainView('structure'))
    const dialog = page.getByRole('dialog', { name: 'Move', exact: true })
    const review = async (): Promise<void> => {
      await page.locator('.structure-scene').filter({ hasText: 'The crossing' }).getByRole('button', { name: 'Move', exact: true }).click()
      await dialog.getByLabel('Destination').selectOption({ label: 'Voyage / The sealed letter' })
      await dialog.getByRole('button', { name: 'Preview move' }).click()
      await expect(dialog.locator('details')).toHaveCount(2)
      const warning = dialog.locator('details').filter({ hasText: 'Lost letter' })
      await warning.locator('summary').click()
      await expect(warning.locator('article')).toHaveCount(2)
      await expect(dialog).toContainText('May 6')
      await expect(dialog).not.toContainText('missing-')
      await expect(dialog.locator('details').filter({ hasText: 'Story date' })).toContainText('12')
      await expect(dialog.locator('details').filter({ hasText: 'Story date' })).toContainText('08')
      expect(await report()).toBe('Kept')
    }
    await review()
    await page.screenshot({ path: test.info().outputPath('preview.png') })
    await dialog.getByRole('button', { name: 'Cancel' }).click()
    expect(shapeOf(await state(h))).toEqual(original)
    await review()
    await h.rpc('project/setSceneDateRange', [guid, first.id, '2030-05-05', '', ''])
    const apply = dialog.getByRole('button', { name: 'Move', exact: true })
    await apply.click()
    await expect(dialog.getByRole('alert')).toContainText('manuscript changed')
    expect(await report()).toBe('Kept')
    await apply.click()
    await expect(page.locator('.structure-board')).toHaveAttribute('aria-busy', 'false')
    await waitForOrder(payoff.id)
    await expect.poll(report).toBe('OutOfOrder')
    await page.locator('.planning-view').getByRole('button', { name: 'Undo', exact: true }).click()
    await expect(page.locator('.structure-board')).toHaveAttribute('aria-busy', 'false')
    await waitForOrder(setup.id)
    await expect.poll(report).toBe('Kept')
    expect(shapeOf(await state(h))).toEqual(original)
  } finally {
    await h.close()
  }
})

test('two destinations with the same title are distinguishable', async () => {
  const h = await launchApp('nl-preview-duplicate-')
  try {
    await seedBook(h, { Arrival: ['Gate', 'Gate', 'Return'] })
    await dismissTour(h.page)
    await h.page.evaluate(() => window.novalistStores.shell.getState().setMainView('structure'))
    await h.page.locator('.structure-scene').filter({ hasText: 'Return' }).getByRole('button', { name: 'Move', exact: true }).click()
    const options = h.page.getByLabel('Destination').locator('option').filter({ hasText: 'Gate' })
    await expect(options).toHaveCount(2)
    expect(new Set(await options.allTextContents()).size).toBe(2)
    await h.page.getByRole('dialog', { name: 'Move', exact: true }).getByRole('button', { name: 'Cancel', exact: true }).click()
  } finally {
    await h.close()
  }
})

test('a backlink crossing the move shows both scenes and the author’s reason', async () => {
  const h = await launchApp('nl-preview-link-')
  try {
    const { page } = h
    const { chapters: [chapter] } = await seedBook(h, { Coast: ['Clue', 'Answer'] })
    await dismissTour(page)
    const [clue, answer] = chapter.scenes
    await h.rpc('links/add', [chapter.guid, clue.id, 'scene', answer.id, 'Explained at the landing'])
    await page.evaluate(() => window.novalistStores.shell.getState().setMainView('structure'))
    await page.locator('.structure-scene').filter({ hasText: 'Answer' }).getByRole('button', { name: 'Move', exact: true }).click()
    const dialog = page.getByRole('dialog', { name: 'Move', exact: true })
    await dialog.getByLabel('Destination').selectOption({ label: 'Coast / Clue' })
    await dialog.getByRole('button', { name: 'Preview move' }).click()
    const row = dialog.locator('details').filter({ hasText: 'Linked scene order' })
    await expect(row).toContainText('Explained at the landing')
    await expect(row).toContainText('Before · Answer → After · Answer')
    await row.locator('summary').click()
    await expect(row.locator('article')).toHaveCount(2)
    await dialog.getByRole('button', { name: 'Cancel', exact: true }).click()
  } finally { await h.close() }
})
