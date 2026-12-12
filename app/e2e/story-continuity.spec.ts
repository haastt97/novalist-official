import { expect, test } from '@playwright/test'
import { dismissTour, launchApp, resizeWindow, seedBook, selectCodexTab, type Harness } from './harness'

async function seedJourney(h: Harness) {
  const { chapters: [chapter] } = await seedBook(h, { Journey: ['Arrive', 'Talk', 'Leave', 'Return'] })
  await dismissTour(h.page)
  await resizeWindow(h, 1568, 960)
  return chapter
}

async function openContinuity(h: Harness) {
  await h.page.locator('.mode-rail-item[data-mode="publish"]').click()
  await h.page.locator('.mode-panel-row[data-view="style"]').click()
  return h.page.locator('.style-continuity').filter({ has: h.page.locator('.style-continuity-rules') })
}

test('a character leaving in scene three is only flagged in scene four', async () => {
  const h = await launchApp('nl-scene-departure-')
  try {
    const { page } = h
    const chapter = await seedJourney(h)
    const mira = await h.rpc<{ id: string }>('entities/create', ['character', 'Mira'])
    for (const scene of chapter.scenes) {
      await h.rpc('scenes/setCast', [chapter.guid, scene.id, [mira.id], null])
    }

    await page.locator('.mode-rail-item[data-mode="world"]').click()
    await page.locator('.codex-row', { hasText: 'Mira' }).click()
    await selectCodexTab(page, 'story')
    const editor = page.locator('details.codex-match').filter({ hasText: 'How this changes through the story' })
    await expect(editor.locator('summary')).toBeVisible()
    await editor.locator('summary').click()
    await editor.getByRole('button', { name: 'Restate at a point' }).click()
    const scene = editor.getByRole('combobox').filter({ has: page.locator('option', { hasText: 'Leave' }) })
    await scene.selectOption({ label: '3. Leave' })
    await expect(scene).toHaveValue(chapter.scenes[2].id)
    await editor.getByRole('checkbox', { name: 'Gone from here on' }).check()
    await expect.poll(() => h.rpc('entities/getStateOverrides', ['character', mira.id]))
      .toMatchObject([{ scene: chapter.scenes[2].id, gone: true }])

    const report = await openContinuity(h)
    await expect(report.locator('.style-continuity-jump')).toHaveText(['Journey - Return'])
    await expect(report.locator('.style-example-context')).toContainText('Mira is in this scene, after leaving the story')
  } finally { await h.close() }
})

test('Calendar, Timeline and Continuity agree on chained dates and keep an undated opening in reading order', async () => {
  const h = await launchApp('nl-story-dates-')
  try {
    const { page } = h
    const { guid, scenes: [, talk, leave, back] } = await seedJourney(h)
    await h.rpc('project/setSceneDateRange', [guid, talk.id, '2030-03-14', '', ''])
    await h.rpc('scenes/setRelativeTime', [guid, leave.id, 2, 'Days'])
    await h.rpc('scenes/setRelativeTime', [guid, back.id, -1, 'Days'])

    await page.locator('.mode-rail-item[data-mode="plan"]').click()
    await page.locator('.mode-panel-row[data-view="timeline"]').click()
    const toolbar = page.locator('.timeline-toolbar')
    await toolbar.getByRole('button', { name: 'Vertical', exact: true }).click()
    const horizontal = page.locator('.timeline-body.horizontal')
    await expect(horizontal).toBeVisible()
    await toolbar.getByRole('button', { name: 'By date', exact: true }).click()
    await expect(page.locator('.timeline-reading')).toBeVisible()
    await expect.soft(horizontal).toBeHidden()
    const rows = page.locator('.timeline-reading-row')
    await expect.soft(rows.locator('.timeline-reading-title')).toHaveText([
      'Journey: Arrive', 'Journey: Talk', 'Journey: Leave', 'Journey: Return'
    ])
    await expect.soft(rows.locator('.timeline-order-badge:not(.chrono)')).toHaveText(['R:1', 'R:2', 'R:3', 'R:4'])
    await expect.soft(rows.locator('.timeline-order-badge.chrono')).toHaveText([
      'no date', '2030-03-14', '2030-03-16', '2030-03-15'
    ])

    await toolbar.getByRole('button', { name: 'In reading order', exact: true }).click()
    await expect(page.locator('.timeline-reading')).toBeHidden()
    await expect(horizontal).toBeVisible()

    await page.locator('.mode-panel-row[data-view="calendar"]').click()
    const calendar = page.locator('.calendar')
    await expect(calendar.locator('.calendar-header-label')).toHaveText('March 2030')
    for (const [title, day] of [['Talk', '14'], ['Leave', '16'], ['Return', '15']]) {
      const cell = calendar.locator('.calendar-cell:not(.outside)').filter({
        has: page.getByRole('button', { name: title, exact: true })
      })
      await expect.soft(cell.locator('.calendar-cell-date')).toHaveText(day)
    }

    const report = await openContinuity(h)
    await expect(report.locator('.style-continuity-jump')).toHaveText(['Journey - Return'])
    await expect(report.locator('.style-example-context')).toContainText('2030-03-16 -> 2030-03-15')
  } finally { await h.close() }
})
