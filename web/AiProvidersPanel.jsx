import React, { useEffect, useState } from 'react'
import {
  Bot,
  Cloud,
  Cpu,
  Ellipsis,
  Plus,
  RefreshCw,
  Terminal,
} from 'lucide-react'
import { affectedSurfacesForConnection, providerLabel } from './aiState'
import './ai-settings.css'

const STATUS_LABELS = {
  ready: 'Ready',
  detected: 'Detected',
  refreshing: 'Refreshing…',
  disabled: 'Disabled',
  no_models: 'No models',
  unsupported: 'Manual IDs',
  offline: 'Offline',
  auth_required: 'Sign-in required',
  error: 'Error',
  unknown: 'Unverified',
  not_refreshed: 'Not refreshed',
}

const DEFAULT_ENDPOINTS = {
  compatible: 'https://api.openai.com/v1',
  anthropic: 'https://api.anthropic.com/v1',
  ollama: 'http://localhost:11434',
}

const CLI_KINDS = new Set(['codex', 'agy', 'claude'])

function ProviderIcon({ kind }) {
  return (
    <span className="ai-provider-icon" data-kind={kind} aria-hidden="true">
      {kind === 'codex' || kind === 'custom-cli' ? (
        <Terminal size={18} />
      ) : kind === 'agy' ? (
        <Cpu size={18} />
      ) : kind === 'ollama' ? (
        <Bot size={18} />
      ) : (
        <Cloud size={18} />
      )}
    </span>
  )
}

function defaultForm(kind = 'compatible') {
  return {
    id: null,
    kind,
    name: '',
    endpoint: CLI_KINDS.has(kind) ? '' : DEFAULT_ENDPOINTS[kind] || '',
    hasKey: false,
    keyAction: 'replace',
    key: '',
    enabled: true,
    builtIn: CLI_KINDS.has(kind),
  }
}

