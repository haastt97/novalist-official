import { test, expect, type Page } from '@playwright/test'
import { dismissTour, launchApp, seedBook, type Harness } from './harness'

/**
 * The Settings button is a toggle: pressed while Settings is in front, it takes
 * the writer back to the view they opened it from, exactly as the header's Back
 * link does. It used to reopen Settings on top of itself and forget where the
 * writer had come from, so the Back link vanished (#106).
 */

const view = (page: Page): Promise<string> =>
  page.evaluate(() => window.novalistStores.shell.getState().mainView)

const settingsButton = (page: Page) => page.locator('.mode-rail-settings')
const back = (page: Page) => page.locator('.settings-origin')
const section = (page: Page) => page.locator('.settings-section-surface')

async function start(prefix: string): Promise<Harness> {
  const h = await launchApp(prefix)
  await seedBook(h, { One: ['A'] })
  await dismissTour(h.page)
  await h.page.evaluate(() => window.novalistStores.shell.getState().setMainView('codex'))
  await expect(h.page.locator('.codex-tabs')).toBeVisible()
  return h
}

test('pressing Settings while Settings is showing returns to the view it was opened from', async () => {
  const h = await start('nl-settings-toggle-')
  try {
    await settingsButton(h.page).click()
    await expect(h.page.locator('.settings-view')).toBeVisible()
    await expect(back(h.page)).toBeVisible()

    await settingsButton(h.page).click()
    await expect(h.page.locator('.codex-tabs')).toBeVisible()
    expect(await view(h.page)).toBe('codex')
    await expect(h.page.locator('.settings-view')).toHaveCount(0)

    // The round trip leaves nothing behind: the next visit has its own way back.
    await h.page.evaluate(() => window.novalistStores.shell.getState().setMainView('timeline'))
    await settingsButton(h.page).click()
    await expect(back(h.page)).toBeVisible()
    await back(h.page).click()
    await expect.poll(() => view(h.page)).toBe('timeline')

    // The menu bar, a hotkey and the command palette all run this one command,
    // so they toggle the same way the button does.
    const menu = (): Promise<void> =>
      h.page.evaluate(() => window.postMessage({ novalist: 'menu-command', command: 'nav.settings' }, '*'))
    await menu()
    await expect(h.page.locator('.settings-view')).toBeVisible()
    await menu()
    await expect.poll(() => view(h.page)).toBe('timeline')
  } finally {
    await h.close()
  }
})

test('a section requested while Settings is showing keeps the way back', async () => {
  const h = await start('nl-settings-toggle-section-')
  try {
    await settingsButton(h.page).click()
    await expect(back(h.page)).toBeVisible()

    // A link from another part of the app, a route and a search: none of them
    // is the plain Settings gesture, so none of them leaves Settings.
    await h.page.evaluate(() => window.novalistStores.shell.getState().openSettings('editor'))
    await expect(section(h.page)).toHaveAttribute('data-settings-section', 'editor')
    await expect(back(h.page)).toBeVisible()

    await h.page.evaluate(() =>
      window.novalistStores.shell.getState().openSettings('settings/appearance/interface-scale')
    )
    await expect(section(h.page)).toHaveAttribute('data-settings-section', 'appearance')
    await expect(back(h.page)).toBeVisible()

    await h.page.evaluate(() => window.novalistStores.shell.getState().openSettings('letter spacing'))
    await expect(h.page.locator('.settings-search')).toHaveValue('letter spacing')
    await expect(back(h.page)).toBeVisible()
    expect(await view(h.page)).toBe('settings')

    await settingsButton(h.page).click()
    await expect.poll(() => view(h.page)).toBe('codex')
  } finally {
    await h.close()
  }
})

test('with nowhere to go back to, pressing Settings again changes nothing', async () => {
  const h = await start('nl-settings-toggle-nowhere-')
  try {
    // A pane retargeted to Settings was not opened from anywhere.
    await h.page.evaluate(() => {
      const shell = window.novalistStores.shell.getState()
      shell.setPaneView(shell.activePaneId, 'settings')
    })
    await expect(h.page.locator('.settings-view')).toBeVisible()
    await expect(back(h.page)).toHaveCount(0)
    await h.page.locator('.settings-nav-item').nth(1).click()
    const before = await section(h.page).getAttribute('data-settings-section')

    await settingsButton(h.page).click()
    await expect(h.page.locator('.settings-view')).toBeVisible()
    expect(await view(h.page)).toBe('settings')
    await expect(section(h.page)).toHaveAttribute('data-settings-section', before!)
    await expect(back(h.page)).toHaveCount(0)

    // And the next ordinary visit still gets its Back link.
    await h.page.evaluate(() => window.novalistStores.shell.getState().setMainView('codex'))
    await settingsButton(h.page).click()
    await expect(back(h.page)).toBeVisible()
  } finally {
    await h.close()
  }
})

test('leaving through the Settings button asks about unsaved edits, and staying keeps the way back', async () => {
  const h = await start('nl-settings-toggle-guard-')
  try {
    await settingsButton(h.page).click()
    await expect(back(h.page)).toBeVisible()
    // What a split window holds when the other pane has an unsaved thread open.
    await h.page.evaluate(() => {
      const state = window as unknown as { unsaved: boolean }
      state.unsaved = true
      window.novalistStores.shell.getState().registerUnsavedGuard({
        id: 'spec', label: 'Thread', isDirty: () => state.unsaved, save: async () => { state.unsaved = false }
      })
    })
    const prompt = h.page.locator('.dialog-card[role="dialog"]')
    const pending = (): Promise<boolean> =>
      h.page.evaluate(() => window.novalistStores.shell.getState().pendingLeave !== null)

    for (const leave of [settingsButton(h.page), back(h.page)]) {
      await leave.click()
      await expect.poll(pending).toBe(true)
      await prompt.locator('.dialog-button').first().click()
      await expect.poll(pending).toBe(false)
      expect(await view(h.page)).toBe('settings')
      await expect(back(h.page)).toBeVisible()
    }

    await settingsButton(h.page).click()
    await expect.poll(pending).toBe(true)
    await prompt.locator('.dialog-button.danger').click()
    await expect.poll(() => view(h.page)).toBe('codex')
  } finally {
    await h.close()
  }
})
