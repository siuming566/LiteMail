import { test, expect } from '@playwright/test'
import { resolveSurfaceSelection } from '../web/aiState.js'

test('legacy AGY default restores the effort encoded in the profile', () => {
  const catalog = buildCatalogState()
  catalog.aliases.push({
    profileId: 'old',
    connectionId: 'builtin-agy',
    familyId: 'gemini-4-neon',
    effort: 'high',
  })
  const selection = { legacyModel: 'profile:old', effort: 'default' }
  for (const surface of ['chat', 'composer']) {
    const result = resolveSurfaceSelection(catalog, { selection }, surface)
    expect(result.status).toBe('ready')
    expect(result.selection.effort).toBe('high')
  }
})

function buildCatalogState() {
  const connections = [
    {
      id: 'builtin-codex',
      kind: 'codex',
      name: 'Codex CLI',
      endpoint: '',
      hasKey: false,
      enabled: true,
      dismissed: false,
      builtIn: true,
      readOnly: false,
      needsRepair: false,
      revision: 1,
      manualModels: [],
      status: 'ready',
      statusMessage: null,
      modelCount: 2,
      stale: false,
      refreshedAt: Date.now(),
      discoverySupported: true,
    },
    {
      id: 'builtin-agy',
      kind: 'agy',
      name: 'Antigravity CLI',
      endpoint: '',
      hasKey: false,
      enabled: true,
      dismissed: false,
      builtIn: true,
      readOnly: false,
      needsRepair: false,
      revision: 1,
      manualModels: [],
      status: 'ready',
      statusMessage: null,
      modelCount: 2,
      stale: false,
      refreshedAt: Date.now(),
      discoverySupported: true,
    },
    {
      id: 'conn-ollama',
      kind: 'ollama',
      name: 'Ollama',
      endpoint: 'http://localhost:11434',
      hasKey: false,
      enabled: true,
      dismissed: false,
      builtIn: false,
      readOnly: false,
      needsRepair: false,
      revision: 1,
      manualModels: [],
      status: 'ready',
      statusMessage: null,
      modelCount: 2,
      stale: false,
      refreshedAt: Date.now(),
      discoverySupported: true,
    },
    {
      id: 'cli:custom',
      kind: 'custom-cli',
      name: 'Local Tool CLI',
      endpoint: '',
      hasKey: false,
      enabled: true,
      dismissed: false,
      builtIn: false,
      readOnly: true,
      needsRepair: false,
      revision: 1,
      manualModels: ['Local Tool CLI'],
      status: 'ready',
      statusMessage: 'Composer only',
      modelCount: 1,
      stale: false,
      refreshedAt: null,
      discoverySupported: false,
    },
  ]
  const entries = [
    {
      connectionId: 'builtin-codex',
      familyId: 'gpt-6.1-terra',
      displayName: 'GPT-6.1 Terra',
      searchAliases: ['gpt-6.1-terra', 'GPT-6.1 Terra'],
      efforts: ['low', 'medium'],
      effortWireIds: { low: 'gpt-6.1-terra', medium: 'gpt-6.1-terra' },
      defaultWireId: 'gpt-6.1-terra',
      chatEligible: true,
      composerEligible: true,
      availability: 'available',
      source: 'discovered',
    },
    {
      connectionId: 'builtin-codex',
      familyId: 'gpt-6-luna',
      displayName: 'GPT-6 Luna',
      searchAliases: ['gpt-6-luna', 'GPT-6 Luna'],
      efforts: ['low', 'medium', 'high'],
      effortWireIds: { low: 'gpt-6-luna', medium: 'gpt-6-luna', high: 'gpt-6-luna' },
      defaultWireId: 'gpt-6-luna',
      chatEligible: true,
      composerEligible: true,
      availability: 'available',
      source: 'discovered',
    },
    {
      connectionId: 'builtin-agy',
      familyId: 'gemini-4-neon',
      displayName: 'Gemini Neon',
      searchAliases: [
        'gemini-4-neon',
        'gemini-4-neon-low',
        'gemini-4-neon-medium',
        'gemini-4-neon-high',
        'gemini-4-neon-xhigh',
      ],
      efforts: ['low', 'medium', 'high', 'xhigh'],
      effortWireIds: {
        low: 'gemini-4-neon-low',
        medium: 'gemini-4-neon-medium',
        high: 'gemini-4-neon-high',
        xhigh: 'gemini-4-neon-xhigh',
      },
      defaultWireId: 'gemini-4-neon-medium',
      chatEligible: true,
      composerEligible: true,
      availability: 'available',
      source: 'discovered',
    },
    {
      connectionId: 'builtin-agy',
      familyId: 'claude-sonnet-4',
      displayName: 'Claude Sonnet',
      searchAliases: ['claude-sonnet-4', 'Claude Sonnet'],
      efforts: [],
      effortWireIds: { '': 'claude-sonnet-4' },
      defaultWireId: 'claude-sonnet-4',
      chatEligible: true,
      composerEligible: true,
      availability: 'available',
      source: 'discovered',
    },
    {
      connectionId: 'conn-ollama',
      familyId: 'qwen3:8b',
      displayName: 'Qwen3',
      searchAliases: ['qwen3:8b', 'Qwen3'],
      efforts: [],
      effortWireIds: { '': 'qwen3:8b' },
      defaultWireId: 'qwen3:8b',
      chatEligible: true,
      composerEligible: true,
      availability: 'available',
      source: 'discovered',
    },
    {
      connectionId: 'conn-ollama',
      familyId: 'llama3.2:latest',
      displayName: 'Llama 3.2',
      searchAliases: ['llama3.2:latest', 'Llama 3.2'],
      efforts: [],
      effortWireIds: { '': 'llama3.2:latest' },
      defaultWireId: 'llama3.2:latest',
      chatEligible: true,
      composerEligible: true,
      availability: 'available',
      source: 'discovered',
    },
    {
      connectionId: 'cli:custom',
      familyId: 'default',
      displayName: 'Local Tool CLI',
      searchAliases: ['Local Tool CLI'],
      efforts: [],
      effortWireIds: { '': 'default' },
      defaultWireId: 'default',
      chatEligible: false,
      composerEligible: true,
      availability: 'available',
      source: 'config',
    },
  ]
  return { connections, entries, aliases: [] }
}

