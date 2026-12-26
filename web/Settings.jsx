import ServerFields, { readServers } from './ServerFields'
import React, { useEffect, useState, useRef } from 'react'
import { AiForm, CloseSettings } from './AiSettings'

const tabs = ['Accounts', 'Outgoing mail', 'AI Assist']
const statuses = {
  queued: 'Queued',
  submitting: 'Submitting',
  'sent-copy-pending': 'Sent copy pending',
  accepted: 'Accepted',
  failed: 'Failed',
  uncertain: 'Uncertain',
}

export default function Settings({ service, model, close, test }) {
  const dialog = useRef()
  const [tab, setTab] = useState(0)
  const [loadedAi, loadAi] = useState(false)
  function activate(index) {
    if (index === 2) loadAi(true)
    setTab(index)
  }
  function navigate(e) {
    const next = {
      ArrowRight: (tab + 1) % tabs.length,
      ArrowLeft: (tab + tabs.length - 1) % tabs.length,
      Home: 0,
      End: tabs.length - 1,
    }[e.key]
    if (next === undefined) return
    e.preventDefault()
    activate(next)
    e.currentTarget.children[next].focus()
  }
  const [id, select] = useState(model.records[0]?.id || '')
  const [provider, choose] = useState('gmail')
  const [busy, wait] = useState(false)
  const [error, report] = useState('')
  const [filter, setFilter] = useState('')
  const [removing, setRemoving] = useState(false)
  const [deliveryError, setDeliveryError] = useState('')
  const rows = model.outbox.filter((item) => !filter || item.state === filter)
  async function remove(item) {
    const message = !item
      ? 'Clear all accepted outgoing records? Messages in Sent will stay intact.'
      : (item.state === 'uncertain'
          ? 'Delivery is uncertain. Check Sent before resolving. '
          : '') +
        'Remove this local outgoing message and its attachments? This will not resend it.'
    if (!window.confirm(message)) return
    setRemoving(true)
    setDeliveryError('')
    try {
      await service.api(
        'outbox/' + (item ? item.id + '?state=' + item.state : 'completed'),
        { method: 'DELETE' },
      )
    } catch (e) {
      setDeliveryError(e.message)
    } finally {
      model.refresh()
      setRemoving(false)
    }
  }
  const account = model.records.find((a) => a.id === id)
  const microsoft = !test && (account?.provider || provider) === 'microsoft'
  const pending = useRef(null)
  useEffect(() => () => pending.current?.abort(), [])
  useEffect(() => {
    dialog.current.showModal()
  }, [])
  async function submit(e) {
    e.preventDefault()
    const form = e.currentTarget
    const action = e.nativeEvent.submitter?.value
    const oauth = action === 'google' || action === 'microsoft'
    if (
      oauth &&
      (!form.email.value || !form.elements.namedItem('name').value.trim())
    ) {
      report('Enter your email address and sender name first.')
      return
    }
    const data = Object.fromEntries(new FormData(form))
    if (form.secret) form.secret.value = ''
    if (form.smtpPassword) form.smtpPassword.value = ''
    wait(true)
    try {
      pending.current = new AbortController()
      await service.api(oauth ? 'accounts/' + action : 'accounts', {
        signal: pending.current.signal,
        method: 'POST',
        body: {
          id: account?.id,
          name: data.name.trim(),
          email: account?.email || data.email.trim(),
          provider: account?.provider || data.provider,
          secret: oauth || microsoft ? '' : data.secret,
          ...(data.incomingHost !== undefined ? readServers(data) : {}),
          enabled: !!data.enabled,
          days: Number(data.days),
          bodyDays: Number(data.bodyDays),
        },
      })
      model.refresh()
      close()
    } catch (e) {
      report(e.message || 'Account could not be saved')
      wait(false)
    }
  }
  return (
    <dialog
      ref={dialog}
      className="settings mailbox-settings"
      onClose={close}
      aria-label="Settings"
    >
      <CloseSettings label="Close mailbox settings" close={close} />
      <h2>Settings</h2>
      <div role="tablist" aria-label="Settings" onKeyDown={navigate}>
        {tabs.map((name, i) => (
          <button
            key={name}
            role="tab"
            id={'settings-tab-' + i}
            aria-controls={'settings-panel-' + i}
            aria-selected={tab === i}
            tabIndex={tab === i ? 0 : -1}
            disabled={busy}
            onClick={() => activate(i)}
          >
            {name}
          </button>
        ))}
      </div>
      <div
        role="tabpanel"
        id="settings-panel-0"
        aria-labelledby="settings-tab-0"
        hidden={tab !== 0}
      >
        <div className="choices">
          {model.records.map((a) => (
            <button
              key={a.id}
              disabled={busy}
              className={a.id === id ? 'selected' : ''}
              onClick={() => {
                select(a.id)
                report('')
              }}
            >
              {a.email} · {a.enabled ? a.status : 'Disconnected'}
            </button>
          ))}
          <button
            disabled={busy}
            onClick={() => {
              select('')
              report('')
            }}
          >
            + Add account
          </button>
        </div>
        <form key={id} onSubmit={submit} autoComplete="off">
          <label>
            Provider
            <select
              name="provider"
              value={test ? 'test' : account?.provider || provider}
              onChange={(event) => choose(event.target.value)}
              disabled={!!account}
            >
              <option value="gmail">Gmail / Google Workspace</option>
              {!test && (
                <option value="microsoft">Microsoft 365 / Outlook.com</option>
              )}
              <option value="yahoo">Yahoo Mail</option>
              {!test && <option value="imap">Other IMAP / SMTP</option>}
              {test && <option value="test">Local test server</option>}
            </select>
          </label>
          <label>
            Email
            <input
              name="email"
              type="email"
              required
              defaultValue={account?.email}
              disabled={!!account}
            />
          </label>
          <label>
            Sender name
            <input
              name="name"
              defaultValue={account?.configured ? account.name : ''}
              required
            />
          </label>
          {!test && (account?.provider || provider) === 'gmail' && (
            <button
              className="primary"
              disabled={busy}
              formNoValidate
              type="submit"
              value="google"
            >
              {busy ? 'Connecting…' : 'Sign in with Google'}
            </button>
          )}
          {microsoft ? (
            <>
              <small>
                Use your Microsoft sign-in address. Sign in on the Windows
                computer running LiteMail. IMAP and authenticated SMTP must be
                allowed.
              </small>
              <button
                type="submit"
                className="primary"
                value="microsoft"
                disabled={busy}
              >
                {busy
                  ? 'Connecting…'
                  : account
                    ? 'Reconnect Microsoft'
                    : 'Sign in with Microsoft'}
              </button>
            </>
          ) : (
            <>
              <label>
                {(account?.provider || provider) === 'imap'
                  ? 'Incoming password'
                  : 'App password'}
                <input
                  key={account?.provider || provider}
                  name="secret"
                  type="password"
                  required={!account?.configured}
                  autoComplete="off"
                  placeholder={
                    account?.oauth
                      ? 'Leave blank to keep Google sign-in'
                      : account?.configured
                        ? 'Leave blank to keep the current credential'
                        : ''
                  }
                />
              </label>
              {!test && (account?.provider || provider) === 'imap' ? (
                <ServerFields servers={account?.servers} />
              ) : (
                <small>
                  For password setup, use a provider-issued app password. Never
                  enter your regular sign-in password.
                </small>
              )}
            </>
          )}
          <div className="policy">
            <label>
              Header days
              <input
                type="number"
                name="days"
                min="1"
                defaultValue={account?.days ?? 365}
                required
              />
            </label>
            <label>
              Body days
              <input
                type="number"
                name="bodyDays"
                min="0"
                defaultValue={account?.bodyDays ?? 90}
                required
              />
            </label>
          </div>
          <label>
            <input
              type="checkbox"
              name="enabled"
              defaultChecked={!account?.configured || account.enabled}
            />{' '}
            Connect and synchronise
          </label>
          {error && <span role="alert">{error}</span>}
          <div className="policy">
            <button type="button" onClick={close}>
              Cancel
            </button>
            {(!microsoft || account) && (
              <button disabled={busy} className="primary push">
                Save account
              </button>
            )}
          </div>
        </form>
      </div>
      <div
        role="tabpanel"
        id="settings-panel-1"
        aria-labelledby="settings-tab-1"
        hidden={tab !== 1}
        tabIndex={0}
      >
        <div className="delivery-tools">
          <select
            aria-label="Filter outgoing mail"
            value={filter}
            onChange={(e) => setFilter(e.target.value)}
          >
            <option value="">All statuses</option>
            {Object.entries(statuses).map(([value, label]) => (
              <option key={value} value={value}>
                {label}
              </option>
            ))}
          </select>
          <button
            disabled={
              removing ||
              !model.outbox.some((item) => item.state === 'accepted')
            }
            onClick={() => remove()}
          >
            Clear completed
          </button>
        </div>
        <small>
          Only the latest 100 accepted messages from the past 7 days are shown.
          Unresolved messages stay listed.
        </small>
        {deliveryError && <p role="alert">{deliveryError}</p>}
        {rows.length ? (
          <table className="delivery-list">
            <thead>
              <tr>
                <th>Subject</th>
                <th>Status</th>
              </tr>
            </thead>
            <tbody>
              {rows.map((item) => (
                <tr key={item.id}>
                  <td>
                    {item.subject || '(No subject)'}
                    <small>
                      {model.records.find((a) => a.id === item.account)?.email}
                      {item.updated &&
                        ' · ' + new Date(item.updated).toLocaleString()}
                    </small>
                  </td>
                  <td>
                    <span data-state={item.state}>
                      {statuses[item.state] || item.state}
                    </span>
                    {['failed', 'uncertain'].includes(item.state) && (
                      <button disabled={removing} onClick={() => remove(item)}>
                        {item.state === 'failed' ? 'Dismiss' : 'Resolve'}
                      </button>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        ) : (
          <p>
            {filter
              ? 'No messages with this status.'
              : 'No outgoing messages yet.'}
          </p>
        )}
      </div>
      <div
        role="tabpanel"
        id="settings-panel-2"
        aria-labelledby="settings-tab-2"
        hidden={tab !== 2}
      >
        {loadedAi && <AiForm service={service} close={close} />}
      </div>
    </dialog>
  )
}
