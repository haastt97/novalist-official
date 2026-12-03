import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'

export const localeUrl = language => new URL(`../src/renderer/src/locales/${language}.json`, import.meta.url)
export const readLocale = language => JSON.parse(readFileSync(localeUrl(language), 'utf8'))

export function flatten(value, prefix = '') {
  return Object.fromEntries(Object.entries(value).flatMap(([key, child]) => {
    const path = prefix ? `${prefix}.${key}` : key
    return child && typeof child === 'object' && !Array.isArray(child)
      ? Object.entries(flatten(child, path))
      : [[path, child]]
  }))
}

export function assertUniqueKeys(node, path = '') {
  if (node.type !== 'ObjectExpression') return
  const keys = new Set()
  for (const property of node.properties) {
    const key = property.key.value
    assert.equal(keys.has(key), false, `Duplicate locale key: ${path}.${key}`)
    keys.add(key)
    assertUniqueKeys(property.value, `${path}.${key}`)
  }
}

export const placeholders = text => [...new Set(text.match(/\{\{\w+\}\}|\{\d+\}/g) ?? [])].sort()
