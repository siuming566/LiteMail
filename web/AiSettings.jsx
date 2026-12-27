import React, { useEffect, useRef, useState } from 'react'
import { Sparkles, X } from 'lucide-react'
import AiProvidersPanel from './AiProvidersPanel'
import AiExecutionSettings from './AiExecutionSettings'
import { loadAiState, savePreferences, useAiCatalog } from './aiState'
import './ai-settings.css'

const fallback = { id: '', name: 'Codex default', efforts: ['low'] }

export function defaults() {
  const state = loadAiState()
  const composer = state.surfaces.composer.selection
  return {
    model: composer?.familyId || composer?.legacyModel || '',
    effort: composer?.effort || 'low',
    include: state.preferences.includeConversation !== false,
    persistHistory: state.preferences.persistHistory !== false,
    rememberModel: state.preferences.rememberModel !== false,
  }
}

export function useModels(service, enabled) {
  const [models, setModels] = useState(null)
  const [updates, refresh] = useState(0)
  useEffect(() => {
    if (!enabled) return
    const reload = () => refresh((n) => n + 1)
    window.addEventListener('ai-profiles-changed', reload)
    window.addEventListener('ai-catalog-changed', reload)
    return () => {
      window.removeEventListener('ai-profiles-changed', reload)
      window.removeEventListener('ai-catalog-changed', reload)
    }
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
    models?.find((m) => m.id === options?.model) ??
    (options?.model?.startsWith('profile:')
      ? { id: options.model, efforts: ['default'] }
      : fallback)
  return {
    model: model.id,
    effort: model.efforts.includes(options?.effort)
      ? options.effort
      : model.efforts[0],
    include: options?.include ?? true,
    persistHistory: options?.persistHistory ?? true,
  }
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
  const effText = effort ? ` · ${effort}` : ''
  return (
    <button
      type="button"
      aria-haspopup="dialog"
      onClick={onClick}
      className="ai-last"
      title={[
        'Open AI Assist settings',
        model + effText,
        ...breakdown(usage),
      ].join('\n')}
    >
      <Sparkles />{' '}
      <span>
        {model}
        {effText} ·{' '}
      </span>
      {format(total(usage))} tokens
    </button>
  )
}

function UsageSummary({ service }) {
  const [open, setOpen] = useState(false)
  const [rows, setRows] = useState(null)
  useEffect(() => {
    if (!open || rows !== null) return
    const controller = new AbortController()
    service
      .api('ai/usage', { signal: controller.signal })
      .then((data) => setRows(Array.isArray(data) ? data : false))
      .catch(() => {
        if (!controller.signal.aborted) setRows(false)
      })
    return () => controller.abort()
  }, [service, open, rows])

  let body
  if (!rows) {
    body = <small>{rows === null ? 'Loading usage…' : 'Usage unavailable'}</small>
  } else if (!rows.length) {
    body = <small>No AI Assist token usage recorded yet.</small>
  } else {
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
    body = (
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

  return (
    <details
      className="ai-settings-collapsible"
      open={open}
      onToggle={(e) => setOpen(e.currentTarget.open)}
    >
      <summary>Usage</summary>
      {body}
    </details>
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
  const [prefs, setPrefs] = useState(() => loadAiState().preferences)
  const { catalog, loading, reload, refreshAll } = useAiCatalog(service, true)

  function handleSave(e) {
    e.preventDefault()
    const saved = savePreferences(prefs)
    close({
      include: saved.preferences.includeConversation,
      persistHistory: saved.preferences.persistHistory,
      rememberModel: saved.preferences.rememberModel,
    })
  }

  return (
    <>
      <AiProvidersPanel
        service={service}
        catalog={catalog}
        loadingCatalog={loading}
        onCatalogChanged={() => {
          reload()
          window.dispatchEvent(new Event('ai-profiles-changed'))
        }}
        onRefreshAll={refreshAll}
      />

      <form onSubmit={handleSave}>
        <section className="ai-preferences-section" aria-label="AI Assist preferences">
          <h3>Preferences</h3>
          <label>
            <input
              type="checkbox"
              checked={prefs.rememberModel}
              onChange={(e) =>
                setPrefs((prev) => ({ ...prev, rememberModel: e.target.checked }))
              }
            />
            Remember last model and effort
          </label>
          <label>
            <input
              type="checkbox"
              checked={prefs.includeConversation}
              onChange={(e) =>
                setPrefs((prev) => ({
                  ...prev,
                  includeConversation: e.target.checked,
                }))
              }
            />
            Include conversation in replies
          </label>
          <label>
            <input
              type="checkbox"
              checked={prefs.persistHistory}
              onChange={(e) =>
                setPrefs((prev) => ({ ...prev, persistHistory: e.target.checked }))
              }
            />
            Save chat history locally
          </label>
          <small>
            The selected provider receives draft fields including Bcc, matching
            contacts and any included conversation. In mailbox AI Assist, the
            provider receives your instruction, context metadata, and content
            retrieved by tools during that task.
          </small>
        </section>

        <AiExecutionSettings service={service} />
        <UsageSummary service={service} />

        <div className="ai-settings-footer">
          <button type="button" onClick={() => close()}>
            Cancel
          </button>
          <button type="submit" className="ai-primary">
            Save
          </button>
        </div>
      </form>
    </>
  )
}
