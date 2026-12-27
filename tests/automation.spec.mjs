import { test, expect } from '@playwright/test'

function makeAccount(overrides = {}) {
  return {
    id: 'acc-1',
    email: 'owner@example.test',
    name: 'Owner',
    provider: 'gmail',
    enabled: true,
    folders: ['AI Activity', 'Ad'],
    status: 'Synced',
    unread: 1,
    ...overrides,
  }
}

function makeCatalog() {
  return {
    connections: [
      {
        id: 'conn-http',
        kind: 'compatible',
        name: 'Fake OpenAI',
        endpoint: 'http://127.0.0.1:9999/v1',
        enabled: true,
        status: 'ready',
        modelCount: 1,
      },
      {
        id: 'builtin-codex',
        kind: 'codex',
        name: 'Codex CLI',
        enabled: true,
        builtIn: true,
        status: 'ready',
        modelCount: 1,
      },
    ],
    entries: [
      {
        connectionId: 'conn-http',
        familyId: 'auto-model',
        displayName: 'Auto Model',
        searchAliases: ['auto'],
        efforts: [],
        chatEligible: true,
        composerEligible: true,
        automationEligible: true,
      },
      {
        connectionId: 'builtin-codex',
        familyId: 'gpt-6.1-terra',
        displayName: 'GPT-6.1 Terra',
        searchAliases: ['codex'],
        efforts: ['low'],
        chatEligible: true,
        composerEligible: true,
        automationEligible: true,
      },
    ],
    aliases: [],
  }
}

