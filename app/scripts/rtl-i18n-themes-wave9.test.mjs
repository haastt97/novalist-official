import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import { JSDOM } from 'jsdom'
import { createInstance } from 'i18next'
import { flatten, readLocale } from './locale-test-support.mjs'

const rendererRoot = new URL('../src/renderer/', import.meta.url)
const readRenderer = (relativePath) => readFileSync(new URL(relativePath, rendererRoot), 'utf8')

function relativeLuminance(hex) {
  const [r, g, b] = [1, 3, 5].map((offset) => {
    const channel = parseInt(hex.slice(offset, offset + 2), 16) / 255
    return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4
  })
  return 0.2126 * r + 0.7152 * g + 0.0722 * b
}

function contrastRatio(hexA, hexB) {
  const [l1, l2] = [relativeLuminance(hexA), relativeLuminance(hexB)].sort((a, b) => b - a)
  return (l1 + 0.05) / (l2 + 0.05)
}

function extractBlock(css, selectorPattern) {
  const match = css.match(selectorPattern)
  assert.ok(match, `Missing CSS block for ${selectorPattern}`)
  return match[1]
}

function extractToken(block, name) {
  const match = block.match(new RegExp(`${name}:\\s*([^;]+);`))
  assert.ok(match, `Missing token ${name}`)
  return match[1].trim()
}

