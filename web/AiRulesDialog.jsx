import React, { useEffect, useRef, useState } from 'react'
import { Bot, Plus, X, Mail, Clock, Send } from 'lucide-react'
import AiModelPicker from './AiModelPicker'
import { formatEffort, loadSurfaceState, resolveSurfaceSelection, useAiCatalog } from './aiState'
import './ai-rules.css'

function newRule(accounts) {
  const model = loadSurfaceState('automation').selection
  const connected = accounts.filter(a => a.enabled)
  return {
    id: '', version: 0, name: '', text: '', enabled: true,
    accounts: connected.length === 1 ? [connected[0].id] : [],
    timezone: Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC',
    connectionId: model?.connectionId || '', familyId: model?.familyId || '',
    effort: model?.effort || '',
  }
}

const tools = {
  flag: 'Flag', markRead: 'Mark read', markUnread: 'Mark unread',
  move: 'Move', createFolder: 'Create folder', report: 'Publish report',
  search: 'Search Inbox', read: 'Read messages', warn: 'Warn before sending',
}

function scheduleTitle(hook) {
  if (hook.scheduleLabel) return hook.scheduleLabel
  if (!hook.frequency || !hook.time) return 'Scheduled task'
  return (hook.frequency === 'daily' ? 'Every day' : 'Weekdays') + ' at ' + hook.time
}

function Review({ rule, accounts, model, back, confirm, busy, error }) {
  const dialog = useRef(null)
  useEffect(() => { dialog.current.showModal() }, [])
  return (
    <dialog ref={dialog} className="auto-review" aria-label="Review automation"
      onCancel={e => { e.preventDefault(); if (!busy) back() }}>
      <h2>Review automation</h2>
      <p><strong>{rule.name}</strong></p>
      <p>{accounts.filter(a => rule.accounts.includes(a.id)).map(a => a.email).join(', ')}</p>
      {rule.hooks.map((hook, i) => {
        const schedule = hook.event === 'schedule'
        const Icon = schedule ? Clock : hook.event === 'arrival' ? Mail : Send
        return <section key={i}>
          <Icon />
          <div>
            <strong>{schedule
              ? scheduleTitle(hook)
              : hook.event === 'arrival' ? 'When mail arrives' : 'Before sending'}</strong>
            {schedule && hook.nextUtc && (
              <p className="auto-next">
                {rule.enabled ? 'Next run' : 'Next run if enabled'} · {' '}
                <time dateTime={new Date(hook.nextUtc).toISOString()}>
                  {new Date(hook.nextUtc).toLocaleString(undefined, {
                    timeZone: rule.timezone, dateStyle: 'full', timeStyle: 'short',
                  })}
                </time> · {rule.timezone}
              </p>
            )}
            <p>{hook.instruction}</p>
            <small>{hook.tools.map(t => tools[t]).join(' · ')}
              {hook.folders?.length > 0 && ' → ' + hook.folders.join(', ')}</small>
          </div>
        </section>
      })}
      {rule.skipReport && <p>Only warnings and errors will appear in AI Activities for this rule.</p>}
      <p className="auto-note">{model}{rule.effort && rule.effort !== 'default' ? ' (' + formatEffort(rule.effort) + ')' : ''} will be used for this task.</p>
      {error && <p role="alert">{error}</p>}
      <footer>
        <button disabled={busy} onClick={back}>Edit again</button>
        <button disabled={busy} className="primary" onClick={confirm}>Confirm</button>
      </footer>
    </dialog>
  )
}

