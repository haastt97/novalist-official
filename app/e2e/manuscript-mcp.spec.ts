import { test, expect } from '@playwright/test'
import { copiedText, dismissTour, launchApp, seedBook } from './harness'

interface McpResponse {
  serverInfo?: { name: string }
  tools?: { name: string }[]
  structuredContent?: { sceneRevision: string }
  isError?: boolean
}

test('Manuscript MCP copies edited JSON and starts each connection with fresh read-only settings', async () => {
  const h = await launchApp('nl-manuscript-mcp-')
  try {
    const book = await seedBook(h, { Chapter: ['Scene'] })
    const [chapter] = book.chapters
    const [scene] = chapter.scenes
    await dismissTour(h.page)
    await h.page.setViewportSize({ width: 1420, height: 900 })
    await h.page.evaluate(async ({ chapterGuid, sceneId }) => {
      const shell = window.novalistStores.shell.getState()
      shell.setPaneWritingScope(shell.activePaneId, 'scene')
      await window.novalistStores.project.getState().openScene(chapterGuid, sceneId)
      const settingsPane = shell.splitPaneById(shell.activePaneId, 'row')!
      window.novalistStores.shell.getState().setActivePane(settingsPane)
      window.novalistStores.shell.getState().openSettings('updatesIntegrations')
    }, { chapterGuid: chapter.guid, sceneId: scene.id })
    const editor = h.page.locator('.pane-leaf[data-view="write"]').frameLocator('.editor-frame')
      .locator(`[data-writing-scene="${scene.id}"]`)
    await expect(editor).toBeVisible()
    const toggle = h.page.getByRole('checkbox', { name: 'Manuscript MCP server' })
    const editToggle = h.page.getByRole('checkbox', { name: 'Allow MCP clients to edit scenes' })
    await expect(toggle).toBeEnabled()
    await expect(toggle).not.toBeChecked()
    await expect(editToggle).toBeDisabled()

    await toggle.click()
    const endpoint = h.page.getByRole('textbox', { name: 'Streamable HTTP URL' })
    const editorConfig = h.page.getByRole('textbox', { name: 'MCP client configuration (JSON)' })
    const copy = h.page.getByRole('button', { name: 'Copy MCP configuration' })
    const reset = h.page.getByRole('button', { name: 'Restore generated configuration' })
    await expect(toggle).toBeChecked()
    await expect(editToggle).toBeEnabled()
    await expect(editToggle).not.toBeChecked()
    await expect(endpoint).toHaveValue(/^http:\/\/127\.0\.0\.1:\d+\/mcp$/)
    await expect(editorConfig).toBeEditable()
    const generated = await editorConfig.inputValue()
    const config = JSON.parse(generated)
    const { url, headers } = config.mcpServers['novalist-manuscript']
    expect(url).toBe(await endpoint.inputValue())
    expect(config.mcpServers['novalist-manuscript'].type).toBe('http')
    expect(/^Bearer [0-9a-f]{64}$/.test(headers.Authorization)).toBe(true)
    await copy.click()
    await expect(h.page.getByText('Configuration copied.', { exact: true })).toBeVisible()
    await expect.poll(async () => await copiedText(h) === generated).toBe(true)

    const edited = JSON.stringify({ ...config, customClientPreference: true }, null, 4)
    await editorConfig.fill(edited)
    await copy.click()
    await expect.poll(async () => await copiedText(h) === edited).toBe(true)

    let id = 0
    const request = async (method: string, params: object = {}): Promise<McpResponse> => {
      const response = await fetch(url, {
        method: 'POST',
        headers: {
          ...headers, 'Content-Type': 'application/json', Accept: 'application/json, text/event-stream',
          'MCP-Protocol-Version': '2025-11-25'
        },
        body: JSON.stringify({ jsonrpc: '2.0', id: ++id, method, params }),
        signal: AbortSignal.timeout(5000)
      })
      expect(response.ok).toBe(true)
      const body = await response.text()
      const data = body.split('\n').find(line => line.startsWith('data: '))?.slice(6) ?? body
      return JSON.parse(data).result
    }
    const initialized = await request('initialize', {
      protocolVersion: '2025-11-25', capabilities: {},
      clientInfo: { name: 'desktop-test', version: '1' }
    })
    expect(initialized.serverInfo?.name).toBe('novalist-manuscript')
    const toolNames = async (): Promise<string[] | undefined> => (await request('tools/list')).tools?.map(tool => tool.name)
    expect(await toolNames()).not.toContain('replace_scene_text')

    await editToggle.click()
    await expect(editToggle).toBeChecked()
    await expect(editorConfig).toBeEditable()
    expect(await editorConfig.inputValue() === edited).toBe(true)
    expect(await toolNames()).toContain('replace_scene_text')
    const identifiers = { chapterId: chapter.guid, sceneId: scene.id }
    const latest = await request('tools/call', { name: 'read_scene', arguments: identifiers })
    expect(latest.structuredContent?.sceneRevision).toBeTruthy()
    const edit = {
      ...identifiers, sceneRevision: latest.structuredContent?.sceneRevision,
      originalText: '', replacementText: 'The lighthouse flashed.'
    }
    const result = await request('tools/call', { name: 'replace_scene_text', arguments: edit })
    expect(result.isError ?? false).toBe(false)
    const second = await request('tools/call', {
      name: 'replace_scene_text',
      arguments: { ...edit, sceneRevision: result.structuredContent?.sceneRevision,
        originalText: 'flashed', replacementText: 'dimmed' }
    })
    expect(second.isError ?? false).toBe(false)
    await expect(editor).toHaveText('The lighthouse dimmed.')

    await editToggle.click()
    await expect(editToggle).not.toBeChecked()
    await expect(reset).toBeEnabled()
    await reset.click()
    expect(await editorConfig.inputValue() === generated).toBe(true)
    expect(await toolNames()).not.toContain('replace_scene_text')
    expect((await request('tools/call', {
      name: 'replace_scene_text',
      arguments: { ...edit, sceneRevision: second.structuredContent?.sceneRevision,
        originalText: 'dimmed', replacementText: 'brightened' }
    })).isError).toBe(true)

    await editorConfig.fill(edited)
    await toggle.click()
    await expect(toggle).not.toBeChecked()
    await expect(endpoint).toHaveCount(0)
    await expect(editorConfig).toHaveCount(0)
    await expect(request('tools/list')).rejects.toThrow()

    await toggle.click()
    await expect(editorConfig).toBeEditable()
    await expect(editToggle).not.toBeChecked()
    const restarted = JSON.parse(await editorConfig.inputValue())
    const resumed = restarted.mcpServers['novalist-manuscript']
    expect(resumed.url).toBe(await endpoint.inputValue())
    expect(restarted.customClientPreference).toBeUndefined()
    expect(/^Bearer [0-9a-f]{64}$/.test(resumed.headers.Authorization)).toBe(true)
    expect(resumed.headers.Authorization !== headers.Authorization).toBe(true)
  } finally { await h.close() }
})
