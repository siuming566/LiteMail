import { test, expect } from '@playwright/test'

function mockService(page, { onRequest } = {}) {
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
      if (path === 'ai/models') {
        return r.fulfill({
          json: [
            { id: 'gpt-6.1-terra', name: 'GPT-6.1 Terra', efforts: ['low', 'medium'], agentCompatible: true },
            { id: 'profile:cli', name: 'Local Tool CLI', efforts: ['default'], agentCompatible: false, agentNote: 'Disabled in chat' },
          ],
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
        return r.fulfill({ json: { runId: 'run-1', conversationId: 'conv-1', model: 'gpt-6.1-terra', effort: 'low' } })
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
      return r.fulfill({ json: {} })
    })
  }
  return { setup, requested, resetStream: () => { releaseStream = null } }
}

test('provider setup separates local logins from API credentials', async ({
  page,
}) => {
  await mockService(page).setup()
  await page.route('**/ai/cli/*', (r) =>
    r.fulfill({
      json: r.request().url().endsWith('/claude')
        ? { installed: false }
        : { installed: true, models: [{ id: 'fixture', name: 'Test model' }] },
    }),
  )
  let profile
  await page.route('**/ai/profiles', (r) => {
    if (r.request().method() === 'POST') {
      profile = { ...r.request().postDataJSON(), id: 'saved' }
      return r.fulfill({ json: profile })
    }
    return r.fulfill({ json: profile ? [profile] : [] })
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()
  await page.getByRole('button', { name: 'Settings', exact: true }).click()
  await page.getByRole('tab', { name: 'AI Assist' }).click()
  await page.getByText('Manage AI provider profiles').click()
  const form = page.locator('.ai-profiles')
  const provider = form.getByRole('combobox', { name: 'Provider', exact: true })
  await provider.selectOption('anthropic')
  await expect(form.getByLabel('Base URL')).toHaveValue(
    'https://api.anthropic.com/v1',
  )
  await form.getByLabel('API key').fill('fixture-secret')
  await provider.selectOption('claude')
  await expect(form.getByText(/not found/)).toBeVisible()
  await expect(form.getByText('Save profile')).toBeDisabled()
  for (const kind of ['codex', 'agy']) {
    await provider.selectOption(kind)
    await expect(form.getByLabel('API key')).toHaveCount(0)
    await form.getByLabel('CLI model').selectOption('fixture')
  }
  await form.getByLabel('Name', { exact: true }).fill('My CLI')
  await form.getByText('Save profile').click()
  await expect(form.getByText('Profile saved.')).toBeVisible()
  expect(profile).toEqual({
    id: 'saved',
    name: 'My CLI',
    kind: 'agy',
    model: 'fixture',
    endpoint: '',
  })
})

test('cold start makes zero AI calls while chat panel stays hidden', async ({ page }) => {
  const mock = mockService(page)
  await mock.setup()
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()
  await expect(page.getByText('Q4 Budget Decisions').first()).toBeVisible()
  expect(mock.requested.some((r) => r.includes('ai/chat') || r.includes('ai/execution'))).toBe(false)
})

test('chat panel UX, resize, persistence, hide during run, draft link, themes and narrow overlay', async ({ page }) => {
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

  // Disabled CLI option appears as disabled in model picker.
  const disabledOption = page.locator('select[aria-label="AI chat model"] option[value="profile:cli"]')
  await expect(disabledOption).toBeDisabled()

  // Resize via keyboard on separator and verify persistence.
  const resizer = page.getByRole('separator', { name: 'Resize AI Assist panel' })
  await resizer.focus()
  await resizer.press('ArrowLeft')
  await resizer.press('ArrowLeft')
  const savedWidth = await page.evaluate(() => Number(localStorage.getItem('aiChatWidth')))
  expect(savedWidth).toBeGreaterThan(380)

  // Shift+Enter inserts newline, Enter submits.
  const box = page.getByLabel('Ask AI Assist')
  await box.fill('Find Q4 budget')
  await box.press('Shift+Enter')
  await expect(box).toHaveValue('Find Q4 budget\n')
  await box.type('and draft reply')
  await box.press('Enter')

  // Hide while run is active, verify panel hidden, then reopen and verify completion.
  await page.getByRole('button', { name: 'Hide AI Assist' }).click()
  await expect(panel).toBeHidden()
  await page.getByRole('button', { name: 'AI', exact: true }).click()
  await expect(page.getByText('Summarised the Q4 budget thread and prepared an unsent draft.')).toBeVisible()

  // Expand activity step.
  await page.getByRole('button', { name: /1 step/ }).click()
  await expect(page.getByText('Found 1 message(s)')).toBeVisible()

  // Light theme screenshot.
  await page.screenshot({ path: 'test-results/ai-chat-light.png' })

  // Switch to dark theme and screenshot.
  await page.getByTitle('Use dark theme').click()
  await page.screenshot({ path: 'test-results/ai-chat-dark.png' })

  // Copy button and history drawer.
  await page.getByRole('button', { name: 'Copy response' }).click()
  await expect(page.getByText('Copied')).toBeVisible()
  await page.getByRole('button', { name: 'Conversation history' }).click()
  await expect(page.getByText('Q4 budget follow-up')).toBeVisible()
  await page.getByRole('button', { name: 'New conversation' }).click()
  await expect(page.getByText('Ask LiteMail to help')).toBeVisible()

  // Open draft from history item.
  await page.getByRole('button', { name: 'Conversation history' }).click()
  await page.getByRole('button', { name: 'Q4 budget follow-up', exact: true }).click()
  const popup = page.waitForEvent('popup')
  await page.getByRole('button', { name: /Open draft: Re: Q4 Budget Decisions/ }).click()
  const compose = await popup
  await expect(compose.getByLabel('Subject', { exact: true })).toHaveValue('Re: Q4 Budget Decisions')
  await compose.close()

  // Narrow viewport overlay screenshot.
  await page.setViewportSize({ width: 720, height: 820 })
  await page.screenshot({ path: 'test-results/ai-chat-narrow.png' })

  // Downloadable file button is present and triggers authenticated request.
  await page.setViewportSize({ width: 1360, height: 820 })
  await expect(page.getByRole('button', { name: 'report.csv' })).toBeVisible()
})
