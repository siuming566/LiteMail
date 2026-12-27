import AiProfiles from './AiProfiles'
import AiExecutionSettings from './AiExecutionSettings'
import React, { useEffect, useRef, useState } from 'react'
import { Sparkles, X } from 'lucide-react'

const storageKey = 'aiDefaults'
const fallback = { id: '', name: 'Codex default', efforts: ['low'] }
export function defaults() {
  const saved = localStorage.getItem(storageKey)
  if (saved) {
    try {
      return JSON.parse(saved) ?? {}
    } catch {}
  }
  return {
    model: 'gpt-6.1-terra',
    effort: 'low',
    include: true,
    persistHistory: true,
  }
}

export function useModels(service, enabled) {
  const [models, setModels] = useState(null)
  const [updates, refresh] = useState(0)
  useEffect(() => {
    if (!enabled) return
    const reload = () => refresh((n) => n + 1)
    window.addEventListener('ai-profiles-changed', reload)
    return () => window.removeEventListener('ai-profiles-changed', reload)
  }, [enabled])
  useEffect(() => {
    if (!enabled) return
    const controller = new AbortController()
    service
      .api('ai/models', { signal: controller.signal })
      .then((list) => {
        if (!controller.signal.aborted)
          setModels(Array.isArray(list) ? list : [])
      })
      .catch(() => {
        if (!controller.signal.aborted) setModels([])
      })
    return () => controller.abort()
  }, [service, enabled, updates])
  return models
}

export function resolveOptions(models, options) {
  const model =
    models?.find((m) => m.id === options.model) ??
    (options.model?.startsWith('profile:')
      ? { id: options.model, efforts: ['default'] }
      : fallback)
  return {
    model: model.id,
    effort: model.efforts.includes(options.effort)
      ? options.effort
      : model.efforts[0],
    include: options.include ?? true,
    persistHistory: options.persistHistory ?? true,
  }
}
export function ModelFields({
  models,
  value,
  onChange,
  disabled,
  defaultsMode = false,
}) {
  const choices = [fallback, ...(models || [])]
  const current = resolveOptions(models, value)
  const selected = choices.find((m) => m.id === current.model)
  if (!selected)
    choices.push({
      id: current.model,
      name: 'Unavailable profile',
      efforts: ['default'],
    })
  const prefix = defaultsMode ? 'Default ' : ''
  return (
    <>
      <label>
        {defaultsMode && 'Default model'}
        <select
          aria-label={prefix + 'Model'}
          disabled={disabled || !models}
          value={current.model}
          onChange={(e) =>
            onChange(
              resolveOptions(models, { ...current, model: e.target.value }),
            )
          }
        >
          {choices.map((m) => (
            <option key={m.id} value={m.id}>
              {models ? m.name : 'Loading models…'}
            </option>
          ))}
        </select>
      </label>
      <label>
        {defaultsMode && 'Default reasoning effort'}
        <select
          aria-label={prefix + 'Reasoning effort'}
          value={current.effort}
          disabled={disabled || !models}
          onChange={(e) => onChange({ ...current, effort: e.target.value })}
        >
          {(selected?.efforts || ['default']).map((level) => (
            <option value={level} key={level}>
              {level === 'xhigh'
                ? 'Extra high'
                : level[0].toUpperCase() + level.slice(1)}
              {!defaultsMode && ' effort'}
            </option>
          ))}
        </select>
      </label>
      {models?.length === 0 && (
        <small>
          Model list unavailable. Using the CLI default with low effort.
        </small>
      )}
    </>
  )
}

const format = (n) => n.toLocaleString('en-GB')
const total = (usage) => usage.input + usage.output
function breakdown(u) {
  return [
    'Input · ' + format(u.input) + ' (' + format(u.cached) + ' cached)',
    'Output · ' + format(u.output) + ' (' + format(u.reasoning) + ' reasoning)',
  ]
}

export function CloseSettings({ label, close }) {
  return (
    <button
      type="button"
      className="settings-close"
      aria-label={label}
      title="Cancel"
      onClick={() => close()}
    >
      <X size={17} />
    </button>
  )
}

export function LastUsage({ request, onClick }) {
  if (!request) return null
  const { usage, model, effort } = request
  if (!usage) return <span>AI usage unavailable</span>
  return (
    <button
      type="button"
      aria-haspopup="dialog"
      onClick={onClick}
      className="ai-last"
      title={[
        'Open AI Assist settings',
        model + ' · ' + effort,
        ...breakdown(usage),
      ].join('\n')}
    >
      <Sparkles />{' '}
      <span>
        {model} · {effort} ·{' '}
      </span>
      {format(total(usage))} tokens
    </button>
  )
}

