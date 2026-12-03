import { expect, test } from '@playwright/test'
import type { Frame, Locator } from '@playwright/test'
import { dismissTour, enterWriting, launchApp, resizeWindow, seedBook, type Harness } from './harness'
import type { EditorWindow } from '../src/renderer/src/views/editor/editorBridge'

type LayoutEditor = EditorWindow & {
  NovalistEditorState: { isFocusing: boolean; pageViewRepaginateScheduled: boolean }
  NovalistWritingDocument: { scenes: Map<string, { snapshot: { html: string } }> }
}
type Scene = { id: string; title: string }

const prose = (count: number): string => Array.from({ length: count }, (_, index) =>
  `<p>Paragraph ${index}: a sentence long enough to wrap inside the paper margins of the page.</p>`).join('')

/** A book of one chapter in page view, in a window small enough that a single page outgrows it. */
async function openBook(h: Harness, scenes: Record<string, number>): Promise<{ chapter: string; scenes: Scene[] }> {
  const book = await seedBook(h, { Chapter: Object.keys(scenes) }, 'Undo viewport', false)
  const chapter = book.chapters[0]
  for (const scene of chapter.scenes) await h.rpc('scenes/write', [chapter.guid, scene.id, prose(scenes[scene.title]), ''])
  await dismissTour(h.page)
  await resizeWindow(h, 1280, 900)
  await enterWriting(h.page)
  await h.page.evaluate(() => window.novalistStores.settings.getState().update('global', {
    pageViewEnabled: true, typewriterScrollEnabled: false, spellCheckEnabled: false, grammarCheckEnabled: false
  }))
  return { chapter: chapter.guid, scenes: chapter.scenes }
}

async function openScene(h: Harness, chapter: string, scene: Scene, scope: 'Scene' | 'Chapter' | 'Manuscript', paper = true): Promise<{ frame: Frame; root: Locator }> {
  await h.page.evaluate(({ chapter, scene }) => window.novalistStores.project.getState().openScene(chapter, scene), { chapter, scene: scene.id })
  await h.page.locator('.writing-scope-segments').getByRole('button', { name: scope, exact: true }).click()
  const frame = h.page.frames().find(candidate => candidate.url().includes('/editor/editor.html'))!
  const root = frame.locator(`[data-writing-scene="${scene.id}"]`)
  await expect(root.locator(paper ? '.nv-page' : 'p').first()).toBeVisible()
  await settle(frame)
  return { frame, root }
}

const settle = (frame: Frame): Promise<void> => expect.poll(() => frame.evaluate(() => {
  const state = (window as unknown as LayoutEditor).NovalistEditorState
  return !state.isFocusing && !state.pageViewRepaginateScheduled
})).toBe(true)

/** Puts the caret at the end of a paragraph, a third of the way down the view. */
async function caretAfter(frame: Frame, sceneId: string, paragraph: 'first' | 'last'): Promise<void> {
  await frame.evaluate(({ id, paragraph }) => {
    const editor = window as unknown as LayoutEditor
    editor.focusEditor()
    const paragraphs = editor.getWritingSceneRoot(id)!.querySelectorAll('p')
    const text = paragraphs[paragraph === 'first' ? 0 : paragraphs.length - 1].firstChild!
    window.getSelection()!.collapse(text, text.textContent!.length)
    const wrapper = document.getElementById('editor-wrapper')!
    const caret = window.getSelection()!.getRangeAt(0).getBoundingClientRect()
    wrapper.scrollTop += caret.top - wrapper.getBoundingClientRect().top - wrapper.clientHeight / 3
  }, { id: sceneId, paragraph })
  await settle(frame)
}

/** Types into the scene and waits until the edit has become an undo step of its own. */
async function write(h: Harness, frame: Frame, sceneId: string, words: string): Promise<void> {
  await h.page.keyboard.type(words)
  await expect.poll(() => frame.evaluate(({ id, words }) =>
    (window as unknown as LayoutEditor).NovalistWritingDocument.scenes.get(id)!.snapshot.html.includes(words.trim()), { id: sceneId, words })).toBe(true)
  await settle(frame)
}

