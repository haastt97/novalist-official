import { test, expect } from '@playwright/test'
import { copiedText, dismissTour, launchApp, seedBook } from './harness'

test('Manuscript MCP can be started, connected and stopped from Settings', async () => {
  const h = await launchApp('nl-manuscript-mcp-')
  try {
    await seedBook(h, { Chapter: ['Scene'] })
    await dismissTour(h.page)
    await h.page.evaluate(() => window.novalistStores.shell.getState().openSettings('updatesIntegrations'))
    const toggle = h.page.getByRole('checkbox', { name: 'Manuscript MCP server' })
    await expect(toggle).toBeEnabled()
    await expect(toggle).not.toBeChecked()

    await toggle.click()
    const endpoint = h.page.getByRole('textbox', { name: 'Streamable HTTP URL' })
    await expect(toggle).toBeChecked()
    await expect(endpoint).toHaveValue(/^http:\/\/127\.0\.0\.1:\d+\/mcp$/)
    await h.page.getByRole('button', { name: 'Copy MCP configuration' }).click()
    await expect(h.page.getByText('Configuration copied.', { exact: false })).toBeVisible()

    await expect.poll(async () => Boolean(await copiedText(h))).toBe(true)
    const config = JSON.parse(await copiedText(h))
    const { url, headers } = config.mcpServers['novalist-manuscript']
    expect(url).toBe(await endpoint.inputValue())
    const request = (): Promise<Response> => fetch(url, {
      method: 'POST',
      headers: { ...headers, 'Content-Type': 'application/json', Accept: 'application/json, text/event-stream' },
      body: JSON.stringify({
        jsonrpc: '2.0',
        id: 1,
        method: 'initialize',
        params: {
          protocolVersion: '2025-11-25', capabilities: {},
          clientInfo: { name: 'desktop-test', version: '1' }
        }
      }),
      signal: AbortSignal.timeout(5000)
    })
    const response = await request()
    expect(response.ok).toBe(true)
    expect(await response.text()).toContain('novalist-manuscript')

    await toggle.click()
    await expect(toggle).not.toBeChecked()
    await expect(endpoint).toHaveCount(0)
    await expect(request()).rejects.toThrow()
  } finally { await h.close() }
})
