import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import { JSDOM } from 'jsdom'

const directory = new URL('../src/renderer/public/editor/', import.meta.url)

for (const page of ['editor.html', 'manuscript-editor.html']) {
  test(`${page} handles a plain Tab at the prose caret`, t => {
    const dom = new JSDOM(readFileSync(new URL(page, directory), 'utf8'), { runScripts: 'outside-only' })
    t.after(() => dom.window.close())
    const { window } = dom
    const { document } = window
    for (const script of document.querySelectorAll('script[src="prose-tab.js"]')) {
      window.eval(readFileSync(new URL(script.getAttribute('src'), directory), 'utf8'))
    }
    const editor = document.querySelector('#editor') ?? document.createElement('div')
    if (!editor.isConnected) {
      editor.className = 'scene-editor'
      editor.setAttribute('contenteditable', 'true')
      document.querySelector('#manuscript-content').append(editor)
    }
    editor.innerHTML = '<p>“Hello.”</p><div contenteditable="false"><button>Scene settings</button></div>'
    const dialogue = editor.querySelector('p').firstChild
    window.getSelection().collapse(dialogue, 0)
    const commands = []
    document.execCommand = (...args) => { commands.push(args); return true }
    const tab = (target, options = {}) => target.dispatchEvent(new window.KeyboardEvent('keydown', {
      key: 'Tab', bubbles: true, cancelable: true, ...options
    }))

    assert.equal(tab(editor), false)
    assert.deepEqual(commands, [['insertText', false, '\t']])
    for (const modifier of ['shiftKey', 'ctrlKey', 'altKey', 'metaKey', 'isComposing']) {
      assert.equal(tab(editor, { [modifier]: true }), true)
    }
    assert.equal(tab(editor.querySelector('button')), true)
    editor.addEventListener('keydown', event => event.preventDefault(), { once: true })
    tab(editor)
    assert.equal(commands.length, 1, 'a picker can consume Tab before the indent handler')
    editor.addEventListener('beforeinput', event => event.preventDefault(), { once: true })
    tab(editor)
    assert.equal(commands.length, 1, 'an editor that handles the insertion receives it only once')
  })
}
