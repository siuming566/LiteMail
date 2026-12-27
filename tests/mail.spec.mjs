import { test, expect } from '@playwright/test'
test.beforeEach(async ({ page }) => {
  await page.goto('/')
  await expect(page.locator('.row')).toHaveCount(16)
})
test('message snippets stay on one line in both themes', async ({ page }) => {
  const preview = page.locator('.row .preview').first()
  await expect(preview).toContainText(
    'Hi Taylor, Please find the latest project update',
  )
  for (const theme of ['dark', 'light']) {
    await page.getByTitle('Use ' + theme + ' theme').click()
    await expect(preview).toHaveCSS('white-space', 'nowrap')
    await expect(preview).toHaveCSS('text-overflow', 'ellipsis')
    expect(
      await preview.evaluate((el) => el.scrollWidth > el.clientWidth),
    ).toBe(true)
  }
})
test('preview, save as, search, move and reload', async ({ page }) => {
  await page.setViewportSize({ width: 1552, height: 1013 })
  await page.screenshot({ path: 'test-results/preview.png' })
  const downloads = []
  page.on('download', (d) => downloads.push(d))
  await page.evaluate(() => {
    window.showSaveFilePicker = async ({ suggestedName }) => {
      window.saved = { suggestedName, bytes: [] }
      return {
        name: suggestedName,
        createWritable: async () =>
          new WritableStream({
            write(bytes) {
              window.saved.bytes.push(...bytes)
            },
          }),
      }
    }
  })
  for (let i = 0; i < 2; i++) {
    const popup = page.waitForEvent('popup')
    await page.getByTitle('Open Project report.pdf').click()
    const pdf = await popup
    await expect(pdf).toHaveURL(/^blob:/)
    await expect(page.locator('dialog')).toHaveCount(0)
    await pdf.close()
  }
  expect(await page.evaluate(() => window.saved)).toBeUndefined()
  await page.getByText('Save As', { exact: true }).click()
  await expect(page.locator('footer')).toContainText('Saved Project report.pdf')
  const saved = await page.evaluate(() => window.saved)
  expect(saved.suggestedName).toBe('Project report.pdf')
  expect(Buffer.from(saved.bytes).toString()).toMatch(/^%PDF-1.4/)
  expect(downloads).toHaveLength(0)
  await page.keyboard.press('Control+k')
  await page.keyboard.type('seedlings')
  await expect(page.locator('h1')).toHaveText('Garden plans')
  await page.getByTitle('Clear search').click()
  await page.getByTitle('Archive', { exact: true }).click()
  await page.reload()
  await page.locator('aside').getByText('Archive').click()
  await expect(page.locator('h1')).toHaveText('Project update')
})
test('format, attach, save draft and send locally', async ({ page }) => {
  await page.getByTitle('Choose sending mailbox').click()
  const compose = await openWindow(
    page,
    page.locator('.split').getByText('Yahoo Mail'),
  )
  await expect(compose.getByLabel('From', { exact: true })).toHaveValue('2')
  await compose.setViewportSize({ width: 600, height: 470 })
  await expect(compose.locator('.compose')).toHaveCSS('height', '470px')
  await compose.getByLabel('To', { exact: true }).fill('tester@example.test')
  await compose.getByLabel('Subject').fill('Local test')
  await compose.locator('.editor').fill('Hello world')
  await compose.keyboard.press('Control+a')
  await compose.getByTitle('Bold').click()
  await compose.locator('input[type=file]').setInputFiles({
    name: 'notes.txt',
    mimeType: 'text/plain',
    buffer: Buffer.from('notes'),
  })
  await compose.getByText('Save draft', { exact: true }).click()
  await page.reload()
  await page.locator('aside').getByText('Drafts').first().click()
  const draft = await openWindow(page, page.getByText('Edit draft'))
  await expect(draft.getByLabel('From', { exact: true })).toHaveValue('2')
  await expect(draft.locator('.editor b')).toHaveText('Hello world')
  await draft.getByText('Send', { exact: true }).click()
  await expect(page.locator('h1')).toHaveText('Local test')
  await expect(page.locator('.attachment')).toContainText('notes.txt')
  await page.getByTitle('Open notes.txt').click()
  await expect(page.locator('dialog pre')).toHaveText('notes')
  await page.evaluate(() => {
    window.showSaveFilePicker = async () => {
      throw new DOMException('Cancelled', 'AbortError')
    }
  })
  await page.locator('dialog').getByText('Save As').click()
  await expect(page.locator('dialog pre')).toBeVisible()
  await expect(page.getByRole('alert')).toHaveCount(0)
})
test('reply all, flag, unread, delete', async ({ page }) => {
  await page.getByText('James', { exact: true }).click()
  const reply = await openWindow(
    page,
    page.getByTitle('Reply all', { exact: true }),
  )
  await expect(reply.getByTitle('james@example.test')).toBeVisible()
  await expect(reply.getByTitle('alex@example.test')).toBeVisible()
  await expect(reply.locator('blockquote')).toContainText(
    'Thanks for the notes',
  )
  await reply.getByText('Discard').click()
  await page.getByTitle('Flag message').click()
  await page.locator('aside').getByText('Flagged').click()
  await expect(page.locator('.row')).toHaveCount(2)
  await page.getByTitle('Delete').click()
  await expect(page.locator('.row')).toHaveCount(1)
  await page.getByText('Unread', { exact: true }).click()
  await expect(page.locator('.row')).toHaveCount(0)
})
test('scroll inside the list and navigate on mobile', async ({ page }) => {
  const rows = page.locator('.rows')
  expect(await rows.evaluate((el) => el.scrollHeight > el.clientHeight)).toBe(
    true,
  )
  await page.setViewportSize({ width: 375, height: 740 })
  await page.getByText('GitHub', { exact: true }).click()
  await expect(page.locator('h1')).toHaveText('Build completed successfully')
  await page.getByText('Messages', { exact: true }).click()
  await page.getByTitle('Folders', { exact: true }).click()
  await page.getByText('Gmail Business', { exact: true }).click()
  await page.locator('aside').getByText('Inbox', { exact: true }).last().click()
  await expect(page.locator('.row')).toHaveCount(3)
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(
    375,
  )
})
async function openWindow(page, button) {
  const pending = page.waitForEvent('popup')
  await button.click()
  return pending
}
test('resize, persist and reset desktop panes', async ({ page }) => {
  await expect(page.locator('nav')).toHaveCount(0)
  await expect(page.locator('main')).toHaveCSS('font-size', '14.72px')
  const handles = page.getByRole('separator')
  const x = async (i) => (await handles.nth(i).boundingBox()).x
  const initial = [await x(0), await x(1)]
  for (const i of [0, 1]) {
    const handle = handles.nth(i)
    await handle.hover()
    await page.mouse.down()
    await page.mouse.move(initial[i] + 54, 350, { steps: 5 })
    await page.mouse.up()
    expect(await x(i)).toBeGreaterThan(initial[i] + 45)
  }
  await page.reload()
  expect(await x(0)).toBeGreaterThan(initial[0] + 45)
  expect(await x(1)).toBeGreaterThan(initial[1] + 45)
  await handles.first().dblclick()
  expect(await x(0)).toBeCloseTo(initial[0])
})
test('right click targets clicked mail', async ({ page }) => {
  await page.getByText('GitHub', { exact: true }).click({ button: 'right' })
  await page.getByRole('menuitem', { name: 'Archive' }).click()
  await page.getByText('Gmail Business', { exact: true }).click()
  await page.locator('aside').getByText('Archive').last().click()
  await expect(page.locator('h1')).toHaveText('Build completed successfully')
  await page.locator('article').click({ button: 'right' })
  await page.keyboard.press('Escape')
  await expect(page.getByRole('menu')).toHaveCount(0)
})
test('reply layout, protected quote and autosave', async ({ page }) => {
  const reply = await openWindow(
    page,
    page.locator('.tools').getByTitle('Reply', { exact: true }),
  )
  await expect(page.locator('.person .sender-email')).toContainText('@')
  await reply.setViewportSize({ width: 1550, height: 1070 })
  await reply.locator('.editor').fill('This is line one.')
  const editor = await reply.locator('.editor').boundingBox()
  const quote = await reply.locator('.original').first().boundingBox()
  expect(quote.y - editor.y).toBeLessThan(100)
  await reply.setViewportSize({ width: 770, height: 798 })
  const font = (locator) =>
    locator.evaluate((node) => {
      const { fontFamily, fontSize } = getComputedStyle(node)
      return [fontFamily, fontSize]
    })
  expect(await font(reply.locator('.commands'))).toEqual(
    await font(page.locator('.tools')),
  )
  expect(await font(reply.locator('.editor'))).toEqual(
    await font(page.locator('.body')),
  )
  const openedRow = page.locator('.row.selected')
  await expect(openedRow.locator('.dot')).toHaveCount(0)
  await expect(openedRow.locator('strong')).toHaveCSS('font-weight', '400')
  await expect(page.locator('h1')).toHaveCSS('font-weight', '600')
  await reply.getByLabel('From', { exact: true }).selectOption('1')
  await reply
    .locator('.editor')
    .fill(
      'Hi Chris,\n\nThank you for the update. Please find the revised quotation attached.\n\nLet me know if you have any questions.\n\nKind regards,\nTaylor',
    )
  await reply.locator('input[type=file]').setInputFiles({
    name: 'Project quotation.pdf',
    mimeType: 'application/pdf',
    buffer: Buffer.alloc(245 * 1024),
  })
  await expect(reply.getByRole('status')).toContainText('Draft saved')
  await reply.screenshot({ path: 'test-results/editor-preview.png' })
  await reply.locator('.editor').click()
  await reply.keyboard.press('Control+a')
  await reply.getByTitle('Yellow highlight').click()
  await reply.getByText('Bcc', { exact: true }).click()
  await reply.getByLabel('Bcc', { exact: true }).fill('sarah')
  await reply.getByLabel('Bcc', { exact: true }).press('Enter')
  await expect(reply.getByTitle('sarah@example.test')).toBeVisible()
  await expect(reply.getByRole('status')).toContainText('Draft saved')
  await reply.close()
  await page.reload()
  await page.locator('aside').getByText('Drafts').first().click()
  await expect(page.locator('.row')).toHaveCount(1)
  const draft = await openWindow(page, page.getByText('Edit draft'))
  await expect(draft.locator('.editor')).toContainText('Hi Chris')
  await expect(draft.locator('.editor [style]').first()).toHaveCSS(
    'background-color',
    'rgb(255, 240, 153)',
  )
  await expect(draft.locator('.original')).toContainText(
    'Everything is progressing',
  )
  await expect(draft.locator('.original')).toHaveJSProperty(
    'isContentEditable',
    false,
  )
  await expect(draft.getByTitle('sarah@example.test')).toBeVisible()
  draft.on('dialog', (dialog) => dialog.accept())
  await draft.getByText('Discard').click()
  await expect(page.locator('.row')).toHaveCount(0)
})
test('font, signature and separate compose windows', async ({ page }) => {
  const first = await openWindow(
    page,
    page.getByText('New mail', { exact: true }),
  )
  const second = await openWindow(
    page,
    page.getByText('New mail', { exact: true }),
  )
  await first.locator('.editor').fill('Status')
  await first.keyboard.press('Control+a')
  await first.getByLabel('Font', { exact: true }).selectOption('Georgia')
  await first.getByLabel('Font size').selectOption('4')
  await expect(first.locator('.editor font').first()).toHaveCSS(
    'font-family',
    'Georgia',
  )
  await first.locator('.editor').press('Control+End')
  await first.getByText('Signature', { exact: true }).click()
  await expect(first.locator('.editor')).toContainText('Kind regards')
  await expect(second.locator('.editor')).toBeEmpty()
  await expect(second.getByText('AI Assist')).toBeDisabled()
  await expect(second.locator('.compose header')).toHaveCount(0)
  await expect(second).toHaveURL(/compose\.html$/)
  await expect(page.getByTitle('Layout')).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Settings' })).toBeDisabled()
  await first.getByText('Save draft').click()
  await Promise.all([
    second.waitForEvent('close'),
    second.getByText('Discard').click({ noWaitAfter: true }),
  ])
  await page.locator('aside').getByText('Drafts').first().click()
  await expect(page.locator('.row')).toHaveCount(1)
  await expect(page.locator('.body')).toContainText('Status')
})

