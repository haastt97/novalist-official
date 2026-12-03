import { expect, test } from '@playwright/test'
import { buildArabicInterface } from './fixtures/arabicInterface'

let url: string
test.beforeAll(async () => { url = await buildArabicInterface() })
test.beforeEach(async ({ page }) => {
  page.on('pageerror', error => { throw error })
  await page.goto(url)
})

test('a Russian regional OS locale starts the Russian interface left to right', async ({ page }) => {
  await page.addInitScript(() => Object.defineProperty(navigator, 'language', { value: 'ru-KZ' }))
  await page.reload()
  await expect(page.locator('#set-language')).toHaveValue('ru')
  await expect(page.locator('html')).toHaveAttribute('lang', 'ru')
  await expect(page.locator('html')).toHaveAttribute('dir', 'ltr')
  await expect(page.locator('label[for="set-language"]')).toHaveText('Язык интерфейса')
})

test('Settings lists Russian by its own name and translates the shell immediately', async ({ page }) => {
  await expect(page.locator('#set-language option[value="ru"]')).toHaveText('Русский')
  await page.locator('#set-language').selectOption('ru')
  await expect(page.locator('html')).toHaveAttribute('lang', 'ru')
  await expect(page.locator('html')).toHaveAttribute('dir', 'ltr')
  await expect(page.locator('label[for="set-language"]')).toHaveText('Язык интерфейса')
  expect((await page.locator('.binder').boundingBox())!.x).toBeLessThan((await page.locator('.inspector').boundingBox())!.x)
  await page.locator('#set-language').selectOption('en')
  await expect(page.locator('label[for="set-language"]')).toHaveText('Interface Language')
})
