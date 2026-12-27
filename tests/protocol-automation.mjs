// Isolated real-protocol automation test against GreenMail (ports 3025 / 3143).
// Runs: save -> compile -> preview -> enable -> sync -> flag -> Ad create & move -> linked report -> restart (no duplicate effects) -> zero outgoing mail.
import assert from 'node:assert/strict'
import { DatabaseSync } from 'node:sqlite'
import { spawn } from 'node:child_process'
import { createConnection } from 'node:net'
import { createInterface } from 'node:readline'
import { mkdtemp, rm } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { once } from 'node:events'
import { randomUUID } from 'node:crypto'
import { setTimeout as delay } from 'node:timers/promises'

const run = 'lm-auto-' + randomUUID().slice(0, 8)
const root = await mkdtemp(join(tmpdir(), run + '-'))
const token = randomUUID() + randomUUID()
const reader = 'auto@example.test'
const serverExe = join(process.cwd(), 'server', 'bin', 'Release', 'net10.0', 'LiteMail.Server.dll')

const listener = createServer().listen(0, '127.0.0.1')
await once(listener, 'listening')
const port = listener.address().port
await new Promise((r) => listener.close(r))
const base = `http://127.0.0.1:${port}`

const modelCalls = []
const fakeModel = createServer(async (req, res) => {
  if (req.url?.startsWith('/v1/models')) {
    res.setHeader('Content-Type', 'application/json')
    res.end(JSON.stringify({ data: [{ id: 'proto-model', display_name: 'Proto Model' }] }))
    return
  }
  const chunks = []
  for await (const c of req) chunks.push(c)
  const body = JSON.parse(Buffer.concat(chunks).toString())
  modelCalls.push(body)
  const sys = body.messages?.[0]?.content || ''
  let content
  if (sys.includes('translate a user')) {
    content = JSON.stringify({
      version: 1,
      rules: [
        { id: 'x1', line: 1, trigger: 'mail.received', scope: 'approvedInboxes', match: { label: 'githubCommentOrUpstreamUpdate' }, actions: [{ kind: 'flag', value: true }] },
        { id: 'x2', line: 2, trigger: 'mail.received', scope: 'approvedInboxes', match: { label: 'adPromotion' }, actions: [{ kind: 'move', targetKind: 'customFolder', folderName: 'Ad' }] },
        { id: 'x3', line: 3, trigger: 'scheduler.tick', schedule: { frequency: 'daily', localTime: '02:00' }, scope: 'approvedInboxes', match: { olderThanCalendarYears: 1, sender: 'archive@example.test' }, actions: [{ kind: 'move', targetKind: 'deliveryYearFolder' }] },
        { id: 'x4', line: 4, trigger: 'scheduler.tick', schedule: { frequency: 'daily', localTime: '09:00' }, scope: 'approvedInboxes', match: { unread: true, flagged: true }, actions: [{ kind: 'briefing' }] },
      ],
    })
  } else if (sys.includes('morning mail briefing')) {
    const { messages } = JSON.parse(body.messages[1].content)
    content = JSON.stringify({ subject: 'Review digest', body: 'One update', links: [{ messageId: messages[0]?.id }] })
  } else {
    const userObj = JSON.parse(body.messages?.[1]?.content || '{}')
    const results = (userObj.messages || []).map((m) => {
      if ((m.from || '').includes('github.com'))
        return { id: m.id, labels: ['githubCommentOrUpstreamUpdate'], confidence: 'high', reason: 'GitHub mention' }
      if ((m.subject || '').toLowerCase().includes('sale'))
        return { id: m.id, labels: ['adPromotion'], confidence: 'high', reason: 'Promotional sale' }
      return { id: m.id, labels: [], confidence: 'low', reason: 'No match' }
    })
    content = JSON.stringify({ results })
  }
  res.setHeader('Content-Type', 'application/json')
  res.end(JSON.stringify({ choices: [{ message: { content } }], usage: { prompt_tokens: 40, completion_tokens: 20 } }))
})
fakeModel.listen(0, '127.0.0.1')
await once(fakeModel, 'listening')
const modelEndpoint = `http://127.0.0.1:${fakeModel.address().port}/v1`

