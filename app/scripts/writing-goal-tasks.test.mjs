import test from 'node:test'
import assert from 'node:assert/strict'
import { googleGoalTasks, syncWritingGoal } from '../src/main/writing-goal-tasks.ts'

function fixture() {
  const tasks = []
  const calls = []
  const options = {
    accountId: 'private-account', bookId: 'private-book', listId: 'selected', period: 'daily', today: '2028-02-27', selected: true,
    totals: {
      dailyGoalTarget: 500, dailyGoalCurrent: 32, week: { current: 1000, goal: 2000 },
      month: { current: 4000, goal: 7000 }, projectGoalTarget: 50000,
      totalWords: 13133, deadline: '2028-08-31',
      projectName: 'private-project', author: 'private-author', recentActivity: ['private-prose']
    }
  }
  const api = {
    async listPage(listId, query) {
      calls.push({ listId, query })
      assert.equal(query.showHidden, true)
      assert.equal(query.showCompleted, true)
      return query.pageToken ? {items: tasks} : {items: [{ id:'personal', title:'Unrelated' }], nextPageToken:'end'}
    },
    async insert(listId, body) {
      calls.push({ listId, body })
      const task = { id: String(tasks.length + 1), status:'needsAction', ...body }
      tasks.push(task)
      return task
    },
    async patch(listId, id, body) {
      calls.push({ listId, id, body })
      return Object.assign(tasks.find(item => item.id === id), body)
    }
  }
  return { api, options, tasks, calls }
}

test('same task ID survives a changed target, another device, and completion', async () => {
  const { api, options, tasks, calls } = fixture()
  const link = await syncWritingGoal(api, options)
  assert.equal(tasks[0].title, 'Daily writing goal · 500 words')
  assert.equal(link.taskId, tasks[0].id)
  tasks[0].notes += '\nKeep my notes'
  options.totals.dailyGoalTarget = 800
  assert.deepEqual(await syncWritingGoal(api, { ...options, link }), link)
  assert.equal(tasks[0].title,'Daily writing goal · 800 words')
  options.totals.dailyGoalCurrent = 800
  assert.deepEqual(await syncWritingGoal(api, options), link)
  assert.equal(tasks[0].status, 'completed')
  assert.equal(tasks[0].notes, link.marker + '\nKeep my notes')
  assert.equal(tasks.length, 1)
  const writes = () => calls.filter(c=>c.body).length
  assert.equal(writes(), 3)
  await syncWritingGoal(api, options)
  assert.equal(writes(), 3)
  assert.equal(JSON.stringify(calls).includes('private-'), false)
  assert.ok(calls.every(c=>c.listId==='selected'))
})

test('roll over the local day, Monday writing week and leap month independently', async () => {
  const { api, options, tasks } = fixture()
  for(const period of ['daily','weekly','monthly','project'])await syncWritingGoal(api,{...options,period})
  assert.deepEqual(tasks.map(t=>t.due.slice(0,10)),['2028-02-27','2028-02-27','2028-02-29','2028-08-31'])
  options.today = '2028-02-28'
  options.totals.deadline = '2028-09-10'
  for(const period of ['daily','weekly','monthly','project'])await syncWritingGoal(api,{...options,period})
  assert.equal(tasks.length,6)
  assert.equal(tasks[3].due.slice(0,10),'2028-09-10')
  assert.equal(tasks[5].due.slice(0,10),'2028-03-05')
})

test('a timeout after a successful insert can be retried without another insert',async()=>{
  const { api, options, tasks } = fixture()
  const uncertain = {...api, async insert(...args){await api.insert(...args);throw new Error('offline')}}
  await assert.rejects(syncWritingGoal(uncertain,options),/offline/)
  assert.equal((await syncWritingGoal(api, options)).taskId, tasks[0].id)
  assert.equal(tasks.length,1)
})

test('disabled goals, missing project deadline and malformed dates never write',async()=>{
  const { api, options, calls } = fixture()
  await syncWritingGoal(api,{...options,selected:false})
  options.totals.deadline = null
  await syncWritingGoal(api,{...options,period:'project'})
  options.totals.dailyGoalTarget=0
  await syncWritingGoal(api,options)
  await assert.rejects(syncWritingGoal(api,{...options,today:'2028-02-30'}),/Invalid writing day/)
  assert.equal(calls.length,0)
})

test('missing, ambiguous, or incomplete remote state never authorizes a duplicate',async()=>{
  const { api, options, tasks } = fixture()
  const link = await syncWritingGoal(api,options)
  tasks.push({...tasks[0],id:'duplicate'})
  await assert.rejects(syncWritingGoal(api,options),/disagree/)
  tasks.length=0
  await assert.rejects(syncWritingGoal(api,{...options,link}),/missing/)
  await assert.rejects(syncWritingGoal({...api,async listPage(){return {nextPageToken:'loop'}}},options),/pagination/)
  await assert.rejects(syncWritingGoal({...api,async listPage(){throw new Error('offline')}},options),/offline/)
  assert.equal(tasks.length,0)
})

test('concurrent refreshes and an uncertain first response share one task', async () => {
  const { api, options, tasks } = fixture()
  const lost = { ...api, async insert(...args) { await api.insert(...args); throw new Error('offline') } }
  const results = await Promise.allSettled([
    syncWritingGoal(lost, options), syncWritingGoal(api, options), syncWritingGoal(api, options)
  ])
  assert.equal(results[0].status, 'rejected')
  assert.deepEqual(results[1].value, results[2].value)
  assert.equal(results[1].value.taskId, tasks[0].id)
  assert.equal(tasks.length, 1)
})

