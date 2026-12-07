import { resolve } from 'node:path'
import { test, expect } from '@playwright/test'
import { dismissTour, launchApp, seedBook } from './harness'

interface McpResponse {
  serverInfo?: { name: string }
  tools?: { name: string }[]
  structuredContent?: { sceneRevision: string }
  isError?: boolean
}

test('the installed MCP extension exposes a fresh read-only session and can edit scenes', async () => {
  const h = await launchApp('nl-manuscript-mcp-')
  try {
    const book = await seedBook(h, { Chapter: ['Scene'] })
    const [chapter] = book.chapters
    const [scene] = chapter.scenes
    await dismissTour(h.page)
    await h.page.setViewportSize({ width: 1420, height: 900 })
    const collaborate = h.page.getByRole('button', { name: 'Collaboration', exact: true })
    const collaboration = h.page.getByRole('dialog', { name: 'Collaboration', exact: true })
    const connectionType = collaboration.getByRole('combobox', { name: 'Connection type' })
    await collaborate.click()
    await connectionType.selectOption('tcp')
    await collaboration.getByRole('button', { name: 'Join', exact: true }).click()
    await connectionType.selectOption('mcp')
    await expect(collaboration.getByText('Install or enable the Novalist MCP extension', { exact: false })).toBeVisible()
    await collaboration.getByRole('button', { name: 'Extensions', exact: true }).click()
    await expect(collaboration).toBeHidden()
    await expect(h.page.getByRole('heading', { name: 'Extensions', exact: true })).toBeVisible()
    await h.page.evaluate(async ({ chapterGuid, sceneId, extensionFolder }) => {
      await window.novalistStores.extensions.getState().install(extensionFolder)
      const shell = window.novalistStores.shell.getState()
      shell.setMainView('write')
      shell.setPaneWritingScope(shell.activePaneId, 'scene')
      await window.novalistStores.project.getState().openScene(chapterGuid, sceneId)
    }, { chapterGuid: chapter.guid, sceneId: scene.id,
      extensionFolder: resolve('../Novalist.Extensions.Mcp/bin/Debug/net10.0') })
    const editor = h.page.locator('.pane-leaf[data-view="write"]').frameLocator('.editor-frame')
      .locator(`[data-writing-scene="${scene.id}"]`)
    await collaborate.click()
    await expect(connectionType).toHaveValue('tcp')
    await collaboration.getByRole('button', { name: 'Join', exact: true }).click()
    await expect(collaboration.getByRole('textbox', { name: 'Invitation link' })).toBeVisible()
    await connectionType.selectOption('mcp')
    await expect(collaboration.getByRole('textbox', { name: 'Invitation link' })).toBeHidden()
    await expect(editor).toBeVisible()
    const panel = collaboration.frameLocator('iframe[title="MCP Connection"]')
    const toggle = panel.getByRole('checkbox', { name: 'Share the open draft with a local MCP client' })
    const editToggle = panel.getByRole('checkbox', { name: 'Allow scene text edits' })
    await expect(toggle).toBeEnabled()
    await expect(toggle).not.toBeChecked()
    await expect(editToggle).toBeHidden()

    await connectionType.focus()
    await h.page.keyboard.press('Tab')
    await expect(toggle).toBeFocused()
    await h.page.keyboard.press('Space')
    const editorConfig = panel.getByRole('textbox', { name: 'MCP client configuration (JSON)' })
    const copy = panel.getByRole('button', { name: 'Copy configuration' })
    const reset = panel.getByRole('button', { name: 'Restore generated configuration' })
    await expect(toggle).toBeChecked()
    await expect(editToggle).toBeEnabled()
    await expect(editToggle).not.toBeChecked()
    await expect(editorConfig).toBeEditable()
    const generated = await editorConfig.inputValue()
    const config = JSON.parse(generated)
    const { url, headers } = config.mcpServers['novalist-manuscript']
    expect(url).toMatch(/^http:\/\/127\.0\.0\.1:\d+\/mcp$/)
    expect(config.mcpServers['novalist-manuscript'].type).toBe('http')
    expect(/^Bearer [0-9a-f]{64}$/.test(headers.Authorization)).toBe(true)

    const edited = JSON.stringify({ ...config, customClientPreference: true }, null, 4)
    // The extension runs in an iframe and uses its own copy command.
    // Capture the requested clipboard contents without touching the desktop clipboard.
    await editorConfig.evaluate((element: HTMLTextAreaElement) => {
      const document = element.ownerDocument
      const execute = document.execCommand.bind(document)
      document.execCommand = (command, ...args) => {
        if (command !== 'copy') return execute(command, ...args)
        element.dataset.copied = element.value.slice(element.selectionStart, element.selectionEnd)
        return true
      }
    })
    await editorConfig.fill(edited)
    await copy.click()
    await expect(panel.locator('#feedback')).toHaveText('Configuration copied.')
    expect((await editorConfig.getAttribute('data-copied')) === edited).toBe(true)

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
    expect(await toolNames()).not.toContain('planning_list_timelines')
    await panel.getByRole('combobox', { name: 'Planning access' }).selectOption('read')
    await expect.poll(toolNames).toContain('planning_list_timelines')
    expect(await toolNames()).not.toContain('planning_save_timeline_event')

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
    await expect(editorConfig).toBeHidden()
    await expect(request('tools/list')).rejects.toThrow()

    await toggle.click()
    await expect(editorConfig).toBeEditable()
    await expect(editToggle).not.toBeChecked()
    const restarted = JSON.parse(await editorConfig.inputValue())
    const resumed = restarted.mcpServers['novalist-manuscript']
    expect(resumed.url).toMatch(/^http:\/\/127\.0\.0\.1:\d+\/mcp$/)
    expect(restarted.customClientPreference).toBeUndefined()
    expect(/^Bearer [0-9a-f]{64}$/.test(resumed.headers.Authorization)).toBe(true)
    expect(resumed.headers.Authorization !== headers.Authorization).toBe(true)
  } finally { await h.close() }
})