function mockService(page, { onRequest } = {}) {
  const catalogState = buildCatalogState()
  const accounts = [
    {
      id: 'acc-1',
      email: 'alex@example.test',
      name: 'Alex',
      provider: 'gmail',
      enabled: true,
      folders: ['Projects'],
      status: 'Synced',
      unread: 1,
    },
  ]
  const messages = [
    {
      id: 'm1',
      account: 'acc-1',
      folder: 'Inbox',
      name: 'David Lee',
      from: 'david@example.org',
      to: 'alex@example.test',
      cc: '',
      bcc: '',
      subject: 'Q4 Budget Decisions',
      date: Date.now() - 3600_000,
      unread: true,
      flagged: false,
      files: [],
      body: 'Let us confirm Thursday works.',
      preview: 'Let us confirm Thursday works.',
      revision: 0,
    },
  ]
  const draft = {
    id: 'draft-1',
    account: 'acc-1',
    folder: 'Drafts',
    name: 'Alex',
    from: 'alex@example.test',
    to: 'david@example.org',
    cc: '',
    bcc: '',
    subject: 'Re: Q4 Budget Decisions',
    date: Date.now(),
    unread: false,
    flagged: false,
    files: [],
    body: 'Thursday works for me.',
    revision: 1,
  }
  const conversations = [
    {
      id: 'conv-1',
      title: 'Q4 budget follow-up',
      account: 'acc-1',
      created: Date.now() - 60000,
      updated: Date.now() - 60000,
      messageCount: 2,
    },
  ]
  let cancelled = false
  let releaseStream = null
  const requested = []
  const runBodies = []

  const setup = async () => {
    await page.route('**/health', (r) => r.fulfill({ json: { mode: 'service' } }))
    await page.route('**/api/v1/**', async (r) => {
      const url = new URL(r.request().url())
      const path = url.pathname.slice(8)
      requested.push(`${r.request().method()} ${path}`)
      onRequest?.(path, r)

      if (path === 'accounts') return r.fulfill({ json: accounts })
      if (path === 'outbox') return r.fulfill({ json: [] })
      if (path === 'contacts') return r.fulfill({ json: {} })
      if (path === 'messages') return r.fulfill({ json: { messages, more: false } })
      if (path === 'messages/m1') return r.fulfill({ json: messages[0] })
      if (path === 'messages/draft-1') return r.fulfill({ json: draft })
      if (path === 'ai/catalog' || path === 'ai/catalog/refresh') {
        return r.fulfill({ json: catalogState })
      }
      if (path === 'ai/connections' && r.request().method() === 'POST') {
        const body = r.request().postDataJSON()
        const saved = {
          id: body.id || 'conn-new-' + catalogState.connections.length,
          kind: body.kind,
          name: body.name || body.kind,
          endpoint: body.endpoint || '',
          hasKey: !!body.key,
          enabled: body.enabled ?? true,
          dismissed: false,
          builtIn: ['codex', 'agy', 'claude'].includes(body.kind),
          readOnly: false,
          needsRepair: false,
          revision: 1,
          manualModels: [],
          status: ['codex', 'agy', 'claude'].includes(body.kind) ? 'detected' : 'not_refreshed',
          statusMessage: null,
          modelCount: 0,
          stale: false,
          refreshedAt: null,
          discoverySupported: true,
        }
        const idx = catalogState.connections.findIndex((c) => c.id === saved.id)
        if (idx >= 0) catalogState.connections[idx] = saved
        else catalogState.connections.push(saved)
        return r.fulfill({ json: saved })
      }
      if (path.startsWith('ai/connections/') && r.request().method() === 'PATCH') {
        const id = decodeURIComponent(path.slice('ai/connections/'.length))
        const body = r.request().postDataJSON()
        const conn = catalogState.connections.find((c) => c.id === id)
        if (conn) Object.assign(conn, body, { revision: conn.revision + 1 })
        return r.fulfill({ json: conn || {} })
      }
      if (path.startsWith('ai/connections/') && path.endsWith('/test')) {
        return r.fulfill({ json: { ok: true, status: 'ready', message: 'Connection reachable.' } })
      }
      if (path.startsWith('ai/connections/') && r.request().method() === 'DELETE') {
        const id = decodeURIComponent(path.slice('ai/connections/'.length))
        catalogState.connections = catalogState.connections.filter((c) => c.id !== id)
        catalogState.entries = catalogState.entries.filter((e) => e.connectionId !== id)
        return r.fulfill({ status: 204 })
      }
      if (path === 'ai/models') {
        return r.fulfill({
          json: catalogState.entries.map((e) => ({
            id: `${e.connectionId}:${e.familyId}`,
            name: e.displayName,
            efforts: e.efforts.length ? e.efforts : ['default'],
            agentCompatible: e.chatEligible,
          })),
        })
      }
      if (path === 'ai/chat/conversations') return r.fulfill({ json: conversations })
      if (path === 'ai/chat/conversations/conv-1') {
        return r.fulfill({
          json: {
            ...conversations[0],
            messages: [
              { id: 'u1', role: 'user', text: 'Find budget email', timestamp: Date.now() },
              {
                id: 'a1',
                role: 'assistant',
                text: 'Found 1 message and prepared a reply draft.',
                timestamp: Date.now(),
                activity: [
                  { id: 's1', tool: 'search_mail', summary: 'Found 1 message(s)', ok: true, detail: '{"count":1}' },
                ],
                refs: [
                  { kind: 'mail', id: 'm1', label: 'Q4 Budget Decisions', account: 'acc-1', folder: 'Inbox' },
                  { kind: 'draft', id: 'draft-1', label: 'Re: Q4 Budget Decisions', account: 'acc-1', folder: 'Drafts' },
                ],
                files: [{ id: 'f1', name: 'report.csv', contentType: 'text/csv', size: 32, created: Date.now() }],
                usage: { input: 200, cached: 50, output: 80, reasoning: 20 },
              },
            ],
          },
        })
      }
      if (path === 'ai/chat/runs' && r.request().method() === 'POST') {
        cancelled = false
        runBodies.push(r.request().postDataJSON())
        return r.fulfill({ json: { runId: 'run-1', conversationId: 'conv-1', model: 'Gemini Neon', effort: 'high' } })
      }
      if (path === 'ai/chat/runs/run-1/cancel') {
        cancelled = true
        releaseStream?.()
        return r.fulfill({ status: 202 })
      }
      if (path === 'ai/chat/runs/run-1/events') {
        if (releaseStream === null) {
          await new Promise((resolve) => {
            releaseStream = resolve
            setTimeout(resolve, 600)
          })
        }
        const assistant = {
          id: 'a2',
          role: 'assistant',
          text: cancelled ? 'Stopped by user.' : 'Summarised the Q4 budget thread and prepared an unsent draft.',
          timestamp: Date.now(),
          stopped: cancelled,
          statusNote: cancelled ? 'Stopped by user.' : null,
          activity: [
            { id: 's1', tool: 'search_mail', summary: 'Found 1 message(s)', ok: true, detail: '{"count":1}' },
          ],
          refs: [
            { kind: 'mail', id: 'm1', label: 'Q4 Budget Decisions', account: 'acc-1', folder: 'Inbox' },
            { kind: 'draft', id: 'draft-1', label: 'Re: Q4 Budget Decisions', account: 'acc-1', folder: 'Drafts' },
          ],
          files: [{ id: 'f1', name: 'report.csv', contentType: 'text/csv', size: 32, created: Date.now() }],
          usage: { input: 300, cached: 100, output: 90, reasoning: 0 },
        }
        const body = [
          'id: 1\nevent: progress\ndata: {"round":1,"status":"Searching mail…"}\n\n',
          'id: 2\nevent: activity\ndata: {"id":"s1","tool":"search_mail","summary":"Found 1 message(s)","ok":true,"detail":"{\\"count\\":1}"}\n\n',
          `id: 3\nevent: ${cancelled ? 'cancelled' : 'done'}\ndata: ${JSON.stringify({ conversationId: 'conv-1', message: assistant })}\n\n`,
        ].join('')
        return r.fulfill({ contentType: 'text/event-stream', body })
      }
      if (path === 'ai/chat/files/conv-1/f1') {
        return r.fulfill({ contentType: 'text/csv', body: 'item,total\nhardware,12000\n' })
      }
      if (path === 'ai/execution/status') {
        return r.fulfill({
          json: {
            mode: 'auto',
            containerHost: false,
            dockerAvailable: false,
            imageReady: false,
            usable: false,
            message: 'Docker is not running or unavailable.',
            activeContainers: 0,
            config: {
              mode: 'auto',
              cpuCores: 1,
              memoryMb: 512,
              workspaceMb: 512,
              timeoutSeconds: 120,
              idleMinutes: 5,
              allowAttachments: true,
              allowOutputs: true,
              autoCleanup: true,
            },
          },
        })
      }
      if (path === 'ai/usage') return r.fulfill({ json: [] })
      return r.fulfill({ json: {} })
    })
  }
  return { setup, requested, runBodies, catalogState, resetStream: () => { releaseStream = null } }
}

