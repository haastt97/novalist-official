import { expect, test, type Page } from '@playwright/test'
import { resolve } from 'node:path'
import { pathToFileURL } from 'node:url'
import type { EditorWindow } from '../src/renderer/src/views/editor/editorBridge'
import type { SceneSnapshot } from '../src/renderer/src/views/editor/writingTypes'

type ManuscriptWindow = Window & { setManuscript(json: string): void }
type Clip = { html: string; text: string }
type Block = [tag: string, text: string]

/**
 * What a paste event carries on Windows. Chromium wraps every HTML flavour it
 * puts on the clipboard in a CF_HTML context (HtmlToCFHtml in
 * ui/base/clipboard/clipboard_util_win.cc) and getData('text/html') returns
 * that context together with the fragment. A copy made in a browser, in
 * another Electron app or in Novalist itself all reach the editor like this.
 */
const windowsClipboard = (fragment: string): string =>
  `<html>\r\n<body>\r\n<!--StartFragment-->${fragment}<!--EndFragment-->\r\n</body>\r\n</html>`

/** The inline style Chromium 149 serialises for prose selected on a web page. */
const webStyle = 'color: rgb(0, 0, 0); font-family: serif; font-size: medium; font-style: normal; ' +
  'font-variant-ligatures: normal; font-variant-caps: normal; font-weight: 400; letter-spacing: normal; ' +
  'orphans: 2; text-align: start; text-indent: 0px; text-transform: none; widows: 2; word-spacing: 0px; ' +
  '-webkit-text-stroke-width: 0px; white-space: normal; text-decoration-thickness: initial; ' +
  'text-decoration-style: initial; text-decoration-color: initial;'

/**
 * Word's clipboard document, after the payload Word 2016 writes: a head of
 * metadata and styles, the fragment set off by blank lines, and source lines
 * wrapped inside the paragraphs themselves.
 */
const wordClipboard = (fragment: string): string =>
  '<html xmlns:o="urn:schemas-microsoft-com:office:office"\r\nxmlns:w="urn:schemas-microsoft-com:office:word"\r\n' +
  'xmlns="http://www.w3.org/TR/REC-html40">\r\n\r\n<head>\r\n<meta http-equiv=Content-Type content="text/html; charset=utf-8">\r\n' +
  '<meta name=ProgId content=Word.Document>\r\n<meta name=Generator content="Microsoft Word 15">\r\n' +
  '<style>\r\n<!--\r\n p.MsoNormal\r\n\t{margin:0cm;\r\n\tfont-size:11.0pt;}\r\n-->\r\n</style>\r\n</head>\r\n\r\n' +
  `<body lang=EN-US style='tab-interval:36.0pt'>\r\n<!--StartFragment-->${fragment}<!--EndFragment-->\r\n</body>\r\n\r\n</html>`

const web = {
  inline: { text: 'pasted',
    html: windowsClipboard(`<span style="${webStyle} display: inline !important; float: none;">pasted</span>`) },
  paragraphs: { text: 'one\r\n\r\ntwo',
    html: windowsClipboard(`<p style="${webStyle}">one</p><p style="${webStyle}">two</p>`) }
}
const word = {
  inline: { text: 'pasted',
    html: wordClipboard("<span lang=EN-US style='mso-ansi-language:EN-US'>pasted<o:p></o:p></span>") },
  paragraphs: { text: 'one\r\ntwo',
    html: wordClipboard('\r\n\r\n<p class=MsoNormal>one<o:p></o:p></p>\r\n\r\n<p class=MsoNormal>two<o:p></o:p></p>\r\n\r\n') }
}

const target = '<p>First scene.</p><p>Next paragraph.</p>'
const gap = '<p>Before.</p><p><br></p><p>After.</p>'
const places = {
  'the middle of a paragraph': { html: target, offset: 6,
    inline: [['P', 'First pastedscene.'], ['P', 'Next paragraph.']],
    paragraphs: [['P', 'First one'], ['P', 'twoscene.'], ['P', 'Next paragraph.']] },
  'the start of a paragraph': { html: target, offset: 0,
    inline: [['P', 'pastedFirst scene.'], ['P', 'Next paragraph.']],
    paragraphs: [['P', 'one'], ['P', 'twoFirst scene.'], ['P', 'Next paragraph.']] },
  'the end of a paragraph': { html: target, offset: 12,
    inline: [['P', 'First scene.pasted'], ['P', 'Next paragraph.']],
    paragraphs: [['P', 'First scene.one'], ['P', 'two'], ['P', 'Next paragraph.']] },
  'an empty paragraph': { html: gap, offset: null,
    inline: [['P', 'Before.'], ['P', 'pasted'], ['P', 'After.']],
    paragraphs: [['P', 'Before.'], ['P', 'one'], ['P', 'two'], ['P', 'After.']] }
} satisfies Record<string, { html: string; offset: number | null; inline: Block[]; paragraphs: Block[] }>

