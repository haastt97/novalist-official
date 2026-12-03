import { test, expect, type Page } from '@playwright/test'
import { resolve } from 'node:path'
import { pathToFileURL } from 'node:url'
import type { EditorWindow } from '../src/renderer/src/views/editor/editorBridge'

type Surface = 'scene' | 'manuscript'
type ManuscriptWindow = Window & {
  setManuscript(json: string): void
  updateSceneContent(id: string, html: string): void
  getSceneContent(root: HTMLElement): string
}

async function load(page: Page, surface: Surface, html: string): Promise<void> {
  await page.evaluate(({ surface, html }) => {
    if (surface === 'scene') (window as unknown as EditorWindow).setContent(html)
    else (window as unknown as ManuscriptWindow).setManuscript(JSON.stringify([{
      chapterGuid: 'chapter', chapterTitle: 'Chapter', status: 'Draft', scenes: [
        { sceneId: 'scene', title: 'Scene', wordCount: 2, html }
      ]
    }]))
  }, { surface, html })
}

async function savedContent(page: Page, surface: Surface): Promise<string> {
  return page.evaluate(surface => surface === 'scene'
    ? (window as unknown as EditorWindow).getContent()
    : (window as unknown as ManuscriptWindow).getSceneContent(document.querySelector<HTMLElement>('.scene-editor')!), surface)
}

for (const surface of ['scene', 'manuscript'] as const) {
  const selector = surface === 'scene' ? '#editor' : '.scene-editor'
  test(`${surface}: Tab indents one dialogue line and keeps the caret in the prose`, async ({ page }) => {
    await page.goto(pathToFileURL(resolve(`src/renderer/public/editor/${surface === 'scene' ? 'editor' : 'manuscript-editor'}.html`)).href)
    await load(page, surface, '<p>She paused.</p><p>“Hello.”</p>')
    const editor = page.locator(selector)
    const dialogue = editor.locator('p').nth(1)
    await editor.focus()
    await dialogue.evaluate(p => window.getSelection()!.collapse(p.firstChild, 0))
    await page.keyboard.press('Tab')
    await expect(editor).toBeFocused()
    expect(await dialogue.textContent()).toBe('\t“Hello.”')
    await page.keyboard.press('Backspace')
    expect(await dialogue.textContent()).toBe('“Hello.”')
    await page.keyboard.press('Tab')
    const saved = await savedContent(page, surface)
    await load(page, surface, '<p>Other scene.</p>')
    await load(page, surface, saved)
    expect(await editor.locator('p').allTextContents()).toEqual(['She paused.', '\t“Hello.”'])
  })

  test(`${surface}: formatted scene files do not gain blank lines on reload`, async ({ page }) => {
    await page.goto(pathToFileURL(resolve(`src/renderer/public/editor/${surface === 'scene' ? 'editor' : 'manuscript-editor'}.html`)).href)
    // Saved scene revisions can have a source-formatting newline after each
    // paragraph. Those are not author-entered <p><br></p> blank paragraphs.
    await load(page, surface, '<p>First.</p>\r\n  <p>Second.</p>\n')
    const editor = page.locator(selector)
    const gap = await editor.evaluate(root => {
      const paragraphs = root.querySelectorAll('p')
      return paragraphs[1].getBoundingClientRect().top - paragraphs[0].getBoundingClientRect().bottom
    })
    expect(gap).toBe(0)
    for (let round = 0; round < 3; round++) {
      const saved = await savedContent(page, surface)
      expect(saved).toBe('<p>First.</p><p>Second.</p>')
      await load(page, surface, saved)
    }
    if (surface === 'scene') {
      await page.evaluate(() => (window as unknown as EditorWindow).setPageView(true))
      expect(await page.evaluate(() => (window as unknown as EditorWindow).getContent()))
        .toBe('<p>First.</p><p>Second.</p>')
    } else {
      await page.evaluate(() => (window as unknown as ManuscriptWindow).updateSceneContent('scene', '<p>First.</p>\n<p>Second.</p>\n'))
      expect(await savedContent(page, surface)).toBe('<p>First.</p><p>Second.</p>')
    }
  })

  test(`${surface}: intentional blank paragraphs, verse and inline spaces survive`, async ({ page }) => {
    await page.goto(pathToFileURL(resolve(`src/renderer/public/editor/${surface === 'scene' ? 'editor' : 'manuscript-editor'}.html`)).href)
    const html = '<p>First.<br>Next line.</p><p><br></p>' +
      '<p class="nv-style-poetry">Verse one\n  Verse two</p>' +
      '<p><b>Two</b> <i>words</i></p><pre>  Code\n\n  here</pre>' +
      'Loose text\nwith a line break'
    await load(page, surface, html)
    expect(await savedContent(page, surface)).toBe(html)
    await load(page, surface, '<blockquote>\n<p>Quoted.</p>\n<p>Again.</p>\n</blockquote>')
    expect(await savedContent(page, surface))
      .toBe('<blockquote><p>Quoted.</p><p>Again.</p></blockquote>')
  })

  test(`${surface}: pasting formatted lists and tables keeps word separators`, async ({ page }) => {
    await page.goto(pathToFileURL(resolve(`src/renderer/public/editor/${surface === 'scene' ? 'editor' : 'manuscript-editor'}.html`)).href)
    await load(page, surface, '<p><br></p>')
    const editor = page.locator(selector)
    await editor.click()
    await editor.evaluate(root => {
      const clipboardData = new DataTransfer()
      clipboardData.setData('text/html', '<ul>\n<li>First item</li>\n<li>Second item</li>\n</ul>' +
        '<table><tbody><tr><td>First cell</td> <td>Second cell</td></tr></tbody></table>')
      root.dispatchEvent(new ClipboardEvent('paste', { clipboardData, bubbles: true, cancelable: true }))
    })
    // The items stay apart as list items; the line breaks that formatted the
    // source would paint as a blank line between them under pre-wrap.
    await expect(editor.locator('li')).toHaveText(['First item', 'Second item'])
    expect(await editor.locator('ul').evaluate(list => list.textContent)).toBe('First itemSecond item')
    await expect(editor).toContainText('First cell Second cell')
  })
}
