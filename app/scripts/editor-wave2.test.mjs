import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import vm from 'node:vm'
import { fileURLToPath } from 'node:url'
import { MessageChannel } from 'node:worker_threads'
import { JSDOM } from 'jsdom'
import { build, transformSync } from 'esbuild'
import { loadRendererSource } from './renderer-source-loader.mjs'
import { writingTextMapping } from '../src/renderer/src/views/editor/writingTextMapping.ts'

const editorDir = new URL('../src/renderer/public/editor/', import.meta.url)
const appDir = fileURLToPath(new URL('..', import.meta.url))
const readEditor = name => readFileSync(new URL(name, editorDir), 'utf8')

function createEditorDom(html = '<p>Hello world</p>') {
  const dom = new JSDOM(`<!DOCTYPE html><body><div id="editor-wrapper"><div id="editor" contenteditable="true">${html}</div></div><div id="context-menu"></div><div id="grammar-popup"><button class="gp-dismiss"></button></div><div id="grammar-status-bar"><span id="status-throbber"></span><span id="status-check-done"></span><span id="status-grammar-count-container"><span id="status-grammar-count"></span></span><span id="status-punctuation-count-container"><span id="status-punctuation-count"></span></span></div><div id="floating-toolbar"><button id="ft-bold"></button><button id="ft-italic"></button><button id="ft-underline"></button><button id="ft-strike"></button><button id="ft-highlight"></button><select id="ft-style"><option value=""></option></select><select id="ft-structure"><option value=""></option></select></div></body>`, {
    url: 'https://fixture.invalid/editor/editor.html',
    runScripts: 'outside-only',
    pretendToBeVisual: true
  })
  const w = dom.window
  const editor = w.document.getElementById('editor')
  const wrapper = w.document.getElementById('editor-wrapper')
  w.NovalistEditorState = {
    editor,
    wrapper,
    isSettingContent: false,
    isComposing: false,
    suggestionMode: false,
    suggestionAuthor: 'Alice',
    grammarIssues: [],
    dismissedGrammarIssues: new Map(),
    spellingDictionary: new Set(),
    entityNames: [],
    contextMenu: w.document.getElementById('context-menu'),
    contextMenuLabels: {},
    floatingToolbar: w.document.getElementById('floating-toolbar'),
    PARAGRAPH_STYLE_PREFIX: 'nv-style-',
    completionWords: [],
    completionTrigger: 3,
    completionState: null,
    completionMatches: [],
    completionIndex: 0,
    slashState: null,
    slashFiltered: [],
    slashSelectedIndex: 0,
    mentionState: null,
    inlineActions: [],
    commentsState: new Map()
  }
  w.sendMessage = () => {}
  w.isCompositionInput = e => Boolean(w.NovalistEditorState.isComposing || e?.isComposing || e?.keyCode === 229)
  w.sceneContentFragment = markup => {
    const t = w.document.createElement('template')
    t.innerHTML = markup
    return t.content
  }
  w.pastedSceneFragment = w.sceneContentFragment
  w.sanitizeSceneFragment = w.sceneContentFragment
  w.toDisplayImages = () => {}
  w.refreshSceneBreakClasses = () => {}
  w.reapplyReadability = () => {}
  w.captureDictationPosition = () => null
  w.restoreDictationPosition = () => {}
  w.setWritingScroll = () => {}
  w.hideGrammarPopup = () => {}
  w.showGrammarPopup = () => {}
  w.updateGrammarStatusBar = () => {}
  w.updateFloatingToolbar = () => {}
  w.cancelWritingReveal = () => {}
  w.requestGrammarCheck = () => {}
  w.requestReadability = () => {}
  w.clearReadability = () => {}
  w.scheduleCommentRender = () => {}
  w.setSceneContext = () => {}
  w.getContainingBlock = node => (node.nodeType === 1 ? node : node.parentElement)?.closest('p,h1,h2,h3,h4,h5,h6,li,blockquote,div') || null
  w.blockOf = w.getContainingBlock
  w.grammarIssueRange = idx => {
    const spans = w.document.querySelectorAll(`.grammar-issue[data-issue-index="${idx}"]`)
    if (!spans.length) return null
    const r = w.document.createRange()
    r.setStartBefore(spans[0])
    r.setEndAfter(spans[spans.length - 1])
    return r
  }
  w.document.execCommand = () => true
  w.document.queryCommandState = () => false
  return { dom, w, editor }
}