const editorUrl = (name: string): string => pathToFileURL(resolve(`src/renderer/public/editor/${name}.html`)).href
const snapshot = (sceneId: string, html: string): SceneSnapshot =>
  ({ bookId: 'book', draftId: 'draft', chapterGuid: 'chapter', sceneId, html, hash: '', revision: 0 })

/** Opens the writing editor on one scene with the caret at a text offset, or in its second paragraph. */
async function open(page: Page, html: string, offset: number | null, source = '<p><br></p>'): Promise<void> {
  await page.goto(editorUrl('editor'))
  await page.evaluate(({ scenes, offset }) => {
    const editor = window as unknown as EditorWindow
    editor.setWritingContext({ workspaceId: 'fixture', workspaceEpoch: 1, bookId: 'book', draftId: 'draft' }, 'fixture')
    editor.setWritingProjection(scenes, null)
    editor.focusEditor()
    if (offset === null) window.getSelection()!.collapse(editor.getWritingSceneRoot('s1')!.children[1], 0)
    else editor.restoreWritingSelection({ anchor: { sceneId: 's1', offset, affinity: 'after' }, focus: { sceneId: 's1', offset, affinity: 'after' } })
  }, { scenes: [snapshot('s1', html), snapshot('source', source)], offset })
}

async function paste(page: Page, clip: Partial<Clip>, selector = '#editor'): Promise<void> {
  await page.locator(selector).evaluate((root, clip) => {
    const transfer = new DataTransfer()
    if (clip.html) transfer.setData('text/html', clip.html)
    if (clip.text) transfer.setData('text/plain', clip.text)
    root.dispatchEvent(new ClipboardEvent('paste', { clipboardData: transfer, bubbles: true, cancelable: true }))
  }, clip)
}

/** The scene as it would be saved, and the blocks the writer sees. Loose text is reported as a block of its own. */
async function stored(page: Page): Promise<{ html: string; blocks: Block[] }> {
  return page.evaluate(() => {
    const editor = window as unknown as EditorWindow
    const html = editor.serializeWritingScene('s1')
    const holder = document.createElement('div')
    holder.innerHTML = html
    return { html, blocks: Array.from(holder.childNodes, node =>
      [node.nodeName, node.textContent ?? ''] as [string, string]) }
  })
}

/** Copies part of the source scene the way the editor's own copy handler does, as it comes back on Windows. */
async function novalistClip(page: Page, from: number, to: number): Promise<Clip> {
  const copied = await page.evaluate(({ from, to }) => {
    const editor = window as unknown as EditorWindow
    const caret = window.getSelection()!
    const { anchorNode, anchorOffset } = caret
    editor.restoreWritingSelection({ anchor: { sceneId: 'source', offset: from, affinity: 'after' },
      focus: { sceneId: 'source', offset: to, affinity: 'after' } })
    const transfer = new DataTransfer()
    document.getElementById('editor')!.dispatchEvent(new ClipboardEvent('copy', { clipboardData: transfer, bubbles: true, cancelable: true }))
    caret.collapse(anchorNode, anchorOffset)
    return { html: transfer.getData('text/html'), text: transfer.getData('text/plain') }
  }, { from, to })
  expect(copied.html).not.toBe('')
  return { html: windowsClipboard(copied.html), text: copied.text }
}