/** Where the view stands, where the caret is inside it, and where the caret is in the document. */
const view = (frame: Frame, sceneId: string) => frame.evaluate(id => {
  const editor = window as unknown as LayoutEditor
  const wrapper = document.getElementById('editor-wrapper')!
  const caret = Math.round(window.getSelection()!.getRangeAt(0).getBoundingClientRect().top - wrapper.getBoundingClientRect().top)
  const scrollTop = Math.round(wrapper.scrollTop)
  return { scrollTop, caret, line: caret + scrollTop, height: wrapper.clientHeight, scene: editor.getWritingSelection()?.focus.sceneId,
    pages: editor.getWritingSceneRoot(id)!.querySelectorAll('.nv-page').length }
}, sceneId)

// Page view gives every scene whole sheets of paper, so the document is taller
// than its prose: a short scene still fills a page, and the last page of a long
// one is mostly blank. Both cases stand the view where only the paper reaches.
const cases = { 'a short scene scrolled down its only page': 12, 'the end of a scene of several pages': 40 }

test('undo in page view leaves the view and the caret where the writer was working', async () => {
  const h = await launchApp('nl-undo-viewport-')
  try {
    const book = await openBook(h, cases)
    for (const scene of book.scenes) {
      await test.step(scene.title, async () => {
        const { frame, root } = await openScene(h, book.chapter, scene, 'Scene')
        await caretAfter(frame, scene.id, 'last')
        const start = await view(frame, scene.id)
        await write(h, frame, scene.id, ' More words.')
        const before = await view(frame, scene.id)
        expect(before.scrollTop).toBeGreaterThan(0)
        expect(before.caret).toBeGreaterThan(0)
        expect(before.caret).toBeLessThan(before.height)

        await h.page.keyboard.press('ControlOrMeta+z')
        await expect(root).not.toContainText('More words.')
        // The scene keeps its paper through the undo instead of being laid out again later.
        expect.soft((await view(frame, scene.id)).pages, 'pages straight after the undo').toBe(before.pages)
        await settle(frame)
        const after = await view(frame, scene.id)
        expect.soft(after.scrollTop, 'scroll position after the undo').toBe(before.scrollTop)
        // The caret is back where the words were typed, on a line the view still shows.
        expect.soft(Math.abs(after.line - start.line), 'caret distance from where the edit began').toBeLessThanOrEqual(2)
        expect(after.caret).toBeGreaterThan(0)
        expect(after.caret).toBeLessThan(after.height)

        await h.page.keyboard.press('ControlOrMeta+Shift+z')
        await expect(root).toContainText('More words.')
        await settle(frame)
        expect((await view(frame, scene.id)).scrollTop).toBe(before.scrollTop)
      })
    }
  } finally { await h.close() }
})

test('undo returns the caret to the passage it changed, not to the one edited before it', async () => {
  const h = await launchApp('nl-undo-caret-')
  try {
    const book = await openBook(h, { Opening: 12, Closing: 40 })
    const [opening, closing] = book.scenes
    const { frame, root } = await openScene(h, book.chapter, opening, 'Manuscript')
    await caretAfter(frame, opening.id, 'first')
    await write(h, frame, opening.id, ' Early.')

    // The writer moves on to the end of the book and keeps writing there.
    await caretAfter(frame, closing.id, 'last')
    const start = await view(frame, closing.id)
    await write(h, frame, closing.id, ' Late.')
    const before = await view(frame, closing.id)
    expect(before.scrollTop).toBeGreaterThan(0)

    await h.page.keyboard.press('ControlOrMeta+z')
    const end = frame.locator(`[data-writing-scene="${closing.id}"]`)
    await expect(end).not.toContainText('Late.')
    await settle(frame)
    const after = await view(frame, closing.id)
    expect.soft(after.scrollTop, 'scroll position after the undo').toBe(before.scrollTop)
    expect.soft(after.scene, 'scene holding the caret after the undo').toBe(closing.id)
    expect.soft(Math.abs(after.line - start.line), 'caret distance from where the edit began').toBeLessThanOrEqual(2)

    // What is typed next lands where the writer is looking, not in the earlier passage.
    await h.page.keyboard.type('X')
    await expect(end.locator('p').last()).toHaveText(/of the page\.X$/)
    await expect(root).toContainText('Early.')
    await expect(root).not.toContainText('X')
  } finally { await h.close() }
})

