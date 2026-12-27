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
let discoveryMode = 'valid'

const fixture = createServer(async (req, res) => {
  const chunks = []
  for await (const chunk of req) chunks.push(chunk)
  const raw = Buffer.concat(chunks).toString()
  const body = raw ? JSON.parse(raw) : null
  requests.push({
    method: req.method,
    path: req.url,
    auth: req.headers.authorization,
    key: req.headers['x-api-key'],
    body,
  })
  res.setHeader('Content-Type', 'application/json')

  if (req.method === 'GET' && req.url.startsWith('/v1/models')) {
    if (discoveryMode === 'auth') {
      res.statusCode = 401
      return res.end(JSON.stringify({ error: 'unauthorized' }))
    }
    if (discoveryMode === 'unsupported') {
      res.statusCode = 404
      return res.end(JSON.stringify({ error: 'not found' }))
    }
    if (discoveryMode === 'malformed') {
      return res.end('{not json')
    }
    if (discoveryMode === 'empty') {
      return res.end(JSON.stringify({ data: [] }))
    }
    if (discoveryMode === 'redirect') {
      res.statusCode = 302
      res.setHeader('Location', '/other')
      return res.end()
    }
    if (discoveryMode === 'paginated') {
      if (req.url.includes('after_id=m1') || req.url.includes('after=m1')) {
        return res.end(JSON.stringify({ data: [{ id: 'm2', display_name: 'Model Two' }], has_more: false }))
      }
      const items = req.headers['x-api-key']
        ? [{ id: 'm1', display_name: 'Model One' }]
        : [
            { id: 'm1', display_name: 'Model One' },
            { id: 'text-embedding-3-small', display_name: 'Embed' },
          ]
      return res.end(JSON.stringify({
        data: items,
        has_more: true,
        last_id: 'm1',
      }))
    }
    return res.end(JSON.stringify({ data: [{ id: 'fixture', display_name: 'Fixture Chat' }] }))
  }

  if (req.method === 'GET' && req.url === '/api/tags') {
    if (discoveryMode === 'empty') return res.end(JSON.stringify({ models: [] }))
    return res.end(JSON.stringify({ models: [{ name: 'qwen3:8b' }, { name: 'llama3.2:latest' }] }))
  }

  const message = { content: '{"subject":"Connection test"}' }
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
  assert.equal(response.status, expected, `${method} ${path} expected ${expected}, got ${response.status}`)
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

  // 1. Fresh connection creation requires no model field and rejects non-HTTPS remote endpoints.
  await api('connections', { kind: 'compatible', name: 'Bad', endpoint: 'http://example.test/v1' }, 'POST', 400)
  const conn = await api('connections', {
    kind: 'compatible',
    name: 'Fixture API',
    endpoint: endpoint + '/v1',
    key,
  })
  assert.equal(conn.hasKey, true)
  assert(!JSON.stringify(conn).includes(key))

  const ollama = await api('connections', {
    kind: 'ollama',
    name: 'Fixture Ollama',
    endpoint,
  })
  const anthropic = await api('connections', {
    kind: 'anthropic',
    name: 'Fixture Anthropic',
    endpoint: endpoint + '/v1',
    key,
  })

  // CLI connections reject endpoints and keys.
  await api('connections', { kind: 'agy', endpoint: 'https://example.org' }, 'POST', 400)
  await api('connections', { kind: 'claude', key }, 'POST', 400)

  // 2. Paginated discovery filters non-chat embeddings and follows bounded pages.
  discoveryMode = 'paginated'
  const refCompat = await api(`connections/${conn.id}/refresh`, {})
  assert.deepEqual(refCompat.entries.map((e) => e.familyId), ['m1', 'm2'])
  const refAnth = await api(`connections/${anthropic.id}/refresh`, {})
  assert.deepEqual(refAnth.entries.map((e) => e.familyId), ['m1', 'm2'])

  // 3. Discovery error modes never convert into an empty 'ready' catalog.
  discoveryMode = 'auth'
  const authRes = await api(`connections/${conn.id}/refresh`, {})
  assert.equal(authRes.connection.status, 'auth_required')
  assert.equal(authRes.connection.stale, true)
  assert.equal(authRes.entries.length, 2, 'Stale cached models retained on auth error')

  discoveryMode = 'malformed'
  const malRes = await api(`connections/${conn.id}/refresh`, {})
  assert.equal(malRes.connection.status, 'error')
  assert.equal(malRes.connection.stale, true)

  discoveryMode = 'redirect'
  const redirRes = await api(`connections/${conn.id}/refresh`, {})
  assert.equal(redirRes.connection.status, 'error')

  discoveryMode = 'unsupported'
  const unsupRes = await api(`connections/${conn.id}/refresh`, {})
  assert.equal(unsupRes.connection.status, 'unsupported')
  assert.equal(unsupRes.connection.discoverySupported, false)

  // 4. Manual model IDs survive refresh.
  await api(`connections/${conn.id}/models`, { modelId: 'custom-chat-v1' })
  discoveryMode = 'empty'
  const emptyRes = await api(`connections/${conn.id}/refresh`, {})
  assert(emptyRes.entries.some((e) => e.familyId === 'custom-chat-v1' && e.source === 'manual'))

  // 5. Ollama discovery & exact tags.
  discoveryMode = 'valid'
  const ollamaRef = await api(`connections/${ollama.id}/refresh`, {})
  assert.deepEqual(ollamaRef.entries.map((e) => e.familyId), ['qwen3:8b', 'llama3.2:latest'])

  // 6. Test connection uses discovery (no unsolicited inference).
  requests.length = 0
  const testRes = await api(`connections/${ollama.id}/test`, {})
  assert.equal(testRes.ok, true)
  assert(requests.every((r) => r.method === 'GET'))

  // 7. Disabled connection performs zero discovery work on catalog refresh.
  await api(`connections/${ollama.id}`, { enabled: false }, 'PATCH')
  requests.length = 0
  await api('catalog/refresh', {})
  assert(!requests.some((r) => r.path === '/api/tags'))
  await api(`connections/${ollama.id}`, { enabled: true }, 'PATCH')

  // 8. Secret preservation vs endpoint change guard.
  const renamed = await api('connections', {
    id: conn.id,
    kind: 'compatible',
    name: 'Fixture API Renamed',
    endpoint: endpoint + '/v1',
    keyAction: 'keep',
  })
  assert.equal(renamed.hasKey, true)
  // Changing endpoint with keyAction='keep' must be rejected.
  await api('connections', {
    id: conn.id,
    kind: 'compatible',
    name: 'Moved',
    endpoint: endpoint + '/changed',
    keyAction: 'keep',
  }, 'POST', 400)
  // Changing endpoint without key drops the old secret so it is never forwarded.
  const moved = await api('connections', {
    id: conn.id,
    kind: 'compatible',
    name: 'Moved',
    endpoint: endpoint + '/changed',
  })
  assert.equal(moved.hasKey, false)
  requests.length = 0
  await api(`edit?connectionId=${conn.id}&familyId=fixture`, { instruction: 'Test' })
  assert.equal(requests.at(-1).path, '/changed/chat/completions')
  assert.equal(requests.at(-1).auth, undefined)

  // 9. Restart preserves connections, encrypted Anthropic key, and legacy custom CLI.
  await stop()
  await start()
  const afterRestart = await api('connections')
  assert(afterRestart.some((c) => c.id === anthropic.id && c.hasKey === true))
  assert(afterRestart.some((c) => c.id === 'cli:' + cliId && c.readOnly === true))
  const editAnth = await api(`edit?connectionId=${anthropic.id}&familyId=claude-test`, { instruction: 'Test' })
  assert.equal(editAnth.edit.subject, 'Connection test')
  assert.equal(requests.at(-1).path, '/v1/messages')
  assert.equal(requests.at(-1).key, key)

  // 10. Built-in dismissal persists across restarts.
  await api('connections/builtin-codex', undefined, 'DELETE', 204)
  await stop()
  await start()
  const codexAfter = (await api('connections')).find((c) => c.id === 'builtin-codex')
  assert.equal(codexAfter.enabled, false)
  assert.equal(codexAfter.dismissed, true)

  // 11. Legacy profile routes still work as compatibility layer.
  const legacyProfile = await api('profiles', {
    kind: 'ollama',
    name: 'Legacy Ollama',
    model: 'qwen3:8b',
    endpoint,
  })
  assert((await api('models')).some((m) => m.id === 'profile:' + legacyProfile.id))
  const legacyTest = await api(`profiles/${legacyProfile.id}/test`, {})
  assert.equal(legacyTest.edit.subject, 'Connection test')
  await api(`profiles/${legacyProfile.id}`, undefined, 'DELETE', 204)
  await api(`edit?model=profile:${legacyProfile.id}`, { instruction: 'Test' }, 'POST', 400)

  console.log('Unified AI connections, discovery, pagination, error handling, manual IDs, key guards, dismissal and legacy compat passed')
} finally {
  await stop()
  await new Promise((resolve) => fixture.close(resolve))
  await rm(root, { recursive: true, force: true })
}
