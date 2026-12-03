import assert from 'node:assert/strict'
import test from 'node:test'
import { loadRendererSource } from './renderer-source-loader.mjs'

const { relationshipEdges } = loadRendererSource('src/views/relationships/layoutTopology.ts', { '../../i18n': {} })

const entry = (id, name, relationships = []) =>
  ({ id, name, displayName: name, surname: '', group: '', role: '', isWorldBible: false, entityType: 'character', relationships })
const tie = (role, target, targetIds) => ({ role, target, category: '', targetIds })
const drawn = entries => Array.from(relationshipEdges(entries), edge => `${edge.from.id} -${edge.role}-> ${edge.to.id}`)

test('the canvas draws to the entries the backend resolved and never reads a name itself', () => {
  const anna = entry('anna', 'Anna', [
    // The text says Bram and the backend found nobody: two entries share the name, perhaps.
    tie('rival', 'Bram', []),
    // The text is a first name and a list; the backend says who that is.
    tie('mentor', 'Bram, Cole', ['bram', 'cole']),
    // An entry is not its own target, whatever its row says.
    tie('self', 'Anna', ['anna']),
    // Named, resolved, and not on the canvas: no line, as for any entry not shown.
    tie('owner', 'The Rope', ['rope'])
  ])
  const bram = entry('bram', 'Bram')
  const cole = entry('cole', 'Cole', [tie('student', 'Anna', ['anna'])])

  assert.deepEqual(drawn([anna, bram, cole]), [
    'anna -mentor-> bram',
    'anna -mentor-> cole',
    'cole -student-> anna'
  ])
})
