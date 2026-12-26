// Called only by Test-Mail.ps1 against its own loopback service and GreenMail.
import { createConnection } from 'node:net'
import { createInterface } from 'node:readline'
import assert from 'node:assert/strict'
import { chromium, expect } from '@playwright/test'
import { setTimeout as delay } from 'node:timers/promises'

const [, , port, label, phase] = process.argv
const origin = 'http://127.0.0.1:' + Number(port)
const token = process.env.LITEMAIL_TOKEN
const health = await fetch(origin + '/health').then((r) => r.json())
assert.equal(health.test, true)
assert.equal(health.mode, 'service')
const base = origin + '/api/v1/'
assert.equal((await fetch(base + 'accounts')).status, 401)
async function api(path, body, method, expected) {
  const form = body instanceof FormData
  const response = await fetch(base + path, {
    method: method || (body ? 'POST' : 'GET'),
    headers: {
      Authorization: 'Bearer ' + token,
      ...(form ? {} : { 'Content-Type': 'application/json' }),
    },
    body: form ? body : JSON.stringify(body),
  })
  if (expected) return assert.equal(response.status, expected, path)
  assert(response.ok, path + ' returned ' + response.status)
  if (response.headers.get('content-type')?.includes('json'))
    return response.json()
}
async function until(fn) {
  for (let i = 0; i < 100; i++) {
    const result = await fn()
    if (result) return result
    await delay(300)
  }
  throw Error('Timed out: ' + fn)
}
const list = async (query = '') => (await api('messages?' + query)).messages
const reader = label + '@example.test'
const sender = 'sender-' + reader
const bytes = async (id) =>
  Buffer.from(
    await (
      await fetch(base + 'messages/' + id + '/parts/0', {
        headers: { Authorization: 'Bearer ' + token },
      })
    ).arrayBuffer(),
  ).toString()
