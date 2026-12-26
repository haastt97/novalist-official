// Desktop-side boundary. The caller supplies an authenticated, account-bound
// transport, a stable opaque book identifier, and the writer's local ISO day.
// Never pass the full dashboard, project name or manuscript to the transport.
import { createHash } from 'node:crypto'

export type Period = 'daily' | 'weekly' | 'monthly' | 'project'
type Horizon = { current: number, goal: number }
export interface GoalTotals {
  dailyGoalTarget: number
  dailyGoalCurrent: number
  week: Horizon
  month: Horizon
  projectGoalTarget: number
  totalWords: number
  deadline: string | null
}

export type TaskLink = { accountId: string, listId: string, taskId: string, marker: string }
type Task = { id: string, title?: string, notes?: string, due?: string, status?: string }
type Change = { title?: string, due?: string, status?: 'completed' }
type Page = { items?: Task[], nextPageToken?: string }
export interface GoalTasks {
  listPage(listId: string, query: {
    showCompleted: true, showHidden: true, maxResults: 100, pageToken?: string
  }): Promise<Page>
  insert(listId: string, body: Change & { notes: string }): Promise<Task>
  patch(listId: string, taskId: string, body: Change): Promise<Task>
}

function calendarDay(day: string): Date {
  const result = new Date(day + 'T00:00:00Z')
  if (!/^\d{4}-\d{2}-\d{2}$/.test(day) || !Number.isFinite(result.getTime()) ||
      result.toISOString().slice(0, 10) !== day) throw new Error('Invalid writing day.')
  return result
}

function goal(period: Period, totals: GoalTotals, day: string) {
  // Use UTC for calendar arithmetic only. The dashboard's day is already local.
  const due = calendarDay(day)
  switch (period) {
    case 'daily':
      return { label: 'Daily', goal: totals.dailyGoalTarget, current: totals.dailyGoalCurrent, due }
    case 'weekly':
      // DashboardRpc starts a writing week on Monday.
      due.setUTCDate(due.getUTCDate() + (7 - due.getUTCDay()) % 7)
      return { label: 'Weekly', goal: totals.week.goal, current: totals.week.current, due }
    case 'monthly':
      due.setUTCMonth(due.getUTCMonth() + 1, 0)
      return { label: 'Monthly', goal: totals.month.goal, current: totals.month.current, due }
    case 'project':
      return totals.deadline ? { label: 'Project', goal: totals.projectGoalTarget,
        current: totals.totalWords, due: calendarDay(totals.deadline) } : null
    default: throw new Error('Invalid goal period.')
  }
}

async function findTask(api: GoalTasks, listId: string, marker: string, linkedId?: string) {
  let task: Task | undefined
  const seen = new Set<string>()
  let pageToken: string | undefined
  do {
    const page: Page = await api.listPage(listId, { showCompleted: true, showHidden: true,
      maxResults: 100, pageToken })
    for (const item of page.items ?? []) {
      if (!item.notes?.split(/\r?\n/).includes(marker)) continue
      if (!item.id || (linkedId && linkedId !== item.id) || (task && task.id !== item.id))
        throw new Error('Writing task links disagree. Review the selected list.')
      task = item
    }
    pageToken = page.nextPageToken
    if (pageToken && seen.has(pageToken)) throw new Error('Task list pagination did not advance.')
    if (pageToken) seen.add(pageToken)
  } while (pageToken)
  if (!task && linkedId) throw new Error('Linked writing task missing or edited. Review before reconnecting.')
  return task
}

/**
 * Sync one opted-in period. Persist the returned link in the account's local
 * settings. A lost response or a second device can recover by the same marker.
 * Simultaneous first writes from different devices are not atomic.
 */
type SyncOptions = {
  accountId: string, bookId: string, listId: string, period: Period, today: string, totals: GoalTotals,
  selected: boolean, link?: TaskLink
}

async function applyGoal(api: GoalTasks, options: SyncOptions): Promise<TaskLink | undefined> {
  const { accountId, bookId, listId, period, today, totals, selected, link } = options
  if (!selected) return link
  if (!accountId.trim() || (link && link.accountId !== accountId))
    throw new Error('Check the Google Tasks account before syncing.')
  if (!bookId.trim() || !listId.trim()) throw new Error('Choose a book and a task list.')
  const target = goal(period, totals, today)
  if (!target || target.goal === 0) return link
  if (!Number.isSafeInteger(target.goal) || target.goal < 0 || !Number.isSafeInteger(target.current))
    throw new Error('Invalid writing goal.')
  const due = target.due.toISOString()
  const title = target.label + ' writing goal · ' + target.goal + ' words'
  // Editing a project deadline updates the same task. Other periods roll over.
  const identity = JSON.stringify([bookId, period, period === 'project' ? '' : due.slice(0, 10)])
  const marker = 'Novalist goal ' + createHash('sha256').update(identity).digest('hex')
  const linkedId = link?.marker === marker && link.listId === listId ? link.taskId : undefined
  const existing = await findTask(api, listId, marker, linkedId)
  const insertKey = JSON.stringify([accountId, listId, marker])
  if (existing) uncertainInserts.delete(insertKey)
  const changes: Change = {}
  if (existing?.title !== title) changes.title = title
  if (existing?.due?.slice(0, 10) !== due.slice(0, 10)) changes.due = due
  if (target.current >= target.goal && existing?.status !== 'completed') changes.status = 'completed'
  // Never overwrite the writer's notes, reopen a completed task or delete a task.
  let result: Task
  if (!existing) {
    // A timed-out POST can still commit after the next list response. Only
    // reconnect to a matching task until the writer can verify its absence.
    if (uncertainInserts.has(insertKey)) throw new Error('Writing task creation unconfirmed. Check the list before retrying.')
    uncertainInserts.add(insertKey)
    try {
      result = await api.insert(listId, { ...changes, notes: marker })
    } catch (error) {
      if (error instanceof RejectedInsert) uncertainInserts.delete(insertKey)
      throw error
    }
  } else if (Object.keys(changes).length) result = await api.patch(listId, existing.id, changes)
  else result = existing
  if (!result.id || (existing && result.id !== existing.id)) throw new Error('Unexpected writing task response.')
  uncertainInserts.delete(insertKey)
  return { accountId, listId, taskId: result.id, marker }
}