test('AI Activities virtual mailbox, real folder collision, linked mail and Rules editor', async ({
  page,
}) => {
  const account = makeAccount()
  let activities = [
    {
      id: 'act-1',
      kind: 'briefing',
      subject: 'Morning briefing',
      preview: 'Two Example enquiries need review.',
      body: 'Two Example enquiries need review.\nOne GitHub comment mentions you.',
      links: [
        {
          label: 'Open discussion email',
          account: 'acc-1',
          messageId: 'msg-gh',
          folder: 'Inbox',
          fallbackQuery: 'discussion',
        },
        {
          label: 'Deleted source email',
          account: 'acc-1',
          messageId: 'msg-missing',
          folder: 'Inbox',
          fallbackQuery: 'archived policy',
        },
      ],
      created: Date.now(),
      unread: true,
      flagged: false,
      linkCount: 2,
    },
    {
      id: 'act-2',
      kind: 'summary',
      subject: 'Flagged 1 message',
      preview: 'Flagged GitHub notification.',
      body: 'Flagged GitHub notification.',
      links: [],
      created: Date.now() - 60000,
      unread: false,
      flagged: true,
      linkCount: 0,
    },
  ]

  let rulesState = {
    enabled: false,
    generation: 1,
    timezone: 'UTC',
    inFlight: 0,
    nextRuns: [],
    draft: null,
    active: null,
  }
  const messageHits = []
  const discoverHits = []
  let savedRulesBody = null

  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', async (route) => {
    const req = route.request()
    const url = new URL(req.url())
    const path = url.pathname.slice('/api/v1/'.length)

    if (path === 'accounts') {
      return route.fulfill({
        json: [account],
        headers: {
          'X-LiteMail-Activity-Unread': String(
            activities.filter((a) => a.unread).length,
          ),
        },
      })
    }
    if (path === 'outbox') return route.fulfill({ json: [] })
    if (path === 'discover') {
      discoverHits.push(url.search)
      return route.fulfill({ json: { hits: [], more: false } })
    }
    if (path === 'messages') {
      messageHits.push(url.search)
      const folder = url.searchParams.get('folder')
      return route.fulfill({
        json: {
          messages: [
            {
              id: folder === 'AI Activity' ? 'real-folder-msg' : 'msg-gh',
              account: 'acc-1',
              folder: folder || 'Inbox',
              name: folder === 'AI Activity' ? 'Real Sender' : 'GitHub',
              from: 'notifications@github.com',
              subject:
                folder === 'AI Activity'
                  ? 'Real folder message'
                  : 'PR #42 discussion',
              date: Date.now(),
              unread: false,
              flagged: false,
              files: [],
            },
          ],
          more: false,
        },
      })
    }
    if (path === 'messages/msg-gh') {
      return route.fulfill({
        json: {
          id: 'msg-gh',
          account: 'acc-1',
          folder: 'Inbox',
          name: 'GitHub',
          from: 'notifications@github.com',
          to: 'owner@example.test',
          subject: 'PR #42 discussion',
          date: Date.now(),
          body: 'Please review PR #42.',
          files: [],
        },
      })
    }
    if (path === 'messages/msg-missing') return route.fulfill({ status: 404 })
    if (path === 'messages/real-folder-msg') {
      return route.fulfill({
        json: {
          id: 'real-folder-msg',
          account: 'acc-1',
          folder: 'AI Activity',
          name: 'Real Sender',
          from: 'real@example.test',
          to: 'owner@example.test',
          subject: 'Real folder message',
          date: Date.now(),
          body: 'This is a normal IMAP folder named AI Activity.',
          files: [],
        },
      })
    }
    if (path === 'ai/catalog') return route.fulfill({ json: makeCatalog() })
    if (path === 'automation/activities' && req.method() === 'GET') {
      const q = (url.searchParams.get('q') || '').toLowerCase()
      const unread = url.searchParams.get('unread') === 'true'
      const filtered = activities.filter((a) => {
        if (unread && !a.unread) return false
        if (q && !(a.subject + ' ' + a.body).toLowerCase().includes(q))
          return false
        return true
      })
      return route.fulfill({
        json: {
          activities: filtered,
          more: false,
          unreadCount: activities.filter((a) => a.unread).length,
        },
      })
    }
    if (path.startsWith('automation/activities/')) {
      const id = path.slice('automation/activities/'.length)
      if (req.method() === 'GET') {
        const found = activities.find((a) => a.id === id)
        return found ? route.fulfill({ json: found }) : route.fulfill({ status: 404 })
      }
      if (req.method() === 'PATCH') {
        const body = req.postDataJSON()
        activities = activities.map((a) => (a.id === id ? { ...a, ...body } : a))
        return route.fulfill({ status: 204 })
      }
      if (req.method() === 'DELETE') {
        activities = activities.filter((a) => a.id !== id)
        return route.fulfill({ status: 204 })
      }
    }
    if (path === 'automation/rules' && req.method() === 'GET')
      return route.fulfill({ json: rulesState })
    if (path === 'automation/rules' && req.method() === 'PUT') {
      savedRulesBody = req.postDataJSON()
      rulesState = {
        ...rulesState,
        draft: {
          id: 'rev-1',
          version: 1,
          text: savedRulesBody.text,
          connectionId: savedRulesBody.connectionId,
          familyId: savedRulesBody.familyId,
          effort: savedRulesBody.effort,
          status: 'valid',
          errors: [],
          summaries: [
            {
              ruleId: 'r1',
              line: 1,
              summary: 'On incoming Inbox mail: for GitHub comments, flag.',
              trigger: 'mail.received',
              scope: '1 approved Inbox(es)',
              folders: [],
              writes: ['Flag message'],
            },
          ],
          grants: {
            allowFlag: true,
            allowCreateFolders: false,
            dataExposure: 'Sends only rules text during compilation.',
          },
        },
      }
      return route.fulfill({
        status: 202,
        json: { jobId: 'job-1', revisionId: 'rev-1', version: 1, status: 'compiling' },
      })
    }
    if (path === 'automation/jobs/job-1') {
      return route.fulfill({
        json: {
          id: 'job-1',
          state: 'done',
          result: { status: 'valid', revisionId: 'rev-1' },
        },
      })
    }
    if (path === 'automation/preview') {
      return route.fulfill({
        status: 202,
        json: { jobId: 'job-prev' },
      })
    }
    if (path === 'automation/jobs/job-prev') {
      return route.fulfill({
        json: {
          id: 'job-prev',
          state: 'done',
          result: {
            empty: false,
            sampled: 1,
            warnings: [],
            items: [
              {
                account: 'acc-1',
                messageId: 'msg-gh',
                folder: 'Inbox',
                subject: 'PR #42 discussion',
                from: 'notifications@github.com',
                proposedAction: 'Flag',
                reason: 'GitHub mention',
              },
            ],
          },
        },
      })
    }
    if (path === 'automation/activate') {
      rulesState = { ...rulesState, enabled: true, active: rulesState.draft }
      return route.fulfill({ json: { enabled: true, activeVersion: 1 } })
    }
    if (path === 'automation/pause') {
      rulesState = { ...rulesState, enabled: false }
      return route.fulfill({ json: { enabled: false, inFlight: 0 } })
    }
    return route.fulfill({ status: 404 })
  })

  await page.goto('/?service')
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()

  // First account starts expanded by default — verify real folder "AI Activity" is visible and works.
  const realFolderBtn = page.locator('aside .account .sub button', { hasText: 'AI Activity' })
  await expect(realFolderBtn).toBeVisible()
  await realFolderBtn.click()
  await expect(page.locator('article h1')).toHaveText('Real folder message')

  // Now open virtual AI Activity in Favourites.
  const msgCountBefore = messageHits.length
  const discCountBefore = discoverHits.length
  await page.getByRole('button', { name: 'AI Activities' }).click()
  await expect(page.locator('.messages h2')).toHaveText('AI Activities')
  await expect(page.locator('.activity-heading').getByRole('button', { name: 'Rules' })).toBeVisible()
  // Real-mail Reply/Forward/Archive/Move buttons are hidden in AI Activity view.
  await expect(page.locator('.tools button', { hasText: 'Reply' })).toHaveCount(0)
  await expect(page.locator('.tools button', { hasText: 'Archive' })).toHaveCount(0)
  // Opening AI Activity triggers zero remote /messages or /discover calls.
  expect(messageHits.length).toBe(msgCountBefore)
  expect(discoverHits.length).toBe(discCountBefore)

  // Local report opens and renders plain text + server-owned links.
  await expect(page.locator('article h1')).toHaveText('Morning briefing')
  await expect(page.locator('.activity-link-btn', { hasText: 'Open discussion email' })).toBeVisible()

  // Clicking linked mail navigates to message and offers Back to AI Activity.
  await page.locator('.activity-link-btn', { hasText: 'Open discussion email' }).click()
  await expect(page.locator('article h1')).toHaveText('PR #42 discussion')
  await page.getByRole('button', { name: 'Back to AI Activities' }).click()
  await expect(page.locator('.messages h2')).toHaveText('AI Activities')

  // Clicking unavailable linked mail shows "Message unavailable" + scoped search.
  await page.locator('.activity-link-btn', { hasText: 'Deleted source email' }).click()
  await expect(page.getByText('Message unavailable')).toBeVisible()
  await expect(page.getByRole('button', { name: /archived policy/ })).toBeVisible()
  await page.getByRole('button', { name: 'Back to AI Activities' }).click()

  // Open Rules dialog: save -> compile -> preview -> enable -> pause.
  await expect(page.locator('.tools').getByRole('button', { name: 'Rules' })).toHaveCount(0)
  await page.locator('.activity-heading').getByRole('button', { name: 'Rules' }).click()
  const dialog = page.getByRole('dialog', { name: 'AI Rules' })
  await expect(dialog).toBeVisible()
  await dialog.getByRole('button', { name: /^Automation model:/ }).click()
  await dialog.getByRole('option', { name: /GPT-6.1 Terra/ }).click()
  await dialog.locator('textarea').fill('Highlight GitHub comments')
  await dialog.getByRole('button', { name: 'Save' }).click()
  await expect.poll(() => savedRulesBody?.connectionId).toBe('builtin-codex')
  await expect(dialog.getByText('On incoming Inbox mail: for GitHub comments, flag.')).toBeVisible()
  await expect(dialog.getByRole('button', { name: 'Test' })).toBeDisabled()
  await dialog.getByLabel(/I understand what data is sent/).check()
  await dialog.getByRole('button', { name: 'Test' }).click()
  await expect(dialog.getByText('PR #42 discussion')).toBeVisible()
  await dialog.getByLabel(/Allow flagging/).check()
  await dialog.getByRole('button', { name: 'Enable' }).click()
  await expect(dialog.locator('.ai-rules-badge')).toHaveText('Active')
  await dialog.getByRole('button', { name: 'Pause' }).click()
  await expect(dialog.locator('.ai-rules-badge')).toHaveText('Paused')
  await dialog.getByRole('button', { name: 'Close' }).click()
  await expect(dialog).toHaveCount(0)

  // Verify local delete removes report without touching real mail.
  await page.locator('.tools button[title="Delete report"]').click()
  await expect(page.locator('.messages .row')).toHaveCount(1)
})
