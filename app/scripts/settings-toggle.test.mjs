import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import { create } from 'zustand'
import { loadRendererSource } from './renderer-source-loader.mjs'

const SECTIONS = ['appearance', 'editor', 'hotkeys']

/** The shell store wired to the real Settings destination store. */
function fixture() {
  const globals = { localStorage: { getItem: () => null }, window: { novalist: { isMobile: false } },
    document: { activeElement: null }, HTMLElement: class {} }
  const modes = { MODE_VIEWS: { write: ['write'], plan: ['timeline'], world: ['codex'] },
    modeOf: view => ({ write: 'write', timeline: 'plan', codex: 'world' })[view] ?? null }
  const registry = { isSettingsSectionKey: value => SECTIONS.includes(value) }
  const navigation = loadRendererSource('src/views/settings/settingsNavigation.ts',
    { zustand: { create }, './settingsRegistry': registry }, globals)
  const migration = loadRendererSource('src/stores/writingLayoutMigration.ts', { '../shell/modes': modes })
  const panes = loadRendererSource('src/stores/shellPanes.ts', { './writingLayoutMigration': migration }, globals)
  const shell = loadRendererSource('src/stores/shellStore.ts', {
    zustand: { create }, './shellPanes': panes, './writingLayoutMigration': migration,
    '../views/settings/settingsNavigation': navigation, '../views/settings/settingsRegistry': registry,
    '../shell/modes': modes,
    './shellPanels': { storedPanels: {}, initialPanelSize: () => 200, shellCapacityForWidth: () => 'wide', screenW: 1200 }
  }, globals, readFileSync(new URL('../src/renderer/src/stores/shellStore.ts', import.meta.url), 'utf8')
    .replace(/^export \{[^}]+\} from '[^']+'$/gm, '')).useShellStore
  const state = () => shell.getState()
  const destination = () => navigation.useSettingsNavigation.getState().destination
  return { state, destination, navigation: navigation.useSettingsNavigation }
}

/** An edit somewhere on screen that leaving would lose. */
function holdUnsavedEdit(state) {
  state().registerUnsavedGuard({ id: 'thread', label: 'Thread', isDirty: () => true, save: async () => {} })
}

test('the plain Settings gesture opens Settings, then returns to the view it was opened from', () => {
  const { state, destination } = fixture()
  state().setMainView('codex')

  state().openSettings()
  assert.equal(state().mainView, 'settings')
  assert.equal(destination().section, 'appearance')
  assert.equal(destination().origin.view, 'codex')
  assert.equal(destination().origin.labelKey, 'shell.view.codex')

  state().openSettings()
  assert.equal(state().mainView, 'codex')
  assert.equal(destination().origin, undefined)

  // A later visit from somewhere else gets its own way back.
  state().setMainView('timeline')
  state().openSettings()
  assert.equal(destination().origin.view, 'timeline')
})

test('a section, a route or a search asked for inside Settings keeps the way back', () => {
  const { state, destination } = fixture()
  state().setMainView('codex')
  state().openSettings()

  state().openSettings('editor')
  assert.equal(state().mainView, 'settings')
  assert.equal(destination().section, 'editor')
  assert.equal(destination().origin.view, 'codex')

  state().openSettings('settings/hotkeys/some-control')
  assert.equal(state().mainView, 'settings')
  assert.equal(destination().section, 'hotkeys')
  assert.equal(destination().control, 'some-control')
  assert.equal(destination().origin.view, 'codex')

  state().openSettings('letter spacing')
  assert.equal(state().mainView, 'settings')
  assert.equal(destination().query, 'letter spacing')
  assert.equal(destination().origin.view, 'codex')

  state().openSettings()
  assert.equal(state().mainView, 'codex')
})

test('with nowhere to go back to, the plain gesture changes nothing', () => {
  const { state, destination, navigation } = fixture()
  // A pane retargeted to Settings was not opened from anywhere.
  state().setPaneView(state().activePaneId, 'settings')
  navigation.getState().setDestination({ section: 'hotkeys' })
  const revision = navigation.getState().revision

  state().openSettings()
  assert.equal(state().mainView, 'settings')
  assert.deepEqual({ ...destination() }, { section: 'hotkeys' })
  assert.equal(navigation.getState().revision, revision)

  state().leaveSettings('editor')
  assert.equal(state().mainView, 'settings')
  assert.deepEqual({ ...destination() }, { section: 'hotkeys' })
})

test('leaving Settings waits on unsaved edits, and staying keeps the way back', async () => {
  const { state, destination } = fixture()
  state().setMainView('codex')
  state().openSettings()
  holdUnsavedEdit(state)

  for (const leave of [() => state().openSettings(), () => state().leaveSettings('editor')]) {
    leave()
    assert.equal(state().mainView, 'settings')
    assert.equal(state().pendingLeave.label, 'Thread')
    await state().resolveLeave('cancel')
    assert.equal(state().pendingLeave, null)
    assert.equal(state().mainView, 'settings')
    assert.equal(destination().origin.view, 'codex')
  }

  state().leaveSettings('editor')
  await state().resolveLeave('discard')
  assert.equal(state().mainView, 'codex')
  // The section the writer was on is what a pane showing Settings returns to.
  assert.deepEqual({ ...destination() }, { section: 'editor' })
})

test('with an extension view in front, the plain gesture brings Settings forward and keeps the way back', () => {
  const { state, destination } = fixture()
  state().setMainView('codex')
  state().openSettings()
  state().setExtView({ extensionId: 'ext', key: 'panel' })

  state().openSettings()
  assert.equal(state().mainView, 'settings')
  assert.equal(state().extView, null)
  assert.equal(destination().origin.view, 'codex')
})
