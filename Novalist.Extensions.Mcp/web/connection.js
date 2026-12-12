const byId = (id) => document.getElementById(id)
const server = byId('server')
const sceneEdits = byId('scene-edits')
const proposals = byId('scene-proposals')
const planning = byId('planning')
const config = byId('config')
const reset = byId('reset')
const copy = byId('copy')

let latest = 0
let pending = false
let url = null
let generated = ''

function request(action, fields = {}) {
  pending = true
  server.disabled = sceneEdits.disabled = proposals.disabled = planning.disabled = true
  window.parent.postMessage({ novalistExt: JSON.stringify({ id: ++latest, action, ...fields }) }, '*')
}

function configurationFor(connection) {
  return JSON.stringify({
    mcpServers: {
      'novalist-manuscript': {
        type: 'http',
        url: connection.url,
        headers: { Authorization: `Bearer ${connection.token}` }
      }
    }
  }, null, 2)
}

window.addEventListener('message', ({ source, data }) => {
  if (source !== window.parent || typeof data?.novalistHost !== 'string') return
  const reply = JSON.parse(data.novalistHost)
  if (reply.changed) {
    if (!pending) request('status')
    return
  }
  if (reply.id !== latest) return

  pending = false
  const { status, connection, canStart, error } = reply
  server.checked = status.running
  server.disabled = !canStart && !status.running
  byId('scope').textContent = status.running
    ? `Sharing ${status.book} · ${status.draft}`
    : canStart ? 'Sharing is off.' : 'Open a book draft to start sharing.'
  byId('sharing').hidden = !status.running
  sceneEdits.disabled = proposals.disabled = planning.disabled = !status.running
  sceneEdits.checked = status.writeEnabled
  proposals.checked = status.proposalsEnabled
  planning.value = status.planningAccess
  const next = connection ? configurationFor(connection) : ''
  if (next !== generated) config.value = next
  generated = next
  url = connection?.url ?? null
  copy.disabled = !connection
  reset.disabled = config.value === generated
  byId('feedback').textContent = error ?? ''
})

server.addEventListener('change', () => request(server.checked ? 'start' : 'stop'))
proposals.addEventListener('change', () => request('sceneProposals', { url, enabled: proposals.checked }))
sceneEdits.addEventListener('change', () => request('sceneEdits', { url, enabled: sceneEdits.checked }))
planning.addEventListener('change', () => request('planningAccess', { url, access: planning.value }))
config.addEventListener('input', () => { reset.disabled = config.value === generated })
reset.addEventListener('click', () => { config.value = generated; reset.disabled = true })
copy.addEventListener('click', () => {
  config.select()
  const copied = document.execCommand('copy')
  byId('feedback').textContent = copied ? 'Configuration copied.' : 'Configuration selected. Use your system copy shortcut.'
})

request('status')