test('empty folder message is centered in the available list area', async ({
  page,
}) => {
  await page.locator('aside').getByText('Drafts').first().click()
  const empty = page.getByText('No messages here')
  await expect(empty).toBeVisible()
  const list = await page.locator('.rows').boundingBox()
  const label = await empty.boundingBox()
  for (const [axis, size] of [
    ['x', 'width'],
    ['y', 'height'],
  ]) {
    expect(
      Math.abs(label[axis] + label[size] / 2 - list[axis] - list[size] / 2),
    ).toBeLessThan(1)
  }
  await page.screenshot({ path: 'test-results/empty-folder.png' })
})
test('dark surfaces persist and visible messages are read after a delay', async ({
  page,
}) => {
  await page.getByTitle('Use dark theme').click()
  await page.reload()
  await expect(page.getByTitle('Use light theme')).toBeVisible()
  const surfaces = await page
    .locator('aside, .messages, article, .tools')
    .evaluateAll((nodes) =>
      nodes.map((node) => getComputedStyle(node).backgroundColor),
    )
  expect(new Set(surfaces).size).toBe(4)
  const dots = page.locator('.row .dot')
  const before = await dots.count()
  await page.waitForTimeout(1000)
  await expect(dots).toHaveCount(before)
  await expect(dots).toHaveCount(before - 1, { timeout: 4000 })
  await page.locator('.row.selected').click({ button: 'right' })
  await page.getByText('Mark as unread', { exact: true }).click()
  await expect(dots).toHaveCount(before)
  await page.reload()
  await expect(dots).toHaveCount(before)
})