// ── Bugs #1 & #5: Suggestion Mode input events + own <ins> deletion + cross-paragraph delete ──
test('Suggestion Mode dispatches input on insert/delete, removes own <ins> directly, and never nests <p> in <del>', t => {
  const { dom, w, editor } = createEditorDom('<p>Hello world</p><p>Second line</p>')
  t.after(() => dom.window.close())
  w.eval(readEditor('suggestions.js'))
  w.eval(readEditor('suggestion-events.js'))
  w.setSuggestionMode(true, 'Alice')

  let inputEvents = 0
  editor.addEventListener('input', () => { inputEvents++ })

  // 1. Insert text dispatches input
  const firstText = editor.querySelector('p').firstChild
  const sel = w.getSelection()
  const r1 = w.document.createRange()
  r1.setStart(firstText, 5)
  r1.collapse(true)
  sel.removeAllRanges()
  sel.addRange(r1)
  const insertEv = new w.Event('beforeinput', { cancelable: true })
  insertEv.inputType = 'insertText'
  insertEv.data = '!'
  editor.dispatchEvent(insertEv)
  assert.equal(insertEv.defaultPrevented, true)
  assert.equal(inputEvents, 1)
  assert.equal(editor.querySelector('ins[data-nl-change]').textContent, '!')

  // 2. Deleting own <ins> removes it directly without creating <del> and dispatches input
  const insText = editor.querySelector('ins[data-nl-change]').firstChild
  const r2 = w.document.createRange()
  r2.setStart(insText, 0)
  r2.setEnd(insText, 1)
  sel.removeAllRanges()
  sel.addRange(r2)
  const delOwn = new w.Event('beforeinput', { cancelable: true })
  delOwn.inputType = 'deleteContentBackward'
  editor.dispatchEvent(delOwn)
  assert.equal(inputEvents, 2)
  assert.equal(editor.querySelector('ins'), null)
  assert.equal(editor.querySelector('del'), null)

  // 3. Cross-paragraph delete wraps text per paragraph without putting <p> inside <del>
  const [p1, p2] = editor.querySelectorAll('p')
  p1.normalize()
  const r3 = w.document.createRange()
  r3.setStart(p1.firstChild, 6) // "world"
  r3.setEnd(p2.firstChild, 6) // "Second"
  sel.removeAllRanges()
  sel.addRange(r3)
  const delCross = new w.Event('beforeinput', { cancelable: true })
  delCross.inputType = 'deleteContentBackward'
  editor.dispatchEvent(delCross)
  assert.equal(inputEvents, 3)
  assert.equal(editor.querySelector('del p'), null, '<p> must never be nested inside <del>')
  const dels = [...editor.querySelectorAll('del[data-nl-change]')]
  assert.equal(dels.length, 2)
  assert.deepEqual(dels.map(d => d.textContent), ['world', 'Second'])
})

// ── Bug #2: Backspace/Delete on empty paragraphs, images, and <hr> at scene boundaries ──
test('writingBeforeInput allows deleting leading/trailing blank paragraphs, images, and <hr> while blocking true scene edges', t => {
  const { dom, w, editor } = createEditorDom('')
  t.after(() => dom.window.close())
  w.eval(readEditor('shortcut-key.js'))
  w.eval(readEditor('writing-selection.js'))
  w.eval(readEditor('writing-document.js'))
  w.eval(readEditor('writing-transactions.js'))
  w.NovalistWritingDocument.enabled = true

  const fireDelete = (html, setCaret, inputType) => {
    editor.innerHTML = `<section data-writing-scene="s1">${html}</section>`
    const root = editor.querySelector('[data-writing-scene]')
    w.NovalistWritingDocument.order = ['s1']
    w.NovalistWritingDocument.scenes = new Map([['s1', { root, snapshot: { sceneId: 's1', html }, normalized: html }]])
    const r = w.document.createRange()
    setCaret(root, r)
    const sel = w.getSelection()
    sel.removeAllRanges()
    sel.addRange(r)
    const ev = new w.Event('beforeinput', { cancelable: true })
    ev.inputType = inputType
    editor.dispatchEvent(ev)
    return ev.defaultPrevented
  }

  // Leading blank paragraph before text: Backspace must NOT be blocked
  assert.equal(fireDelete('<p><br></p><p>Hello</p>', (root, r) => { r.setStart(root.children[1].firstChild, 0); r.collapse(true) }, 'deleteContentBackward'), false)
  // Trailing blank paragraph after text: Delete must NOT be blocked
  assert.equal(fireDelete('<p>Hello</p><p><br></p>', (root, r) => { r.setStart(root.children[0].firstChild, 5); r.collapse(true) }, 'deleteContentForward'), false)
  // Image before caret: Backspace must NOT be blocked
  assert.equal(fireDelete('<p><img src="a.png"></p>', (root, r) => { r.setStart(root.firstChild, 1); r.collapse(true) }, 'deleteContentBackward'), false)
  // <hr> before paragraph: Backspace must NOT be blocked
  assert.equal(fireDelete('<hr><p>Hi</p>', (root, r) => { r.setStart(root.children[1].firstChild, 0); r.collapse(true) }, 'deleteContentBackward'), false)
  // True start of single paragraph: Backspace MUST be blocked
  assert.equal(fireDelete('<p>Hello</p>', (root, r) => { r.setStart(root.firstChild.firstChild, 0); r.collapse(true) }, 'deleteContentBackward'), true)
  // True end of single empty paragraph: both Backspace and Delete MUST be blocked
  assert.equal(fireDelete('<p><br></p>', (root, r) => { r.setStart(root.firstChild, 0); r.collapse(true) }, 'deleteContentBackward'), true)
  assert.equal(fireDelete('<p><br></p>', (root, r) => { r.setStart(root.firstChild, 0); r.collapse(true) }, 'deleteContentForward'), true)
})