for (const [place, { html, offset, inline, paragraphs }] of Object.entries(places)) {
  for (const [origin, clips] of Object.entries({ 'a web page': web, 'a word processor': word })) {
    test(`words copied from ${origin} join ${place} without new paragraphs`, async ({ page }) => {
      await open(page, html, offset)
      await paste(page, clips.inline)
      expect((await stored(page)).blocks).toEqual(inline)
    })

    test(`paragraphs copied from ${origin} into ${place} keep their own breaks and gain none`, async ({ page }) => {
      await open(page, html, offset)
      await paste(page, clips.paragraphs)
      expect((await stored(page)).blocks).toEqual(paragraphs)
    })
  }

  test(`formatted words copied in Novalist join ${place} without new paragraphs`, async ({ page }) => {
    await open(page, html, offset, '<p>A <b>pasted</b> word.</p>')
    await paste(page, await novalistClip(page, 2, 8))
    const scene = await stored(page)
    expect(scene.blocks).toEqual(inline)
    expect(scene.html).toContain('<b>pasted</b>')
  })

  test(`paragraphs copied in Novalist into ${place} keep their own breaks and gain none`, async ({ page }) => {
    await open(page, html, offset, '<p>one</p><p>two</p>')
    await paste(page, await novalistClip(page, 0, 7))
    expect((await stored(page)).blocks).toEqual(paragraphs)
  })

  test(`plain text pasted into ${place} is laid out as before`, async ({ page }) => {
    await open(page, html, offset)
    await paste(page, { text: 'pasted' })
    expect((await stored(page)).blocks).toEqual(inline)
    await open(page, html, offset)
    await paste(page, { text: 'one\r\ntwo' })
    expect((await stored(page)).blocks).toEqual(paragraphs)
  })
}

// The wraps Word put into its source become the spaces they stood for. A space typed at the end of a paragraph stays.
test('a word processor paragraph wrapped in its source arrives as one unbroken paragraph', async ({ page }) => {
  await open(page, gap, null)
  await paste(page, { text: 'Line bold and a sentence that Word wraps in its source.\r\nSecond paragraph. ', html: wordClipboard(
    "\r\n\r\n<p class=MsoNormal>Line <b\r\nstyle='mso-bidi-font-weight:normal'>bold</b> and a sentence that Word wraps\r\n" +
    'in its source.<o:p></o:p></p>\r\n\r\n<p class=MsoNormal>Second  paragraph. <o:p></o:p></p>\r\n\r\n') })
  expect((await stored(page)).blocks).toEqual([['P', 'Before.'], ['P', 'Line bold and a sentence that Word wraps in its source.'],
    ['P', 'Second paragraph. '], ['P', 'After.']])
})

test('a selection that ends in a space keeps it between the words', async ({ page }) => {
  await open(page, target, 6)
  await paste(page, { text: 'pasted ', html: windowsClipboard(
    `<span style="${webStyle} display: inline !important; float: none;">pasted<span> </span></span>`) })
  expect((await stored(page)).blocks[0]).toEqual(['P', 'First pasted scene.'])
  await open(page, target, 6)
  await paste(page, { text: 'pasted ', html: wordClipboard("<span lang=EN-US style='mso-ansi-language:EN-US'>pasted <o:p></o:p></span>") })
  expect((await stored(page)).blocks[0]).toEqual(['P', 'First pasted scene.'])
})

test('a line break typed in Novalist survives its own copy and paste', async ({ page }) => {
  await open(page, gap, null, '<p>Line one\nLine  two</p><p>Second.</p>')
  await paste(page, await novalistClip(page, 0, 26))
  expect((await stored(page)).html).toBe('<p>Before.</p><p>Line one\nLine  two</p><p>Second.</p><p>After.</p>')
})

test('line breaks the source declares as kept still separate pasted lines', async ({ page }) => {
  for (const fragment of ['<span style="white-space: pre-wrap;">one\ntwo</span>', '<pre>one\ntwo</pre>']) {
    await open(page, gap, null)
    await paste(page, { text: 'one\r\ntwo', html: windowsClipboard(fragment) })
    expect((await stored(page)).blocks).toEqual(places['an empty paragraph'].paragraphs)
  }
})

test('a fragment without the Windows context is pasted as before', async ({ page }) => {
  await open(page, target, 6)
  await paste(page, { text: 'pasted', html: `<meta charset='utf-8'><span style="${webStyle}">pasted</span>` })
  expect((await stored(page)).blocks).toEqual(places['the middle of a paragraph'].inline)
  await open(page, target, 6)
  await paste(page, { text: 'one\n\ntwo', html: `<meta charset='utf-8'><p style="${webStyle}">one</p><p style="${webStyle}">two</p>` })
  expect((await stored(page)).blocks).toEqual(places['the middle of a paragraph'].paragraphs)
})

test('a suggested paste without a plain-text flavour proposes the words alone', async ({ page }) => {
  await open(page, target, 6)
  await page.evaluate(() => (window as unknown as EditorWindow).setSuggestionMode(true, 'Editor'))
  await paste(page, { html: web.inline.html })
  expect(await page.locator('[data-writing-scene="s1"] ins').evaluate(suggestion => suggestion.textContent)).toBe('pasted')
})