// Undoing or redoing a scene break replaces the workspace, so the editor is
// rebuilt underneath the writer. The rebuilt editor must come back to the place
// the writer was looking at, with the caret in it and the zoom unchanged.
const liveFrame = (h: Harness): Frame | undefined => h.page.frames().find(candidate => candidate.url().includes('/editor/editor.html'))
const sceneCount = (h: Harness): Promise<number> => h.page.evaluate(() =>
  window.novalistStores.project.getState().chapters.flatMap(chapter => chapter.scenes).length).catch(() => -1)
/** Where the rebuilt editor stands, once it has laid itself out; null while it is still being replaced. */
const rebuiltState = (h: Harness) => liveFrame(h)?.evaluate(() => {
  const editor = window as unknown as LayoutEditor
  const state = editor.NovalistEditorState
  const wrapper = document.getElementById('editor-wrapper')
  if (!wrapper || !state || state.isFocusing || state.pageViewRepaginateScheduled || !document.querySelector('[data-writing-scene]')) return null
  const selection = editor.getWritingSelection()
  const range = document.hasFocus() && window.getSelection()!.rangeCount ? window.getSelection()!.getRangeAt(0) : null
  return { focus: selection ? `${selection.focus.sceneId}@${selection.focus.offset}` : null, hasFocus: document.hasFocus(),
    caret: range ? Math.round(range.getBoundingClientRect().top - wrapper.getBoundingClientRect().top) : null, height: wrapper.clientHeight,
    zoom: getComputedStyle(document.getElementById('editor')!).getPropertyValue('--writing-zoom-scale') }
}).catch(() => null) ?? Promise.resolve(null)
/** The workspace has finished replacing itself and the editor holds the keyboard, so a keypress reaches it. */
async function untilIdle(h: Harness): Promise<void> {
  await expect.poll(() => h.page.evaluate(() => {
    const project = window.novalistStores.project.getState()
    return !project.workspaceBusy && !project.workspaceSuspended && !project.changingSceneStructure && project.workspaceTransitionToken === null
  }).catch(() => false), { timeout: 20_000 }).toBe(true)
  await expect.poll(async () => (await rebuiltState(h))?.hasFocus, { timeout: 20_000 }).toBe(true)
}
async function rebuiltView(h: Harness) {
  let state: Awaited<ReturnType<typeof rebuiltState>> = null
  await expect.poll(async () => (state = await rebuiltState(h)) !== null, { timeout: 20_000 }).toBe(true)
  return state!
}

