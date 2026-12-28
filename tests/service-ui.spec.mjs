import { test, expect } from '@playwright/test'

test('startup shows the mailbox shell while the service connects', async ({ page }) => {
  const health = Promise.withResolvers()
  const retry = Promise.withResolvers()
  const accounts = Promise.withResolvers()
  let attempts = 0
  await page.addInitScript(() => {
    window.liteMailAuthorized = true
  })
  await page.route('**/health', async (route) => {
    const status = await (++attempts === 1 ? health.promise : retry.promise)
    await route.fulfill({ status, json: { mode: 'service' } })
  })
  await page.route('**/api/v1/**', async (route) => {
    const path = new URL(route.request().url()).pathname
    if (path.endsWith('/accounts')) return route.fulfill({ json: await accounts.promise })
    if (path.endsWith('/messages')) return route.fulfill({ json: { messages: [] } })
    return route.fulfill({ json: [] })
  })
  await page.goto('/?service')
  await expect(page.getByRole('status')).toHaveText('Opening mailbox…')
  const folders = await page.getByRole('complementary', { name: 'Folders' }).boundingBox()
  const inbox = await page.getByRole('region', { name: 'Inbox' }).boundingBox()
  expect(inbox.x).toBeGreaterThan(folders.x)
  health.resolve(502)
  await expect(page.getByRole('alert')).toContainText('LiteMail service unavailable.')
  await page.getByRole('button', { name: 'Retry' }).click()
  await expect(page.getByRole('status')).toHaveText('Opening mailbox…')
  const accountRequest = page.waitForRequest('**/api/v1/accounts')
  retry.resolve(200)
  await accountRequest
  await expect(page.getByRole('status')).toHaveText('Opening mailbox…')
  accounts.resolve([{ id: 'work', email: 'work@example.test', folders: [], unread: 0 }])
  await expect(page.getByRole('button', { name: 'New mail' })).toBeVisible()
})

test('incoming mail keeps the open message in the reader', async ({ page }) => {
  const account = { id: 'work', email: 'work@example.test', folders: [], unread: 0 }
  const original = {
    id: 'original',
    account: account.id,
    folder: 'Inbox',
    from: 'sender@example.test',
    subject: 'Original message',
    date: Date.now(),
    files: [],
  }
  const incoming = { ...original, id: 'incoming', subject: 'Incoming message' }
  let messages = [original]
  await page.clock.install()
  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', (route) => {
    const path = new URL(route.request().url()).pathname
    if (path.endsWith('/accounts')) return route.fulfill({ json: [account] })
    if (path.endsWith('/outbox')) return route.fulfill({ json: [] })
    if (path.endsWith('/messages'))
      return route.fulfill({ json: { messages, more: true } })
    if (path.endsWith('/messages/original'))
      return route.fulfill({ json: { ...original, body: 'Original body' } })
    return route.abort()
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('fixture')
  await page.getByText('Connect', { exact: true }).click()
  const reader = page.locator('article')
  await expect(reader).toContainText('Original body')

  messages = [incoming, original]
  await page.clock.fastForward(12_000)
  await expect(page.locator('.row').first()).toContainText('Incoming message')
  await expect(reader).toContainText('Original body')

  const originalRow = page.locator('.row').filter({ hasText: 'Original message' })
  await originalRow.click()
  messages = [incoming]
  await page.clock.fastForward(12_000)
  await expect(originalRow).toHaveCount(0)
  await expect(reader).toContainText('Original body')
})

test('account sync statuses use their sidebar colors', async ({ page }) => {
  const accounts = [
    {
      id: 'work',
      email: 'work@example.test',
      provider: 'gmail',
      enabled: true,
      status: 'Synced',
    },
    {
      id: 'personal',
      email: 'personal@gmail.com',
      provider: 'gmail',
      enabled: true,
      status: 'Syncing',
    },
    { id: 'yahoo', email: 'mail@yahoo.com', provider: 'yahoo', enabled: false },
  ].map((account) => ({ ...account, folders: [], unread: 0 }))
  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', (route) => {
    const path = new URL(route.request().url()).pathname
    if (path.endsWith('/accounts')) return route.fulfill({ json: accounts })
    if (path.endsWith('/messages'))
      return route.fulfill({ json: { messages: [] } })
    if (path.endsWith('/outbox')) return route.fulfill({ json: [] })
    return route.abort()
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('fixture')
  await page.getByText('Connect', { exact: true }).click()
  const statuses = page.locator('footer .account-status')
  await expect(statuses).toHaveText(['Synced', 'Syncing', 'Disconnected'])
  for (const theme of ['light', 'dark']) {
    for (let i = 0; i < accounts.length; i++) {
      const color = await page
        .locator('aside .account .section')
        .nth(i)
        .evaluate((el) => getComputedStyle(el).color)
      await expect(statuses.nth(i)).toHaveCSS('color', color)
      await expect(statuses.nth(i)).toHaveAttribute('title', accounts[i].email)
    }
    if (theme === 'light') await page.getByTitle('Use dark theme').click()
  }
})

