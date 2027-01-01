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
      body: 'Findings\n## Enquiries\n\n- **Two** need review.\n\n| Topic | Count |\n| --- | --- |\n| GitHub | 1 |\n\n<img src="/tracker">[unsafe](javascript:alert(1))',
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

  let saved = []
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
    if (path === 'messages/older') {
      return route.fulfill({ json: {
        id: 'older', account: 'acc-1', folder: 'Inbox', name: 'Sender',
        from: 'sender@example.test', to: 'owner@example.test', date: Date.now(),
        subject: 'Older email', body: 'This message is outside the current page.', files: [],
      } })
    }
    if (path === 'ai/chat/conversations') {
      return route.fulfill({ json: [{ id: 'links', title: 'Saved mail links', updated: Date.now() }] })
    }
    if (path === 'ai/chat/conversations/links') {
      return route.fulfill({ json: { id: 'links', messages: [{
        id: 'response', role: 'assistant', text: 'Here is the email.', timestamp: Date.now(),
        refs: [{ kind: 'mail', id: 'older', label: 'Open older email', account: 'acc-1', folder: 'Archive' }],
      }] } })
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
    if (path === 'automation/sets') return route.fulfill({ json: saved })
    if (path === 'automation/review') {
      savedRulesBody = { ...req.postDataJSON(), id: 'rule1', name: 'GitHub', version: 1,
        timezone: 'Asia/Hong_Kong',
        hooks: [
          { event: 'arrival', instruction: 'Flag GitHub comments', tools: ['flag'] },
          { event: 'schedule', scheduleLabel: 'Every Monday', tools: ['report'],
            nextUtc: Date.parse('2031-01-06T01:00:00Z'), instruction: 'Prepare briefing' },
        ] }
      return route.fulfill({ json: { token: 'review', rule: savedRulesBody } })
    }
    if (path === 'automation/confirm/review') {
      saved = [savedRulesBody]
      return route.fulfill({ json: saved })
    }
    if (path === 'automation/toggle') {
      saved[0].enabled = req.postDataJSON().enabled
      return route.fulfill({ json: saved })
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
  await expect(page.locator('.tools').getByRole('button', { name: 'Automation' })).toBeVisible()
  // Real-mail Reply/Forward/Archive/Move buttons are hidden in AI Activity view.
  await expect(page.locator('.tools button', { hasText: 'Reply' })).toHaveCount(0)
  await expect(page.locator('.tools button', { hasText: 'Archive' })).toHaveCount(0)
  // Opening AI Activity triggers zero remote /messages or /discover calls.
  expect(messageHits.length).toBe(msgCountBefore)
  expect(discoverHits.length).toBe(discCountBefore)

  // The model controls Markdown formatting, but only server-owned links are active.
  await expect(page.locator('article h1')).toHaveText('Morning briefing')
  const report = page.locator('.activity-markdown')
  await expect(report.locator('h2')).toHaveText('Enquiries')
  await expect(report.locator('li strong')).toHaveText('Two')
  await expect(report.locator('td').first()).toHaveText('GitHub')
  await expect(report.locator('img, a')).toHaveCount(0)
  await expect(page.locator('.activity-link-btn', { hasText: 'Open discussion email' })).toBeVisible()

  await page.getByRole('button', { name: 'AI', exact: true }).click()
  await page.getByRole('button', { name: 'Conversation history' }).click()
  await page.getByRole('button', { name: 'Saved mail links', exact: true }).click()
  await page.getByRole('button', { name: 'Open older email' }).click()
  await expect(page.locator('.messages h2')).toHaveText('Inbox')
  await expect(page.locator('article h1')).toHaveText('Older email')
  await expect(page.locator('.row', { hasText: 'Older email' })).toHaveCount(0)
  await page.getByRole('button', { name: 'Back to AI Activities' }).click()
  await expect(page.locator('article h1')).toHaveText('Morning briefing')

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

  await expect(page.locator('.tools').getByText('New mail')).toBeVisible()
  await expect(page.locator('.tools').getByRole('button', { name: 'Rules' })).toHaveCount(0)
  await page.locator('.tools').getByRole('button', { name: 'Automation' }).click()
  const dialog = page.getByRole('dialog', { name: 'Automation' })
  await expect(dialog).toBeVisible()
  const close = dialog.getByRole('button', { name: 'Close', exact: true })
  const edits = dialog.getByRole('button', { name: /^(Cancel|Save)$/ })
  await expect(close).toBeEnabled()
  await expect(edits).toHaveCount(0)
  const skip = dialog.getByRole('checkbox', { name: 'Skip report' })
  await expect(skip).not.toBeChecked()
  await skip.check()
  await expect(edits).toHaveCount(2)
  await skip.uncheck()
  await expect(close).toBeEnabled()
  const instructions = dialog.locator('textarea')
  const original = await instructions.inputValue()
  await instructions.fill(original + ' changed')
  await expect(close).toHaveCount(0)
  await expect(edits).toHaveCount(2)
  await instructions.fill(original)
  await expect(close).toBeEnabled()
  await dialog.getByRole('button', { name: /^Automation model:/ }).click()
  await dialog.getByRole('option', { name: /GPT-6.1 Terra/ }).click()
  await skip.check()
  await dialog.locator('textarea').fill('Highlight GitHub comments')
  await dialog.getByRole('button', { name: 'Save' }).click()
  await expect.poll(() => savedRulesBody?.connectionId).toBe('builtin-codex')
  expect(savedRulesBody.skipReport).toBe(true)
  await expect(dialog.getByText('Flag GitHub comments')).toBeVisible()
  await expect(dialog.locator('time')).toHaveAttribute('datetime', '2031-01-06T01:00:00.000Z')
  await expect(dialog.locator('time')).toContainText('9:00')
  await expect(dialog.locator('.auto-next')).toContainText('Asia/Hong_Kong')
  expect(saved).toHaveLength(0)
  await dialog.getByRole('button', { name: 'Confirm' }).click()
  await dialog.getByRole('switch', { name: 'Pause GitHub' }).click()
  await expect(dialog.getByRole('switch', { name: 'Enable GitHub' })).not.toBeChecked()
  await close.click()
  await expect(dialog).toHaveCount(0)

  // Verify local delete removes report without touching real mail.
  await page.locator('.tools button[title="Delete report"]').click()
  await expect(page.locator('.messages .row')).toHaveCount(1)
})