test('providers settings separates connections from model selection', async ({ page }) => {
  await mockService(page).setup()
  await page.setViewportSize({ width: 1280, height: 800 })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()
  await page.getByRole('button', { name: 'Settings', exact: true }).click()
  await page.getByRole('tab', { name: 'AI Assist' }).click()

  // Provider list visible with NO model or effort selector in setup.
  const section = page.getByRole('region', { name: 'AI providers' })
  await expect(section.getByText('Codex CLI')).toBeVisible()
  await expect(section.getByText('Antigravity CLI')).toBeVisible()
  await expect(section.getByText('Ollama')).toBeVisible()
  await expect(section.getByLabel(/Default model/i)).toHaveCount(0)
  await expect(section.getByLabel(/Default reasoning effort/i)).toHaveCount(0)

  // Preferences checkboxes present including Remember last model and effort.
  await expect(page.getByLabel('Remember last model and effort')).toBeChecked()
  await expect(page.getByLabel('Include conversation in replies')).toBeChecked()
  await expect(page.getByLabel('Save chat history locally')).toBeChecked()

  // Screenshots in dark and light mode for visual review.
  await page.screenshot({ path: 'test-results/ai-providers-light.png' })

  // Add a provider connection without entering any model ID.
  await section.getByRole('button', { name: 'Add provider' }).click()
  const editor = section.locator('.ai-provider-editor')
  await editor.getByLabel('Provider type').selectOption('anthropic')
  await expect(editor.getByLabel('Base URL')).toHaveValue('https://api.anthropic.com/v1')
  await expect(editor.getByLabel(/Model/i)).toHaveCount(0)
  await editor.getByLabel('Name (optional)').fill('Work Claude')
  await editor.getByLabel(/API key/).fill('fixture-secret')
  await editor.getByRole('button', { name: 'Save connection' }).click()
  await expect(section.getByText('Work Claude')).toBeVisible()

  // Switching to dark mode and capturing screenshot.
  await page.getByRole('button', { name: 'Close mailbox settings' }).click()
  await page.getByTitle('Use dark theme').click()
  await page.getByRole('button', { name: 'Settings', exact: true }).click()
  await page.getByRole('tab', { name: 'AI Assist' }).click()
  await page.screenshot({ path: 'test-results/ai-providers-dark.png' })
})