test('service login, protected reply and durable save acknowledgement', async ({
  page,
}) => {
  const account = {
    id: 'primary',
    email: 'owner@example.test',
    name: 'Owner',
    provider: 'gmail',
    enabled: true,
    folders: [],
    status: 'Ready',
    unread: 1,
  }
  const message = {
    id: 'one',
    account: account.id,
    folder: 'Inbox',
    name: 'Sender',
    subject: 'Service mail',
    from: 'sender@example.test',
    replyTo: 'replies@example.test',
    to: account.email,
    cc: 'team@example.test',
    messageId: 'one@example.test',
    date: Date.now(),
    unread: true,
    files: [{ type: 'text/plain', name: 'sample.txt', size: 7 }],
    body: null,
    html: null,
    revision: 0,
  }
  const writes = []
  const release = Promise.withResolvers()
  const leaked = []
  await page.route('https://tracker.invalid/**', (route) => {
    leaked.push(route.request().url())
    return route.abort()
  })
  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', async (route) => {
    const request = route.request()
    if (request.headers().authorization !== 'Bearer synthetic')
      return route.fulfill({ status: 401 })
    const path = new URL(request.url()).pathname.slice('/api/v1/'.length)
    if (path === 'accounts') return route.fulfill({ json: [account] })
    if (path === 'outbox') return route.fulfill({ json: [] })
    if (path === 'contacts')
      return route.fulfill({ json: { 'jane@example.test': 'Jane Doe' } })
    if (path === 'messages')
      return route.fulfill({ json: { messages: [message], more: false } })
    if (path === 'messages/one')
      return route.fulfill({
        json: {
          ...message,
          body: 'Quote',
          html: '<div style="background-color:white"><b>Quote</b></div><img src="https://tracker.invalid/pixel"><script>throw 1</script>',
        },
      })
    if (path === 'messages/one/parts/0')
      return route.fulfill({ body: 'example' })
    if (path === 'automation/before-send') {
      expect(request.postDataJSON().account).toBe(account.id)
      return route.fulfill({ json: { warnings: [] } })
    }
    if (path.startsWith('drafts/')) {
      writes.push(request.postDataBuffer().toString())
      if (writes.length === 1) return route.fulfill({ status: 503 })
      if (writes.length === 2)
        return route.fulfill({ json: { revision: 1, state: 'draft' } })
      await release.promise
      return route.fulfill({ json: { revision: 2, state: 'queued' } })
    }
    return route.fulfill({ status: 404 })
  })
  await page.goto('/?service')
  const connect = async (token) => {
    await page.getByLabel('Service token').fill(token)
    await page.getByText('Connect', { exact: true }).click()
  }
  await connect('invalid')
  await expect(page.getByRole('alert')).toContainText('Access denied')
  await expect(page.locator('.row')).toHaveCount(0)
  await connect('synthetic')
  const body = page.frameLocator('.body iframe')
  await expect(body.locator('b')).toHaveText('Quote')
  await page.getByTitle('Use dark theme').click()
  await expect(body.locator('b')).toHaveCSS('color', 'rgb(185, 193, 202)')
  await expect(body.locator('html')).toHaveCSS(
    'background-color',
    'rgb(35, 39, 45)',
  )
  await page.getByTitle('Show original message colors').click()
  await expect(body.locator('b')).toHaveCSS('color', 'rgb(32, 36, 42)')
  await page.getByTitle('Use dark message colors').click()
  await expect(body.locator('b')).toHaveCSS('color', 'rgb(185, 193, 202)')
  await expect(body.locator('img[src],script')).toHaveCount(0)
  await page.getByTitle('Open sample.txt').click()
  await expect(page.locator('dialog pre')).toHaveText('example')
  await page.getByTitle('Close preview').click()
  const popup = page.waitForEvent('popup')
  await page.getByTitle('Reply all', { exact: true }).click()
  const reply = await popup
  const quote = reply.frameLocator('.original iframe')
  await expect(quote.locator('html')).toHaveCSS(
    'background-color',
    'rgb(35, 39, 45)',
  )
  await expect(quote.locator('b')).toHaveCSS('color', 'rgb(185, 193, 202)')
  await page.getByTitle('Use light theme').click()
  await expect(quote.locator('html')).toHaveCSS(
    'background-color',
    'rgb(255, 255, 255)',
  )
  await page.getByTitle('Use dark theme').click()
  await expect(quote.locator('html')).toHaveCSS(
    'background-color',
    'rgb(35, 39, 45)',
  )
  await expect(reply.getByTitle(message.replyTo)).toBeVisible()
  await expect(reply.getByTitle(message.cc)).toBeVisible()
  await expect(reply.locator('.chip')).toHaveCount(2)
  const to = reply.getByLabel('To', { exact: true })
  await to.fill('ja')
  await expect(reply.locator('.suggestions')).toContainText('jane@example.test')
  await to.press('Enter')
  await expect(reply.getByTitle('jane@example.test')).toBeVisible()
  await reply.locator('.editor').fill('Draft text')
  await expect(reply.getByRole('status')).toContainText('Save failed')
  await reply.keyboard.press('Control+s')
  await expect(reply.getByRole('status')).toContainText('Draft saved')
  await reply.getByText('Send', { exact: true }).click()
  await expect.poll(() => writes.length).toBe(3)
  expect(reply.isClosed()).toBe(false)
  const closed = reply.waitForEvent('close')
  release.resolve()
  await closed
  expect(writes[2]).toContain('"revision":1')
  expect(writes[2]).toContain('"messageId":"one@example.test"')
  expect(writes[2]).toContain('"account":"primary"')
  expect(writes[2]).toContain('Draft text')
  expect(writes[2]).toMatch(/name="action"\s+send/)
  expect(leaked).toEqual([])
  expect(await page.evaluate(() => JSON.stringify(localStorage))).not.toContain(
    'synthetic',
  )
  expect(await page.evaluate(() => indexedDB.databases())).toEqual([])
})