// ── Bug #3: macOS Option+Backspace/Delete, Cmd+Backspace/Delete, Option+Arrow, Option-composed chars ──
test('isTextEditingShortcut preserves macOS Option/Cmd editing and Option-composed characters without stealing Ctrl+Alt splits', () => {
  const shared = vm.createContext({})
  vm.runInContext(readEditor('shortcut-key.js'), shared)
  const macCtx = vm.createContext({ window: shared, navigator: { platform: 'MacIntel' } })
  vm.runInContext(readEditor('clipboard-focus.js'), macCtx)

  assert.equal(macCtx.isTextEditingShortcut({ key: 'Backspace', code: 'Backspace', altKey: true }), true)
  assert.equal(macCtx.isTextEditingShortcut({ key: 'Delete', code: 'Delete', altKey: true }), true)
  assert.equal(macCtx.isTextEditingShortcut({ key: 'Backspace', code: 'Backspace', metaKey: true }), true)
  assert.equal(macCtx.isTextEditingShortcut({ key: 'Delete', code: 'Delete', metaKey: true }), true)
  assert.equal(macCtx.isTextEditingShortcut({ key: 'ArrowLeft', code: 'ArrowLeft', altKey: true }), true)
  assert.equal(macCtx.isTextEditingShortcut({ key: 'ArrowRight', code: 'ArrowRight', altKey: true, shiftKey: true }), true)
  assert.equal(macCtx.isTextEditingShortcut({ key: '@', code: 'KeyL', altKey: true }), true)
  assert.equal(macCtx.isTextEditingShortcut({ key: 'Dead', code: 'KeyE', altKey: true }), true)
  assert.equal(macCtx.isTextEditingShortcut({ key: '–', code: 'Minus', altKey: true }), true)
  // Split-pane Ctrl+Alt+Arrow and Ctrl+Alt+Backspace still forward to host
  assert.equal(macCtx.isTextEditingShortcut({ key: 'ArrowRight', code: 'ArrowRight', ctrlKey: true, altKey: true }), false)
  assert.equal(macCtx.isTextEditingShortcut({ key: 'ArrowDown', code: 'ArrowDown', ctrlKey: true, altKey: true }), false)
  assert.equal(macCtx.isTextEditingShortcut({ key: 'Backspace', code: 'Backspace', ctrlKey: true, altKey: true }), false)

  // Non-Apple platforms still forward Alt+letter custom hotkeys
  const winCtx = vm.createContext({ window: shared, navigator: { platform: 'Win32' } })
  vm.runInContext(readEditor('clipboard-focus.js'), winCtx)
  assert.equal(winCtx.isTextEditingShortcut({ key: 'f', code: 'KeyF', altKey: true }), false)
})

// ── Bug #4: Suggestion Mode skips auto-replacements in typing-events.js ──
test('typing-events beforeinput skips auto-replacement when suggestionMode is active or defaultPrevented', t => {
  const { dom, w, editor } = createEditorDom('<p>well</p>')
  t.after(() => dom.window.close())
  let replacedCalls = 0
  w.handleEditorInput = () => {}
  w.tryAutoReplace = () => { replacedCalls++; return { replacement: '—', backtrack: 1 } }
  w.eval(readEditor('typing-events.js'))
  w.NovalistEditorState.suggestionMode = true

  const ev = new w.Event('beforeinput', { cancelable: true })
  ev.inputType = 'insertText'
  ev.data = '-'
  editor.dispatchEvent(ev)
  assert.equal(replacedCalls, 0)
  assert.equal(ev.defaultPrevented, false)
})

// ── Bugs #6 & #15: Stale grammar underlines on scene switch + overlapping highlights ──
test('setWritingServiceScene clears previous scene highlights and applyGrammarHighlights drops overlapping spans cleanly', t => {
  const { dom, w, editor } = createEditorDom('<section data-writing-scene="s1"><p>The very quick fox</p></section><section data-writing-scene="s2"><p>Second scene text</p></section>')
  t.after(() => dom.window.close())
  w.eval(readEditor('writing-selection.js'))
  w.eval(readEditor('writing-document.js'))
  w.eval(readEditor('grammar-highlights.js'))
  w.eval(readEditor('proofing-toolbar.js'))

  const [s1, s2] = editor.querySelectorAll('[data-writing-scene]')
  w.NovalistWritingDocument.enabled = true
  w.NovalistWritingDocument.order = ['s1', 's2']
  w.NovalistWritingDocument.scenes = new Map([
    ['s1', { root: s1, snapshot: { sceneId: 's1' } }],
    ['s2', { root: s2, snapshot: { sceneId: 's2' } }]
  ])
  w.NovalistWritingDocument.activeId = 's1'

  // Overlapping issues in s1: [0,8) overlaps [4,14), [15,18) is separate
  w.NovalistEditorState.grammarIssues = [
    { offset: 0, length: 8, type: 'grammar', message: 'A' },
    { offset: 4, length: 10, type: 'style', message: 'B' },
    { offset: 15, length: 3, type: 'spelling', message: 'C' }
  ]
  w.applyGrammarHighlights()
  const spans = [...s1.querySelectorAll('.grammar-issue')]
  assert.equal(spans.length, 2)
  assert.equal(w.NovalistEditorState.grammarIssues.length, 2)
  assert.deepEqual(spans.map(s => s.textContent), ['The very', 'fox'])
  assert.deepEqual(spans.map(s => s.getAttribute('data-issue-index')), ['0', '1'])

  // Switching to s2 must remove s1's grammar underlines
  w.setWritingServiceScene('s2')
  assert.equal(s1.querySelectorAll('.grammar-issue').length, 0)
})

