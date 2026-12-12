import { expect, test } from '@playwright/test'
import { copiedText, dismissTour, launchApp, seedBook, type Harness } from './harness'

async function chooseFolder(app: Harness, path: string): Promise<void> {
  await app.app.evaluate(({ dialog }, folder) => {
    dialog.showOpenDialog = async () => ({ canceled: false, filePaths: [folder] })
  }, path)
}

test('project sync exchanges changes between paired desktop profiles', async () => {
  const owner = await launchApp('novalist-sync-owner-')
  const guest = await launchApp('novalist-sync-guest-')
  try {
    const book = await seedBook(owner, { Opening: ['Arrival'] }, 'Project sync novel')
    const chapter = book.chapters[0]
    const scene = chapter.scenes[0]
    await dismissTour(owner.page)
    await dismissTour(guest.page)
    await owner.page.getByRole('button', { name: 'Project sync', exact: true }).click()
    const hostPanel = owner.page.getByRole('dialog', { name: 'Project sync', exact: true })
    await expect(hostPanel.getByLabel('Sync storage')).toHaveCount(0)
    await hostPanel.getByRole('button', { name: 'Set up sync', exact: true }).click()
    await expect(hostPanel.getByRole('status')).toHaveText('Saved for paired devices.')
    await hostPanel.getByRole('button', { name: 'Add a device', exact: true }).click()
    const code = await hostPanel.getByRole('textbox', { name: 'Pairing code', exact: true }).inputValue()

    await guest.page.evaluate(() => {
      const request = window.novalistRpc.request.bind(window.novalistRpc)
      const releaseStatus = new Promise<void>(resolve => {
        window.addEventListener('release-test-sync-status', () => resolve(), { once: true })
      })
      window.novalistRpc.request = async <T,>(
        method: string, params?: unknown, options?: { signal?: AbortSignal }
      ): Promise<T> => {
        if (method !== 'projectSync/status') return request<T>(method, params, options)
        window.novalistRpc.request = request
        const result = await request<T>(method, params, options)
        document.documentElement.dataset.testSyncStatus = 'held'
        await releaseStatus
        document.documentElement.dataset.testSyncStatus = 'released'
        return result
      }
    })
    await guest.page.getByRole('button', { name: 'Project sync', exact: true }).click()
    const guestPanel = guest.page.getByRole('dialog', { name: 'Project sync', exact: true })
    await expect(guestPanel.getByLabel('Sync storage')).toHaveCount(0)
    await guestPanel.getByLabel('Paste a pairing code').fill(code)
    await chooseFolder(guest, guest.workDir)
    await guestPanel.getByRole('button', { name: 'Choose parent folder', exact: true }).click()
    await guestPanel.getByRole('button', { name: 'Open synced project', exact: true }).click()
    await expect.poll(() => guest.page.evaluate(() => window.novalistStores.project.getState().projectName))
      .toBe('Project sync novel')
    await expect.poll(() => guest.page.evaluate(() => window.novalistStores.project.getState().chapters[0]?.title))
      .toBe('Opening')

    await expect(guestPanel.getByRole('button', { name: 'Sync now', exact: true })).toBeVisible()
    await expect(guest.page.locator('html')).toHaveAttribute('data-test-sync-status', 'held')
    const epoch = await guest.page.evaluate(() => window.novalistStores.project.getState().workspaceEpoch)
    await guestPanel.getByRole('button', { name: 'Sync now', exact: true }).click()
    await expect(guestPanel.getByRole('status')).toHaveText('Up to date.')
    await guest.page.evaluate(() => window.dispatchEvent(new Event('release-test-sync-status')))
    await expect(guest.page.locator('html')).toHaveAttribute('data-test-sync-status', 'released')
    await expect(guestPanel.getByRole('status')).toHaveText('Up to date.')
    expect(await guest.page.evaluate(() => window.novalistStores.project.getState().workspaceEpoch)).toBe(epoch)

    const edited = 'The first device added a paragraph.'
    await owner.rpc('scenes/write', [chapter.guid, scene.id, '<p>' + edited + '</p>', edited])
    await hostPanel.getByRole('button', { name: 'Sync now', exact: true }).click()
    await expect(hostPanel.getByRole('status')).toHaveText('Saved for paired devices.')
    await guestPanel.getByRole('button', { name: 'Sync now', exact: true }).click()
    await expect(guestPanel.getByRole('status')).toHaveText('Synced to this device.')
    await expect.poll(async () => (await guest.rpc<{ html: string }>('scenes/read', [chapter.guid, scene.id])).html)
      .toContain(edited)
    expect(await guest.page.evaluate(() => window.novalistStores.project.getState().workspaceEpoch)).toBe(epoch + 1)
  } finally {
    await guest.close()
    await owner.close()
  }
})