test('private presets stay disconnected until the user chooses an account', async ({
  page,
}) => {
  const accounts = ['gmail', 'gmail', 'yahoo'].map((provider, i) => ({
    provider,
    id: String(i),
    email: 'account' + i + '@example.test',
    enabled: false,
    configured: false,
    folders: [],
    unread: 0,
  }))
  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', (route) => {
    const path = new URL(route.request().url()).pathname
    if (path.endsWith('/accounts')) return route.fulfill({ json: accounts })
    if (path.endsWith('/messages'))
      return route.fulfill({ json: { messages: [] } })
    if (path.endsWith('/outbox')) return route.fulfill({ json: [] })
    return route.abort()
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('fixture')
  await page.getByText('Connect', { exact: true }).click()
  const dialog = page.getByRole('dialog')
  await expect(dialog.getByLabel('Email', { exact: true })).toHaveValue(
    accounts[0].email,
  )
  await expect(dialog.getByText('Sign in with Google')).toBeVisible()
  await dialog.getByText(/account1@/).click()
  await expect(dialog.getByLabel('Provider')).toHaveValue('gmail')
  await dialog.getByText(/account2@/).click()
  await expect(dialog.getByLabel('Provider')).toHaveValue('yahoo')
  await expect(dialog.getByText('Sign in with Google')).toHaveCount(0)
  await expect(dialog.getByLabel('App password')).toHaveValue('')
})

