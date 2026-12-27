import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { once } from 'node:events'
import { randomUUID } from 'node:crypto'

const root = await mkdtemp(join(tmpdir(), 'litemail-ai-'))
const config = join(root, 'config')
const token = randomUUID()
const cliId = randomUUID()
const key = 'synthetic-key-' + randomUUID()
const requests = []
const fixture = createServer(async (req, res) => {
  const chunks = []
  for await (const chunk of req) chunks.push(chunk)
  const body = JSON.parse(Buffer.concat(chunks).toString())
  requests.push({
    path: req.url,
    auth: req.headers.authorization,
    key: req.headers['x-api-key'],
    body,
  })
  const message = { content: '{"subject":"Connection test"}' }
  res.setHeader('Content-Type', 'application/json')
  res.end(
    JSON.stringify(
      req.url === '/v1/messages'
        ? { content: [{ type: 'text', text: message.content }] }
        : req.url === '/api/chat'
          ? { message }
          : { choices: [{ message }] },
    ),
  )
})
fixture.listen(0, '127.0.0.1')
await once(fixture, 'listening')
const listener = createServer().listen(0, '127.0.0.1')
await once(listener, 'listening')
const port = listener.address().port
await new Promise((resolve) => listener.close(resolve))
const endpoint = 'http://127.0.0.1:' + fixture.address().port
const base = 'http://127.0.0.1:' + port
let worker
async function api(path, body, method = body ? 'POST' : 'GET', expected = 200) {
  const response = await fetch(base + '/api/v1/ai/' + path, {
    method,
    headers: {
      Authorization: 'Bearer ' + token,
      'Content-Type': 'application/json',
    },
    body: body && JSON.stringify(body),
  })
  assert.equal(response.status, expected)
  return expected === 204 ? null : response.json()
}
async function stop() {
  if (!worker || worker.exitCode !== null || worker.signalCode !== null) return
  const exited = once(worker, 'exit')
  worker.kill()
  await exited
}
try {
  await mkdir(config)
  const script = join(root, 'provider.cjs')
  await writeFile(
    script,
    "process.stdin.resume(); process.stdin.on('end', () => console.log(JSON.stringify({subject:'Connection test'})))",
  )
  await writeFile(
    join(config, 'ai-cli.json'),
    JSON.stringify([
      {
        id: cliId,
        name: 'Fixture CLI',
        executable: process.execPath,
        arguments: [script],
      },
    ]),
  )
  async function start() {
    worker = spawn(
      'dotnet',
      ['server/bin/Release/net10.0/LiteMail.Server.dll'],
      {
        env: {
          ...process.env,
          LITEMAIL_PORT: String(port),
          LITEMAIL_DATA_DIR: root,
          LITEMAIL_TOKEN: token,
          LITEMAIL_MODE: 'service',
          LITEMAIL_TEST: '0',
        },
        stdio: 'ignore',
        windowsHide: true,
      },
    )
    for (let attempt = 0; attempt < 100; attempt++) {
      if (worker.exitCode !== null) throw Error('Service exited')
      if (
        await fetch(base + '/health')
          .then((res) => res.ok)
          .catch(() => false)
      )
        return
      await new Promise((resolve) => setTimeout(resolve, 100))
    }
    throw Error('Service did not start')
  }
  await start()
  const compatible = {
    kind: 'compatible',
    name: 'Fixture API',
    model: 'fixture',
    endpoint: endpoint + '/v1',
    key,
  }
  await api(
    'profiles',
    { ...compatible, endpoint: 'http://example.test' },
    'POST',
    400,
  )
  const { id } = await api('profiles', compatible)
  const ollama = await api('profiles', {
    kind: 'ollama',
    name: 'Fixture Ollama',
    model: 'local',
    endpoint,
  })
  const models = await api('models')
  assert(models.some((m) => m.id === 'profile:' + cliId))
  const listed = await api('profiles')
  assert.equal(listed.find((p) => p.id === id).hasKey, true)
  assert(!JSON.stringify(listed).includes(key))
  await stop()
  await start()
  for (const profileId of [id, ollama.id, cliId]) {
    const result = await api('profiles/' + profileId + '/test', {})
    assert.equal(result.edit.subject, 'Connection test')
  }
  assert.equal(requests[0].path, '/v1/chat/completions')
  assert.equal(requests[0].auth, 'Bearer ' + key)
  assert.equal(requests[1].path, '/api/chat')
  assert.equal(requests[1].body.format, 'json')
  assert(requests.every((r) => r.body.stream === false))
  const anthropic = await api('profiles', { ...compatible, kind: 'anthropic' })
  assert.equal(
    (await api('profiles/' + anthropic.id + '/test', {})).edit.subject,
    'Connection test',
  )
  assert.equal(requests.at(-1).path, '/v1/messages')
  assert.equal(requests.at(-1).key, key)
  assert(requests.at(-1).body.system.includes('LiteMail'))
  for (const kind of ['codex', 'agy', 'claude']) {
    const p = { kind, name: 'Test CLI', model: 'test-model', endpoint: '' }
    await api('profiles', { ...p, model: '--flag' }, 'POST', 400)
    await api(
      'profiles',
      { ...p, endpoint: 'https://example.org' },
      'POST',
      400,
    )
    await api('profiles', { ...p, key }, 'POST', 400)
    const saved = await api('profiles', p)
    assert(
      (await api('models')).some(
        (m) => m.id === 'profile:' + saved.id && m.agentCompatible,
      ),
    )
    await api('profiles/' + saved.id, undefined, 'DELETE', 204)
  }
  await api('profiles', {
    ...compatible,
    id,
    endpoint: endpoint + '/changed',
    key: undefined,
  })
  await api('profiles/' + id + '/test', {})
  assert.equal(requests.at(-1).auth, undefined)
  await api('profiles/' + id, undefined, 'DELETE', 204)
  await api('edit?model=profile:' + id, { instruction: 'Test' }, 'POST', 400)
  console.log(
    'OpenAI-compatible, Ollama and local CLI profiles, encrypted restart, redaction and deletion passed',
  )
} finally {
  await stop()
  await new Promise((resolve) => fixture.close(resolve))
  await rm(root, { recursive: true })
}