export default function AiProvidersPanel({
  service,
  catalog,
  loadingCatalog,
  onCatalogChanged,
  onRefreshAll,
}) {
  const [menuConnId, setMenuConnId] = useState(null)
  const [editor, setEditor] = useState(null)
  const [confirmRemove, setConfirmRemove] = useState(null)
  const [rowState, setRowState] = useState({})
  const [busy, setBusy] = useState(false)
  const [formError, setFormError] = useState('')
  const [globalNote, setGlobalNote] = useState('')

  const connections = (catalog?.connections || []).filter((c) => !c.dismissed)

  useEffect(() => {
    if (!menuConnId) return
    function close(e) {
      if (!e.target.closest?.('.ai-row-menu-wrap')) setMenuConnId(null)
    }
    document.addEventListener('mousedown', close)
    return () => document.removeEventListener('mousedown', close)
  }, [menuConnId])

  function setRowNote(id, patch) {
    setRowState((prev) => ({
      ...prev,
      [id]: { ...(prev[id] || {}), ...patch },
    }))
  }

  function startEdit(conn) {
    setMenuConnId(null)
    setFormError('')
    setEditor({
      id: conn.id,
      kind: conn.kind,
      name: conn.name,
      endpoint: conn.endpoint || '',
      originalKind: conn.kind,
      originalEndpoint: conn.endpoint || '',
      hasKey: !!conn.hasKey,
      keyAction: conn.hasKey ? 'keep' : 'replace',
      key: '',
      enabled: conn.enabled,
      builtIn: !!conn.builtIn,
    })
  }

  async function saveConnection(e) {
    e.preventDefault()
    if (!editor) return
    setBusy(true)
    setFormError('')
    setGlobalNote('')
    try {
      const isCli = CLI_KINDS.has(editor.kind)
      const destChanged =
        editor.id &&
        (editor.kind !== editor.originalKind ||
          editor.endpoint.trim().replace(/\/+$/, '') !==
            (editor.originalEndpoint || '').replace(/\/+$/, ''))
      const effectiveKeyAction = isCli
        ? undefined
        : editor.keyAction === 'clear'
          ? 'clear'
          : editor.key
            ? 'replace'
            : editor.hasKey && !destChanged && editor.keyAction === 'keep'
              ? 'keep'
              : 'clear'

      await service.api('ai/connections', {
        method: 'POST',
        body: {
          id: editor.id || undefined,
          kind: editor.kind,
          name: editor.name.trim() || undefined,
          endpoint: isCli ? '' : editor.endpoint.trim(),
          key: isCli ? undefined : editor.key || undefined,
          keyAction: effectiveKeyAction,
          enabled: editor.enabled,
        },
      })
      setEditor(null)
      onCatalogChanged()
      setGlobalNote('Connection saved.')
    } catch (err) {
      setFormError(err.message || 'Could not save connection.')
    } finally {
      setBusy(false)
    }
  }

  async function testConnection(conn) {
    setMenuConnId(null)
    setRowNote(conn.id, { busy: true, note: 'Testing connection…', ok: null })
    try {
      const res = await service.api(
        `ai/connections/${encodeURIComponent(conn.id)}/test`,
        { method: 'POST' },
      )
      setRowNote(conn.id, {
        busy: false,
        note: res.message || (res.ok ? 'Connection reachable.' : 'Connection check failed.'),
        ok: !!res.ok,
      })
      onCatalogChanged()
    } catch (err) {
      setRowNote(conn.id, {
        busy: false,
        note: err.message || 'Connection test failed.',
        ok: false,
      })
    }
  }

  async function refreshOne(conn) {
    setMenuConnId(null)
    setRowNote(conn.id, { busy: true, note: '', ok: null })
    try {
      await service.api(
        `ai/connections/${encodeURIComponent(conn.id)}/refresh`,
        { method: 'POST' },
      )
      setRowNote(conn.id, { busy: false, note: '', ok: true })
      onCatalogChanged()
    } catch (err) {
      setRowNote(conn.id, {
        busy: false,
        note: err.message || 'Refresh failed.',
        ok: false,
      })
    }
  }

  async function toggleEnabled(conn) {
    setMenuConnId(null)
    setRowNote(conn.id, { busy: true, note: '', ok: null })
    try {
      await service.api(`ai/connections/${encodeURIComponent(conn.id)}`, {
        method: 'PATCH',
        body: { enabled: !conn.enabled },
      })
      setRowNote(conn.id, { busy: false, note: '', ok: null })
      onCatalogChanged()
    } catch (err) {
      setRowNote(conn.id, {
        busy: false,
        note: err.message || 'Could not update connection.',
        ok: false,
      })
    }
  }

  async function confirmDelete(conn) {
    setBusy(true)
    setGlobalNote('')
    try {
      await service.api(`ai/connections/${encodeURIComponent(conn.id)}`, {
        method: 'DELETE',
      })
      setConfirmRemove(null)
      onCatalogChanged()
      setGlobalNote(`${conn.name} removed from LiteMail.`)
    } catch (err) {
      setGlobalNote(err.message || 'Could not remove connection.')
    } finally {
      setBusy(false)
    }
  }

  const destChanged =
    editor?.id &&
    (editor.kind !== editor.originalKind ||
      editor.endpoint.trim().replace(/\/+$/, '') !==
        (editor.originalEndpoint || '').replace(/\/+$/, ''))

  return (
    <section className="ai-providers-section" aria-label="AI providers">
      <div className="ai-providers-header">
        <div>
          <h3>Providers</h3>
          <p>Connect once. Choose a model in chat or the composer.</p>
        </div>
        <button
          type="button"
          className="ai-add-provider-btn"
          onClick={() => {
            setMenuConnId(null)
            setFormError('')
            setEditor(defaultForm('compatible'))
          }}
        >
          <Plus size={14} aria-hidden="true" /> Add provider
        </button>
      </div>

      <div className="ai-provider-list" role="list">
        {connections.length === 0 ? (
          <div className="ai-provider-row">
            <span className="ai-provider-name-col" style={{ gridColumn: '1 / -1' }}>
              {loadingCatalog
                ? 'Loading providers…'
                : 'No providers configured yet. Click + Add provider to connect one.'}
            </span>
          </div>
        ) : (
          connections.map((conn) => {
            const rs = rowState[conn.id] || {}
            const statusKey = rs.busy ? 'refreshing' : conn.status || 'unknown'
            const statusText = STATUS_LABELS[statusKey] || conn.status
            const countLabel =
              conn.status === 'disabled' && !conn.modelCount
                ? '—'
                : `${conn.modelCount} ${conn.modelCount === 1 ? 'model' : 'models'}${conn.stale ? ' (cached)' : ''}`
            const showSub =
              (conn.endpoint && conn.kind !== 'codex') ||
              (conn.name !== providerLabel(conn.kind) && conn.kind !== 'custom-cli') ||
              conn.readOnly
            return (
              <div
                key={conn.id}
                role="listitem"
                className={'ai-provider-row' + (!conn.enabled ? ' is-disabled' : '')}
              >
                <ProviderIcon kind={conn.kind} />
                <div className="ai-provider-name-col">
                  <div className="ai-provider-name" title={conn.name}>
                    {conn.name}
                  </div>
                  {showSub && (
                    <div className="ai-provider-sub" title={conn.endpoint || providerLabel(conn.kind)}>
                      {conn.readOnly
                        ? 'Local CLI · composer only'
                        : conn.endpoint || providerLabel(conn.kind)}
                    </div>
                  )}
                </div>
                <span className="ai-provider-status" title={conn.statusMessage || statusText}>
                  <span className="ai-status-dot" data-status={statusKey} aria-hidden="true" />
                  <span>{statusText}</span>
                </span>
                <span
                  className={'ai-provider-count' + (conn.stale ? ' is-stale' : '')}
                  title={conn.stale ? 'Cached count from last refresh' : undefined}
                >
                  {countLabel}
                </span>
                <div className="ai-row-menu-wrap">
                  <button
                    type="button"
                    aria-label={`Actions for ${conn.name}`}
                    aria-haspopup="menu"
                    aria-expanded={menuConnId === conn.id}
                    disabled={rs.busy}
                    onClick={() =>
                      setMenuConnId((cur) => (cur === conn.id ? null : conn.id))
                    }
                  >
                    <Ellipsis size={16} aria-hidden="true" />
                  </button>
                  {menuConnId === conn.id && (
                    <div className="ai-row-menu" role="menu">
                      {!conn.readOnly && (
                        <button type="button" role="menuitem" onClick={() => startEdit(conn)}>
                          Edit connection
                        </button>
                      )}
                      <button type="button" role="menuitem" onClick={() => testConnection(conn)}>
                        Test connection
                      </button>
                      {conn.enabled && !conn.readOnly && (
                        <button type="button" role="menuitem" onClick={() => refreshOne(conn)}>
                          Refresh models
                        </button>
                      )}
                      {!conn.readOnly && (
                        <button type="button" role="menuitem" onClick={() => toggleEnabled(conn)}>
                          {conn.enabled ? 'Disable' : 'Enable'}
                        </button>
                      )}
                      {!conn.readOnly && (
                        <button
                          type="button"
                          role="menuitem"
                          className="danger"
                          onClick={() => {
                            setMenuConnId(null)
                            setConfirmRemove(conn)
                          }}
                        >
                          Remove
                        </button>
                      )}
                    </div>
                  )}
                </div>
                {(rs.note || conn.statusMessage) && statusKey !== 'ready' && (
                  <div
                    className={'ai-provider-row-note' + (rs.ok ? ' is-ok' : '')}
                    role="status"
                  >
                    {rs.note || conn.statusMessage}
                  </div>
                )}
                {rs.note && statusKey === 'ready' && (
                  <div
                    className={'ai-provider-row-note' + (rs.ok ? ' is-ok' : '')}
                    role="status"
                  >
                    {rs.note}
                  </div>
                )}
              </div>
            )
          })
        )}
      </div>

      <button
        type="button"
        className="ai-refresh-all-btn"
        disabled={loadingCatalog}
        onClick={onRefreshAll}
      >
        <RefreshCw size={14} aria-hidden="true" /> Refresh models
      </button>

      {globalNote && <small role="status">{globalNote}</small>}

      {confirmRemove && (
        <div className="ai-confirm-box" role="alertdialog" aria-label="Confirm removal">
          <strong>Remove {confirmRemove.name}?</strong>
          <span>
            This only removes the connection from LiteMail. It will not uninstall
            any CLI, sign out, delete models, or erase chat history.
            {(() => {
              const affected = affectedSurfacesForConnection(confirmRemove.id)
              return affected.length
                ? ` Currently selected in: ${affected.join(' and ')}. Those selections will prompt you to choose another model.`
                : ''
            })()}
          </span>
          <div className="ai-actions">
            <button type="button" onClick={() => setConfirmRemove(null)}>
              Cancel
            </button>
            <button
              type="button"
              disabled={busy}
              onClick={() => confirmDelete(confirmRemove)}
            >
              Remove connection
            </button>
          </div>
        </div>
      )}

      {editor && (
        <form className="ai-provider-editor" onSubmit={saveConnection}>
          <h4>{editor.id ? `Edit ${editor.name || 'connection'}` : 'Add provider'}</h4>
          <label>
            Provider type
            <select
              value={editor.kind}
              disabled={!!editor.id && editor.builtIn}
              onChange={(e) => {
                const nextKind = e.target.value
                setFormError('')
                setEditor((prev) => ({
                  ...prev,
                  kind: nextKind,
                  endpoint: CLI_KINDS.has(nextKind)
                    ? ''
                    : DEFAULT_ENDPOINTS[nextKind] || '',
                  key: '',
                  keyAction: prev.id && prev.originalKind === nextKind && prev.hasKey ? 'keep' : 'replace',
                }))
              }}
            >
              <option value="compatible">OpenAI-compatible API</option>
              <option value="anthropic">Claude API (Anthropic)</option>
              <option value="ollama">Ollama</option>
              <option value="codex">Codex CLI</option>
              <option value="agy">Antigravity CLI (agy)</option>
              <option value="claude">Claude Code CLI</option>
            </select>
          </label>

          <label>
            Name (optional)
            <input
              type="text"
              placeholder={providerLabel(editor.kind)}
              value={editor.name}
              maxLength={100}
              onChange={(e) => setEditor((prev) => ({ ...prev, name: e.target.value }))}
            />
          </label>

          {CLI_KINDS.has(editor.kind) ? (
            <small>
              Uses the CLI executable and login on the mail server.
              {editor.kind === 'codex' && ' Sign in with codex login.'}
              {editor.kind === 'agy' &&
                ' Sign in with agy login. Includes Claude models when available.'}
              {editor.kind === 'claude' &&
                ' Uses the standalone Claude Code executable (distinct from Claude via AGY or Anthropic).'}
              {' '}After enabling, click Refresh models to load available choices.
            </small>
          ) : (
            <>
              <label>
                {editor.kind === 'ollama' ? 'Server URL' : 'Base URL'}
                <input
                  type="url"
                  required
                  value={editor.endpoint}
                  placeholder={DEFAULT_ENDPOINTS[editor.kind] || 'https://'}
                  onChange={(e) =>
                    setEditor((prev) => ({
                      ...prev,
                      endpoint: e.target.value,
                      keyAction:
                        prev.hasKey &&
                        e.target.value.trim().replace(/\/+$/, '') ===
                          (prev.originalEndpoint || '').replace(/\/+$/, '') &&
                        prev.kind === prev.originalKind
                          ? prev.keyAction
                          : prev.keyAction === 'keep'
                            ? 'replace'
                            : prev.keyAction,
                    }))
                  }
                />
              </label>

              {editor.hasKey && !destChanged && (
                <div className="ai-key-modes" role="radiogroup" aria-label="API key action">
                  <label>
                    <input
                      type="radio"
                      name="keyAction"
                      checked={editor.keyAction === 'keep'}
                      onChange={() =>
                        setEditor((prev) => ({ ...prev, keyAction: 'keep', key: '' }))
                      }
                    />
                    Keep saved key
                  </label>
                  <label>
                    <input
                      type="radio"
                      name="keyAction"
                      checked={editor.keyAction === 'replace'}
                      onChange={() =>
                        setEditor((prev) => ({ ...prev, keyAction: 'replace' }))
                      }
                    />
                    Replace key
                  </label>
                  <label>
                    <input
                      type="radio"
                      name="keyAction"
                      checked={editor.keyAction === 'clear'}
                      onChange={() =>
                        setEditor((prev) => ({ ...prev, keyAction: 'clear', key: '' }))
                      }
                    />
                    Clear key
                  </label>
                </div>
              )}

              {(!editor.hasKey || destChanged || editor.keyAction === 'replace') && (
                <label>
                  API key {editor.kind === 'anthropic' ? '' : '(optional)'}
                  <input
                    type="password"
                    autoComplete="new-password"
                    placeholder={
                      destChanged
                        ? 'Enter key for new endpoint (previous key will not be forwarded)'
                        : editor.kind === 'anthropic'
                          ? 'sk-ant-…'
                          : 'If required'
                    }
                    value={editor.key}
                    onChange={(e) =>
                      setEditor((prev) => ({ ...prev, key: e.target.value }))
                    }
                  />
                </label>
              )}

              <small>
                Remote endpoints require HTTPS. Loopback endpoints may use HTTP.
                Keys are encrypted at rest and never sent to a changed provider or URL.
              </small>
            </>
          )}

          {formError && <p role="alert">{formError}</p>}
          <div className="ai-actions">
            <button type="button" onClick={() => setEditor(null)}>
              Cancel
            </button>
            <button type="submit" className="ai-primary" disabled={busy}>
              Save connection
            </button>
          </div>
        </form>
      )}
    </section>
  )
}
