import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { runInNewContext } from 'node:vm'
import { build } from 'esbuild'

const compiledStreamingAudio = (await build({
  entryPoints: [fileURLToPath(new URL('../src/renderer/src/audio/StreamingAudio.ts', import.meta.url))],
  bundle: true,
  platform: 'node',
  format: 'cjs',
  write: false
})).outputFiles[0].text

function loadStreamingAudio() {
  const module = { exports: {} }
  runInNewContext(compiledStreamingAudio, {
    module,
    exports: module.exports,
    atob,
    Uint8Array,
    performance,
    Promise,
    Error,
    Number,
    Math,
    Set
  })
  return module.exports.StreamingAudio
}

const StreamingAudio = loadStreamingAudio()

// ── Bug 20: StreamingAudio.cancel() clears buffering and survives throwing source.stop() ──

test('StreamingAudio.cancel clears buffering flag and survives throwing source.stop()', async () => {
  // 1. Cancel while buffering clears buffering back to false
  const idleContext = {
    currentTime: 0,
    destination: {},
    async resume() {},
    async decodeAudioData() { return { duration: 0.5 } },
    createBufferSource() { throw new Error('should not create source while buffering') }
  }
  const bufferingAudio = new StreamingAudio(idleContext, 0, () => 10)
  const bufferingEvents = []
  const bufferedPlay = bufferingAudio.play((b) => bufferingEvents.push(b))
  await Promise.resolve()
  bufferingAudio.cancel(new Error('cancelled-while-buffering'))
  await assert.rejects(bufferedPlay, /cancelled-while-buffering/)
  assert.deepEqual(bufferingEvents, [true, false])

  // 2. Cancel while a source is active survives throwing source.stop() and disconnects
  let disconnected = 0
  let stopCalls = 0
  const activeContext = {
    currentTime: 0,
    destination: {},
    async resume() {},
    async decodeAudioData() { return { duration: 0.5 } },
    createBufferSource() {
      return {
        buffer: null,
        onended: null,
        connect() {},
        start() {},
        stop() {
          stopCalls++
          throw new Error('already stopped')
        },
        disconnect() {
          disconnected++
        }
      }
    }
  }

  const audio = new StreamingAudio(activeContext, 0, () => 10)
  const playPromise = audio.play()
  await audio.append(Buffer.from('fake-audio').toString('base64'))
  audio.finish()
  await Promise.resolve()
  await Promise.resolve()

  audio.cancel(new Error('user-stopped'))

  await assert.rejects(playPromise, /user-stopped/)
  assert.equal(stopCalls, 1)
  assert.equal(disconnected, 1)
})

// ── Bugs 17 & 20: narrationPlayback duplicate segment keys & narrationStore play() double-click / stop race ──

const compiledNarrationStore = (await build({
  entryPoints: [fileURLToPath(new URL('../src/renderer/src/stores/narrationStore.ts', import.meta.url))],
  bundle: true,
  platform: 'node',
  format: 'cjs',
  write: false,
  plugins: [{
    name: 'narration-wave6-boundaries',
    setup(builder) {
      builder.onResolve({ filter: /^\.\.\/rpc\/client$/ }, () => ({ path: 'rpc', namespace: 'nw6' }))
      builder.onLoad({ filter: /.*/, namespace: 'nw6' }, () => ({
        contents: 'export const rpc = harness.rpc',
        loader: 'js'
      }))
    }
  }]
})).outputFiles[0].text

