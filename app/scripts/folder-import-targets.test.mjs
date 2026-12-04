import assert from 'node:assert/strict'
import test from 'node:test'
import { folderImportAssignments } from '../src/renderer/src/shell/folderImportTargets.ts'

test('direct suggestions stay in their own folder and manual choices take precedence across pages', () => {
  const suggestions = { '': 'character', Cast: 'character', 'World/Places': 'location', Notes: 'research', Factions: 'faction' }
  const choices = { '': 'skip', World: 'skip', Notes: '', Factions: 'lore' }
  assert.deepEqual(folderImportAssignments(suggestions, choices), {
    directTargets: { '': 'skip', Cast: 'character' },
    overrides: { World: 'skip', Factions: 'lore' }
  })
})

test('folder names matching object properties can be suggested or manually mapped', () => {
  const suggestions = { ['__proto__']: 'research', 'constructor/nested': 'item' }
  assert.deepEqual(folderImportAssignments(suggestions, {}), { directTargets: suggestions, overrides: {} })
  assert.deepEqual(folderImportAssignments(suggestions, { constructor: 'skip' }), {
    directTargets: { ['__proto__']: 'research' }, overrides: { constructor: 'skip' }
  })
})