test('desktop pairing shows a QR and text code and accepts the pasted code without a camera', async () => {
  const owner = await launchApp('novalist-device-owner-')
  const guest = await launchApp('novalist-device-guest-')
  try {
    await seedBook(owner, { Opening: ['Arrival'] }, 'Paired novel')
    await dismissTour(owner.page)
    await dismissTour(guest.page)

    await guest.page.getByRole('button', { name: 'Project sync', exact: true }).click()
    const guestPanel = guest.page.getByRole('dialog', { name: 'Project sync', exact: true })
    await expect(guestPanel.getByLabel('Paste a pairing code')).toBeVisible()
    await expect(guestPanel.getByRole('button', { name: 'Scan QR code', exact: true })).toHaveCount(0)
    await expect(guestPanel.locator('video')).toHaveCount(0)

    await owner.page.getByRole('button', { name: 'Project sync', exact: true }).click()
    const ownerPanel = owner.page.getByRole('dialog', { name: 'Project sync', exact: true })
    await ownerPanel.getByRole('button', { name: 'Set up sync', exact: true }).click()
    await ownerPanel.getByRole('button', { name: 'Add a device', exact: true }).click()
    await expect(ownerPanel.getByRole('img', { name: 'Device pairing QR code' })).toBeVisible()
    const displayedCode = ownerPanel.getByRole('textbox', { name: 'Pairing code', exact: true })
    await expect(displayedCode).toBeVisible()
    await expect(displayedCode).not.toBeEditable()
    await ownerPanel.getByRole('button', { name: 'Copy pairing code', exact: true }).click()
    const code = await displayedCode.inputValue()
    expect(code.startsWith('novalist-sync:')).toBe(true)
    await expect.poll(async () => (await copiedText(owner)) === code).toBe(true)

    await guestPanel.getByLabel('Paste a pairing code').fill(code)
    await chooseFolder(guest, guest.workDir)
    await guestPanel.getByRole('button', { name: 'Choose parent folder', exact: true }).click()
    await guestPanel.getByRole('button', { name: 'Open synced project', exact: true }).click()
    await expect(guestPanel.getByRole('button', { name: 'Sync now', exact: true })).toBeVisible()
    await expect.poll(() => guest.page.evaluate(() => window.novalistStores.project.getState().projectName))
      .toBe('Paired novel')
    await guestPanel.getByRole('button', { name: 'Repair device connection', exact: true }).click()
    await expect(guestPanel.getByLabel('Paste a pairing code')).toBeVisible()
    await expect(guestPanel.getByRole('button', { name: 'Scan QR code', exact: true })).toHaveCount(0)
  } finally {
    await guest.close()
    await owner.close()
  }
})

test('review preserves independent scenes and requires a choice for an overlap', async () => {
  const owner = await launchApp('novalist-review-owner-')
  const guest = await launchApp('novalist-review-guest-')
  try {
    const book = await seedBook(owner, { Opening: ['Arrive', 'Talk', 'Leave'] }, 'Review novel')
    const chapter = book.chapters[0]
    const [arrive, talk, leave] = chapter.scenes
    await dismissTour(owner.page)
    await dismissTour(guest.page)
    for (const app of [owner, guest]) await app.page.getByRole('button', { name: 'Project sync', exact: true }).click()
    const host = owner.page.getByRole('dialog', { name: 'Project sync', exact: true })
    const other = guest.page.getByRole('dialog', { name: 'Project sync', exact: true })
    await host.getByRole('button', { name: 'Set up sync', exact: true }).click()
    await host.getByRole('button', { name: 'Add a device', exact: true }).click()
    const code = await host.getByRole('textbox', { name: 'Pairing code', exact: true }).inputValue()
    await other.getByLabel('Paste a pairing code').fill(code)
    await chooseFolder(guest, guest.workDir)
    await other.getByRole('button', { name: 'Choose parent folder', exact: true }).click()
    await other.getByRole('button', { name: 'Open synced project', exact: true }).click()
    await expect(other.getByRole('status')).toHaveText('Synced to this device.')

    const write = async (app: Harness, id: string, text: string): Promise<void> => {
      await app.rpc('scenes/write', [chapter.guid, id, '<p>' + text + '</p>', text])
    }
    await write(owner, arrive.id, 'I waited.')
    await write(guest, talk.id, 'A whispered greeting.')
    await write(owner, leave.id, 'I left first.')
    await write(guest, leave.id, 'We left together.')
    await other.getByRole('button', { name: 'Sync now', exact: true }).click()
    await expect(other.getByRole('status')).toHaveText('Saved for paired devices.')
    await host.getByRole('button', { name: 'Sync now', exact: true }).click()
    await host.getByRole('button', { name: 'Review scene changes' }).click()
    await expect(host.getByRole('button', { name: 'Add a device', exact: true })).toHaveCount(0)
    const apply = host.getByRole('button', { name: 'Apply reviewed scenes' })
    await expect(apply).toBeDisabled()
    await expect(host.getByText('I waited.')).toBeVisible()
    await expect(host.getByText('A whispered greeting.')).toBeVisible()
    const overlap = host.getByRole('group', { name: /Opening.*Leave/ })
    await expect(overlap.getByText('I left first.')).toBeVisible()
    await expect(overlap.getByText('We left together.')).toBeVisible()
    await overlap.getByRole('radio', { name: 'Use paired copy' }).check()
    await apply.click()
    await expect(host.getByRole('status')).toHaveText('Saved for paired devices.')
    await expect(host.getByText(/previous local version/)).toBeVisible()
    await expect(host.getByText(/cannot confirm delivery/)).toBeVisible()
    await other.getByRole('button', { name: 'Sync now', exact: true }).click()
    await expect(other.getByRole('status')).toHaveText('Synced to this device.')
    for (const app of [owner, guest]) {
      for (const [index, text] of ['I waited.', 'A whispered greeting.', 'We left together.'].entries()) {
        const saved = await app.rpc<{ html: string }>('scenes/read', [chapter.guid, chapter.scenes[index].id])
        expect(saved.html).toContain(text)
      }
    }
  } finally {
    await guest.close()
    await owner.close()
  }
})