test('newsletter images require one-time or per-sender consent and preferences survive reload', async ({
  page,
}) => {
  await page.setViewportSize({ width: 1580, height: 900 })
  const account = {
    id: 'one',
    name: 'Test',
    email: 'one@example.test',
    enabled: true,
    unread: 0,
    folders: [],
  }
  const messages = ['first', 'second', 'third'].map((id) => ({
    id,
    account: 'one',
    folder: 'Inbox',
    subject: id,
    name: 'Newsletter',
    from: id === 'third' ? 'different@example.test' : 'newsletter@example.test',
    to: account.email + ', other@example.test',
    cc: 'a@example.test, b@example.test, c@example.test, d@example.test',
    files: [],
    date: Date.now(),
    revision: 0,
  }))
  const html = `<!doctype html><html><head>
    <style>
      @import "https://tracker.invalid/remote.css";
      .title{display:none}
      .offer{background-color:#184aad}
      @media (min-width: 300px){.offer{padding:18px}}
    </style></head>
    <body><div style="display:none">Hidden preheader</div>
    <table width="560" align="center" cellpadding="0" cellspacing="0" border="0">
    <tr><td class="offer"><table><tr><td>Newsletter text</td></tr></table>
    <a href="javascript:alert(1)">Unsafe</a>
    <a href="https://example.test/rewards">Rewards</a>
    <img alt="Photo" src="https://tracker.invalid/offer.png" onerror="alert(1)">
    <div style="background-image:url(https://tracker.invalid/bg.png)">Banner</div>
    <iframe src="https://tracker.invalid/child"></iframe><script>alert(1)</script></td></tr>
    </table></body></html>`
  const requests = []
  await page.route('https://tracker.invalid/**', (route) => {
    requests.push(route.request().url())
    return route.fulfill({
      contentType: 'image/gif',
      body: Buffer.from(
        'R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==',
        'base64',
      ),
    })
  })
  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', (route) => {
    const key = new URL(route.request().url()).pathname.split('/').pop()
    if (key === 'accounts') return route.fulfill({ json: [account] })
    if (key === 'messages')
      return route.fulfill({ json: { messages, more: false } })
    if (key === 'outbox') return route.fulfill({ json: [] })
    return route.fulfill({
      json: { ...messages.find((m) => m.id === key), html },
    })
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('test')
  await page.getByText('Connect', { exact: true }).click()
  const doc = page.frameLocator('.body iframe')
  await expect(doc.locator('.offer')).toHaveCSS(
    'background-color',
    'rgb(24, 74, 173)',
  )
  await expect(doc.locator('.offer')).toHaveCSS('padding-top', '18px')
  await expect(doc.locator('.offer')).toHaveCSS('border-top-width', '0px')
  await expect(doc.locator('table').first()).toHaveCSS('width', '560px')
  await expect(doc.getByText('Hidden preheader')).toBeHidden()
  await expect(page.locator('.title')).toBeVisible()
  await expect(doc.locator('script,iframe,[onerror],[href]')).toHaveCount(0)
  await expect(doc.getByRole('link')).toHaveText('Rewards')
  const to = page.getByRole('list', { name: 'To', exact: true })
  await expect(to.getByRole('listitem')).toHaveCount(2)
  await expect(to.locator('.self')).toHaveText(account.email)
  const cc = page.getByRole('list', { name: 'Cc' })
  await expect(cc.getByRole('listitem')).toHaveCount(3)
  await cc.getByText('+1 more').click()
  await expect(cc.getByRole('listitem')).toHaveCount(4)
  await expect(doc.locator('img')).toHaveCount(0)
  await expect(doc.locator('.offer')).toContainText('Photo')
  expect(requests).toEqual([])
  await page.getByText('Load images').click()
  await expect(doc.locator('img')).toHaveJSProperty('naturalWidth', 1)
  expect(requests).toContain('https://tracker.invalid/offer.png')
  expect(requests.every((u) => u.endsWith('.png'))).toBe(true)
  await page.locator('.row').filter({ hasText: 'second' }).click()
  await expect(page.getByText('Load images')).toBeVisible()
  await expect(doc.locator('img')).toHaveCount(0)
  await page.getByText('Always load from newsletter@example.test').click()
  await expect(doc.locator('img')).toHaveJSProperty('naturalWidth', 1)
  await page.locator('.row').filter({ hasText: 'third' }).click()
  await expect(page.getByText('Load images')).toBeVisible()
  await expect(doc.locator('img')).toHaveCount(0)
  const divider = page.getByRole('separator', { name: 'Folder width' })
  await divider.press('ArrowRight')
  const width = await divider.getAttribute('aria-valuenow')
  await page.locator('.account .section').click()
  await page.getByText('By date', { exact: true }).click()
  await page.getByText('By sender', { exact: true }).click()
  await page.reload()
  await page.getByLabel('Service token').fill('test')
  await page.getByText('Connect', { exact: true }).click()
  await expect(divider).toHaveAttribute('aria-valuenow', width)
  await expect(page.locator('.account .section')).toHaveAttribute(
    'aria-expanded',
    'false',
  )
  await expect(page.getByText('By sender', { exact: true })).toBeVisible()
  await expect(doc.locator('img')).toHaveJSProperty('naturalWidth', 1)
  await page.getByText('Stop automatic loading').click()
  await expect(page.getByText('Load images')).toBeVisible()
  await page.locator('.row').filter({ hasText: 'second' }).click()
  await expect(page.getByText('Load images')).toBeVisible()
  await expect(doc.locator('img')).toHaveCount(0)
})

