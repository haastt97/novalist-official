import { expect, test } from '@playwright/test'
import { cpSync } from 'node:fs'
import { join } from 'node:path'
import { mobileHost } from './mobileHarness'
import { copiedText, dismissTour, launchApp, seedBook, type Harness } from './harness'

async function chooseFolder(app: Harness, path: string): Promise<void> {
  await app.app.evaluate(({ dialog }, folder) => {
    dialog.showOpenDialog = async () => ({ canceled: false, filePaths: [folder] })
  }, path)
}

// Exercise the account UI using a second local profile as the transport double.
// The backend storage tests exercise Drive requests and account checks separately.
async function simulateGoogleDrive(app: Harness, pairingCode?: string): Promise<void> {
  await app.page.evaluate(code => {
    const request = window.novalistRpc.request.bind(window.novalistRpc)
    const account = { id: 'drive-user', email: 'writer@example.test' }
    let connected = false
    window.novalistRpc.request = async <T,>(
      method: string, params?: unknown, options?: { signal?: AbortSignal }
    ): Promise<T> => {
      if (method === 'projectSync/cloudProviders')
        return { googleAvailable: true, appleAvailable: false, googleAccount: connected ? account : null } as T
      if (method === 'projectSync/connectGoogle') {
        connected = true
        return account as T
      }
      const args = Array.isArray(params) ? params : []
      if (method === 'projectSync/cloudProjects') {
        if (args[0] !== 'google-drive-account' || args[1] !== account.id) throw new Error('Expected the displayed Google Drive account')
        return [{ id: 'remote-folder-id', name: 'Project sync novel' }, { id: 'older-folder-id', name: 'Project sync novel' }] as T
      }
      if (method === 'projectSync/enable' && args[0] === 'google-drive-account') {
        if (args[3] !== account.id) throw new Error('Expected the displayed Google Drive account')
        if (args[1] !== null) throw new Error('Google Drive setup must not receive a local folder')
        const [address] = await request<string[]>('projectSync/addresses')
        const result = await request<object>(method, ['devices', null, address], options)
        return { ...result, mode: 'google-drive-account' } as T
      }
      if (method === 'projectSync/join' && args[0] === 'google-drive-account') {
        if (args[4] !== account.id) throw new Error('Expected the displayed Google Drive account')
        if (args[1] !== 'remote-folder-id') throw new Error('Expected the selected remote folder ID')
        const result = await request<{ status: object }>(method, ['paired', null, code, args[3]], options)
        return { ...result, status: { ...result.status, mode: 'google-drive-account' } } as T
      }
      if (method === 'projectSync/run') {
        const result = await request<{ status: object }>(method, params, options)
        return { ...result, status: { ...result.status, mode: 'google-drive-account' } } as T
      }
      return request<T>(method, params, options)
    }
  }, pairingCode)
}

