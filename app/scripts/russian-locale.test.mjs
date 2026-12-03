import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import { parseExpression } from '@babel/parser'
import { createInstance } from 'i18next'
import { assertUniqueKeys, flatten, localeUrl, placeholders, readLocale } from './locale-test-support.mjs'
import { loadRendererSource } from './renderer-source-loader.mjs'

test('Russian is valid UTF-8 JSON without duplicate keys, damaged text or pictographs', () => {
  const source = new TextDecoder('utf-8', { fatal: true }).decode(readFileSync(localeUrl('ru')))
  JSON.parse(source)
  assertUniqueKeys(parseExpression(source))
  assert.doesNotMatch(source, /[ÂÃ][\u0080-¿]|Ð[\u0080-¿]|Ñ[\u0080-¿]|�/)
  assert.doesNotMatch(source, /[☀-✔✖-➿\u{1f300}-\u{1faff}]/u)
})

test('Russian covers every current English key with matching value types and placeholders', () => {
  const english = flatten(readLocale('en'))
  const russian = flatten(readLocale('ru'))
  for (const key of Object.keys(russian)) {
    if (key === 'language.name' || key in english) continue
    const pluralBase = key.replace(/_(few|many)$/, '')
    assert.ok(pluralBase !== key && `${pluralBase}_other` in english, `Unexpected Russian key: ${key}`)
    assert.deepEqual(placeholders(russian[key]), placeholders(english[`${pluralBase}_other`]), key)
  }
  assert.equal(russian['language.name'], 'Русский')
  for (const [key, source] of Object.entries(english)) {
    const translated = russian[key]
    assert.equal(Array.isArray(translated), Array.isArray(source), key)
    if (Array.isArray(source)) continue
    assert.equal(typeof translated, 'string', key)
    assert.ok(translated.trim().length > 0, `${key} is empty`)
    assert.deepEqual(placeholders(translated), placeholders(source), key)
  }
})

test('Russian counts resolve in Russian for the one, few and many categories', async () => {
  const english = flatten(readLocale('en'))
  const russian = flatten(readLocale('ru'))
  const i18n = createInstance()
  await i18n.init({
    lng: 'ru', fallbackLng: 'en', keySeparator: false, nsSeparator: false,
    resources: { ru: { translation: russian }, en: { translation: english } },
    interpolation: { escapeValue: false }
  })
  for (const key of Object.keys(english).filter(key => key.endsWith('_other'))) {
    const base = key.slice(0, -'_other'.length)
    for (const count of [0, 1, 2, 4, 5, 11, 14, 21, 22, 25, 100, 101]) {
      const result = i18n.t(base, { count, from: 1, to: 4, chapter: 2, removed: 1, returnDetails: true })
      assert.equal(result.usedLng, 'ru', `${base} (${count}) fell back to English`)
      assert.match(result.res, /\p{Script=Cyrillic}/u, `${base} (${count})`)
      assert.doesNotMatch(result.res, /\{\{|\}\}/, `${base} (${count})`)
    }
  }
  const scenes = count => i18n.t('calendar.sceneCount', { count })
  assert.deepEqual([1, 3, 5, 11, 21, 22, 25].map(scenes),
    ['1 сцена', '3 сцены', '5 сцен', '11 сцен', '21 сцена', '22 сцены', '25 сцен'])
  assert.equal(i18n.t('snapshots.batchCount', { count: 2 }), '2 снимка')
  assert.equal(i18n.t('castAbsence.gap', { count: 21, from: 3, to: 24 }), 'отсутствует 21 главу: 3–24')
})

test('Russian relationship keywords match ordinary role text', () => {
  const { relationships } = readLocale('ru')
  const { matchesAny } = loadRendererSource('src/views/relationships/layoutTopology.ts', { '../../i18n': {} })
  const roles = { parent: 'Приёмная мать', child: 'сын', partner: 'бывшая жена', sibling: 'Младший брат', pseudo: 'тётя' }
  for (const [kind, role] of Object.entries(roles)) {
    const keywords = relationships[kind]
    assert.ok(Array.isArray(keywords) && keywords.length > 0, kind)
    for (const word of keywords) {
      assert.match(word, /^\p{Script=Cyrillic}+( \p{Script=Cyrillic}+)*$/u, `${kind}: ${word}`)
      assert.equal(word, word.toLowerCase(), `${kind}: ${word}`)
    }
    assert.equal(matchesAny(role, new Set(keywords)), true, kind)
    assert.equal(matchesAny('друг', new Set(keywords)), false, kind)
  }
})

test('Russian import instructions contain readable lines and usable JSON examples', () => {
  const prompt = readLocale('ru').importApi.agentPrompt
  assert.equal(prompt.split('\n').length, readLocale('en').importApi.agentPrompt.split('\n').length)
  assert.doesNotMatch(prompt, /\\[nrt"]/)
  const imageExample = prompt.match(/\{"imageId":[^}]+\}/)?.[0]
  assert.ok(imageExample)
  assert.deepEqual(Object.keys(JSON.parse(imageExample)), ['imageId', 'name', 'alt'])
})
