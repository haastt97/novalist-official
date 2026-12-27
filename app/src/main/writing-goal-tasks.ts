// Desktop-side boundary. The caller supplies an authenticated, account-bound
// transport, a stable opaque book identifier, and the writer's local ISO day.
// Never pass the full dashboard, project name or manuscript to the transport.
import { createHash, randomUUID } from 'node:crypto'
import { lstat, mkdir, open, readFile, rename, unlink } from 'node:fs/promises'
import { dirname, isAbsolute, join } from 'node:path'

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

async function findTask(api: GoalTasks, listId: string, marker: string, linkedId?: string, signal?: AbortSignal) {
  let task: Task | undefined
  const seen = new Set<string>()
  let pageToken: string | undefined
  do {
    checkCancellation(signal)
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

type SyncOptions = {
  accountId: string, bookId: string, listId: string, period: Period, today: string, totals: GoalTotals,
  selected: boolean, link?: TaskLink, signal?: AbortSignal
}

function validTaskId(value: unknown): value is string {
  if (typeof value !== 'string' || !value.trim() || value === '.' || value === '..') return false
  try { encodeURIComponent(value); return true } catch { return false }
}

function checkCancellation(signal: AbortSignal | undefined) {
  if (signal?.aborted) throw new Error('Writing task sync cancelled.')
}

// A pending file records an uncertain create. A separate confirmed record
// allows recovery once Google lists the task.
async function readLinkedId(directory: string): Promise<string | undefined> {
  try {
    const id: unknown = JSON.parse(await readFile(join(directory, 'link.json'), 'utf8'))
    if (validTaskId(id)) return id
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === 'ENOENT') return undefined
  }
  throw new Error('Cannot read the local writing task link.')
}

async function syncDirectory(path: string) {
  // Windows does not expose directory fsync through Node. Exclusive creation
  // protects against desktop process exits there.
  if (process.platform === 'win32') return
  const directory = await open(path, 'r')
  try { await directory.sync() } finally { await directory.close() }
}

async function ensureJournalDirectory(path: string) {
  try {
    await mkdir(path, { mode: 0o700 })
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code !== 'EEXIST' || !(await lstat(path)).isDirectory()) throw error
  }
  await syncDirectory(dirname(path))
}

async function checkJournalDirectories(root: string, directory: string) {
  try {
    if (!(await lstat(dirname(root))).isDirectory()) throw new Error('Invalid private profile directory.')
    for (const path of [root, directory]) {
      const entry = await lstat(path).catch(error => {
        if ((error as NodeJS.ErrnoException).code !== 'ENOENT') throw error
        return undefined
      })
      if (entry && !entry.isDirectory()) throw new Error('Invalid writing task directory.')
    }
  } catch {
    throw new Error('Cannot prepare the local writing task journal.')
  }
}

async function prepareJournal(root: string, directory: string) {
  try {
    if (!(await lstat(dirname(root))).isDirectory()) throw new Error('Invalid private profile directory.')
    await ensureJournalDirectory(root)
    await ensureJournalDirectory(directory)
  } catch {
    throw new Error('Cannot prepare the local writing task journal.')
  }
}

async function rememberId(directory: string, id: string) {
  if (!validTaskId(id)) throw new Error('Invalid linked writing task ID.')
  const prior = await readLinkedId(directory)
  if (prior === id) return
  if (prior) throw new Error('Writing task links disagree. Review the selected list.')
  // First-time adoption can also be interrupted before publishing link.json.
  await reservePending(directory, true)
  const temporary = join(directory, randomUUID() + '.tmp')
  let created = false
  try {
    const file = await open(temporary, 'wx', 0o600)
    created = true
    try {
      await file.writeFile(JSON.stringify(id), 'utf8')
      await file.sync()
    } finally { await file.close() }
    // The profile lock and local queue give this path one writer.
    await rename(temporary, join(directory, 'link.json'))
    await syncDirectory(directory)
  } catch {
    throw new Error('Cannot confirm the local writing task link.')
  } finally {
    if (created) await unlink(temporary).catch(() => {})
  }
}

async function clearPending(path: string) {
  try {
    await unlink(path)
    await syncDirectory(dirname(path))
  } catch {
    throw new Error('Cannot clear the local writing task reservation. Check the list before retrying.')
  }
}

async function reservePending(directory: string, allowExisting = false) {
  const pending = join(directory, 'create.pending')
  let owned = false
  try {
    const reservation = await open(pending, 'wx', 0o600)
    owned = true
    try { await reservation.sync() } finally { await reservation.close() }
    await syncDirectory(directory)
  } catch (error) {
    if (owned) await clearPending(pending)
    else if ((error as NodeJS.ErrnoException).code === 'EEXIST') {
      if (allowExisting) return pending
      throw new Error('Writing task creation unconfirmed. Check the list before retrying.')
    }
    throw new Error('Cannot record writing task creation locally.')
  }
  return pending
}