export default function AiRulesDialog({ service, accounts, onClose, onManageProviders, proposal }) {
  const dialog = useRef(null)
  const { catalog, loading, refreshAll, addManualModel } = useAiCatalog(service)
  const [rules, setRules] = useState([])
  const [draft, setDraft] = useState(() => newRule(accounts))
  const [original, setOriginal] = useState(draft)
  const dirty = ['name', 'text', 'connectionId', 'familyId', 'effort'].some(
    key => (draft[key] ?? '') !== (original[key] ?? ''),
  ) || !!draft.skipReport !== !!original.skipReport || draft.accounts.length !== original.accounts.length ||
    draft.accounts.some(id => !original.accounts.includes(id))
  const [busy, setBusy] = useState('Loading…')
  const [error, setError] = useState('')
  const [review, setReview] = useState(null)
  const preferences = loadSurfaceState('automation')
  const resolved = resolveSurfaceSelection(catalog, {
    ...preferences, selection: draft.connectionId ? draft : null,
  }, 'automation')

  useEffect(() => {
    const root = dialog.current
    root.showModal()
    const controller = new AbortController()
    service.api('automation/sets', { signal: controller.signal }).then(items => {
      setRules(items)
      if (proposal?.id === '' && proposal.version === 0) {
        setDraft(current => ({
          ...current, name: proposal.name, text: proposal.text,
          accounts: proposal.accounts.length ? proposal.accounts : current.accounts,
        }))
        return
      }
      const target = proposal && items.find(item => item.id === proposal.id)
      const saved = target || items[0]
      if (saved) {
        setDraft(saved)
        setOriginal(saved)
      }
      if (proposal) {
        if (target?.version !== proposal.version) {
          setError('This proposal is out of date. Ask AI Assist to read the rule again.')
          return
        }
        setDraft({ ...target, ...proposal })
      }
    }).catch(e => { if (!controller.signal.aborted) setError(e.message) })
      .finally(() => { if (!controller.signal.aborted) setBusy('') })
    return () => { controller.abort(); root.close() }
  }, [service, proposal])

  function select(rule) {
    const next = rule || newRule(accounts)
    setDraft(next)
    setOriginal(next)
    setReview(null)
    setError('')
  }
  function edit(patch) {
    setDraft({ ...draft, ...patch })
    setError('')
  }
  function canLeave() {
    return !busy && (!dirty || window.confirm('Discard your unsaved changes?'))
  }
  function close() {
    if (canLeave()) onClose()
  }
  async function post(path, body, label, apply) {
    if (busy) return
    setBusy(label)
    setError('')
    try { apply(await service.api('automation/' + path, { method: 'POST', body })) }
    catch (e) { setError(e.message) }
    finally { setBusy('') }
  }
  function toggle(rule) {
    if (!rule.id) {
      edit({ enabled: !draft.enabled })
      return
    }
    post('toggle', { id: rule.id, version: rule.version, enabled: !rule.enabled }, 'Updating…', items => {
      setRules(items)
      if (rule.id === draft.id) {
        const updated = items.find(item => item.id === rule.id)
        setDraft(current => ({ ...current, enabled: updated.enabled, version: updated.version }))
      }
    })
  }
  function save() {
    if (resolved.status !== 'ready') return setError(resolved.reason || 'Choose a model.')
    if (!draft.accounts.length || !draft.text.trim()) return setError('Select a mailbox and enter instructions.')
    const { connectionId, familyId, effort } = resolved.selection
    post('review', { ...draft, connectionId, familyId, effort }, 'Reviewing instructions…', setReview)
  }
  function confirm() {
    post('confirm/' + review.token, {}, 'Saving…', items => {
      setRules(items)
      select(items.find(r => r.id === review.rule.id))
    })
  }
  function remove() {
    if (!window.confirm('Delete this rule set?')) return
    post('delete', { id: draft.id, version: draft.version }, 'Deleting…', items => {
      setRules(items)
      select(items[0])
    })
  }
  const list = draft.id ? rules : [...rules, draft]
  return (
    <dialog ref={dialog} className="ai-rules-dialog" aria-label="Automation"
      onCancel={e => { e.preventDefault(); close() }}>
      <div className="ai-rules-header">
        <Bot className="auto-bot" /><h2>Automation</h2>
        <button disabled={!!busy} aria-label="Close automation" onClick={close}><X /></button>
      </div>
      <div className="auto-layout">
        <div className="auto-sets">
          <strong>Rule sets</strong>
          <div className="auto-list">
            {list.map(item => {
              const selected = item.id === draft.id
              const rule = selected ? draft : item
              const name = rule.name || 'New rule set'
              return <div key={rule.id} className={selected ? 'selected' : ''}>
                <button disabled={!!busy} title={name}
                  onClick={() => { if (!selected && canLeave()) select(rule) }}><span>{name}</span></button>
                <button role="switch" aria-checked={rule.enabled} disabled={!!busy}
                  aria-label={(rule.enabled ? 'Pause ' : 'Enable ') + name}
                  title={rule.enabled ? 'Pause' : 'Enable'} onClick={() => toggle(rule)} />
              </div>
            })}
          </div>
          <button disabled={!!busy} onClick={() => { if (canLeave()) select() }}><Plus />New rule set</button>
        </div>
        <div className="auto-edit">
          <input className="auto-name" aria-label="Rule set name" disabled={!!busy} value={draft.name}
            placeholder="Name (optional)" onChange={e => edit({ name: e.target.value })} />
          {draft.id && proposal?.id === draft.id && proposal.version === original.version && dirty &&
            <details><summary>Proposed by AI Assist · View saved instructions</summary>
              <p style={{ whiteSpace: 'pre-wrap', maxHeight: '7em', overflow: 'auto' }}>{original.text}</p>
            </details>}
          <strong>Applies to</strong>
          <div className="auto-accounts">
            {accounts.map(a => <label key={a.id}>
              <input type="checkbox" checked={draft.accounts.includes(a.id)}
                disabled={!!busy || (!a.enabled && !draft.accounts.includes(a.id))}
                onChange={e => edit({ accounts: e.target.checked ? [...draft.accounts, a.id] :
                  draft.accounts.filter(id => id !== a.id) })} />
              {a.email}{!a.enabled && ' (disconnected)'}
            </label>)}
          </div>
          <div className="auto-text">
            <textarea aria-label="Instructions" disabled={!!busy} maxLength={12000} value={draft.text}
              placeholder="Describe what you want to happen when mail arrives, on a schedule or before sending."
              onChange={e => edit({ text: e.target.value })} />
            <div className="auto-options">
              <label title="Skip routine reports but keep warnings and errors in AI Activities">
                <input type="checkbox" disabled={!!busy} checked={!!draft.skipReport}
                  onChange={e => edit({ skipReport: e.target.checked })} />
                Skip report
              </label>
              <AiModelPicker surface="automation" label="Automation model" catalog={catalog} loading={loading}
                disabled={!!busy} resolved={resolved} recents={preferences.recents}
                effortByModel={preferences.effortByModel}
                onSelect={({ connectionId, familyId, effort }) => edit({ connectionId, familyId, effort })}
                onEffortChange={effort => edit({ effort })}
                onRetry={refreshAll} onAddManualModel={addManualModel}
                onManageProviders={() => { if (canLeave()) onManageProviders() }} />
            </div>
          </div>
          <div className="auto-note" role="status">{busy || error || (draft.id && !draft.hooks?.length
            ? <button disabled={!!busy} onClick={save}>Review previous instructions</button>
            : 'Save sends your instructions to the selected model for review.')}</div>
          <footer>
            {draft.id && <button disabled={!!busy} className="auto-delete" onClick={remove}>Delete</button>}
            {dirty ? (
              <>
                <button disabled={!!busy} onClick={close}>Cancel</button>
                <button disabled={!!busy} className="primary" onClick={save}>Save</button>
              </>
            ) : (
              <button disabled={!!busy} className="primary" onClick={close}>Close</button>
            )}
          </footer>
        </div>
      </div>
      {review && <Review rule={review.rule} accounts={accounts}
        model={resolved.selection?.displayName || draft.familyId} busy={!!busy} error={error}
        back={() => { setReview(null); setError('') }} confirm={confirm} />}
    </dialog>
  )
}
