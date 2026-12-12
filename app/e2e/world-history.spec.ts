import { createHash } from 'node:crypto'
import { mkdir, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { dismissTour, launchApp, resizeWindow, seedBook } from './harness'

test('world history follows a flashback without spoiling character knowledge or changing the pin', async ({}, info) => {
  const h = await launchApp('nl-world-history-')
  try {
    const { page } = h
    const { chapters: [chapter] } = await seedBook(h, { Port: ['Closure', 'News', 'Memory', 'Undated'] })
    await dismissTour(page)
    await resizeWindow(h, 1580, 970)
    const [closure, news, memory, undated] = chapter.scenes
    const harbour = await h.rpc<{ id: string }>('entities/create', ['location', 'Harbour'])
    const rae = await h.rpc<{ id: string }>('entities/create', ['character', 'Rae'])
    const text = '<p>Rae reads the closure notice.</p>'
    await h.rpc('scenes/write', [chapter.guid, news.id, text, 'Rae reads the closure notice.'])
    const { html } = await h.rpc<{ html: string }>('scenes/read', [chapter.guid, news.id])
    const folder = join(h.workDir, 'Spec', '.novalist', 'analysis')
    await mkdir(folder, { recursive: true })
    await writeFile(join(folder, news.id + '.json'), JSON.stringify({
      schemaVersion: 1, sceneId: news.id, sceneContentHash: createHash('sha256').update(html).digest('hex').toUpperCase(),
      characters: [{ characterId: rae.id, presence: 'present', learned: ['Harbour closed'] }]
    }))
    await h.rpc('project/setSceneDateRange', [chapter.guid, closure.id, '2040-05-12', '', ''])
    await h.rpc('scenes/setRelativeTime', [chapter.guid, news.id, 2, 'Days'])
    await h.rpc('project/setSceneDateRange', [chapter.guid, memory.id, '2040-05-10', '', ''])
    await h.rpc('scenes/setNarrativeMode', [chapter.guid, memory.id, 'flashback', null])
    const map = await h.rpc<{ id: string }>('maps/create', ['Coast'])
    await page.locator('.mode-rail-item[data-mode="plan"]').click()
    await page.locator('.mode-panel-row[data-view="timeline"]').click()
    const toggle = page.getByRole('button', { name: 'World history', exact: true })
    await toggle.click()
    const panel = page.locator('.world-history')
    const at = panel.getByLabel('As of scene')
    await at.selectOption(news.id)
    await panel.getByRole('button', { name: 'Saved Knowledge suggestions' }).click()
    await panel.getByRole('button', { name: 'Use as proposal' }).click()
    await expect(panel.getByLabel('After', { exact: true })).toHaveValue('Harbour closed')
    await expect(panel.getByLabel('Change takes effect')).toHaveValue('')
    await expect(panel.getByLabel('Learns in scene')).toHaveValue(news.id)
    await expect(panel.getByLabel('Confirm as canon')).not.toBeChecked()
    await panel.getByRole('button', { name: 'Cancel', exact: true }).click()
    await expect(panel.locator('.wh-fact')).toHaveCount(0)
    await panel.getByRole('button', { name: 'Add fact' }).click()
    await panel.getByLabel('Codex entry').selectOption(harbour.id)
    await panel.getByLabel('Property').fill('Access')
    await panel.getByLabel('Before').fill('Open')
    await panel.getByLabel('After').fill('Closed')
    await panel.getByLabel('Change takes effect').selectOption(closure.id)
    await panel.getByLabel('Reader learns').selectOption(news.id)
    await panel.getByRole('button', { name: 'Add character' }).click()
    await panel.getByLabel('Learns in scene').selectOption(news.id)
    await panel.getByRole('button', { name: 'Save', exact: true }).click()
    await expect(panel.locator('.wh-status')).toHaveText('Proposed')
    await expect(panel.locator('.wh-value')).toHaveCount(0)
    await panel.getByRole('button', { name: 'Edit', exact: true }).click()
    await panel.getByLabel('Confirm as canon').check()
    await panel.getByRole('button', { name: 'Save', exact: true }).click()
    await expect(panel.locator('.wh-status')).toHaveText('Canon')
    await at.selectOption(news.id)
    await expect(panel.locator('.wh-value strong')).toHaveText('Closed')
    await expect(panel.locator('.wh-fact')).toContainText('Rae · Known')
    await at.selectOption(memory.id)
    await expect(panel.locator('.wh-value strong')).toHaveText('Open')
    await expect(panel.locator('.wh-fact')).toContainText('Rae · Not yet')
    await expect(panel.locator('.wh-fact')).toContainText('Reader learns · Known')
    await page.screenshot({ path: info.outputPath('history.png') })
    await at.selectOption(undated.id)
    await expect(panel.locator('.wh-value strong')).toHaveText('Unknown')
    await toggle.click()
    await page.locator('.mode-rail-item[data-mode="world"]').click()
    await page.locator('.mode-panel-row[data-view="maps"]').click()
    const iframe = page.locator('iframe[title="map"]')
    await expect(iframe).toBeVisible()
    const frame = await (await iframe.elementHandle())?.contentFrame()
    if (!frame) throw new Error('Map not mounted')
    await frame.waitForFunction((id) => {
      const engine = window as unknown as { getMapData?(): string; addPinAtCenter?: unknown }
      return engine.getMapData && engine.addPinAtCenter && JSON.parse(engine.getMapData()).id === id
    }, map.id)
    await page.locator('.map-panel-add').click()
    await frame.waitForFunction(() => {
      const engine = window as unknown as { getMapData(): string }
      return JSON.parse(engine.getMapData()).layers.length > 0
    })
    await frame.evaluate(id => {
      const engine = window as unknown as { addPinAtCenter(label: string, type: string, id: string, colour: string): void }
      engine.addPinAtCenter('Port', 'location', id, '#ffffff')
    }, harbour.id)
    await expect(frame.locator('.nv-pin-label')).toHaveText('Port')
    await toggle.click()
    await at.selectOption(memory.id)
    const badge = frame.locator('.nv-pin-history')
    await expect(badge).toHaveText('Access · Open')
    const caption = await page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--nl-font-caption').trim())
    expect(caption).not.toBe('')
    await expect(badge).toHaveCSS('font-size', caption)
    await expect(badge).toBeVisible()
    await page.screenshot({ path: info.outputPath('map-history.png') })
    const layer = await frame.locator('.nv-pin-host').getAttribute('data-layer-id')
    if (!layer) throw new Error('Expected pin on a map layer')
    // Floor annotations use separate overlays from their owning layer.
    await frame.evaluate(id => {
      const engine = window as unknown as { getMapData(): string; setMapData(json: string): void }
      const map = JSON.parse(engine.getMapData())
      const owner = map.layers.find((node: { id: string }) => node.id === id)
      owner.buildings = [{
        id: 'pier', type: 'hall', floorCount: 1, activeFloor: 0, planMinZoom: 0,
        footprint: [{ x: 10, y: 10 }, { x: 90, y: 10 }, { x: 90, y: 80 }, { x: 10, y: 80 }],
        floors: [{ pins: [{ id: 'dock', x: 20, y: 20 }], labels: [{ id: 'gate', text: 'Gate', x: 70, y: 70 }] }]
      }]
      engine.setMapData(JSON.stringify(map))
    }, layer)
    const floorPin = frame.locator('.nv-pin-host[data-floor-bld="pier"]')
    const floorSelector = frame.locator('.nv-floor-selector')
    const floorLabel = frame.locator('.nv-label[data-floor-bld="pier"]')
    await expect(floorPin).toBeVisible()
    await expect(floorLabel).toBeVisible()
    await expect(floorSelector).toBeVisible()
    await panel.getByRole('button', { name: 'Edit', exact: true }).click()
    await panel.getByLabel('Layer before').selectOption(layer)
    await panel.getByRole('button', { name: 'Save', exact: true }).click()
    await expect(badge).toBeVisible()
    await at.selectOption(news.id)
    await expect(badge).toHaveText('Access · Closed')
    await expect(badge).toBeHidden()
    await expect(floorPin).toHaveCount(0)
    await expect(floorLabel).toHaveCount(0)
    await expect(floorSelector).toHaveCount(0)
    await at.selectOption(undated.id)
    await expect(badge).toBeVisible()
    await expect(floorPin).toBeVisible()
    await expect(floorLabel).toBeVisible()
    await expect(floorSelector).toBeVisible()
    await at.selectOption(news.id)
    await expect(badge).toBeHidden()
    await expect(floorPin).toHaveCount(0)
    await expect(floorLabel).toHaveCount(0)
    await expect(floorSelector).toHaveCount(0)
    await toggle.click()
    await expect(badge).toHaveCount(0)
    await expect(floorPin).toBeVisible()
    await expect(floorLabel).toBeVisible()
    await expect(floorSelector).toBeVisible()
    await expect(frame.locator('.nv-pin-label')).toBeVisible()
    await expect(frame.locator('.nv-pin-label')).toHaveText('Port')
    const saved = await frame.evaluate(() => (window as unknown as { getMapData(): string }).getMapData())
    expect(saved).not.toContain('Access')
    await toggle.click()
    await panel.locator('.wh-link').filter({ hasText: 'News' }).first().click()
    await expect.poll(() => page.evaluate(() => window.novalistStores.project.getState().openSceneId)).toBe(news.id)
  } finally { await h.close() }
})