async function imapCmds(commands) {
  const socket = createConnection(3143, '127.0.0.1')
  socket.setTimeout(5000, () => socket.destroy())
  const lines = createInterface({ input: socket })[Symbol.asyncIterator]()
  const out = []
  async function send(cmd, expectPrefix) {
    if (cmd !== null) socket.write(cmd + '\r\n')
    while (true) {
      const { value, done } = await lines.next()
      if (done) throw new Error('IMAP closed early')
      out.push(value)
      if (!expectPrefix || value.startsWith(expectPrefix) || value.startsWith('err')) return value
    }
  }
  try {
    await send(null, '* OK')
    await send(`a0 LOGIN "${reader}" "fixture"`, 'a0 OK')
    let n = 1
    for (const c of commands) {
      if (c.append) {
        const { folder, raw, date } = c.append
        const stamp = date ? ` "${date}"` : ''
        await send(`a${n} APPEND ${folder}${stamp} {${Buffer.byteLength(raw)}}`, '+')
        await send(raw, `a${n} OK`)
      } else {
        await send(`a${n} ${c}`, `a${n} OK`)
      }
      n++
    }
    return out
  } finally {
    socket.destroy()
  }
}

let worker
async function startServer() {
  worker = spawn('dotnet', [serverExe], {
    env: { ...process.env, LITEMAIL_PORT: String(port), LITEMAIL_DATA_DIR: root, LITEMAIL_TOKEN: token, LITEMAIL_MODE: 'service', LITEMAIL_TEST: '1' },
    stdio: 'pipe',
    windowsHide: true,
  })
  for (let i = 0; i < 80; i++) {
    const ok = await fetch(`${base}/health`).then((r) => r.ok).catch(() => false)
    if (ok) return
    await delay(100)
  }
  throw new Error('Server failed to start')
}
async function stopServer() {
  if (!worker || worker.exitCode !== null) return
  const exited = once(worker, 'exit')
  worker.kill()
  await exited
}
async function api(path, { method = 'GET', body } = {}) {
  const res = await fetch(`${base}/api/v1/${path}`, {
    method,
    headers: { Authorization: `Bearer ${token}`, ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
    body: body !== undefined ? JSON.stringify(body) : undefined,
  })
  assert(res.ok, `${method} ${path} failed with ${res.status}`)
  if (res.status === 204) return null
  const text = await res.text()
  return text ? JSON.parse(text) : null
}
async function waitJob(id) {
  for (let i = 0; i < 80; i++) {
    const j = await api(`automation/jobs/${id}`)
    if (['done', 'failed', 'cancelled'].includes(j.state)) return j
    await delay(100)
  }
  throw new Error(`Job ${id} timed out`)
}
async function until(fn, desc) {
  for (let i = 0; i < 80; i++) {
    const v = await fn()
    if (v) return v
    await delay(200)
  }
  const debug = new DatabaseSync(join(root, 'database', 'mail.db'), { readOnly: true })
  console.log(debug.prepare('select status,error from automation_effect').all())
  debug.close()
  throw new Error('Timed out waiting for: ' + desc)
}
async function docker(args) {
  const p = spawn('docker', args, { stdio: 'pipe', windowsHide: true })
  const [code] = await once(p, 'exit')
  if (code !== 0) throw new Error(`docker ${args.join(' ')} exited ${code}`)
}

let greenmailStarted = false
try {
  await docker(['run', '-d', '--name', run, '-p', '127.0.0.1:3025:3025', '-p', '127.0.0.1:3143:3143', 'greenmail/standalone:2.1.3'])
  greenmailStarted = true
  await delay(2000)

  // Seed baseline Inbox mail before automation is enabled.
  await imapCmds([
    { append: { folder: 'INBOX', raw: 'From: old@example.test\r\nSubject: Baseline old\r\nMessage-ID: <base-1@example.test>\r\n\r\nExisting mail\r\n' } },
  ])

  await startServer()
  const acct = await api('accounts', {
    method: 'POST',
    body: { email: reader, name: 'Auto', provider: 'test', secret: 'fixture', enabled: true },
  })
  const conn = await api('ai/connections', {
    method: 'POST',
    body: { kind: 'compatible', name: 'Proto LLM', endpoint: modelEndpoint, enabled: true },
  })
  await api('ai/catalog/refresh', { method: 'POST' })

  // Save -> Compile -> Preview -> Enable
  const saved = await api('automation/rules', {
    method: 'PUT',
    body: {
      text: 'Highlight GitHub comments\nPut ad mails in Ad\nArchive mail from archive@example.test older than a year into yearXXXX\nSummarize flagged unread mail at 9',
      connectionId: conn.id,
      familyId: 'proto-model',
      timezone: 'UTC',
      accountIds: [acct.id],
    },
  })
  const cj = await waitJob(saved.jobId)
  assert.equal(cj.result.status, 'valid')
  const pj = await waitJob((await api('automation/preview', { method: 'POST', body: { revisionId: saved.revisionId, acceptDataExposure: true } })).jobId)
  assert.equal(pj.state, 'done')

  await api('automation/activate', {
    method: 'POST',
    body: { revisionId: saved.revisionId, allowFlag: true, allowCreateFolders: true, acceptDataExposure: true },
  })

  // First sync establishes baseline (existing mail NOT flagged or moved).
  await api('sync', { method: 'POST' })
  await until(async () => (await api('messages?folder=Inbox')).messages.length === 1, 'baseline sync')
  await until(async () => !(await api('automation/rules')).baselinePending, 'baseline cursor recorded')

  // Inject new GitHub notification + Ad email (both UNSEEN).
  await imapCmds([
    { append: { folder: 'INBOX', raw: 'From: notifications@github.com\r\nSubject: PR #7 comment mentions you\r\nMessage-ID: <gh-7@example.test>\r\n\r\nReview PR #7 please.\r\n' } },
    { append: { folder: 'INBOX', raw: 'From: deals@shop.example\r\nSubject: Big Weekend Sale!\r\nMessage-ID: <ad-7@example.test>\r\n\r\nSave 50% now.\r\n' } },
  ])
  await api('sync', { method: 'POST' })

  // Wait for GitHub email to be flagged and Ad email moved to Ad folder, both preserving UNREAD.
  await until(async () => {
    const msgs = (await api('messages?folder=Inbox')).messages
    return msgs.some((m) => m.from.includes('github.com') && m.flagged && m.unread)
  }, 'GitHub email flagged and still unread')
  await until(async () => {
    const adMsgs = (await api('messages?folder=Ad')).messages
    return adMsgs.some((m) => m.subject.includes('Sale') && m.unread)
  }, 'Ad email moved to Ad and still unread')

  // Linked report published in AI Activity.
  const acts = await until(async () => {
    const r = await api('automation/activities')
    return r.activities.length > 0 ? r : null
  }, 'AI Activity report created')
  const countBeforeRestart = acts.activities.length

  // Check zero outgoing mail.
  assert.equal((await api('outbox')).length, 0)

  // Verify server-observed flags on GreenMail directly.
  const imapCheck = await imapCmds(['SELECT INBOX', 'SEARCH FLAGGED', 'SELECT Ad', 'SEARCH ALL'])
  const searchLines = imapCheck.filter((l) => l.startsWith('* SEARCH'))
  assert(searchLines.length >= 2 && searchLines[0].trim().length > '* SEARCH'.length, 'GitHub flag observed on IMAP server')
  assert(searchLines[1].trim().length > '* SEARCH'.length, 'Ad message observed in Ad folder on IMAP server')

  // Restart server and sync again -> no duplicate effects or duplicate reports!
  await stopServer()
  await startServer()
  await api('sync', { method: 'POST' })
  await delay(1500)
  const actsAfter = await api('automation/activities')
  assert.equal(actsAfter.activities.length, countBeforeRestart, 'No duplicate reports after restart')
  assert.equal((await api('outbox')).length, 0, 'Still zero outgoing mail after restart')

  // Force overdue schedules in the stopped disposable service only.
  await stopServer()
  await imapCmds(['archive', 'keep', ...Array.from({ length: 25 }, (_, i) => 'other' + i)].map(name => ({ append: {
    folder: 'INBOX', date: '15-Jan-2020 10:00:00 +0000',
    raw: `From: ${name}@example.test\r\nDate: Wed, 15 Jan 2020 10:00:00 +0000\r\nSubject: Historical ${name}\r\nMessage-ID: <${name}@example.test>\r\n\r\nOld mail\r\n`,
  } })))
  const db = new DatabaseSync(join(root, 'database', 'mail.db'))
  const info = await imapCmds(['SELECT INBOX', 'UID SEARCH BEFORE 01-Jan-2021'])
  const epoch = Number(info.join(' ').match(/UIDVALIDITY (\d+)/)[1])
  const uids = info.find(l => l.startsWith('* SEARCH')).split(' ').slice(2).map(Number)
  assert.equal(uids.length, 27)
  // Recreate a crash after the newest 25 nonmatching headers have been scanned.
  const progress = { [acct.id]: { Epoch: epoch, BeforeUid: uids[2], Complete: false } }
  db.prepare(`INSERT INTO automation_job
    (id,event_key,revision_id,generation,kind,origin,depth,rule_id,payload_json,due_at,
     lease_until,attempts,state,continuation_json,created,updated)
    SELECT 'resume','resume',active_revision,generation,'schedule','scheduler',0,'r3','{}',0,
      1,1,'running',?,?,? FROM automation_state`).run(JSON.stringify(progress), Date.now(), Date.now())
  assert.equal(db.prepare("UPDATE automation_schedule SET next_utc=? WHERE rule_id='r4'").run(Date.now() - 1000).changes, 1)
  db.close()
  await startServer()
  await until(async () => (await api('automation/activities')).activities.some(a => a.subject === 'Review digest'), 'scheduled briefing')
  const digest = modelCalls.find(c => c.messages[0].content.includes('morning mail briefing'))
  assert.deepEqual(JSON.parse(digest.messages[1].content).messages.map(m => m.subject), ['PR #7 comment mentions you'])
  await until(async () => (await api('automation/activities')).activities.some(a => a.subject.startsWith('Archived 1 ')), 'filtered historical move')
  const folders = await imapCmds(['SELECT INBOX', 'SEARCH FROM "keep@example.test"', 'SELECT year2020', 'SEARCH FROM "archive@example.test"'])
  assert.equal(folders.filter(l => /^\* SEARCH \d/.test(l)).length, 2)
  const check = new DatabaseSync(join(root, 'database', 'mail.db'), { readOnly: true })
  const recovered = check.prepare("SELECT attempts, continuation_json FROM automation_job WHERE id='resume'").get()
  check.close()
  assert.equal(recovered.attempts, 2)
  assert.equal(JSON.parse(recovered.continuation_json)[acct.id].Complete, true)
  assert.equal((await api('outbox')).length, 0)
  console.log('GreenMail passed including filtered historical archive and scheduled briefing')
} finally {
  await stopServer()
  fakeModel.close()
  if (greenmailStarted) await docker(['rm', '-f', run]).catch(() => {})
  await rm(root, { recursive: true, force: true }).catch(() => {})
}