test('RTL CSS flips collaboration popover, drawers, freeform stages, map peek/measure bar, and library controls', () => {
  const rtl = readRenderer('src/styles/rtl.css')

  // Bug 1: Collaboration panel flips to left: 0 in RTL (and mobile left: var(--nl-space-sm))
  assert.match(rtl, /\.collaboration-panel[\s\S]*?right:\s*auto;\s*left:\s*0;/)
  assert.match(rtl, /:root\[dir='rtl'\]\s*\.mobile\s+\.collaboration-panel[\s\S]*?right:\s*auto;\s*left:\s*var\(--nl-space-sm\);/)

  // Bug 2: Inspector drawers, compact binder, and narrow library inspector slot flip in RTL
  assert.match(rtl, /:root\[dir='rtl'\]\s*\.shell-capacity-compact\s+\.binder[\s\S]*?left:\s*auto;\s*right:\s*var\(--nl-mode-rail-width\);/)
  assert.match(rtl, /:root\[dir='rtl'\]\s*:is\(\.shell-capacity-medium\s+\.inspector,\s*\.shell-capacity-compact\s+\.inspector\)[\s\S]*?right:\s*auto;\s*left:\s*0;/)
  assert.match(rtl, /@media\s*\(max-width:\s*900px\)\s*\{\s*:root\[dir='rtl'\]\s*\.library-inspector-slot[\s\S]*?right:\s*auto;\s*left:\s*0;/)

  // Bug 3: Freeform coordinate scroll stages stay LTR while card contents return to RTL
  assert.match(rtl, /\.canvas-surface,\s*\.corkboard-freeform,\s*\.corkboard-surface\)\s*\{\s*direction:\s*ltr;/)
  assert.match(rtl, /\.canvas-card[\s\S]*?\.corkboard-freeform-bar,\s*\.corkboard-card-placed\)\s*\{\s*direction:\s*rtl;/)

  // Bug 4: Map peek flips to right while map measure bar flips to left (no collision)
  assert.match(rtl, /:root\[dir='rtl'\]\s*\.map-peek\s*\{\s*left:\s*auto;\s*right:\s*var\(--nl-space-md\);/)
  assert.doesNotMatch(rtl, /\.map-measure-bar,\s*\.map-peek/)
  const mapCss = readRenderer('src/views/maps/map.css')
  assert.match(mapCss, /\.map-peek-close\s*\{[\s\S]*?inset-inline-end:\s*var\(--nl-space-tighter\);/)

  // Bug 5: Library filters flips margin-right:auto -> margin-left:auto, and library-sort flips <=600px
  assert.match(rtl, /:root\[dir='rtl'\]\s*\.library-filters\s*\{\s*margin-right:\s*0;\s*margin-left:\s*auto;/)
  assert.match(rtl, /@media\s*\(max-width:\s*600px\)\s*\{\s*:root\[dir='rtl'\]\s*\.library-sort\s*\{\s*margin-left:\s*0;\s*margin-right:\s*auto;/)
})

test('Bug 6: RTL logical properties and HelpOverlay LTR manual direction are applied across views', () => {
  const helpTsx = readRenderer('src/shell/HelpOverlay.tsx')
  assert.match(helpTsx, /className="help-content"\s+dir="ltr"/)

  const helpCss = readRenderer('src/shell/help.css')
  assert.match(helpCss, /\.help-sidebar\s*\{[\s\S]*?border-inline-end:/)
  assert.match(helpCss, /\.help-close\s*\{[\s\S]*?inset-inline-end:\s*var\(--nl-space-lg\);/)
  assert.match(helpCss, /\.help-content\s*>\s*p:first-of-type::first-letter\s*\{[\s\S]*?float:\s*inline-start;[\s\S]*?color:\s*var\(--nl-accent\);/)
  assert.match(helpCss, /\.help-content blockquote\s*\{[\s\S]*?border-inline-start:/)

  const corkboardTsx = readRenderer('src/views/manuscript/Corkboard.tsx')
  assert.doesNotMatch(corkboardTsx, /\bborderLeft\b/)
  assert.match(corkboardTsx, /borderInlineStart:/)

  const plotGridTsx = readRenderer('src/views/plotgrid/PlotGridView.tsx')
  assert.doesNotMatch(plotGridTsx, /\bborderLeftColor\b/)
  assert.match(plotGridTsx, /borderInlineStartColor:/)

  const canvasTsx = readRenderer('src/views/canvas/CanvasSurface.tsx')
  assert.match(canvasTsx, /className="canvas-card-title"\s+dir="auto"/)
  assert.match(canvasTsx, /className="canvas-card-text"\s+dir="auto"/)

  for (const [file, pattern] of [
    ['src/shell/sceneChecklist.css', /\.scene-checklist-children\s*\{[^}]*border-inline-start:[^}]*padding-inline-start:/],
    ['src/views/settings/settings.css', /\.settings-subgroup\s*\{[^}]*border-inline-start:[^}]*padding-inline-start:/],
    ['src/views/wiki/wiki.css', /\.wiki-appearance\s*\{[^}]*border-inline-start:[^}]*padding-inline-start:/],
    ['src/views/codex/match-settings.css', /\.state-override\s*\{[^}]*border-inline-start:[^}]*padding-inline-start:/],
    ['src/views/timeline/timeline.css', /\.timeline-group\.highlighted\s+\.timeline-group-label\s*\{[^}]*border-inline-start:[^}]*padding-inline-start:/],
    ['src/views/timeline/structure.css', /\.structure-beat\s*\{[^}]*border-inline-start:[^}]*padding-inline-start:/],
    ['src/views/manuscript/structure.css', /\.structure-count\s*\{[^}]*margin-inline-start:\s*auto;/],
    ['src/shell/shell.css', /\.inbox-anchor\s*\{[^}]*border-inline-start:[^}]*padding-inline-start:/],
    ['src/shell/shell.css', /\.filter-presets\s*\{[^}]*margin-inline-start:\s*auto;/],
    ['src/views/dialogue/dialogue.css', /\.dialogue-line\s*\{[^}]*border-inline-start:/],
    ['src/views/narration/narration.css', /\.narration-cast\s*\{[^}]*border-inline-end:/]
  ]) {
    assert.match(readRenderer(file), pattern, `Missing logical RTL rule in ${file}`)
  }
})

test('Bugs 8 & 9: readability badges clear WCAG contrast targets and editor/wiki/help avoid dark-only colors', () => {
  const tokens = readRenderer('src/styles/tokens.css')
  const statusbar = readRenderer('src/shell/statusbar.css')
  assert.match(statusbar, /\.status-readability-badge\s*\{[\s\S]*?color:\s*var\(--nl-readability-ink\);/)

  const brandBlock = extractBlock(tokens, /:root\s*\{([\s\S]*?)\n\}/)
  const darkBlock = extractBlock(tokens, /:root,\s*:root\[data-theme='dark'\]\s*\{([\s\S]*?)\n\}/)
  const lightBlock = extractBlock(tokens, /:root\[data-theme='light'\]\s*\{([\s\S]*?)\n\}/)
  const hcBlock = extractBlock(tokens, /:root\[data-theme='high-contrast'\]\s*\{([\s\S]*?)\n\}/)

  const resolveColor = (block, value) => {
    if (value.startsWith('#')) return value
    const ref = value.match(/var\((--n[lv]-[a-z0-9-]+)\)/)?.[1]
    assert.ok(ref, `Unable to resolve ${value}`)
    const inBlock = block.match(new RegExp(`${ref}:\\s*(#[0-9a-fA-F]{6})`))
    if (inBlock) return inBlock[1]
    const inBrand = brandBlock.match(new RegExp(`${ref}:\\s*(#[0-9a-fA-F]{6})`))
    assert.ok(inBrand, `Unable to resolve ${ref}`)
    return inBrand[1]
  }

  const levels = [
    '--nl-readability-very-easy',
    '--nl-readability-easy',
    '--nl-readability-moderate',
    '--nl-readability-difficult',
    '--nl-readability-very-difficult'
  ]

  for (const [name, block, minContrast] of [
    ['dark', darkBlock, 4.5],
    ['light', lightBlock, 4.5],
    ['high-contrast', hcBlock, 7.0]
  ]) {
    const ink = resolveColor(block, extractToken(block, '--nl-readability-ink'))
    for (const level of levels) {
      const bg = resolveColor(block, extractToken(block, level))
      const ratio = contrastRatio(bg, ink)
      assert.ok(ratio >= minContrast, `${name} ${level} (${bg} vs ${ink}) contrast ${ratio.toFixed(2)} < ${minContrast}`)
    }
  }

  assert.doesNotMatch(readRenderer('src/views/wiki/wiki.css'), /--nv-gold-light/)
  assert.doesNotMatch(readRenderer('src/shell/help.css'), /--nv-gold-light/)

  const editorHtml = readRenderer('public/editor/editor.html')
  assert.match(editorHtml, /--editor-spelling:\s*light-dark\(/)
  assert.match(editorHtml, /--editor-grammar:\s*light-dark\(/)
  assert.match(editorHtml, /--editor-style:\s*light-dark\(/)
  assert.match(editorHtml, /\.grammar-issue\[data-issue-type="spelling"\]\s*\{\s*text-decoration-color:\s*var\(--editor-spelling\);/)
  assert.match(editorHtml, /\.nv-fn\s*\{[\s\S]*?color:\s*var\(--editor-grammar\);/)
  assert.match(editorHtml, /\.status-check-done\s*\{[\s\S]*?color:\s*var\(--editor-style\);/)
})

test('Bug 10: floating toolbar Comment/Footnote and grammar popup Dismiss are localized', () => {
  const editorConfig = readRenderer('src/views/editor/editorConfiguration.ts')
  for (const prop of ['addComment:', 'addFootnote:', 'comment:', 'footnote:', 'dismiss:']) {
    assert.ok(editorConfig.includes(prop), `editorConfiguration.ts missing ${prop}`)
  }

  const dom = new JSDOM(`<!DOCTYPE html><body>
    <div id="editor"></div>
    <div id="grammar-popup"><div class="gp-message"></div><div class="gp-suggestions"></div><div class="gp-dismiss">Dismiss</div></div>
    <div id="floating-toolbar">
      <select id="ft-style"><option value="">Body</option></select>
      <select id="ft-structure"><option value="">Insert structure</option></select>
      <button id="ft-comment" title="Add comment" aria-label="Add comment">Comment</button>
      <button id="ft-footnote" title="Add footnote" aria-label="Add footnote">Footnote</button>
    </div>
  </body>`)
  const context = vm.createContext({
    window: dom.window,
    document: dom.window.document,
    console
  })
  dom.window.NovalistEditorState = {
    contextMenuLabels: {},
    grammarIssues: [{ message: 'Rechtschreibung', type: 'grammar', replacements: ['gut'] }],
    grammarPopup: dom.window.document.getElementById('grammar-popup')
  }
  dom.window.getWritingServiceRoot = () => dom.window.document.getElementById('editor')
  vm.runInContext(readRenderer('public/editor/context-menu-actions.js'), context)
  vm.runInContext(readRenderer('public/editor/grammar-corrections.js'), context)

  dom.window.setContextMenuLabels(JSON.stringify({
    addComment: 'Kommentar hinzufügen',
    addFootnote: 'Fußnote hinzufügen',
    comment: 'Kommentar',
    footnote: 'Fußnote',
    dismiss: 'Ignorieren'
  }))

  const commentBtn = dom.window.document.getElementById('ft-comment')
  const footnoteBtn = dom.window.document.getElementById('ft-footnote')
  const dismissEl = dom.window.document.querySelector('#grammar-popup .gp-dismiss')
  assert.equal(commentBtn.textContent, 'Kommentar')
  assert.equal(commentBtn.title, 'Kommentar hinzufügen')
  assert.equal(commentBtn.getAttribute('aria-label'), 'Kommentar hinzufügen')
  assert.equal(footnoteBtn.textContent, 'Fußnote')
  assert.equal(footnoteBtn.title, 'Fußnote hinzufügen')
  assert.equal(dismissEl.textContent, 'Ignorieren')

  dismissEl.textContent = 'Dismiss'
  dom.window.showGrammarPopup(0, 10, 10)
  assert.equal(dismissEl.textContent, 'Ignorieren')
  dom.window.close()
})

test('Bugs 11 & 12: built-in templates/presets/structures and word-count plurals localize across all 5 languages', async () => {
  const locales = Object.fromEntries(
    ['en', 'de', 'zh-CN', 'ar', 'ru'].map((lang) => [lang, flatten(readLocale(lang))])
  )

  for (const key of [
    'welcome.templates.blank.name',
    'welcome.templates.threeAct.name',
    'welcome.templates.saveTheCat.name',
    'welcome.templates.heroJourney.name',
    'welcome.templates.nonFiction.name',
    'export.presets.default.name',
    'export.presets.shunnManuscript.name',
    'export.presets.ebookFlow.name',
    'export.presets.largePrint.name',
    'export.presets.normseiten.name',
    'structure.templates.threeAct.name',
    'structure.templates.saveTheCat.name',
    'structure.templates.heroJourney.name',
    'structure.templates.sevenPoint.name'
  ]) {
    for (const lang of ['en', 'de', 'zh-CN', 'ar', 'ru']) {
      assert.ok(locales[lang][key]?.trim().length > 0, `Missing ${lang}::${key}`)
    }
  }

  for (const lang of ['en', 'de', 'zh-CN', 'ar', 'ru']) {
    const i18n = createInstance()
    await i18n.init({
      lng: lang,
      fallbackLng: 'en',
      keySeparator: false,
      nsSeparator: false,
      resources: { [lang]: { translation: locales[lang] } },
      interpolation: { escapeValue: false }
    })
    if (lang === 'ru') {
      for (const key of ['unifiedWriting.words', 'focus.words']) {
        assert.deepEqual(
          [1, 2, 5, 11, 21, 22, 25].map((count) => i18n.t(key, { count })),
          ['1 слово', '2 слова', '5 слов', '11 слов', '21 слово', '22 слова', '25 слов'],
          key
        )
      }
    } else if (lang === 'de') {
      assert.equal(i18n.t('unifiedWriting.words', { count: 1 }), '1 Wort')
      assert.equal(i18n.t('unifiedWriting.words', { count: 2 }), '2 Wörter')
      assert.equal(i18n.t('focus.words', { count: 1 }), '1 Wort')
    } else if (lang === 'en') {
      assert.equal(i18n.t('unifiedWriting.words', { count: 1 }), '1 word')
      assert.equal(i18n.t('unifiedWriting.words', { count: 2 }), '2 words')
      assert.equal(i18n.t('focus.words', { count: 1 }), '1 word')
    } else if (lang === 'ar') {
      assert.equal(i18n.t('unifiedWriting.words', { count: 2 }), '\u2067كلمتان\u2069')
      assert.equal(i18n.t('focus.words', { count: 3 }), '\u20673 كلمات\u2069')
    }
  }
})

test('Bug 13: Russian ЙЦУКЕН Ctrl+/ resolves to slash without breaking US, DE, or AZERTY', () => {
  const context = vm.createContext({})
  vm.runInContext(readRenderer('public/editor/shortcut-key.js'), context)
  const resolve = (event) => context.NovalistShortcutKeys.key({ ctrlKey: true, ...event })

  // Russian ЙЦУКЕН
  assert.equal(resolve({ key: '.', code: 'Slash' }), '/')
  assert.equal(resolve({ key: ',', code: 'Slash', shiftKey: true }), '/')
  assert.equal(resolve({ key: '.', code: 'Slash', ctrlKey: false, metaKey: true }), '/')
  assert.equal(resolve({ key: 'ю', code: 'Period' }), '.')
  assert.equal(resolve({ key: 'б', code: 'Comma' }), ',')
  assert.equal(resolve({ key: '.', code: 'Slash', ctrlKey: false }), '.')

  // US, German QWERTZ, French AZERTY, Arabic
  assert.equal(resolve({ key: '/', code: 'Slash' }), '/')
  assert.equal(resolve({ key: '.', code: 'Period' }), '.')
  assert.equal(resolve({ key: '-', code: 'Slash' }), '-')
  assert.equal(resolve({ key: '!', code: 'Slash' }), '!')
  assert.equal(resolve({ key: 'ظ', code: 'Slash' }), '/')
})

test('Bug 14: all 5 locale files contain zero emoji or dingbat glyphs', () => {
  const prohibited = /[\u2600-\u27bf\u{1f300}-\u{1faff}]/u
  for (const lang of ['en', 'de', 'zh-CN', 'ar', 'ru']) {
    const raw = readRenderer(`src/locales/${lang}.json`)
    assert.doesNotMatch(raw, prohibited, `Prohibited dingbat/emoji found in ${lang}.json`)
  }
})