// ── Bug #7: Native Electron spelling context menu in non-prose fields ──
test('attachSpellingMenu shows native spelling menu outside prose iframe and forwards suggestions inside prose iframe', () => {
  const popups = []
  const sent = []
  let handler = null
  const spell = loadRendererSource('../main/spellcheck.ts', {
    electron: {
      ipcMain: { on() {}, handle() {} },
      BrowserWindow: class {},
      Menu: { buildFromTemplate: tpl => ({ tpl, popup: opts => popups.push({ tpl, opts }) }) },
      session: { defaultSession: { addWordToSpellCheckerDictionary() {}, availableSpellCheckerLanguages: [] } }
    }
  })

  const win = {
    webContents: {
      on: (name, fn) => { if (name === 'context-menu') handler = fn },
      send: (ch, payload) => sent.push({ ch, payload }),
      replaceMisspelling() {}
    }
  }
  spell.attachSpellingMenu(win, () => ({ addToDictionary: 'Add', noSuggestions: 'None' }))

  // Non-prose field (main renderer URL) -> native popup MUST show, no prose spelling-context hijack
  handler({}, { frameURL: 'file:///app/index.html', isEditable: true, misspelledWord: 'teh', dictionarySuggestions: ['the'] })
  assert.equal(popups.length, 1)
  assert.equal(popups[0].tpl[0].label, 'the')
  assert.equal(sent.length, 0)

  // Prose iframe URL -> sends novalist:spelling-context and suppresses native popup
  handler({}, { frameURL: 'file:///app/editor/editor.html', isEditable: true, misspelledWord: 'teh', dictionarySuggestions: ['the'] })
  assert.equal(popups.length, 1)
  assert.equal(sent.length, 1)
  assert.equal(sent[0].ch, 'novalist:spelling-context')
  assert.equal(sent[0].payload.word, 'teh')
})

// ── Bugs #8 & #19: toggleHighlight and wrapSelectionAsComment across paragraphs + input events ──
test('toggleHighlight and wrapSelectionAsComment wrap per paragraph without nesting <p> inside <span> and dispatch input', t => {
  const { dom, w, editor } = createEditorDom('<p>Alpha beta</p><p>Gamma delta</p>')
  t.after(() => dom.window.close())
  w.findEntityAtCaret = () => null
  w.proseBlocks = () => [...editor.querySelectorAll('p')]
  w.eval(readEditor('formatting.js'))
  w.eval(readEditor('annotations.js'))

  let inputs = 0
  editor.addEventListener('input', () => { inputs++ })

  const [p1, p2] = editor.querySelectorAll('p')
  editor.focus()
  const sel = w.getSelection()
  const r = w.document.createRange()
  r.setStart(p1.firstChild, 6)
  r.setEnd(p2.firstChild, 5)
  sel.removeAllRanges()
  sel.addRange(r)

  w.toggleHighlight()
  assert.equal(inputs, 1)
  assert.equal(editor.querySelector('.nv-highlight p'), null)
  assert.deepEqual([...editor.querySelectorAll('.nv-highlight')].map(s => s.textContent), ['beta', 'Gamma'])

  // Unhighlight also dispatches input
  const firstHl = editor.querySelector('.nv-highlight').firstChild
  const rUn = w.document.createRange()
  rUn.setStart(firstHl, 0)
  rUn.setEnd(firstHl, 4)
  sel.removeAllRanges()
  sel.addRange(rUn)
  w.toggleHighlight()
  assert.equal(inputs, 2)

  // Comment across paragraphs
  p1.normalize()
  p2.normalize()
  const rC = w.document.createRange()
  rC.setStart(p1.firstChild, 0)
  rC.setEnd(p2.lastChild, 5)
  sel.removeAllRanges()
  sel.addRange(rC)
  const anchor = w.wrapSelectionAsComment('cm-1')
  assert.ok(anchor.includes('Alpha'))
  assert.equal(editor.querySelector('.nv-comment p'), null)
  assert.equal(editor.querySelectorAll('span.nv-comment[data-comment-id="cm-1"]').length >= 2, true)
  assert.equal(inputs, 3)

  // Single-block inline bold selection (including scene-clipped ranges) keeps .nv-comment > b
  editor.innerHTML = '<div data-writing-scene="a"><p>First <b>scene.</b></p></div><div data-writing-scene="b"><p><b>Second</b> scene.</p></div>'
  const sceneA = editor.querySelector('[data-writing-scene="a"]')
  const sceneB = editor.querySelector('[data-writing-scene="b"]')
  const rA = w.document.createRange()
  rA.setStart(sceneA.querySelector('b').firstChild, 0)
  rA.setEnd(sceneA, sceneA.childNodes.length)
  sel.removeAllRanges()
  sel.addRange(rA)
  assert.equal(w.wrapSelectionAsComment('shared-id'), 'scene.')
  assert.equal(sceneA.querySelectorAll('.nv-comment b').length, 1)
  assert.equal(sceneA.querySelector('.nv-comment p'), null)

  const rB = w.document.createRange()
  rB.setStart(sceneB, 0)
  rB.setEnd(sceneB.querySelector('b').firstChild, 6)
  sel.removeAllRanges()
  sel.addRange(rB)
  assert.equal(w.wrapSelectionAsComment('shared-id'), 'Second')
  assert.equal(sceneB.querySelectorAll('.nv-comment b').length, 1)
  assert.equal(sceneB.querySelector('.nv-comment p'), null)
})

