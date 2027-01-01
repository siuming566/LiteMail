import { test } from '@playwright/test'
import assert from 'node:assert/strict'
test('sidebar reordering persists and messages move only within their account', async ({
  page: p,
}) => {
  await p.goto('/')
  await p.locator('.row').first().waitFor()
  for (const n of ['C', 'B', 'A']) {
    p.once('dialog', (d) => d.accept(n))
    await p.locator('.sub').getByText('New folder').first().click()
  }
  const rows = p.locator('.sub button[draggable=true]')
  async function check(s) {
    await rows.first().waitFor()
    assert.equal((await rows.allTextContents()).join(''), s)
  }
  await check('ABC')
  await rows.first().dragTo(rows.last(), { targetPosition: { x: 45, y: 22 } })
  await check('BCA')
  await rows.last().dragTo(rows.nth(1), { targetPosition: { x: 45, y: 3 } })
  await check('BAC')
  await p.reload()
  await check('BAC')
  const heads = p.locator('.account > .section')
  const before = await heads.allTextContents()
  await heads.first().dragTo(heads.nth(2), { targetPosition: { x: 40, y: 26 } })
  const expected = [before[1], before[2], before[0], ...before.slice(3)]
  assert.deepEqual(await heads.allTextContents(), expected)
  assert.equal(await heads.nth(2).getAttribute('aria-expanded'), 'true')
  await p.reload()
  await heads.first().waitFor()
  assert.deepEqual(await heads.allTextContents(), expected)
  await heads.nth(2).dragTo(heads.first(), { targetPosition: { x: 40, y: 2 } })
  assert.deepEqual(await heads.allTextContents(), before)
  const folder = (n) =>
    p
      .locator('.account')
      .first()
      .locator('.sub button')
      .filter({ has: p.getByText(n, { exact: true }) })
  await folder('Inbox').click()
  const msgs = p.locator('.row')
  const n = await msgs.count()
  assert(n >= 3)
  await heads.nth(1).click()
  await msgs
    .first()
    .dragTo(p.locator('.account').nth(1).getByText('Archive', { exact: true }))
  assert.equal(await msgs.count(), n)
  await msgs.first().dragTo(folder('Sent'))
  assert.equal(await msgs.count(), n)
  await msgs.first().dragTo(folder('A'))
  assert.equal(await msgs.count(), n - 1)
  await msgs.first().click({ modifiers: ['Control'] })
  await msgs.nth(1).click({ modifiers: ['Control'] })
  await msgs.first().dragTo(folder('Archive'))
  assert.equal(await msgs.count(), n - 3)
  await folder('Archive').click()
  assert.equal(await msgs.count(), 2)
  await folder('A').click()
  assert.equal(await msgs.count(), 1)
})