for (const pageView of [true, false]) for (const scope of ['Manuscript', 'Chapter', 'Scene'] as const) {
  test(`undo and redo of a scene break keep the place, the caret and the zoom (${pageView ? 'page view' : 'normal view'}, ${scope} scope)`, async () => {
    const h = await launchApp('nl-undo-structure-')
    try {
      const book = await seedBook(h, { One: ['A', 'B'], Two: ['C', 'D'] }, 'Undo structure', false)
      const scenes = book.chapters.flatMap(chapter => chapter.scenes.map(scene => ({ chapter: chapter.guid, ...scene })))
      for (const [index, scene] of scenes.entries()) await h.rpc('scenes/write', [scene.chapter, scene.id, prose([12, 30, 25, 40][index]), ''])
      await dismissTour(h.page)
      await resizeWindow(h, 1280, 900)
      await enterWriting(h.page)
      await h.page.evaluate(pages => window.novalistStores.settings.getState().update('global', {
        pageViewEnabled: pages, typewriterScrollEnabled: false, spellCheckEnabled: false, grammarCheckEnabled: false
      }), pageView)
      const last = scenes[3]
      const { frame } = await openScene(h, last.chapter, last, scope, pageView)
      await caretAfter(frame, last.id, 'last')
      // Stand in the middle of the scene, a third of the way down the view.
      const split = await frame.evaluate(id => {
        const editor = window as unknown as LayoutEditor
        const text = editor.getWritingSceneRoot(id)!.querySelectorAll('p')[20].firstChild!
        window.getSelection()!.collapse(text, 10)
        const wrapper = document.getElementById('editor-wrapper')!
        wrapper.scrollTop += window.getSelection()!.getRangeAt(0).getBoundingClientRect().top - wrapper.getBoundingClientRect().top - wrapper.clientHeight / 3
        return editor.getWritingSelection()!.focus.offset
      }, last.id)
      await settle(frame)
      await frame.evaluate(() => (window as unknown as LayoutEditor).requestWritingStructure('sceneBreak'))
      await expect.poll(() => sceneCount(h), { timeout: 20_000 }).toBe(5)
      const created = (await h.page.evaluate(() => window.novalistStores.project.getState().chapters.flatMap(chapter => chapter.scenes.map(scene => scene.id))))
        .find(id => !scenes.some(scene => scene.id === id))!
      await expect.poll(async () => (await rebuiltState(h))?.focus).toBe(`${created}@0`)
      await untilIdle(h)
      const broken = await rebuiltView(h)

      await h.page.keyboard.press('ControlOrMeta+z')
      await expect.poll(() => sceneCount(h), { timeout: 20_000 }).toBe(4)
      await expect.poll(async () => (await rebuiltState(h))?.focus, { message: 'caret after the undo', timeout: 20_000 }).toBe(`${last.id}@${split}`)
      await untilIdle(h)
      const undone = await rebuiltView(h)
      expect(undone.hasFocus).toBe(true)
      expect(Math.abs(undone.caret! - broken.caret!), 'place in the view after the undo').toBeLessThanOrEqual(2)
      expect(undone.zoom, 'zoom after the undo').toBe(broken.zoom)

      await h.page.keyboard.press('ControlOrMeta+Shift+z')
      await expect.poll(() => sceneCount(h), { timeout: 20_000 }).toBe(5)
      await expect.poll(async () => (await rebuiltState(h))?.focus, { message: 'caret after the redo', timeout: 20_000 }).toBe(`${created}@0`)
      const redone = await rebuiltView(h)
      expect(Math.abs(redone.caret! - undone.caret!), 'place in the view after the redo').toBeLessThanOrEqual(2)
      expect(redone.caret!).toBeGreaterThanOrEqual(0)
      expect(redone.caret!).toBeLessThan(redone.height)
      expect(redone.zoom, 'zoom after the redo').toBe(broken.zoom)

      // Typing carries on where the writer was, not at the top of the document.
      await h.page.keyboard.type('X')
      await expect(liveFrame(h)!.locator(`[data-writing-scene="${created}"] p`).first()).toHaveText(/^X20: a sentence/)
    } finally { await h.close() }
  })
}

test('page zoom comes back when the view widens again without the window resizing', async () => {
  const h = await launchApp('nl-undo-zoom-')
  try {
    const book = await openBook(h, { Only: 12 })
    const { frame } = await openScene(h, book.chapter, book.scenes[0], 'Scene')
    const zoom = () => frame.evaluate(() => getComputedStyle(document.getElementById('editor')!).getPropertyValue('--writing-zoom-scale'))
    const before = await zoom()
    // A rebuilt editor can measure its zoom cap while the view is still narrower than it ends up.
    await frame.evaluate(async scale => {
      const wrapper = document.getElementById('editor-wrapper')!
      wrapper.style.width = '40%'
      ;(window as unknown as LayoutEditor).setWritingZoom(Number(scale))
      await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
      wrapper.style.removeProperty('width')
    }, before)
    expect(before).not.toBe('')
    await expect.poll(zoom).toBe(before)
  } finally { await h.close() }
})