// ── Bug #9: CleanupDialog flushes pending writes and refreshes WritingDocumentRegistry & project store ──
test('CleanupDialog flushes pending writes before cleanup/run and refreshes writing owners + project state afterward', async t => {
  const bundle = await build({
    stdin: {
      resolveDir: appDir,
      loader: 'tsx',
      contents: `
        import { act } from 'react'
        import { createRoot } from 'react-dom/client'
        import { CleanupDialog } from './src/renderer/src/shell/CleanupDialog'
        const root = createRoot(document.body.appendChild(document.createElement('main')))
        export { act }
        export const mount = () => act(async () => root.render(<CleanupDialog onClose={() => {}} />))
        export const close = () => act(async () => root.unmount())
      `
    },
    bundle: true, write: false, format: 'iife', globalName: 'cleanupFixture', jsx: 'automatic',
    define: { 'process.env.NODE_ENV': '"development"' },
    plugins: [{
      name: 'cleanup-mocks',
      setup(builder) {
        const mods = {
          'react-i18next': 'export const useTranslation = () => ({ t: k => k })',
          client: 'export const rpc = { request: (...args) => window.rpcRequest(...args) }',
          pendingWrites: 'export const flushPendingWrites = () => window.events.push("flushPendingWrites")',
          projectStore: 'export const useProjectStore = Object.assign(sel => sel(window.project), { getState: () => window.project })',
          settingsStore: 'export const useSettingsStore = sel => sel({ view: { effective: { autoReplacementEnabled: true } } })',
          writingExternalRefresh: 'export const refreshWritingOwners = ctx => { window.events.push(["refreshWritingOwners", ctx]); return Promise.resolve([]) }',
          backEvents: 'export const dismissOnAndroidBack = () => {}'
        }
        builder.onResolve({ filter: /.*/ }, args => {
          if (args.path === 'react-dom/client') return
          const key = args.path.split('/').at(-1)
          if (Object.hasOwn(mods, key)) return { path: key, namespace: 'cleanup-mock' }
        })
        builder.onLoad({ filter: /.*/, namespace: 'cleanup-mock' }, args => ({ contents: mods[args.path] }))
      }
    }]
  })
  const dom = new JSDOM('<body></body>', { url: 'http://localhost', runScripts: 'outside-only' })
  const w = dom.window
  const channels = []
  w.MessageChannel = class extends MessageChannel { constructor() { super(); channels.push(this) } }
  w.IS_REACT_ACT_ENVIRONMENT = true
  w.novalist = { isMobile: false }
  w.events = []
  w.project = {
    chapters: [], openChapterGuid: null, projectPath: '/book', workspaceEpoch: 7,
    flushPendingSave: () => { w.events.push('flushPendingSave'); return Promise.resolve() },
    refreshWorkspaceEditors: () => { w.events.push('refreshWorkspaceEditors'); return Promise.resolve() },
    applyState: state => { w.events.push(['applyState', state.projectName]) }
  }
  w.rpcRequest = async method => {
    w.events.push(['rpc', method])
    if (method === 'cleanup/run') return { scenesConsidered: 1, scenesChanged: 1, changedTitles: ['Opening'] }
    if (method === 'project/getState') return { projectName: 'Cleaned' }
    return {}
  }
  w.eval(bundle.outputFiles[0].text)
  t.after(async () => { await w.cleanupFixture.close(); w.close(); for (const ch of channels) { ch.port1.close(); ch.port2.close() } })
  await w.cleanupFixture.mount()
  const runBtn = [...w.document.querySelectorAll('button')].find(b => b.textContent === 'cleanup.run')
  await w.cleanupFixture.act(async () => { runBtn.click() })
  assert.deepEqual(JSON.parse(JSON.stringify(w.events)), [
    'flushPendingWrites',
    'flushPendingSave',
    ['rpc', 'cleanup/run'],
    ['refreshWritingOwners', { workspaceId: '/book', workspaceEpoch: 7 }],
    'refreshWorkspaceEditors',
    ['rpc', 'project/getState'],
    ['applyState', 'Cleaned']
  ])
})

