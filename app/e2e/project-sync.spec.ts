import { expect, test } from '@playwright/test'
import { mkdir, readdir } from 'node:fs/promises'
import { join } from 'node:path'
import { dismissTour, launchApp, seedBook, type Harness } from './harness'

async function chooseFolder(app: Harness, path: string): Promise<void> {
  await app.app.evaluate(({ dialog }, folder) => {
    dialog.showOpenDialog = async () => ({ canceled: false, filePaths: [folder] })
  }, path)
}

// Simulate the Google account boundary while exercising the packaged folder
// engine underneath. The backend storage tests cover the real provider protocol.
async function simulateGoogleDrive(app: Harness, localStorageFolder: string): Promise<void> {
  await app.page.evaluate(storage => {
    const request = window.novalistRpc.request.bind(window.novalistRpc)
    const account = { id: 'drive-user', email: 'writer@example.test' }
    let connected = false
    window.novalistRpc.request = async <T,>(
      method: string, params?: unknown, options?: { signal?: AbortSignal }
    ): Promise<T> => {
      if (method === 'projectSync/cloudProviders')
        return { googleAvailable: true, googleAccount: connected ? account : null } as T
      if (method === 'projectSync/connectGoogle') {
        connected = true
        return account as T
      }
      const args = Array.isArray(params) ? params : []
      if (method === 'projectSync/cloudProjects') {
        if (args[0] !== 'google-drive-account' || args[1] !== account.id) throw new Error('Expected the displayed Google Drive account')
        return [{ id: 'remote-folder-id', name: 'Project sync novel' }] as T
      }
      if (method === 'projectSync/enable' && args[0] === 'google-drive-account') {
        if (args[3] !== account.id) throw new Error('Expected the displayed Google Drive account')
        if (args[1] !== null) throw new Error('Google Drive setup must not receive a local folder')
        return request<T>(method, ['folder', storage, null], options)
      }
      if (method === 'projectSync/join' && args[0] === 'google-drive-account') {
        if (args[4] !== account.id) throw new Error('Expected the displayed Google Drive account')
        if (args[1] !== 'remote-folder-id') throw new Error('Expected the selected remote folder ID')
        return request<T>(method, ['folder', storage, null, args[3]], options)
      }
      return request<T>(method, params, options)
    }
  }, localStorageFolder)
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
    const cloud = join(owner.workDir, 'Cloud files')
    await mkdir(cloud)
    await simulateGoogleDrive(owner, cloud)
    await owner.page.evaluate(() => window.novalistStores.shell.getState().openSettings('backups'))
    await owner.page.getByRole('button', { name: 'Google Drive', exact: true }).click()
    const hostPanel = owner.page.getByRole('group', { name: 'Project sync', exact: true })
    await expect(hostPanel.getByText('Novalist uses your Google account email to identify the connection', { exact: false })).toBeVisible()
    await hostPanel.getByRole('button', { name: 'Connect Google Drive', exact: true }).click()
    await expect(hostPanel.getByText('Connected as writer@example.test')).toBeVisible()
    await hostPanel.getByRole('button', { name: 'Set up sync', exact: true }).click()
    await expect(hostPanel.getByRole('status')).toHaveText('Saved to sync storage.')
    const folders = await readdir(cloud)
    expect(folders).toHaveLength(1)
    const storage = join(cloud, folders[0])
    expect((await readdir(storage)).filter(name => name.endsWith('.nvsync'))).toHaveLength(1)

    await simulateGoogleDrive(guest, storage)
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
    await expect(storageMode.locator('option')).toHaveText(['My devices', 'Sync folder', 'Google Drive'])
    await storageMode.selectOption('google-drive-account')
    await guestPanel.getByRole('button', { name: 'Connect Google Drive', exact: true }).click()
    await guestPanel.getByRole('button', { name: 'Find synced projects', exact: true }).click()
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