test('Google adapter lists, creates, updates and completes with a narrow request body', async () => {
  const { options } = fixture()
  const calls = []
  let task
  const api = googleGoalTasks(async (href, init) => {
    const { origin, pathname, searchParams } = new URL(href)
    assert.equal(origin, 'https://tasks.googleapis.com')
    assert.equal(init.redirect, 'error')
    assert.equal(init.credentials, 'omit')
    calls.push([pathname, init.method, init.body])
    if (pathname.endsWith('/users/@me/lists')) {
      return Response.json(searchParams.get('pageToken') === 'next +'
        ? { items: [{ id: 'writing/list', title: 'Writing' }] }
        : { nextPageToken: 'next +' })
    }
    const collection = '/tasks/v1/lists/writing%2Flist/tasks'
    if (init.method === 'GET') {
      assert.equal(pathname, collection)
      assert.equal(searchParams.get('showHidden'), 'true')
      assert.equal(searchParams.get('showCompleted'), 'true')
      return Response.json(task ? { items: [task] } : {})
    }
    const body = JSON.parse(init.body)
    if (init.method === 'POST') {
      assert.equal(pathname, collection)
      assert.deepEqual(Object.keys(body).sort(), ['due', 'notes', 'title'])
      task = { ...body, id: 'id?x', status: 'needsAction' }
    } else {
      assert.equal(init.method, 'PATCH')
      assert.equal(pathname, collection + '/id%3Fx')
      assert.deepEqual(body, { title: 'Daily writing goal · 100 words', status: 'completed' })
      Object.assign(task, body)
    }
    return Response.json({ id: task.id })
  })
  const lists = await api.lists()
  assert.deepEqual(lists, [{ id: 'writing/list', title: 'Writing' }])
  options.listId = lists[0].id
  const link = await syncWritingGoal(api, options)
  options.totals.dailyGoalTarget = options.totals.dailyGoalCurrent = 100
  assert.deepEqual(await syncWritingGoal(api, { ...options, link }), link)
  assert.equal(task.status, 'completed')
  assert.equal(JSON.stringify(calls).includes('private-'), false)
})

test('invalid pages, cancellation and account errors stop before any write', async () => {
  const { options } = fixture()
  const before = structuredClone(options)
  for (const answer of [
    () => Response.json({ error: 'personal detail' }, { status: 401 }),
    () => Response.json({ items: null }),
    () => Response.json({ items: [{ id: 'missing-notes', notes: false }] }),
    () => Response.json({ nextPageToken: 10 }),
    () => { throw new DOMException('Cancelled', 'AbortError') }
  ]) {
    const methods = []
    const api = googleGoalTasks(async (_, init) => { methods.push(init.method); return answer() })
    await assert.rejects(syncWritingGoal(api, options), error => !String(error).includes('personal detail'))
    assert.deepEqual(methods, ['GET'])
    assert.deepEqual(before, options)
  }
  await assert.rejects(syncWritingGoal(googleGoalTasks(() => assert.fail()), { ...options, listId: '..' }), /identifier/)
})

test('a late insert is never resubmitted while it is invisible to list requests', async () => {
  const { api, options, tasks } = fixture()
  let commit
  const delayed = { ...api, async insert(...args) {
    commit = () => api.insert(...args)
    throw new Error('timeout')
  } }
  await assert.rejects(syncWritingGoal(delayed, options), /timeout/)
  await assert.rejects(syncWritingGoal(api, options), /unconfirmed/)
  assert.equal(tasks.length, 0)
  await commit()
  const link = await syncWritingGoal(api, options)
  assert.equal(link.taskId, tasks[0].id)
  assert.equal(tasks.length, 1)
})

test('malformed JSON cannot echo private task text in a sync error', async () => {
  const { options } = fixture()
  const api = googleGoalTasks(async () => new Response('private diary title'))
  await assert.rejects(syncWritingGoal(api, options), { message: 'Invalid Google Tasks response.' })
})

test('one account cannot clear an uncertain write in a second account', async () => {
  const a = fixture(), b = fixture()
  b.options.accountId = 'another-private-account'
  const late = { ...a.api, async insert() { throw new Error('timeout') } }
  await assert.rejects(syncWritingGoal(late, a.options), /timeout/)
  const other = await syncWritingGoal(b.api, b.options)
  assert.equal(b.tasks.length, 1)
  await assert.rejects(syncWritingGoal(a.api, { ...a.options, link: other }), /account/)
  await assert.rejects(syncWritingGoal(a.api, a.options), /unconfirmed/)
  assert.equal(a.tasks.length, 0)
  a.tasks.push({ id: 'late', notes: other.marker })
  assert.equal((await syncWritingGoal(a.api, a.options)).taskId, 'late')
})

test('confirmed authorization rejection allows a fresh attempt', async () => {
  const { options } = fixture()
  let posts = 0
  const api = googleGoalTasks(async (_, init) => {
    if (init.method === 'GET') return Response.json({})
    if (!posts++) return Response.json({}, { status: 403 })
    return Response.json({ id: 'granted' })
  })
  await assert.rejects(syncWritingGoal(api, options), /403/)
  assert.equal((await syncWritingGoal(api, options)).taskId, 'granted')
  assert.equal(posts, 2)
})