test('cold start discovers models without opening chat or requesting inference', async ({ page }) => {
  const mock = mockService(page)
  await mock.setup()
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()
  await expect(page.getByText('Q4 Budget Decisions').first()).toBeVisible()
  await expect.poll(() => mock.requested.filter((r) => r === 'GET ai/catalog')).toHaveLength(1)
  expect(mock.requested.some((r) => r.includes('ai/chat') || r.includes('ai/execution'))).toBe(false)
  expect(mock.runBodies).toHaveLength(0)
})

test('grouped model picker search, effort recall, recents, remember toggle and chat UX', async ({ page }) => {
  const mock = mockService(page)
  await mock.setup()
  await page.setViewportSize({ width: 1360, height: 820 })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()
  await expect(page.getByText('Q4 Budget Decisions').first()).toBeVisible()

  await page.getByRole('button', { name: 'AI', exact: true }).click()
  const panel = page.getByRole('region', { name: 'AI Assist chat' })
  await expect(panel).toBeVisible()
  expect((await panel.boundingBox()).width).toBeCloseTo(380, -1)

  // Open grouped model menu and verify composer-only CLI is excluded from chat.
  await panel.getByRole('button', { name: /AI chat model:/ }).click()
  const menu = page.getByRole('dialog', { name: 'Choose AI model' })
  await expect(menu.getByRole('option', { name: 'Local Tool CLI' })).toHaveCount(0)
  await expect(menu.getByRole('option', { name: 'Gemini Neon' })).toBeVisible()

  // Light screenshot of grouped model menu in chat panel.
  await page.screenshot({ path: 'test-results/ai-picker-light.png' })

  // Search for Neon and press Enter — selects model without submitting chat.
  const search = menu.getByLabel('Find a model')
  await search.fill('neon')
  await search.press('Enter')
  expect(mock.runBodies.length).toBe(0)
  await expect(panel.getByRole('button', { name: /AI chat model: Gemini Neon/ })).toBeVisible()

  // Choose High effort, switch to Qwen3 (no effort control), switch back to Gemini Neon -> High returns.
  const effortSel = panel.getByLabel('AI chat reasoning effort')
  await effortSel.selectOption('high')
  await panel.getByRole('button', { name: /AI chat model:/ }).click()
  await menu.getByRole('option', { name: 'Qwen3' }).click()
  await expect(panel.getByLabel('AI chat reasoning effort')).toHaveCount(0)

  await panel.getByRole('button', { name: /AI chat model:/ }).click()
  await expect(menu.getByText('Recently used')).toBeVisible()
  await menu.getByRole('group', { name: 'Recently used' }).getByRole('option', { name: /Gemini Neon/ }).click()
  await expect(panel.getByLabel('AI chat reasoning effort')).toHaveValue('high')

  // Submit a message and verify structured connectionId/familyId/effort payload.
  const box = page.getByLabel('Ask AI Assist')
  await box.fill('Find Q4 budget')
  await box.press('Shift+Enter')
  await expect(box).toHaveValue('Find Q4 budget\n')
  await box.type('and draft reply')
  await box.press('Enter')
  expect(mock.runBodies[0]).toMatchObject({
    connectionId: 'builtin-agy',
    familyId: 'gemini-4-neon',
    effort: 'high',
    connectionRevision: 1,
  })

  // Hide while run is active, verify panel hidden, then reopen and verify completion.
  await page.getByRole('button', { name: 'Hide AI Assist' }).click()
  await expect(panel).toBeHidden()
  await page.getByRole('button', { name: 'AI', exact: true }).click()
  await expect(page.getByText('Summarised the Q4 budget thread and prepared an unsent draft.')).toBeVisible()

  // Expand activity step.
  await page.getByRole('button', { name: /1 step/ }).click()
  await expect(page.getByText('Found 1 message(s)')).toBeVisible()

  // Dark theme screenshot with picker open.
  await page.getByTitle('Use dark theme').click()
  await panel.getByRole('button', { name: /AI chat model:/ }).click()
  await page.screenshot({ path: 'test-results/ai-picker-dark.png' })
  await page.keyboard.press('Escape')

  // Resize via keyboard on separator and verify persistence.
  const resizer = page.getByRole('separator', { name: 'Resize AI Assist panel' })
  await resizer.focus()
  await resizer.press('ArrowLeft')
  const savedWidth = await page.evaluate(() => Number(localStorage.getItem('aiChatWidth')))
  expect(savedWidth).toBeGreaterThan(380)

  // Manage providers link opens Settings directly on AI Assist tab.
  await panel.getByRole('button', { name: /AI chat model:/ }).click()
  await menu.getByRole('button', { name: 'Manage providers…' }).click()
  await expect(page.getByRole('tab', { name: 'AI Assist' })).toHaveAttribute('aria-selected', 'true')
  // Disable AGY and close Settings -> chat keeps Neon visible with warning instead of silently switching.
  const agyRow = page.locator('.ai-provider-row').filter({ hasText: 'Antigravity CLI' })
  await agyRow.getByRole('button', { name: 'Actions for Antigravity CLI' }).click()
  await agyRow.getByRole('menuitem', { name: 'Disable' }).click()
  await page.getByRole('button', { name: 'Close mailbox settings' }).click()
  await expect(panel.getByRole('button', { name: /AI chat model: Gemini Neon/ })).toBeVisible()
  await expect(panel.getByRole('alert')).toContainText('Antigravity CLI is disabled')

  // Narrow viewport screenshot.
  await page.setViewportSize({ width: 720, height: 820 })
  await page.screenshot({ path: 'test-results/ai-chat-narrow.png' })
})

test('turning Remember last model and effort off clears durable selection on reload', async ({ page }) => {
  const mock = mockService(page)
  await mock.setup()
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()
  await page.getByRole('button', { name: 'AI', exact: true }).click()
  const panel = page.getByRole('region', { name: 'AI Assist chat' })
  await panel.getByRole('button', { name: /AI chat model:/ }).click()
  await page.getByRole('dialog', { name: 'Choose AI model' }).getByRole('option', { name: 'Qwen3' }).click()
  await expect(panel.getByRole('button', { name: /AI chat model: Qwen3/ })).toBeVisible()

  // Turn off Remember last model and effort in Settings.
  await page.getByRole('button', { name: 'Settings', exact: true }).click()
  await page.getByRole('tab', { name: 'AI Assist' }).click()
  await page.getByLabel('Remember last model and effort').uncheck()
  await page.getByRole('button', { name: 'Save', exact: true }).click()

  // Reload -> durable selection must be cleared (falls back to default Codex model).
  await page.reload()
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()
  const reloadedPanel = page.getByRole('region', { name: 'AI Assist chat' })
  await expect(reloadedPanel.getByRole('button', { name: /AI chat model: GPT-6.1 Terra/ })).toBeVisible()
})
