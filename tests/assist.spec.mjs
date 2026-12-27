import { test, expect } from '@playwright/test'

function buildCatalog() {
  return {
    connections: [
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
    ],
    entries: [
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
        familyId: 'test',
        displayName: 'Test model',
        searchAliases: ['test', 'Test model'],
        efforts: ['high', 'medium'],
        effortWireIds: { high: 'test', medium: 'test' },
        defaultWireId: 'test',
        chatEligible: true,
        composerEligible: true,
        availability: 'available',
        source: 'discovered',
      },
    ],
    aliases: [],
  }
}

test('AI edits all fields as one undoable change', async ({ page }) => {
  test.setTimeout(30000)
  const accounts = ['one', 'two'].map((id) => ({
    id,
    email: id + '@example.test',
    name: id,
    provider: 'gmail',
    enabled: true,
    folders: [],
    status: 'Ready',
    unread: 0,
  }))
  let result = {
    from: accounts[1].email,
    to: ['a@example.test'],
    cc: ['b@example.test'],
    bcc: ['c@example.test'],
    subject: 'Updated',
    bodyHtml: '<b>Hello</b><script>bad()</script>',
  }
  let selection, payload
  let outbox = [
    {
      id: 'sent',
      subject: 'Project update',
      state: 'accepted',
      account: 'one',
    },
    {
      id: 'problem',
      subject: 'Delivery error',
      state: 'failed',
      account: 'one',
    },
    { id: 'pending', subject: 'Waiting', state: 'queued', account: 'one' },
  ]
  const catalog = buildCatalog()
  await page.route('**/health', (r) => r.fulfill({ json: { mode: 'service' } }))
  await page.route('**/api/v1/**', (r) => {
    const path = new URL(r.request().url()).pathname.slice(8)
    if (r.request().method() === 'DELETE') {
      if (path === 'outbox/completed')
        outbox = outbox.filter((item) => item.state !== 'accepted')
      if (
        path === 'outbox/problem' &&
        r.request().url().endsWith('?state=failed')
      )
        outbox = outbox.filter((item) => item.id !== 'problem')
      return r.fulfill({ status: 204 })
    }
    if (path === 'ai/edit') payload = r.request().postDataJSON()
    if (path === 'ai/edit')
      selection = Object.fromEntries(new URL(r.request().url()).searchParams)
    const data = {
      'ai/catalog': catalog,
      'ai/catalog/refresh': catalog,
      'ai/models': [
        {
          id: 'gpt-6.1-terra',
          name: 'GPT-6.1 Terra',
          efforts: ['low', 'medium'],
        },
        { id: 'test', name: 'Test model', efforts: ['high', 'medium'] },
      ],
      accounts,
      contacts: {},
      outbox,
      messages: { messages: [], more: false },
      'ai/edit': {
        edit: result,
        usage: { input: 2100, cached: 1500, output: 350, reasoning: 120 },
      },
      'ai/usage': [
        {
          model: 'test',
          since: '2026-12-26',
          requests: 2,
          input: 4200,
          output: 700,
          cached: 3000,
          reasoning: 240,
          today: 4900,
        },
        {
          model: 'other',
          since: '2026-12-25',
          requests: 1,
          input: 100,
          output: 20,
          cached: 0,
          reasoning: 0,
          today: 0,
        },
      ],
    }
    return r.fulfill({ json: data[path] ?? { revision: 1 } })
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()
  const popup = page.waitForEvent('popup')
  await page.getByText('New mail', { exact: true }).first().click()
  const compose = await popup
  const editor = compose.locator('.editor')
  const subject = compose.getByLabel('Subject', { exact: true })
  const from = compose.getByLabel('From', { exact: true })
  await subject.fill('Before')
  await editor.fill('Original')
  await editor.press('Control+k')
  const prompt = compose.getByLabel('AI instruction')
  await expect(prompt).toHaveAttribute('rows', '5')
  await prompt.fill('Line one')
  await prompt.press('Enter')
  await expect(prompt).toHaveValue('Line one\n')
  await compose.getByTitle('Expand prompt').click()
  await expect(prompt).toHaveAttribute('rows', '12')

  // Open grouped model picker inside composer pop-out window.
  await compose.getByRole('button', { name: /Model: GPT-6.1 Terra/ }).click()
  const menu = compose.getByRole('dialog', { name: 'Choose AI model' })
  await expect(menu).toBeVisible()
  await compose.screenshot({ path: 'test-results/ai-composer-picker.png' })
  await menu.getByRole('option', { name: 'Test model' }).click()
  const effort = compose.getByLabel('Reasoning effort', { exact: true })
  await effort.selectOption('high')

  await prompt.fill('Use a@example.test, b@example.test, c@example.test')
  await prompt.press('Control+Enter')
  await expect(editor.locator('b')).toHaveText('Hello')
  expect(selection).toEqual({
    connectionId: 'builtin-codex',
    familyId: 'test',
    connectionRevision: '1',
    effort: 'high',
  })
  await expect(editor.locator('script')).toHaveCount(0)
  await expect(subject).toHaveValue('Updated')
  await expect(from).toHaveValue('1')
  await expect(compose.locator('.chip')).toHaveCount(3)
  await compose.keyboard.press('Control+z')
  await expect(editor).toHaveText('Original')
  await expect(compose.getByRole('status')).toContainText('2,450 tokens')
  const usageButton = compose.getByRole('button', { name: /2,450 tokens/ })
  await usageButton.click()
  await expect(compose.getByLabel('Include conversation in replies')).toBeChecked()
  await compose.getByLabel('Include conversation in replies').uncheck()
  await compose.getByRole('button', { name: 'Close AI Assist settings' }).click()
  await expect(prompt).toHaveCount(0)
  await usageButton.click()
  await expect(compose.getByLabel('Include conversation in replies')).toBeChecked()
  await compose.getByRole('button', { name: 'Close AI Assist settings' }).click()
  await editor.focus()
  await expect(compose.locator('.ai-last')).toHaveAttribute(
    'title',
    /1,500 cached.*120 reasoning/s,
  )
  await expect(subject).toHaveValue('Before')
  await expect(from).toHaveValue('0')
  await expect(compose.locator('.chip')).toHaveCount(0)
  await expect(compose.getByLabel('Bcc', { exact: true })).toHaveCount(0)
  await compose.keyboard.press('Control+y')
  await expect(editor).toHaveText('Hello')
  await expect(compose.locator('.chip')).toHaveCount(3)
  result = { subject: 'Wrong', to: ['invented@example.test'] }
  await compose.getByText('AI Assist', { exact: true }).click()
  await expect(prompt).toHaveAttribute('rows', '12')
  await expect(effort).toHaveValue('high')
  await prompt.fill('Add someone')
  await prompt.press('Control+Enter')
  await expect(compose.getByRole('alert')).toContainText('verify')
  await expect(subject).toHaveValue('Updated')
  await prompt.press('Escape')
  await editor.press('Home')
  await editor.press('Shift+ArrowRight')
  result = { bodyHtml: 'J' }
  await editor.press('Control+k')
  await prompt.fill('Replace selection with J')
  await prompt.press('Control+Enter')
  await expect(editor).toHaveText('Jello')
  await compose.getByTitle('Undo', { exact: true }).click()
  await expect(editor.locator('b')).toHaveText('Hello')
  await editor.fill('One two three')
  await editor.press('Control+k')
  await editor.press('Home')
  for (let i = 0; i < 4; i++) await editor.press('ArrowRight')
  for (let i = 0; i < 3; i++) await editor.press('Shift+ArrowRight')
  await prompt.click()
  await prompt.fill('Extend by three sentences')
  await expect(
    compose.getByText('Selected text', { exact: true }),
  ).toBeVisible()
  expect(
    await compose.evaluate(() =>
      CSS.highlights.get('assist').values().next().value.toString(),
    ),
  ).toBe('two')
  result = { bodyHtml: 'two more' }
  await prompt.press('Control+Enter')
  await expect(editor).toHaveText('One two more three')
  expect(payload.selection).toBe('two')
  expect(payload.cursor).toBe(4)
  await compose.getByText('AI Assist', { exact: true }).click()
  await editor.press('Home')
  for (let i = 0; i < 3; i++) await editor.press('ArrowRight')
  await prompt.click()
  await expect(compose.locator('.ai-caret')).toBeVisible()
  await prompt.fill('Insert here')
  result = { insertHtml: ' extra' }
  await prompt.press('Control+Enter')
  await expect(editor).toHaveText('One extra two more three')
  expect(payload.cursor).toBe(3)
  await subject.focus()
  await subject.press('Control+k')
  const question = 'What is the previous nightly build?'
  result = { answer: 'Build 301', bodyHtml: 'Ignored' }
  await prompt.fill(question)
  await prompt.press('Control+Enter')
  const answer = compose.getByRole('region', { name: 'AI answer' })
  await expect(answer).toContainText('Build 301')
  await compose.evaluate(() => {
    navigator.clipboard.writeText = async (text) => {
      window.testCopy = text
    }
  })
  await answer.getByText('Copy', { exact: true }).click()
  await expect(answer.getByText('Copied')).toBeVisible()
  expect(await compose.evaluate(() => window.testCopy)).toBe('Build 301')
  expect(payload.cursor).toBeUndefined()
  await expect(editor).toHaveText('One extra two more three')
  await answer.getByText('Ask follow-up').click()
  await expect(prompt).toHaveValue('')
  await prompt.fill('Which day?')
  result = { answer: 'December 26 <test>' }
  await prompt.press('Control+Enter')
  await expect(answer).toContainText('December 26 <test>')
  expect(payload.previousExchange).toEqual({ question, answer: 'Build 301' })
  await answer.getByText('Insert into draft').click()
  await expect(prompt).toBeHidden()
  await expect(editor).toHaveText('One extra two more threeDecember 26 <test>')
  await compose.keyboard.press('Control+z')
  await expect(editor).toHaveText('One extra two more three')
  await subject.press('Control+k')
  result = { insertHtml: ' appended' }
  await prompt.fill('Append a word')
  await prompt.press('Control+Enter')
  await expect(prompt).toBeHidden()
  await expect(editor).toHaveText('One extra two more three appended')
  expect(payload.previousExchange).toBeUndefined()
  await compose.keyboard.press('Control+z')
  await expect(editor).toHaveText('One extra two more three')
  await editor.press('Home')
  await editor.press('Shift+ArrowRight')
  await compose.getByText('AI Assist', { exact: true }).click()
  await prompt.press('Escape')
  expect(await compose.evaluate(() => getSelection().toString())).toBe('O')
  await page.getByRole('button', { name: 'Settings', exact: true }).click()
  const mailbox = page.getByRole('dialog', { name: 'Settings' })
  const senderName = mailbox.locator('input[name=name]')
  const originalName = await senderName.inputValue()
  await senderName.fill('Unsaved')
  await expect(mailbox.getByText('Project update')).toBeHidden()
  await mailbox.getByRole('tab', { name: 'Outgoing mail' }).click()
  await expect(mailbox.getByText('Project update')).toBeVisible()
  await expect(mailbox.locator('td [data-state=accepted]')).toBeVisible()
  const filter = mailbox.getByLabel('Filter outgoing mail')
  await filter.selectOption('failed')
  await expect(mailbox.getByText('Project update')).toBeHidden()
  page.once('dialog', (d) => d.accept())
  await mailbox.getByText('Dismiss', { exact: true }).click()
  await expect(mailbox.getByText('No messages with this status.')).toBeVisible()
  await filter.selectOption('')
  page.once('dialog', (d) => d.accept())
  await mailbox.getByText('Clear completed').click()
  await expect(mailbox.getByText('Project update')).toBeHidden()
  await expect(mailbox.getByText('Waiting')).toBeVisible()
  await mailbox.getByRole('tab', { name: 'Outgoing mail' }).focus()
  await page.keyboard.press('ArrowRight')
  await expect(mailbox.getByRole('tab', { name: 'AI Assist' })).toHaveAttribute(
    'aria-selected',
    'true',
  )
  await mailbox.getByText('Usage', { exact: true }).click()
  const usage = page.getByLabel('AI Assist usage')
  await expect(usage).toContainText('4,900 tokens')
  await expect(usage).toContainText('5,020 tokens')
  await usage.getByText('By model').click()
  await expect(usage.getByText('120 tokens', { exact: true })).toBeVisible()
  await mailbox.getByRole('tab', { name: 'Accounts' }).click()
  await expect(senderName).toHaveValue('Unsaved')
  await page.setViewportSize({ width: 360, height: 640 })
  expect(await mailbox.evaluate((el) => el.scrollWidth <= el.clientWidth)).toBe(
    true,
  )
  await page.getByRole('button', { name: 'Close mailbox settings' }).click()
  await expect(mailbox).toHaveCount(0)
  await page.getByRole('button', { name: 'Settings', exact: true }).click()
  await expect(senderName).toHaveValue(originalName)
})

test('AI retrieves progressively, confirms web and recipients, and stops pending work', async ({
  page,
}) => {
  const calls = []
  const web = []
  const steps = [
    { tool: 'contacts', query: 'Chris VW' },
    { tool: 'mail', query: 'release' },
    { tool: 'read', query: '1' },
    { tool: 'web', query: 'public release date' },
    { cc: ['chris@vw.test'], bodyHtml: 'Please take a look.' },
    { tool: 'mail', query: 'release' },
    { tool: 'mail', query: 'Release' },
    { error: 'I cannot search contacts in this session.' },
    { cc: ['chris@vw.test', 'hei@vw.test'] },
    { error: 'Which address?' },
  ]
  const account = {
    id: 'one',
    email: 'one@example.test',
    name: 'One',
    provider: 'gmail',
    enabled: true,
    folders: [],
    status: 'Ready',
    unread: 0,
  }
  const catalog = buildCatalog()
  await page.route('**/health', (r) => r.fulfill({ json: { mode: 'service' } }))
  await page.route('**/api/v1/**', async (r) => {
    const url = new URL(r.request().url())
    const path = url.pathname.slice(8)
    if (path === 'ai/edit') {
      calls.push(r.request().postDataJSON())
      if (!steps.length) return r.abort()
      return r.fulfill({ json: { edit: steps.shift() } })
    }
    if (path === 'ai/web') {
      web.push(r.request().postDataJSON())
      return r.fulfill({ json: { edit: { summary: 'Today' } } })
    }
    if (path === 'messages' && url.searchParams.get('q') === 'release') {
      expect(url.searchParams.get('account')).toBe('one')
      return r.fulfill({
        json: {
          messages: [
            { id: 'abc', subject: 'Release', bcc: 'secret@example.test' },
          ],
        },
      })
    }
    const data = {
      'ai/catalog': catalog,
      'ai/catalog/refresh': catalog,
      'ai/models': [],
      accounts: [account],
      contacts: {
        'chris@vw.test': 'Chris VW',
        'chris@abc.test': 'Chris',
        'hei@vw.test': 'Hei VW',
      },
      messages: { messages: [] },
      'messages/abc': { body: 'Private note' },
      outbox: [],
    }
    return r.fulfill({ json: data[path] ?? { revision: 1 } })
  })
  await page.goto('/?service')
  await page.getByLabel('Service token').fill('synthetic')
  await page.getByText('Connect', { exact: true }).click()
  const opened = page.waitForEvent('popup')
  await page.getByText('New mail', { exact: true }).first().click()
  const compose = await opened
  const editor = compose.locator('.editor')
  await editor.fill('Original')
  await editor.press('Control+k')
  const prompt = compose.getByLabel('AI instruction')
  await prompt.fill('CC Chris VW and check the release')
  await prompt.press('Control+Enter')
  await expect(compose.getByText('public release date')).toBeVisible()
  expect(web).toEqual([])
  expect(calls[0].contacts).toBeUndefined()
  expect(calls[0].availableTools).toEqual(['contacts', 'mail', 'read', 'web'])
  expect(calls[0].research).toBeUndefined()
  expect(calls[1].research[0].data[0].email).toBe('chris@vw.test')
  expect(JSON.stringify(calls)).not.toContain('secret@example.test')
  expect(calls[3].research[2].data.body).toBe('Private note')
  await compose.getByText('Search web', { exact: true }).click()
  await compose.getByText('Add recipients', { exact: true }).click()
  expect(web).toEqual([{ query: 'public release date' }])
  await expect(editor).toHaveText('Please take a look.')
  await editor.press('Control+k')
  await prompt.fill('Try again')
  await prompt.press('Control+Enter')
  await expect(compose.getByRole('alert')).toContainText('repeated search')
  await prompt.fill('cc hei vw too')
  await prompt.press('Control+Enter')
  await expect(
    compose.getByText('Add recipients', { exact: true }),
  ).toBeVisible()
  expect(calls.at(-1).research[0]).toMatchObject({
    tool: 'contacts',
    query: 'hei vw',
  })
  await compose.getByText('Decline', { exact: true }).click()
  await compose.getByLabel('Mail search', { exact: true }).selectOption('off')
  await prompt.press('Control+Enter')
  await expect(compose.getByRole('alert')).toContainText('Which address?')
  expect(calls.at(-1).availableTools).toEqual(['web'])
  await prompt.fill('Try again')
  let finish
  const wait = new Promise((resolve) => {
    finish = resolve
  })
  await page.route('**/ai/edit?*', async (r) => {
    await wait
    await r.fulfill({ json: { edit: { bodyHtml: 'Too late' } } })
  })
  await prompt.press('Control+Enter')
  await expect(compose.locator('.ai-progress')).toContainText('Working')
  await compose.getByText('Stop', { exact: true }).click()
  finish()
  await expect(prompt).toBeEditable()
  await expect(prompt).toHaveValue('Try again')
  await expect(editor).toHaveText('Please take a look.')
})