// A single desktop process can receive overlapping dashboard refreshes. Do
// the marker lookup after any previous write, including an uncertain response.
// Session-local. The account integration must also persist unresolved
// markers across restarts before enabling automatic synchronization.
const uncertainInserts = new Set<string>()
const inFlight = new Map<string, Promise<void>>()

export async function syncWritingGoal(api: GoalTasks, options: SyncOptions): Promise<TaskLink | undefined> {
  if (!options.selected) return options.link
  const key = JSON.stringify([options.accountId, options.bookId, options.listId, options.period])
  const previous = inFlight.get(key) ?? Promise.resolve()
  const result = previous.then(() => applyGoal(api, options))
  const settled = result.then(() => {}, () => {})
  inFlight.set(key, settled)
  try {
    return await result
  } finally {
    if (inFlight.get(key) === settled) inFlight.delete(key)
  }
}

class RejectedInsert extends Error {}

type List = { id: string, title: string }
type Request = (url: string, init: RequestInit) => Promise<Response>

function segment(id: string): string {
  if (typeof id !== 'string' || !id.trim() || id === '.' || id === '..')
    throw new Error('Invalid Google Tasks identifier.')
  return encodeURIComponent(id)
}

/**
 * The caller binds requests to one account and its cancellation signal.
 * Authentication and account storage stay out of the goal synchronizer.
 */
export function googleGoalTasks(request: Request): GoalTasks & { lists(): Promise<List[]> } {
  async function send(path: string, query: URLSearchParams, method = 'GET', body?: Change) {
    const url = new URL('https://tasks.googleapis.com/tasks/v1/' + path)
    url.search = query.toString()
    const response = await request(url.href, {
      method, redirect: 'error', cache: 'no-store', credentials: 'omit',
      ...(body ? { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) } : {})
    })
    if (!response.ok) {
      const message = 'Google Tasks request failed (' + response.status + ').'
      if (method === 'POST' && [400, 401, 403, 404].includes(response.status)) throw new RejectedInsert(message)
      throw new Error(message)
    }
    let data: unknown
    try {
      data = await response.json()
    } catch {
      // JSON parser diagnostics can quote the writer's task titles or notes.
      throw new Error('Invalid Google Tasks response.')
    }
    if (!data || typeof data !== 'object' || Array.isArray(data))
      throw new Error('Invalid Google Tasks response.')
    return data as Record<string, unknown>
  }

  async function page(path: string, query: URLSearchParams) {
    const result = await send(path, query)
    const { items = [], nextPageToken } = result
    if (!Array.isArray(items) || (nextPageToken !== undefined && typeof nextPageToken !== 'string'))
      throw new Error('Invalid Google Tasks page.')
    for (const item of items) {
      if (!item || typeof item !== 'object') throw new Error('Invalid Google Tasks item.')
      segment(item.id)
      for (const field of ['title', 'notes', 'due', 'status']) {
        if (item[field] !== undefined && typeof item[field] !== 'string')
          throw new Error('Invalid Google Tasks field.')
      }
    }
    return { items, nextPageToken }
  }

  async function write(path: string, body: Change, method: 'POST' | 'PATCH') {
    const result = await send(path, new URLSearchParams({ fields: 'id' }), method, body)
    if (typeof result.id !== 'string') throw new Error('Missing Google Tasks result ID.')
    segment(result.id)
    return { id: result.id }
  }

  return {
    async lists() {
      const lists: List[] = []
      const seen = new Set<string>()
      const query = new URLSearchParams({ maxResults: '100', fields: 'nextPageToken,items(id,title)' })
      while (true) {
        const result = await page('users/@me/lists', query)
        for (const {id, title} of result.items) {
          if (typeof title !== 'string') throw new Error('Missing Google Tasks list title.')
          lists.push({ id, title })
        }
        if (!result.nextPageToken) return lists
        if (seen.has(result.nextPageToken)) throw new Error('Task list pagination did not advance.')
        seen.add(result.nextPageToken)
        query.set('pageToken', result.nextPageToken)
      }
    },
    listPage(listId, options) {
      const query = new URLSearchParams({
        fields: 'nextPageToken,items(id,title,notes,due,status)', maxResults: String(options.maxResults),
        showCompleted: String(options.showCompleted), showHidden: String(options.showHidden)
      })
      if (options.pageToken) query.set('pageToken', options.pageToken)
      return page('lists/' + segment(listId) + '/tasks', query)
    },
    insert(listId, body) {
      return write('lists/' + segment(listId) + '/tasks', body, 'POST')
    },
    patch(listId, taskId, body) {
      return write('lists/' + segment(listId) + '/tasks/' + segment(taskId), body, 'PATCH')
    }
  }
}