test('the single-scene editor joins pasted words to the paragraph', async ({ page }) => {
  await page.goto(editorUrl('editor'))
  await page.evaluate(html => {
    (window as unknown as EditorWindow).setContent(html)
    const text = document.querySelector('#editor p')!.firstChild!
    window.getSelection()!.collapse(text, 6)
  }, target)
  await page.locator('#editor').focus()
  await paste(page, web.inline)
  expect(await page.evaluate(() => (window as unknown as EditorWindow).getContent()))
    .toBe('<p>First pastedscene.</p><p>Next paragraph.</p>')
})

test('the manuscript editor joins pasted words to the paragraph', async ({ page }) => {
  await page.goto(editorUrl('manuscript-editor'))
  await page.evaluate(html => (window as unknown as ManuscriptWindow).setManuscript(JSON.stringify([{
    chapterGuid: 'chapter', chapterTitle: 'Chapter', status: 'Draft', scenes: [{ sceneId: 'scene', title: 'Scene', wordCount: 4, html }]
  }])), target)
  const editor = page.locator('.scene-editor')
  await editor.focus()
  await editor.locator('p').first().evaluate(paragraph => window.getSelection()!.collapse(paragraph.firstChild, 6))
  await paste(page, web.inline, '.scene-editor')
  await expect(editor.locator('p')).toHaveCount(2)
  expect(await editor.locator('p').first().evaluate(paragraph => paragraph.textContent)).toBe('First pastedscene.')
  await editor.locator('p').first().evaluate(paragraph => window.getSelection()!.collapse(paragraph, paragraph.childNodes.length))
  await paste(page, word.paragraphs, '.scene-editor')
  expect(await editor.evaluate(root => root.textContent)).not.toMatch(/[\r\n]/)
})

// Word names the face of right-to-left and Asian text in mso-bidi- properties
// beside the real ones. Those describe other text, not the words pasted.
const wordFaces = { text: 'bold slanted wide upright', html: wordClipboard(
  "<p class=MsoNormal><b style='mso-bidi-font-weight:normal'>bold</b> <i style='mso-bidi-font-style:normal'>slanted</i> " +
  "<span style='mso-bidi-font-weight:bold'>wide</span> <span style='mso-bidi-font-style:italic'>upright</span><o:p></o:p></p>") }

/** How each pasted word is drawn: its weight and whether it leans. Reads stored HTML, or the editor at a selector. */
const faces = (page: Page, from: { html?: string; selector?: string }) => page.evaluate(({ html, selector }) => {
  const root = selector ? document.querySelector(selector)! : document.body.appendChild(document.createElement('div'))
  if (html !== undefined) root.innerHTML = html
  const result = Object.fromEntries(['bold', 'slanted', 'wide', 'upright'].map(word => {
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT)
    let node = walker.nextNode()
    while (node && !node.textContent!.includes(word)) node = walker.nextNode()
    const style = getComputedStyle(node!.parentElement!)
    return [word, { bold: Number(style.fontWeight) >= 600, italic: style.fontStyle === 'italic' }]
  }))
  if (!selector) root.remove()
  return result
}, from)
const wordExpected = { bold: { bold: true, italic: false }, slanted: { bold: false, italic: true },
  wide: { bold: false, italic: false }, upright: { bold: false, italic: false } }

test('bold and italic pasted from Word keep their face, and Word\'s right-to-left face is not applied', async ({ page }) => {
  await open(page, gap, null)
  await paste(page, wordFaces)
  expect(await faces(page, { html: (await stored(page)).html })).toEqual(wordExpected)
})

test('the manuscript editor keeps the face of bold and italic pasted from Word', async ({ page }) => {
  await page.goto(editorUrl('manuscript-editor'))
  await page.evaluate(html => (window as unknown as ManuscriptWindow).setManuscript(JSON.stringify([{
    chapterGuid: 'chapter', chapterTitle: 'Chapter', status: 'Draft', scenes: [{ sceneId: 'scene', title: 'Scene', wordCount: 4, html }]
  }])), gap)
  const editor = page.locator('.scene-editor')
  await editor.focus()
  await editor.locator('p').nth(1).evaluate(paragraph => window.getSelection()!.collapse(paragraph, 0))
  await paste(page, wordFaces, '.scene-editor')
  expect(await faces(page, { selector: '.scene-editor' })).toEqual(wordExpected)
})