function createNarrationHarness() {
  const rpcCalls = []
  const listeners = new Map()
  const state = {
    rpc: {
      request(method, params) {
        return new Promise((resolve, reject) => {
          rpcCalls.push({ method, params, resolve, reject })
        })
      },
      onNotification(name, handler) {
        listeners.set(name, handler)
        return () => listeners.delete(name)
      }
    }
  }

  class FakeAudio {
    constructor(src) {
      this.src = src
      this.onended = null
      this.onerror = null
    }
    play() {
      queueMicrotask(() => this.onended?.())
      return Promise.resolve()
    }
    pause() {}
  }

  const module = { exports: {} }
  runInNewContext(compiledNarrationStore, {
    module,
    exports: module.exports,
    require: createRequire(import.meta.url),
    process,
    harness: state,
    Audio: FakeAudio,
    crypto,
    window: { novalist: { narrationClipUrl: (name) => `clip://${name}` } },
    performance,
    queueMicrotask,
    setTimeout: (cb) => setTimeout(cb, 0),
    clearTimeout
  })

  return {
    store: module.exports.useNarrationStore,
    rpcCalls,
    async settle(turns = 6) {
      for (let i = 0; i < turns; i++) await Promise.resolve()
    }
  }
}

function twoSceneBookWithIdenticalKey() {
  return {
    chapters: [{
      guid: 'ch-1',
      title: 'Chapter 1',
      scenes: [
        {
          sceneId: 'sc-1',
          sceneTitle: 'Scene A',
          segments: [{
            index: 0,
            kind: 'narration',
            key: 'n:deadbeef:0',
            lineKey: 'n:deadbeef:0',
            text: 'Same line.',
            speakerId: null,
            voiceId: 'v-1',
            direction: 'neutral',
            directionSource: 'none'
          }]
        },
        {
          sceneId: 'sc-2',
          sceneTitle: 'Scene B',
          segments: [{
            index: 0,
            kind: 'narration',
            key: 'n:deadbeef:0',
            lineKey: 'n:deadbeef:0',
            text: 'Same line.',
            speakerId: null,
            voiceId: 'v-1',
            direction: 'neutral',
            directionSource: 'none'
          }]
        }
      ]
    }]
  }
}

test('performedReading pairs duplicate keys across scenes to distinct step indices and composite heard keys', async () => {
  const h = createNarrationHarness()
  const book = twoSceneBookWithIdenticalKey()
  const speakingLog = []
  h.store.subscribe((s, prev) => {
    if (s.speaking !== prev.speaking && s.speaking) {
      speakingLog.push(`${s.speaking.sceneId}:${s.speaking.key}`)
    }
  })

  // Seed state via loadBook + designed voice so play() runs performedReading
  const loadPromise = h.store.getState().loadBook()
  // loadBook calls stop() -> voices/stop + narration/renderStop, then narration/book
  for (const call of h.rpcCalls) {
    if (call.method === 'narration/book') call.resolve(book)
    else call.resolve(true)
  }
  await loadPromise

  h.store.setState({
    designed: [{ id: 'v-1', name: 'Narrator', engineId: 'eng-1' }],
    engines: [{ engineId: 'eng-1', isReady: true, features: 0 }]
  })

  // Respond automatically to each narration/render window with clips sharing the duplicate key
  let clipNum = 0
  const autoRespond = setInterval(() => {
    for (const call of h.rpcCalls.splice(0)) {
      if (call.method === 'narration/render') {
        const [from, count] = call.params
        const slice = h.store.getState().reading.slice(from, from + count)
        call.resolve({
          engineId: 'eng-1',
          total: h.store.getState().reading.length,
          clips: slice.map((step) => ({
            key: step.segment.key,
            clip: `clip-${++clipNum}.wav`,
            durationMs: 100,
            error: null
          }))
        })
      } else {
        call.resolve(true)
      }
    }
  }, 0)

  try {
    await h.store.getState().play()
  } finally {
    clearInterval(autoRespond)
  }

  assert.deepEqual(speakingLog, ['sc-1:n:deadbeef:0', 'sc-2:n:deadbeef:0'])
  const heard = h.store.getState().heard
  assert.equal(heard['sc-1:n:deadbeef:0'], 'clip-1.wav')
  assert.equal(heard['sc-2:n:deadbeef:0'], 'clip-2.wav')
})