async function seedHistory() {
  const socket = createConnection(3143, '127.0.0.1')
  socket.setTimeout(5000, () => socket.destroy())
  const lines = createInterface({ input: socket })[Symbol.asyncIterator]()
  async function send(command, expected) {
    if (command) socket.write(command + '\r\n')
    const { value } = await lines.next()
    assert(value?.startsWith(expected), value)
  }
  try {
    await send('', '* OK')
    await send('a LOGIN "' + reader + '" "fixture"', 'a OK')
    const mail =
      'From: test@example.test\r\nSubject: Old receipt\r\nDate: Wed, 1 Jan 2020 12:00:00 +0000\r\n\r\nHyacinth\r\n'
    await send(
      'b APPEND Projects "01-Jan-2020 12:00:00 +0000" {' + mail.length + '}',
      '+',
    )
    await send(mail, 'b OK')
  } finally {
    socket.destroy()
  }
}
if (phase === 'first') {
  assert.deepEqual(await api('accounts'), [])
  const browser = await chromium.launch({ channel: 'msedge' })
  try {
    const page = await browser.newPage()
    await page.goto(origin)
    await page.getByLabel('Service token').fill(token)
    await page.getByText('Connect', { exact: true }).click()
    await page.getByLabel('Provider').selectOption('test')
    await page.getByLabel('Email', { exact: true }).fill(reader)
    await page.getByLabel('Sender name').fill('Reader')
    await page.getByLabel('App password').fill('fixture')
    await page.getByText('Save account').click()
    await until(async () => (await list()).length)
    await page.getByTitle('Refresh local mail').click()
    await expect(page.locator('article .body')).toContainText('Orchid', {
      timeout: 18000,
    })
    // Check the production CSS transform, which differs from Vite dev mode.
    const checkDay = async () => {
      await expect(page.locator('.title')).toHaveCSS(
        'background-color',
        'rgb(230, 239, 250)',
      )
      await expect(page.locator('aside')).toHaveCSS(
        'background-color',
        'rgb(243, 246, 251)',
      )
      await expect(page.locator('.row.selected')).toHaveCSS(
        'background-color',
        'rgb(213, 231, 255)',
      )
    }
    await checkDay()
    await expect(page.locator('aside [data-folder="Inbox"]').first()).toHaveCSS(
      'color',
      'rgb(0, 105, 169)',
    )
    await expect(page.locator('aside [data-folder="Drafts"]').first()).toHaveCSS(
      'color',
      'rgb(154, 99, 0)',
    )
    await expect(page.locator('.sync-icon').first()).toHaveCSS(
      'color',
      'rgb(0, 118, 95)',
    )
    await page.getByTitle('Use dark theme').click()
    await expect(page.locator('aside [data-folder="Inbox"]').first()).toHaveCSS(
      'color',
      'rgb(101, 196, 255)',
    )
    await page.getByTitle('Use light theme').click()
    await checkDay()
    await page.locator('.row').first().click()
    await until(async () => !(await list())[0].unread)
    await page.getByTitle('Open note.txt').click()
    await expect(page.locator('dialog pre')).toHaveText('fixture bytes')
    await page.getByTitle('Close preview').click()
    const popup = page.waitForEvent('popup')
    await page.getByTitle('Reply', { exact: true }).first().click()
    const reply = await popup
    await reply.locator('.editor').fill('Verified response')
    await reply.locator('input[type=file]').setInputFiles({
      name: 'answer.txt',
      mimeType: 'text/plain',
      buffer: Buffer.from('outgoing bytes'),
    })
    await reply.keyboard.press('Control+s')
    await expect(reply.getByRole('status')).toContainText('Draft saved')
    const [draft] = await list('folder=Drafts')
    assert.equal(await bytes(draft.id), 'outgoing bytes')
    const stale = new FormData()
    stale.set('mail', JSON.stringify({ ...draft, revision: 0 }))
    stale.set('action', 'save')
    await api('drafts/' + draft.id, stale, 'PUT', 409)
    const closed = reply.waitForEvent('close', { timeout: 8000 })
    await reply.getByText('Send', { exact: true }).click()
    await closed
    stale.set('action', 'send')
    await api('drafts/' + draft.id, stale, 'PUT', 409)
  } finally {
    await browser.close()
  }
  await until(async () => (await api('outbox'))[0]?.state === 'accepted')
  const [account] = await api('accounts')
  const inbox = (await list())[0]
  // The reply may already have synced to Sent with the same subject.
  const cached = await list('q=Orchid')
  assert.equal(cached.filter((m) => m.id === inbox.id).length, 1)
  assert(cached.every((m) => m.id === inbox.id || m.folder === 'Sent'))
  const found = await api('discover', {
    account: account.id,
    q: 'Orchid',
    skip: 0,
  })
  assert(found.hits.includes(inbox.id))
  const merged = await api(
    'results?q=bodyonly&sort=Newest&unread=false&offset=0',
    found.hits,
  )
  assert(merged.messages.some((m) => m.id === inbox.id))
  await api('messages/' + inbox.id, { flagged: true, unread: false }, 'PATCH')
  await api('folders', { account: account.id, folder: 'Projects' })
  await until(async () =>
    (await api('accounts'))[0].folders.includes('Projects'),
  )
  await seedHistory()
  assert.equal((await list('folder=Projects')).length, 0)
  const history = await api('discover', {
    account: account.id,
    folder: 'Projects',
    skip: 0,
  })
  assert.equal(history.hits.length, 1)
  assert.equal((await list('folder=Projects'))[0].subject, 'Old receipt')
  assert.equal((await list('q=Hyacinth')).length, 0)
  const bodyMatch = await api('discover', {
    account: account.id,
    q: 'Hyacinth',
    skip: 0,
  })
  assert.deepEqual(bodyMatch.hits, history.hits)
  assert.match((await api('messages/' + history.hits[0])).body, /Hyacinth/)
  await api('messages/' + inbox.id, { folder: 'Projects' }, 'PATCH')
  await api('accounts', {
    email: sender,
    name: 'Sender',
    provider: 'test',
    secret: 'fixture',
    days: 30,
    bodyDays: 10,
    enabled: true,
  })
  const form = new FormData()
  form.set(
    'mail',
    JSON.stringify({
      account: account.id,
      subject: 'Restart draft',
      body: 'Durable content',
    }),
  )
  form.set('action', 'save')
  await api('drafts/' + crypto.randomUUID(), form, 'PUT')
}
await api('sync', {})
const moved = await until(async () =>
  (await list('folder=Projects')).find((m) => m.flagged),
)
assert.equal((await list('folder=Projects')).length, 2)
assert(moved.flagged && !moved.unread)
assert.equal(await bytes(moved.id), 'fixture bytes')
const received = await until(async () =>
  (await list()).find((m) => m.from === reader),
)
assert.equal(received.to, sender)
assert.match((await api('messages/' + received.id)).body, /Verified response/)
assert.equal(await bytes(received.id), 'outgoing bytes')
assert.equal((await list()).length, 1)
assert.equal((await list('folder=Sent')).length, 1)
assert.equal((await api('outbox')).length, 1)
if (phase === 'restart') {
  const [completed] = await api('outbox')
  await api('outbox/' + completed.id + '?state=failed', undefined, 'DELETE', 409)
  await api('outbox/completed', undefined, 'DELETE', 204)
  assert.equal((await api('outbox')).length, 0)
  assert.equal((await list('folder=Sent')).length, 1)
}
const [saved] = await list('folder=Drafts')
assert.equal((await api('messages/' + saved.id)).body, 'Durable content')
const start = performance.now()
for (let i = 0; i < 20; i++) await list(i % 2 ? 'q=Orchid' : 'folder=Projects')
console.log(
  label,
  phase,
  'mail checks passed. Mean list/search ms (small fixture)',
  ((performance.now() - start) / 20).toFixed(2),
)