// ── Bug #10: Cross-scene / cross-scope Undo navigates to unmounted scene ──
test('WritingPaneController.changeHistory navigates when undone scene is outside the mounted scope', async () => {
  const returned = []
  const restored = []
  let historyResult = { status: 'applied', selection: { anchor: { sceneId: 'scene-a', offset: 2 }, focus: { sceneId: 'scene-a', offset: 2 } } }
  const { WritingPaneController } = loadRendererSource('src/views/editor/writingPaneController.ts', {
    '../../stores/projectStore': { useProjectStore: { getState: () => ({}) }, editorPane: () => ({}) },
    '../../stores/shellStore': { useShellStore: { getState: () => ({ activePaneId: 'pane-1' }) } },
    '../../stores/writingHistory': {
      acceptSharedWritingTransaction() {}, acceptWritingTransaction() {},
      getWritingHistory: () => ({ undo: async () => historyResult, redo: async () => historyResult })
    },
    '../../collaboration/sharedWritingSessions': {},
    '../../collaboration/SharedWritingHistory': { SharedWritingHistory: class {} },
    '../../collaboration/WritingSharedPresence': { WritingSharedPresence: class { update() {} close() {} } },
    '../../collaboration/sharedWritingAnnotations': {},
    '../../collaboration/sharedProjectNotifications': {},
    './writingServiceScheduler': { WritingServiceScheduler: class {} },
    './writingAnnotationRefresh': {},
    '../../stores/writingEditingClaims': { writingEditingClaims: { blur() {} } },
    './writingTextMapping': { writingTextMapping },
    './writingNavigation': { registerWritingNavigation: () => () => {} },
    './writingHistoryReturn': {
      receiveWritingHistoryReturn: () => () => {},
      takeWritingHistoryReturn: () => null,
      returnToWritingHistoryPosition: (paneId, pos) => returned.push({ paneId, pos })
    },
    './writingAnnotationMessages': { applyWritingAnnotations() {}, handleWritingAnnotationMessage: () => false, pushWritingAnnotations() {} },
    './writingAnnotationTransfers': {}
  }, { crypto: globalThis.crypto }, transformSync(readFileSync(
    new URL('../src/renderer/src/views/editor/writingPaneController.ts', import.meta.url), 'utf8'
  ), { loader: 'ts', format: 'cjs' }).code)

  const controller = new WritingPaneController('pane-1', { ready() {}, selection() {}, projection() {}, error() {}, structure() {} })
  controller.registry = { context: { workspaceId: 'w', workspaceEpoch: 1, bookId: 'b', draftId: 'd' } }
  const fakeEditor = {
    configureWritingTextMapping() {}, setWritingContext() {}, setWritingStructureEnabled() {},
    captureWritingChanges: () => [],
    writingServiceState: () => null,
    getWritingSelection: () => null,
    getWritingSceneRoot: id => id === 'scene-b' ? { isConnected: true } : null,
    restoreWritingSelection: sel => restored.push(sel),
    document: { getElementById: () => null }
  }
  controller.references = new Map([['scene-b', { bookId: 'b', draftId: 'd', chapterGuid: 'c', sceneId: 'scene-b' }]])
  controller.ready(fakeEditor)

  // Undo targets unmounted scene-a -> must navigate via returnToWritingHistoryPosition
  controller.message({ type: 'writingHistoryRequested', direction: 'undo' })
  await new Promise(r => setImmediate(r))
  assert.equal(returned.length, 1)
  assert.equal(returned[0].pos.selection.focus.sceneId, 'scene-a')
  assert.equal(restored.length, 0)

  // Undo targets mounted scene-b -> restores in place
  historyResult = { status: 'applied', selection: { anchor: { sceneId: 'scene-b', offset: 1 }, focus: { sceneId: 'scene-b', offset: 1 } } }
  controller.message({ type: 'writingHistoryRequested', direction: 'undo' })
  await new Promise(r => setImmediate(r))
  assert.equal(restored.length, 1)
  assert.equal(restored[0].focus.sceneId, 'scene-b')
})