test('Backups connects Google Drive and opens a synced project by its cloud ID', async () => {
  const owner = await launchApp('novalist-sync-owner-')
  const guest = await launchApp('novalist-sync-guest-')
  try {
    const book = await seedBook(owner, { Opening: ['Arrival'] }, 'Project sync novel')
    const chapter = book.chapters[0]
    const scene = chapter.scenes[0]
    await dismissTour(owner.page)
    await dismissTour(guest.page)
    await simulateGoogleDrive(owner)
    await owner.page.evaluate(() => window.novalistStores.shell.getState().openSettings('backups'))
    if (process.platform !== 'darwin') await expect(owner.page.getByRole('button', { name: 'iCloud Drive', exact: true })).toHaveCount(0)
    await owner.page.getByRole('button', { name: 'Google Drive', exact: true }).click()
    const hostPanel = owner.page.getByRole('group', { name: 'Project sync', exact: true })
    await hostPanel.getByRole('button', { name: 'Connect Google Drive', exact: true }).click()
    await expect(hostPanel.getByText('Connected as writer@example.test')).toBeVisible()
    await hostPanel.getByRole('button', { name: 'Set up sync', exact: true }).click()
    await expect(hostPanel.getByRole('status')).toHaveText('Saved to sync storage.')
    const pairing = await owner.rpc<string>('projectSync/pairingCode')
    await simulateGoogleDrive(guest, pairing)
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
    const storageMode = guestPanel.getByLabel('Sync storage')
    if (process.platform !== 'darwin') await expect(storageMode.locator('option[value="icloud-account"]')).toHaveCount(0)
    await storageMode.selectOption('google-drive-account')
    await guestPanel.getByRole('button', { name: 'Connect Google Drive', exact: true }).click()
    await guestPanel.getByRole('button', { name: 'Find synced projects', exact: true }).click()
    await expect(guestPanel.getByRole('option', { name: 'Project sync novel · older-folder-id' })).toHaveCount(1)
    await expect(guestPanel.getByRole('option', { name: 'Project sync novel · remote-folder-id' })).toHaveCount(1)
    await guestPanel.getByLabel('Cloud project').selectOption('remote-folder-id')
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
    await expect(guestPanel.getByRole('status')).toHaveText('Up to date with the sync storage.')
    await guest.page.evaluate(() => window.dispatchEvent(new Event('release-test-sync-status')))
    await expect(guest.page.locator('html')).toHaveAttribute('data-test-sync-status', 'released')
    await expect(guestPanel.getByRole('status')).toHaveText('Up to date with the sync storage.')
    expect(await guest.page.evaluate(() => window.novalistStores.project.getState().workspaceEpoch)).toBe(epoch)

    const edited = 'The first device added a paragraph.'
    await owner.rpc('scenes/write', [chapter.guid, scene.id, '<p>' + edited + '</p>', edited])
    await hostPanel.getByRole('button', { name: 'Sync now', exact: true }).click()
    await expect(hostPanel.getByRole('status')).toHaveText('Saved to sync storage.')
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

test('iPad opens the selected iCloud Drive project in a local working folder', async ({ page }) => {
  const guest = await mobileHost(page, 'tablet', 'darwin')
  try {
    // Stage the downloaded copy in the tablet's private test root. The cloud
    // contract is simulated, but the real backend must open the chosen folder.
    await page.evaluate(async root => {
      await window.novalistRpc.request('project/create', [root, 'Island novel', 'Book'])
      await window.novalistRpc.request('project/createChapter', ['Harbour'])
      await window.novalistStores.project.getState().closeProject()
    }, guest.root)
    const destination = join(guest.root, 'Island copy')
    cpSync(join(guest.root, 'Island novel'), destination, { recursive: true })
    await page.evaluate(() => {
      const folder = 'Island novel (ad123456 Novalist Sync)'
      const request = window.novalistRpc.request.bind(window.novalistRpc)
      let joined = false
      window.novalistRpc.request = async <T,>(
        method: string, params?: unknown, options?: { signal?: AbortSignal }
      ): Promise<T> => {
        const args = Array.isArray(params) ? params : []
        if (method === 'projectSync/cloudProviders')
          return { googleAvailable: false, appleAvailable: true } as T
        if (method === 'projectSync/cloudProjects') {
          if (args[0] !== 'icloud-account' || args[1] !== null) throw new Error('Expected the device Apple Account')
          return [{ id: folder, name: 'Island novel' }] as T
        }
        if (method === 'projectSync/join') {
          if (args[0] !== 'icloud-account' || args[1] !== folder || args[2] !== null || args[4] !== null)
            throw new Error('Expected the selected iCloud folder without pairing or Google credentials')
          const project = await request('project/open', [args[3]], options)
          joined = true
          return { project, status: { mode: 'icloud-account', state: 'downloaded', folder: 'Island novel' } } as T
        }
        if (method === 'projectSync/status' && joined)
          return { mode: 'icloud-account', state: 'ready', folder: 'Island novel' } as T
        return request<T>(method, params, options)
      }
    })
    await dismissTour(page)
    await page.getByRole('button', { name: 'Project sync', exact: true }).click()
    const panel = page.getByRole('dialog', { name: 'Project sync', exact: true })
    await panel.getByLabel('Sync storage').selectOption({ label: 'iCloud Drive' })
    await expect(panel.getByText('Novalist uses the Apple Account', { exact: false })).toBeVisible()
    await panel.getByRole('button', { name: 'Find synced projects' }).click()
    const open = panel.getByRole('button', { name: 'Open synced project' })
    await expect(panel.getByLabel('Cloud project')).toBeVisible()
    await expect(open).toBeDisabled()
    await panel.getByLabel('Cloud project').selectOption({ label: 'Island novel' })
    await panel.getByLabel('Local project folder name').fill('Island copy')
    await open.click()
    await expect(panel.getByRole('status')).toHaveText('Synced to this device.')
    await expect(panel.getByText('Island novel', { exact: true })).toBeVisible()
    await expect.poll(() => page.evaluate(() => window.novalistStores.project.getState().projectPath))
      .toBe(destination)
    expect(await page.evaluate(() => window.novalistStores.project.getState().chapters[0]?.title)).toBe('Harbour')

    await dismissTour(page)
    await panel.getByRole('button', { name: 'Close', exact: true }).click()
    await page.evaluate(() => window.novalistStores.shell.getState().openSettings('backups'))
    await page.getByRole('button', { name: 'iCloud Drive', exact: true }).click()
    const settings = page.getByRole('group', { name: 'Project sync', exact: true })
    await expect(settings.getByText('Island novel', { exact: true })).toBeVisible()
    await expect(settings.getByRole('button', { name: 'Sync now' })).toBeVisible()
  } finally {
    await guest.close()
  }
})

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
    await expect(hostPanel.getByLabel('Sync storage')).toHaveValue('devices')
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
    await expect(guestPanel.getByLabel('Sync storage')).toHaveValue('devices')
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

test('review preserves independent scenes and requires decisions on overlaps, deletions and structure', async () => {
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
    await expect(host.getByText(/Device [a-f0-9]{8} ·/)).toBeVisible()
    await host.getByRole('button', { name: 'Review scene changes' }).click()
    await expect(host.getByRole('button', { name: 'Add a device', exact: true })).toHaveCount(0)
    const apply = host.getByRole('button', { name: 'Apply reviewed scenes' })
    await expect(apply).toBeDisabled()
    await expect(host.getByText('I waited.')).toBeVisible()
    await expect(host.getByText('A whispered greeting.')).toBeVisible()
    const overlap = host.getByRole('group', { name: /Opening.*Leave/ })
    await expect(overlap.getByText('I left first.')).toBeVisible()
    await expect(overlap.getByText('We left together.')).toBeVisible()
    await host.screenshot({ path: test.info().outputPath('sync-review.png') })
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

    // A later edit conflicts with a deletion. The review itself must not
    // discard the edited copy or offer a one-click whole-project replacement.
    await write(owner, leave.id, 'Keep this ending.')
    await guest.rpc('project/deleteScene', [chapter.guid, leave.id])
    await other.getByRole('button', { name: 'Sync now', exact: true }).click()
    await expect(other.getByRole('status')).toHaveText('Saved for paired devices.')
    await host.getByRole('button', { name: 'Sync now', exact: true }).click()
    const review = host.getByRole('button', { name: 'Review scene changes' })
    await expect(review).toBeVisible()
    const whole = host.getByText('Choose one whole project')
    await expect(whole).toHaveCount(0)
    await review.click()
    await expect(host.getByRole('alert')).toContainText('deleted or moved')
    await expect(host.getByRole('alert')).toContainText('Missing in the other copy')
    await expect(host.getByRole('alert')).toContainText('Leave · ' + leave.id)
    await expect(apply).toHaveCount(0)
    await whole.click()
    const confirm = host.getByRole('checkbox', { name: /including its deletions and structural changes/ })
    const keepLocal = host.getByRole('button', { name: 'Keep this device’s version' })
    await expect(keepLocal).toBeDisabled()
    await expect(host.getByRole('button', { name: 'Use the other version' })).toBeDisabled()
    await confirm.check()
    await expect(keepLocal).toBeEnabled()
    await write(owner, talk.id, 'Changed after review.')
    await keepLocal.click()
    await expect(host.getByRole('alert')).toContainText('changed since the review')
    await expect(whole).toHaveCount(0)
    expect((await owner.rpc<{ html: string }>('scenes/read', [chapter.guid, talk.id])).html).toContain('Changed after review.')
    await review.click()
    await whole.click()
    await expect(confirm).not.toBeChecked()
    expect((await owner.rpc<{ html: string }>('scenes/read', [chapter.guid, leave.id])).html).toContain('Keep this ending.')
    await confirm.check()
    await keepLocal.click()
    await expect(host.getByRole('status')).toHaveText('Saved for paired devices.')
    await other.getByRole('button', { name: 'Sync now', exact: true }).click()
    await expect(other.getByRole('status')).toHaveText('Synced to this device.')
    expect((await guest.rpc<{ html: string }>('scenes/read', [chapter.guid, leave.id])).html).toContain('Keep this ending.')

    // An incompatible structure requires the same confirmation. Keeping the
    // other copy must retain the previous working project for recovery.
    await write(owner, arrive.id, 'Save this in recovery.')
    await guest.rpc('project/createScene', [chapter.guid, 'Epilogue'])
    await other.getByRole('button', { name: 'Sync now', exact: true }).click()
    await expect(other.getByRole('status')).toHaveText('Saved for paired devices.')
    await host.getByRole('button', { name: 'Sync now', exact: true }).click()
    await review.click()
    await expect(host.getByRole('alert')).toContainText('cannot be combined by scene')
    await whole.click()
    const useOther = host.getByRole('button', { name: 'Use the other version' })
    await expect(useOther).toBeDisabled()
    await confirm.check()
    await write(owner, arrive.id, 'A late change to keep in recovery.')
    await useOther.click()
    await expect(host.getByRole('alert')).toContainText('changed since the review')
    await expect(whole).toHaveCount(0)
    expect((await owner.rpc<{ html: string }>('scenes/read', [chapter.guid, arrive.id])).html).toContain('A late change')
    await review.click()
    await whole.click()
    await expect(useOther).toBeDisabled()
    await confirm.check()
    await useOther.click()
    await expect(host.getByRole('status')).toHaveText('Synced to this device.')
    await expect(host.getByText(/previous local version/)).toBeVisible()
    await expect.poll(() => owner.page.evaluate(() =>
      window.novalistStores.project.getState().chapters[0].scenes.map(scene => scene.title)
    )).toEqual(['Arrive', 'Talk', 'Leave', 'Epilogue'])
  } finally {
    await guest.close()
    await owner.close()
  }
})