test('cached search appears before remote matches, including subsequent batches', async ({
  page,
}) => {
  const account = {
    id: 'one',
    email: 'test@example.test',
    enabled: true,
    provider: 'gmail',
    folders: ['Projects'],
    unread: 0,
  }
  const messages = ['cached', 'online', 'older'].map((id) => ({
    id,
    subject: id,
    folder: 'Projects',
    account: 'one',
    files: [],
    name: 'Test',
    date: Date.now(),
    revision: 0,
  }))
  const release = Promise.withResolvers()
  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', async (route) => {
    const req = route.request()
    const url = new URL(req.url())
    const key = url.pathname.split('/').pop()
    const ok = (json) => route.fulfill({ json })
    if (key === 'accounts') return ok([account])
    if (key === 'outbox') return ok([])
    if (key === 'messages')
      return ok({
        messages: url.searchParams.get('q') ? [messages[0]] : [],
        more: false,
      })
    if (key === 'discover') {
      await release.promise
      const { skip, q } = req.postDataJSON()
      expect(q).toBe('receipt')
      return ok({ hits: [skip ? 'older' : 'online'], more: !skip })
    }
    if (key === 'results')
      return ok({
        messages: messages.filter(
          (m) => m.id === 'cached' || req.postDataJSON().includes(m.id),
        ),
        more: false,
      })
    return ok({ ...messages.find((m) => m.id === key), body: 'receipt' })
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('test')
  await page.getByText('Connect', { exact: true }).click()
  await page.getByPlaceholder('Search all mailboxes').fill('receipt')
  await expect(page.locator('.row')).toHaveCount(1)
  await expect(page.locator('.row')).toContainText('cached')
  release.resolve()
  await expect(page.locator('.row')).toHaveCount(2)
  await page.getByText('Load more from server').click()
  await expect(page.locator('.row')).toHaveCount(3)
})

test('image attachments appear inline with attachment controls', async ({
  page,
}) => {
  const account = {
    id: 'a',
    email: 'a@example.test',
    name: 'A',
    provider: 'gmail',
    enabled: true,
    folders: [],
    unread: 0,
  }
  const message = {
    id: 'image',
    account: 'a',
    folder: 'Inbox',
    name: 'Sender',
    from: 'sender@example.test',
    to: account.email,
    subject: 'Image attachment',
    date: Date.now(),
    unread: false,
    revision: 0,
    files: [
      { name: 'poster.png', type: 'image/png', size: 68 },
      { name: 'notes.txt', type: 'text/plain', size: 4 },
    ],
    body: 'Hello',
    html: null,
  }
  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', (route) => {
    const path = new URL(route.request().url()).pathname.slice(
      '/api/v1/'.length,
    )
    if (path === 'accounts') return route.fulfill({ json: [account] })
    if (path === 'outbox') return route.fulfill({ json: [] })
    if (path === 'messages')
      return route.fulfill({ json: { messages: [message], more: false } })
    if (path === 'messages/image') return route.fulfill({ json: message })
    if (path === 'messages/image/parts/0')
      return route.fulfill({
        contentType: 'image/png',
        body: Buffer.from(
          'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/aXcAAAAASUVORK5CYII=',
          'base64',
        ),
      })
    return route.fulfill({ status: 404 })
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()
  const preview = page.locator('img.inline-attachment')
  await expect(preview).toHaveAttribute('alt', 'poster.png')
  await expect
    .poll(() => preview.evaluate((img) => img.complete && img.naturalWidth))
    .toBe(1)
  await expect(page.getByTitle('Open poster.png')).toBeVisible()
  await expect(page.getByTitle('Save As · poster.png')).toBeVisible()
  await expect(page.locator('img.inline-attachment')).toHaveCount(1)
})