// ── Bug #11: #completion-picker & #slash-picker CSS, selectionchange closing, acceptCompletion node check ──
test('completion and slash pickers have fixed CSS, close on selectionchange, and guard acceptCompletion when caret moved', t => {
  const html = readEditor('editor.html')
  assert.match(html, /#completion-picker,\s*#slash-picker\s*\{[\s\S]*?position:\s*fixed;/)

  const { dom, w, editor } = createEditorDom('<p>hello</p><p>other</p>')
  t.after(() => dom.window.close())
  w.handleEditorInput = () => {}
  w.notifyFormattingChanged = () => {}
  w.getCaretPosition = () => ({ line: 1, column: 1 })
  w.eval(readEditor('completion.js'))
  w.eval(readEditor('slash-commands.js'))
  w.eval(readEditor('typing-events.js'))

  const [p1, p2] = editor.querySelectorAll('p')
  w.NovalistEditorState.completionState = { node: p1.firstChild, start: 0, query: 'hel' }
  w.NovalistEditorState.completionMatches = ['helloWorld']

  // Move caret to p2 and call acceptCompletion -> must NOT corrupt p1
  const sel = w.getSelection()
  const r2 = w.document.createRange()
  r2.setStart(p2.firstChild, 2)
  r2.collapse(true)
  sel.removeAllRanges()
  sel.addRange(r2)
  w.acceptCompletion(0)
  assert.equal(p1.textContent, 'hello')
  assert.equal(w.NovalistEditorState.completionState, null)

  // selectionchange closes completionState and slashState when caret leaves their node
  w.NovalistEditorState.completionState = { node: p1.firstChild, start: 0, query: 'hel' }
  w.NovalistEditorState.slashState = { node: p1.firstChild, atOffset: 0, query: 'cmd' }
  w.document.dispatchEvent(new w.Event('selectionchange'))
  assert.equal(w.NovalistEditorState.completionState, null)
  assert.equal(w.NovalistEditorState.slashState, null)
})

// ── Bug #13: Find & Replace Codex titles + Replace Notes store reload ──
test('findReplaceSearch preserves Codex titles and reloads project state after replaceWritingNotes', async () => {
  let appliedState = null
  const search = loadRendererSource('src/shell/findReplaceSearch.ts', {
    '../rpc/client': { rpc: { request: async method => method === 'project/getState' ? { projectName: 'Updated' } : null } },
    '../stores/projectStore': { useProjectStore: { getState: () => ({ applyState: state => { appliedState = state } }) } },
    '../views/editor/writingSearchHost': {
      findWriting: async () => ({
        targets: [],
        matches: [
          { ref: { bookId: 'b', draftId: '', chapterGuid: '', sceneId: '' }, field: 'codex', index: 0, length: 4, hash: 'Aria', revision: 0, before: '', matchedText: 'Aria', after: '' },
          { ref: { bookId: 'b', draftId: 'd', chapterGuid: 'c', sceneId: 's' }, field: 'notes', index: 0, length: 4, hash: '', revision: 0, before: '', matchedText: 'note', after: '' }
        ]
      }),
      replaceWriting: async () => ({ count: 0 }),
      replaceWritingNotes: async () => 1,
      revealWritingMatch: async () => {}
    },
    '../views/editor/writingSearch': { searchRefKey: ref => JSON.stringify(ref) }
  }, { window: { novalist: { isMobile: false } } })

  const res = await search.searchManuscript({ pattern: 'Aria', matchCase: false, wholeWord: false, useRegex: false, includeCodex: true, includeSceneNotes: true }, 'ActiveBook')
  assert.equal(res.matches[0].sceneTitle, 'Aria')
  assert.equal(res.matches[0].chapterTitle, 'Aria')

  const outcome = await res.replace([res.matches[1]], 'updated', 'notes')
  assert.equal(outcome.count, 1)
  assert.equal(appliedState?.projectName, 'Updated')
})

// ── Bug #14: writingTextMapping block separators ──
test('writingTextMapping emits newlines for h1-h6, li, blockquote, div (excluding .nv-page) and round-trips offsets', () => {
  const doc = new JSDOM('<main><div class="nv-page"><h1>Title</h1><ul><li>Alpha</li><li>Beta</li></ul><blockquote>Quote</blockquote><div>Box</div></div></main>').window.document
  const root = doc.querySelector('main')
  const text = writingTextMapping.parts(root).map(p => p.text).join('')
  assert.equal(text, 'Title\nAlpha\nBeta\nQuote\nBox\n')

  const betaText = doc.querySelectorAll('li')[1].firstChild
  assert.equal(writingTextMapping.offset(root, betaText, 2), 'Title\nAlpha\nBe'.length)
  const pt = writingTextMapping.domPoint(root, 'Title\nAlpha\nBe'.length)
  assert.equal(pt.node, betaText)
  assert.equal(pt.offset, 2)
})

// ── Bug #16: Split-pane spellcheck context menu delivers to inactive pane with visible menu ──
test('deliverSpellingContext delivers suggestions to whichever editor iframe has #context-menu.visible', () => {
  const receivedA = []
  const receivedB = []
  const dom = new JSDOM('<body><iframe title="editor"></iframe><iframe title="editor"></iframe></body>')
  const [frameA, frameB] = dom.window.document.querySelectorAll('iframe')
  Object.defineProperty(frameA, 'contentDocument', { value: new JSDOM('<div id="context-menu"></div>').window.document })
  Object.defineProperty(frameA, 'contentWindow', { value: { setSpellingSuggestions: (w, s) => receivedA.push([w, s]) } })
  Object.defineProperty(frameB, 'contentDocument', { value: new JSDOM('<div id="context-menu" class="visible"></div>').window.document })
  Object.defineProperty(frameB, 'contentWindow', { value: { setSpellingSuggestions: (w, s) => receivedB.push([w, s]) } })

  const sync = loadRendererSource('src/views/editor/useEditorSynchronization.ts', {
    react: { useEffect() {}, useLayoutEffect() {} },
    '../../stores/editorBridgeStore': { useEditorBridge: { getState: () => ({ editor: frameA.contentWindow }) } },
    '../../stores/projectStore': { editorPane: () => ({}), useProjectStore: { getState: () => ({}) } },
    '../../stores/shellStore': { useShellStore: { getState: () => ({}) } },
    '../../stores/pendingWrites': { registerPendingWrite: () => () => {} },
    '../../collaboration/sharedEditors': { captureSharedEditor: () => false, syncSharedEditor: () => null }
  }, { document: dom.window.document })

  sync.deliverSpellingContext('teh', ['the'])
  assert.equal(receivedA.length, 0)
  assert.deepEqual(receivedB, [['teh', ['the']]])
  dom.window.close()
})

// ── Bug #17: Floating toolbar routes through window.toggleBold/Italic/Underline/Strikethrough ──
test('floating selection toolbar routes bold/italic/underline/strike through window toggle commands', t => {
  const { dom, w, editor } = createEditorDom('<p>Hello</p>')
  t.after(() => dom.window.close())
  const called = []
  w.toggleBold = () => called.push('bold')
  w.toggleItalic = () => called.push('italic')
  w.toggleUnderline = () => called.push('underline')
  w.toggleStrikethrough = () => called.push('strike')
  w.eval(readEditor('selection-toolbar-events.js'))

  const sel = w.getSelection()
  const r = w.document.createRange()
  r.setStart(editor.firstChild.firstChild, 0)
  r.setEnd(editor.firstChild.firstChild, 5)
  sel.removeAllRanges()
  sel.addRange(r)
  w.captureQuickEditSelection()

  for (const id of ['ft-bold', 'ft-italic', 'ft-underline', 'ft-strike']) {
    w.document.getElementById(id).click()
  }
  assert.deepEqual(called, ['bold', 'italic', 'underline', 'strike'])
})

// ── Bug #18: Dialogue auto-correction skips Suggestion Mode and dispatches input ──
test('dialogue auto-correction skips suggestionMode and dispatches input when modifying text', t => {
  const { dom, w, editor } = createEditorDom('<p>"Hello." she said.</p>')
  t.after(() => dom.window.close())
  Object.defineProperty(w.HTMLElement.prototype, 'innerText', {
    get() { return this.textContent },
    configurable: true
  })
  w.NovalistDialogue = { correctEnglishDialogue: () => '"Hello," she said.' }
  w.eval(readEditor('dialogue-input.js'))
  w.setDialogueCorrectionConfig(JSON.stringify({ enabled: true, ruleFamily: 'en', openQuote: '"', closeQuote: '"', speechVerbs: ['said'] }))

  let inputs = 0
  editor.addEventListener('input', () => { inputs++ })
  const p = editor.querySelector('p')
  const sel = w.getSelection()
  const r = w.document.createRange()
  r.setStart(p.firstChild, 10)
  r.collapse(true)
  sel.removeAllRanges()
  sel.addRange(r)

  w.NovalistEditorState.suggestionMode = true
  w.tryDialogueCorrection()
  assert.equal(p.textContent, '"Hello." she said.')
  assert.equal(inputs, 0)

  w.NovalistEditorState.suggestionMode = false
  w.tryDialogueCorrection()
  assert.equal(p.textContent, '"Hello," she said.')
  assert.equal(inputs, 1)
})

// ── Bugs #20 & #21: Context menu paste/cutToDarlings + Google Docs bold + Suggestion Mode paste beforeSelection ──
test('context menu paste reads rich HTML, cutToDarlings uses deleteWritingSelection, Google Docs numeric bold preserved, suggestion paste prepares beforeSelection', async t => {
  const { dom, w, editor } = createEditorDom('<section data-writing-scene="s1"><p>Hello</p></section>')
  t.after(() => dom.window.close())
  const styles = readEditor('scene-html.js').match(/function pastedStyleValue\(style, property\) \{[\s\S]*?\n\}/)[0]
  w.eval(`${styles}\nwindow.pastedStyleValue = pastedStyleValue;`)
  w.eval(readEditor('shortcut-key.js'))
  w.eval(readEditor('clipboard-focus.js'))
  w.eval(readEditor('context-menu-actions.js'))

  // Bug #21a: Google Docs / Notion numeric font-weight: 600-900
  const cleaned = w.sanitizePastedHtml('<p><span style="font-weight: 700">Bold</span> <span style="font-weight: 600">Semi</span> <b style="font-weight: normal">Plain</b></p>')
  assert.match(cleaned, /font-weight:bold[^>]*>Bold/)
  assert.match(cleaned, /font-weight:bold[^>]*>Semi/)
  assert.match(cleaned, /font-weight:normal[^>]*>Plain/)

  // Bug #21b: Suggestion mode paste calls prepareWritingPaste before inserting
  let prepared = 0
  let suggested = ''
  w.NovalistWritingDocument = { enabled: true }
  w.prepareWritingPaste = () => { prepared++; return true }
  w.insertSuggested = text => { suggested = text }
  w.NovalistEditorState.suggestionMode = true
  assert.equal(w.insertPastedContent('<p><b>Hi</b></p>', 'Hi'), true)
  assert.equal(prepared, 1)
  assert.equal(suggested, 'Hi')

  // Bug #20a: Context menu paste reads text/html via navigator.clipboard.read()
  w.NovalistEditorState.suggestionMode = false
  let pastedArgs = null
  w.insertPastedContent = (html, text) => { pastedArgs = { html, text }; return true }
  Object.defineProperty(w.navigator, 'clipboard', {
    configurable: true,
    value: {
      read: async () => [{
        types: ['text/html', 'text/plain'],
        getType: async type => ({ text: async () => type === 'text/html' ? '<p><b>Rich</b></p>' : 'Rich' })
      }],
      readText: async () => 'Rich'
    }
  })
  w.applyContextAction('paste')
  await new Promise(r => setImmediate(r))
  assert.deepEqual(pastedArgs, { html: '<p><b>Rich</b></p>', text: 'Rich' })

  // Bug #20b: Context menu cutToDarlings uses deleteWritingSelection()
  let deletedUnified = 0
  w.deleteWritingSelection = () => { deletedUnified++; return true }
  const p = editor.querySelector('p')
  const r = w.document.createRange()
  r.setStart(p.firstChild, 0)
  r.setEnd(p.firstChild, 5)
  w.NovalistEditorState.contextMenuRange = r
  w.NovalistEditorState.contextMenuText = 'Hello'
  w.applyContextAction('cutToDarlings')
  assert.equal(deletedUnified, 1)
})

// ── Bug #22: proseDirectionObserver IME composition guard ──
test('proseDirectionObserver and updateProseContainer skip dir mutation during IME composition', async t => {
  const { dom, w, editor } = createEditorDom('<p data-nv-auto-direction="" dir="rtl"></p>')
  t.after(() => dom.window.close())
  w.document.documentElement.dir = 'rtl'
  w.eval(readEditor('prose-direction.js'))

  const p = editor.querySelector('p')
  w.NovalistEditorState.isComposing = true
  p.textContent = 'a'
  await new Promise(r => setImmediate(r))
  assert.equal(p.dir, 'rtl', 'dir must not mutate during active IME composition')

  w.NovalistEditorState.isComposing = false
  w.refreshProseDirection()
  assert.equal(p.dir, 'auto')
})