async function applyGoal(api: GoalTasks, options: SyncOptions, journalDirectory: string): Promise<TaskLink | undefined> {
  const { accountId, bookId, listId, period, today, totals, selected, link, signal } = options
  if (!selected) return link
  checkCancellation(signal)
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
  if (!isAbsolute(journalDirectory)) throw new Error('Choose a private writing task directory.')
  const key = createHash('sha256').update(JSON.stringify([accountId, listId, marker])).digest('hex')
  const directory = join(journalDirectory, key)
  const supplied = link?.marker === marker && link.listId === listId ? link : undefined
  if (supplied && !validTaskId(supplied.taskId))
    throw new Error('Invalid linked writing task ID.')
  await checkJournalDirectories(journalDirectory, directory)
  const storedId = await readLinkedId(directory)
  if (storedId && supplied && storedId !== supplied.taskId)
    throw new Error('Writing task links disagree. Review the selected list.')
  if (!storedId && supplied) {
    await prepareJournal(journalDirectory, directory)
    await rememberId(directory, supplied.taskId)
  }
  const linkedId = storedId ?? supplied?.taskId
  const existing = await findTask(api, listId, marker, linkedId, signal)
  if (existing && !linkedId) {
    await prepareJournal(journalDirectory, directory)
    await rememberId(directory, existing.id)
  }
  checkCancellation(signal)
  const changes: Change = {}
  if (existing?.title !== title) changes.title = title
  if (existing?.due?.slice(0, 10) !== due.slice(0, 10)) changes.due = due
  if (target.current >= target.goal && existing?.status !== 'completed') changes.status = 'completed'
  // Never overwrite the writer's notes, reopen a completed task or delete a task.
  let result: Task
  if (!existing) {
    // A timed-out POST can still commit after the next list response. Only
    // reconnect to a matching task until the writer can verify its absence.
    await prepareJournal(journalDirectory, directory)
    const pending = await reservePending(directory)
    let dispatched = false
    try {
      checkCancellation(signal)
      dispatched = true
      result = await api.insert(listId, { ...changes, notes: marker })
    } catch (error) {
      if (!dispatched || error instanceof RejectedInsert) await clearPending(pending)
      throw error
    }
  } else if (Object.keys(changes).length) {
    checkCancellation(signal)
    result = await api.patch(listId, existing.id, changes)
  } else result = existing
  if (!validTaskId(result.id) || (existing && result.id !== existing.id))
    throw new Error('Unexpected writing task response.')
  if (!existing) await rememberId(directory, result.id)
  return { accountId, listId, taskId: result.id, marker }
}

// Serialize all operations on the goal, including reading and publishing links.
const inFlight = new Map<string, Promise<void>>()

/**
 * Create the app-owned writer only from the Electron main process holding
 * the profile's single-instance lock. Use its existing userData directory.
 * Independent devices need coordination before enabling creation.
 */
export function createWritingGoalWriter(profileDirectory: string, ownsProfileLock: () => boolean) {
  if (!isAbsolute(profileDirectory)) throw new Error('Choose a private writing task directory.')
  const journalDirectory = join(profileDirectory, 'writing-task-links')
  return async function syncWritingGoal(api: GoalTasks, options: SyncOptions): Promise<TaskLink | undefined> {
    if (!options.selected) return options.link
    if (!ownsProfileLock()) throw new Error('This window cannot update writing tasks.')
    const t = options.totals
    const snapshot = {
      ...options,
      link: options.link && { ...options.link },
      totals: { dailyGoalTarget: t.dailyGoalTarget, dailyGoalCurrent: t.dailyGoalCurrent,
        week: { ...t.week }, month: { ...t.month }, projectGoalTarget: t.projectGoalTarget,
        totalWords: t.totalWords, deadline: t.deadline },
    }
    const key = JSON.stringify([journalDirectory, options.accountId, options.bookId, options.listId, options.period])
    const previous = inFlight.get(key) ?? Promise.resolve()
    const result = previous.then(() => {
      if (!ownsProfileLock()) throw new Error('This window cannot update writing tasks.')
      return applyGoal(api, snapshot, journalDirectory)
    })
    const settled = result.then(() => {}, () => {})
    inFlight.set(key, settled)
    try {
      return await result
    } finally {
      if (inFlight.get(key) === settled) inFlight.delete(key)
    }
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