test('custom IMAP account submits explicit TLS settings and independent SMTP login', async ({
  page,
}) => {
  let saved
  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', (route) => {
    if (route.request().method() === 'POST') {
      saved = route.request().postDataJSON()
      return route.fulfill({ json: { id: 'fixture' } })
    }
    return route.fulfill({
      json: route.request().url().includes('/messages') ? { messages: [] } : [],
    })
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('fixture')
  await page.getByText('Connect', { exact: true }).click()
  const dialog = page.getByRole('dialog', { name: 'Settings' })
  await expect(dialog).toBeVisible()
  await dialog.getByLabel('Provider').selectOption('imap')
  await dialog.getByLabel('Email', { exact: true }).fill('reader@example.test')
  await dialog.getByLabel('Sender name').fill('Fixture')
  await dialog.getByLabel('Incoming password').fill('synthetic')
  await dialog.getByLabel('Host').first().fill('in.example.test')
  await dialog.getByLabel('Host').last().fill('out.example.test')
  await dialog.getByLabel('Username').last().fill('sender')
  await dialog.getByLabel('Use a different SMTP password').check()
  await dialog.getByLabel('SMTP password', { exact: true }).fill('other')
  await dialog.getByText('Folder mapping').click()
  await dialog.getByLabel('Sent', { exact: true }).fill('Sent Items')
  await dialog.getByText('Save account').click()
  await expect
    .poll(() => saved)
    .toMatchObject({
      provider: 'imap',
      smtpPassword: 'other',
      servers: {
        incoming: { port: 993, security: 'tls' },
        outgoing: { port: 587, security: 'starttls', username: 'sender' },
        separate: true,
        sent: 'Sent Items',
      },
    })
})

test('Microsoft sign-in hides passwords and keeps failed setup retryable', async ({
  page,
}) => {
  let body
  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', (route) => {
    if (route.request().url().endsWith('/accounts/microsoft')) {
      body = route.request().postDataJSON()
      return route.fulfill({ status: 400, json: { error: 'Consent denied' } })
    }
    return route.fulfill({ json: [] })
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('fixture')
  await page.getByText('Connect', { exact: true }).click()
  const dialog = page.getByRole('dialog', { name: 'Settings' })
  await dialog.getByLabel('Provider').selectOption('microsoft')
  await expect(dialog.locator('input[type=password]')).toHaveCount(0)
  await dialog.getByLabel('Email', { exact: true }).fill('user@example.test')
  await dialog.getByLabel('Sender name').fill('Fixture')
  const login = dialog.getByRole('button', { name: 'Sign in with Microsoft' })
  await login.click()
  await expect(dialog.getByRole('alert')).toHaveText('Consent denied')
  await expect(login).toBeEnabled()
  expect(body).toMatchObject({
    provider: 'microsoft',
    email: 'user@example.test',
    secret: '',
  })
  expect(body.servers).toBeUndefined()
})

test('first run connects an account and saves a second sender identity', async ({
  page,
}) => {
  let account
  let identities
  await page.route('**/health', (route) =>
    route.fulfill({ json: { mode: 'service' } }),
  )
  await page.route('**/api/v1/**', async (route) => {
    const path = new URL(route.request().url()).pathname
    const method = route.request().method()
    if (path.endsWith('/accounts') && method === 'POST') {
      account = {
        ...route.request().postDataJSON(),
        id: 'studio',
        configured: true,
        unread: 0,
        folders: [],
      }
      return route.fulfill({ json: { id: account.id } })
    }
    if (path.endsWith('/identities') && method === 'PUT') {
      identities = route.request().postDataJSON()
      return route.fulfill({ json: identities })
    }
    return route.fulfill({
      json: path.endsWith('/messages')
        ? { messages: [] }
        : path.endsWith('/accounts') && account
          ? [{ ...account, identities }]
          : [],
    })
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('fixture')
  await page.getByText('Connect', { exact: true }).click()
  const settings = page.getByRole('dialog', { name: 'Settings' })
  await expect(settings.getByText('Connect your mailbox')).toBeVisible()
  await settings.getByLabel('Provider').selectOption('yahoo')
  await settings.getByLabel('Email', { exact: true }).fill('alex@example.test')
  await settings.getByLabel('Sender name').fill('Alex')
  await settings.getByLabel('App password').fill('fixture')
  await settings.getByRole('button', { name: 'Save account' }).click()
  await settings.getByRole('button', { name: 'Add identity' }).click()
  await settings.getByLabel('Display name').fill('Studio')
  await settings.getByLabel('Email address').fill('studio@example.test')
  await settings.getByRole('textbox', { name: 'Signature' }).fill('Studio team')
  await settings.getByRole('button', { name: 'Make default' }).click()
  await settings.getByRole('button', { name: 'Continue' }).click()
  await expect(settings.getByText('Setup complete')).toBeVisible()
  expect(identities).toEqual(
    expect.arrayContaining([
      expect.objectContaining({
        email: 'studio@example.test',
        signature: 'Studio team',
        default: true,
      }),
    ]),
  )
  await settings.getByRole('button', { name: 'Open inbox' }).click()
  await expect(settings).toBeHidden()
})