test('narrationStore.play guards against double-click overlap and stop() race', async () => {
  const h = createNarrationHarness()
  const book = twoSceneBookWithIdenticalKey()

  const loadPromise = h.store.getState().loadBook()
  for (const call of h.rpcCalls) {
    if (call.method === 'narration/book') call.resolve(book)
    else call.resolve(true)
  }
  await loadPromise

  h.rpcCalls.length = 0
  // Trigger two concurrent play() calls while their upfront stop RPCs are in flight
  const firstPlay = h.store.getState().play()
  const secondPlay = h.store.getState().play()
  await h.settle()
  for (const call of h.rpcCalls) {
    if (call.method === 'voices/stop' || call.method === 'narration/renderStop') call.resolve(true)
  }
  await h.settle()

  const speakCalls = h.rpcCalls.filter((c) => c.method === 'voices/speak')
  assert.equal(speakCalls.length, 1, 'second play() must supersede first without overlapping voices/speak')

  // Calling stop() while speak is pending prevents advancing to second scene
  const stopPromise = h.store.getState().stopAsync()
  for (const call of h.rpcCalls) {
    if (call.method === 'voices/stop' || call.method === 'narration/renderStop') call.resolve(true)
  }
  speakCalls[0].resolve(true)
  await Promise.all([firstPlay, secondPlay, stopPromise])

  assert.equal(h.store.getState().speaking, null)
  assert.equal(h.rpcCalls.filter((c) => c.method === 'voices/speak').length, 1)
})

// ── Bugs 14, 17, 21: Renderer view scope/key contracts ──

test('useExportModel reloads on book/workspace scope changes and forwards includedBooks to export/preview', () => {
  const src = readFileSync(
    fileURLToPath(new URL('../src/renderer/src/views/export/useExportModel.ts', import.meta.url)),
    'utf8'
  )
  assert.match(src, /function useExportScope\(\)/)
  assert.match(src, /bookScope/)
  assert.match(src, /workspaceEpoch/)
  assert.match(src, /setExtraBooks\(new Set\(\)\)/)
  assert.match(src, /export\/preview',\s*\[\[\.\.\.selected\],\s*presetId,\s*\[\.\.\.stageFilter\],\s*includedBooks,\s*format\]/)
  assert.match(src, /\[chaptersVisible,\s*isData,\s*selected,\s*presetId,\s*stageFilter,\s*extraBooks,\s*format,\s*exportScope\]/)
  // Codex entities effect must track loadedScope via ref (not state in deps) so it never self-cancels
  assert.match(src, /loadedScopeRef = useRef<string \| null>\(null\)/)
  assert.match(src, /\[entitiesVisible,\s*exportScope\]/)
})

test('AudiobookPanel clears asked estimate ref while running and includes book/workspace scope in chapterKey', () => {
  const src = readFileSync(
    fileURLToPath(new URL('../src/renderer/src/views/export/AudiobookPanel.tsx', import.meta.url)),
    'utf8'
  )
  assert.match(src, /if \(running\)\s*\{\s*asked\.current = ''\s*return\s*\}/)
  assert.match(src, /bookScope/)
  assert.match(src, /workspaceEpoch/)
})

test('NarrationVoiceScope keys scenes by sceneId with fallback display title and DirectionEditor uses composite key', () => {
  const scopeSrc = readFileSync(
    fileURLToPath(new URL('../src/renderer/src/views/narration/NarrationVoiceScope.tsx', import.meta.url)),
    'utf8'
  )
  assert.match(scopeSrc, /id:\s*`scene:\$\{chapter\.guid\}:\$\{scene\.sceneId\}`/)
  assert.match(scopeSrc, /scene\.sceneTitle\.trim\(\)\.length > 0 \? scene\.sceneTitle : scene\.sceneId/)

  const dirSrc = readFileSync(
    fileURLToPath(new URL('../src/renderer/src/views/narration/DirectionEditor.tsx', import.meta.url)),
    'utf8'
  )
  assert.match(dirSrc, /segmentCompositeKey\(step\.sceneId,\s*step\.segment\.key\)/)
})
