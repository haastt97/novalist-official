import test from 'node:test'
import assert from 'node:assert/strict'
import { loadRendererSource } from './renderer-source-loader.mjs'

const { hiddenLayersAt, valuesAt, knowledgeAt, revealAt } = loadRendererSource('src/views/timeline/worldHistory.ts')
const scene = (id, day, position, minute = null) => ({ id, day, position, minute })
const closes = scene('closes', 12, 1)
const news = scene('news', 14, 2)
const memory = scene('memory', 10, 3)
const unknown = scene('unknown', null, 4)
const byId = new Map([closes, news, memory, unknown].map(s => [s.id, s]))
const fact = { entityId: 'port', property: 'Access', before: 'Open', after: 'Closed',
  confirmed: true, eventSceneId: 'closes', revealSceneId: 'news' }

test('a flashback restores the old world while the reader remembers a later event', () => {
  assert.equal(valuesAt([fact], memory, byId)[0].value, 'Open')
  assert.equal(valuesAt([fact], closes, byId)[0].value, 'Closed')
  assert.equal(knowledgeAt(news, memory), 'later')
  assert.equal(knowledgeAt(news, news), 'known')
  assert.equal(revealAt(news, memory), 'known')
  assert.equal(revealAt(news, closes), 'later')
  assert.equal(revealAt(news, unknown), 'known')
})

test('proposals are excluded and uncertain dates never borrow reading order', () => {
  assert.equal(valuesAt([{ ...fact, confirmed: false }], memory, byId).length, 0)
  assert.equal(valuesAt([fact], unknown, byId)[0].value, null)
  assert.equal(valuesAt([{ ...fact, before: '' }], memory, byId)[0].value, null)
  assert.equal(valuesAt([{ ...fact, eventSceneId: 'deleted' }], memory, byId)[0].value, null)
  assert.equal(knowledgeAt(unknown, memory), 'unknown')
  assert.equal(knowledgeAt(undefined, memory), 'unknown')
  assert.equal(knowledgeAt(closes, scene('same', 12, 6)), 'unknown')
  assert.equal(knowledgeAt(scene('first', 12, 6, 60), scene('second', 12, 4, 60)), 'unknown')
  assert.equal(knowledgeAt(scene('first', 12, 6, 60), scene('next', 12, 4, 120)), 'known')
  assert.equal(revealAt(undefined, memory), 'unknown')
})

test('successive confirmed changes use the latest event and flag inconsistent transitions', () => {
  const next = { ...fact, before: 'Closed', after: 'Restricted', eventSceneId: 'news' }
  assert.equal(valuesAt([next, fact], news, byId)[0].value, 'Restricted')
  assert.equal(valuesAt([next, fact], scene('mid', 13, 4), byId)[0].value, 'Closed')
  assert.equal(valuesAt([{ ...next, before: 'Open' }, fact], scene('mid', 13, 4), byId)[0].conflict, true)
  assert.equal(valuesAt([next, { ...fact, confirmed: false }], news, byId)[0].conflict, false)
  const simultaneous = new Map(byId).set('news', { ...news, day: closes.day })
  assert.equal(valuesAt([next, fact], scene('later', 15, 5), simultaneous)[0].value, null)
})

test('map filters respect the selected world, map, proposal and unresolved conflicts', () => {
  const linked = { ...fact, layers: [{ mapId: 'port', beforeLayerId: 'open', afterLayerId: 'shut' }] }
  const at = (scene, facts = [linked], map = 'port') => Array.from(hiddenLayersAt(valuesAt(facts, scene, byId), map))
  assert.deepEqual(at(memory), ['shut'])
  assert.deepEqual(at(news), ['open'])
  assert.deepEqual(at(unknown), [])
  assert.deepEqual(at(news, [linked], 'elsewhere'), [])
  assert.deepEqual(at(news, [{ ...linked, confirmed: false }]), [])
  assert.deepEqual(at(news, [linked, { ...fact, eventSceneId: news.id }]), [])
})

test('an automatic flush cannot confirm a fact on the writer’s behalf', async () => {
  let flush, guard
  let writes = 0
  const { useUnsavedGuard } = loadRendererSource('src/shell/useUnsavedGuard.ts', {
    react: { useRef: current => ({ current }), useEffect: effect => effect() },
    '../stores/shellStore': { useShellStore: { getState: () => ({
      registerUnsavedGuard: entry => { guard = entry }
    }) } },
    '../stores/pendingWrites': { registerPendingWrite: action => { flush = action } }
  })
  useUnsavedGuard('history', 'World history', true, async () => { writes++ }, 'Finish editing')
  await assert.rejects(flush, /Finish editing/)
  assert.equal(writes, 0)
  await guard.save()
  assert.equal(writes, 1)
})