function UsageSummary({ service }) {
  const [rows, setRows] = useState(null)
  useEffect(() => {
    const controller = new AbortController()
    service
      .api('ai/usage', { signal: controller.signal })
      .then((data) => setRows(Array.isArray(data) ? data : false))
      .catch(() => {
        if (!controller.signal.aborted) setRows(false)
      })
    return () => controller.abort()
  }, [service])
  if (!rows)
    return (
      <small>{rows === null ? 'Loading usage…' : 'Usage unavailable'}</small>
    )
  if (!rows.length) return <small>No AI Assist token usage recorded yet.</small>
  const totals = {
    input: 0,
    output: 0,
    cached: 0,
    reasoning: 0,
    today: 0,
    requests: 0,
  }
  for (const row of rows)
    for (const field of Object.keys(totals)) totals[field] += row[field]
  const since = rows.map((r) => r.since).sort()[0]
  return (
    <section className="ai-usage" aria-label="AI Assist usage">
      <div>
        <b>LiteMail usage</b>
        <small>Since {since}</small>
      </div>
      <div>
        <span>Today</span>
        <b>{format(totals.today)} tokens</b>
      </div>
      <div>
        <span>
          All time · {format(totals.requests)}{' '}
          {totals.requests === 1 ? 'request' : 'requests'}
        </span>
        <b>{format(total(totals))} tokens</b>
      </div>
      {breakdown(totals).map((line) => (
        <small key={line}>{line}</small>
      ))}
      <details>
        <summary>By model</summary>
        {rows.map((row) => (
          <div key={row.model} title={breakdown(row).join('\n')}>
            <span>{row.model}</span>
            <span>{format(total(row))} tokens</span>
          </div>
        ))}
      </details>
    </section>
  )
}

export function AiSettings({ service, close }) {
  const dialog = useRef()
  useEffect(() => {
    dialog.current.showModal()
  }, [])
  return (
    <dialog
      className="settings ai-settings"
      ref={dialog}
      aria-label="AI Assist settings"
      onCancel={() => close()}
      onKeyDown={(e) => e.stopPropagation()}
    >
      <CloseSettings label="Close AI Assist settings" close={close} />
      <h2>
        <Sparkles size={18} /> AI Assist
      </h2>
      <AiForm service={service} close={close} />
    </dialog>
  )
}

export function AiForm({ service, close }) {
  const [value, setValue] = useState(defaults)
  const models = useModels(service, true)
  function save(e) {
    e.preventDefault()
    const next = resolveOptions(models, value)
    localStorage.setItem(storageKey, JSON.stringify(next))
    window.dispatchEvent(new Event('ai-defaults-changed'))
    close(next)
  }
  return (
    <>
      <AiProfiles
        service={service}
        changed={() => window.dispatchEvent(new Event('ai-profiles-changed'))}
      />
      <form onSubmit={save}>
        <ModelFields
          models={models}
          value={value}
          onChange={setValue}
          defaultsMode
        />
        <small>Override these defaults in mailbox chat or in the composer.</small>
        <label>
          <input
            type="checkbox"
            checked={value.include}
            onChange={(e) => setValue({ ...value, include: e.target.checked })}
          />{' '}
          Include conversation by default
        </label>
        <label>
          <input
            type="checkbox"
            checked={value.persistHistory !== false}
            onChange={(e) =>
              setValue({ ...value, persistHistory: e.target.checked })
            }
          />{' '}
          Save mailbox AI chat history locally
        </label>
        <small>
          The selected provider receives draft fields including Bcc, matching
          contacts and any included conversation. In mailbox AI Assist, the
          provider receives your instruction, context metadata, and content
          retrieved by tools during that task.
        </small>
        <AiExecutionSettings service={service} />
        <UsageSummary service={service} />
        <small>
          Enter for a new line · Ctrl+Enter to apply
          <br />
          Ctrl+Z to undo the entire edit
        </small>
        <div className="ai-actions">
          <button type="button" onClick={() => close()}>
            Cancel
          </button>
          <button className="ai-primary" disabled={!models}>
            Save defaults
          </button>
        </div>
      </form>
    </>
  )
}
