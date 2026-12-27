import React, { useCallback, useEffect, useRef, useState } from 'react'
import { Pause, Play, RefreshCw, Sparkle, TestTube2, X } from 'lucide-react'
import AiModelPicker from './AiModelPicker'
import {
  loadSurfaceState,
  persistSurfaceSelection,
  resolveSurfaceSelection,
  useAiCatalog,
} from './aiState'
import './ai-rules.css'

function browserTimezone() {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'
  } catch {
    return 'UTC'
  }
}

export default function AiRulesDialog({
  service,
  accounts = [],
  onClose,
  onManageProviders,
  onChanged,
}) {
  const dialogRef = useRef(null)
  const textareaRef = useRef(null)
  const [text, setText] = useState('')
  const [savedText, setSavedText] = useState('')
  const [state, setState] = useState(null)
  const [draftRev, setDraftRev] = useState(null)
  const [activeRev, setActiveRev] = useState(null)
  const [timezone, setTimezone] = useState(browserTimezone)
  const [loading, setLoading] = useState(true)
  const [checking, setChecking] = useState(false)
  const [previewing, setPreviewing] = useState(false)
  const [preview, setPreview] = useState(null)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  const [allowFlag, setAllowFlag] = useState(false)
  const [allowCreateFolders, setAllowCreateFolders] = useState(false)
  const [scope, setScope] = useState(null)
  const [scopeChanged, setScopeChanged] = useState(false)
  const [acceptExposure, setAcceptExposure] = useState(false)
  const [surfaceState, setSurfaceState] = useState(() => loadSurfaceState('automation'))
  const { catalog, loading: catalogLoading, reload: reloadCatalog, addManualModel } = useAiCatalog(service, true)

  const resolved = resolveSurfaceSelection(catalog, surfaceState, 'automation')
  const [modelChanged, setModelChanged] = useState(false)
  const dirty = text !== savedText || modelChanged || scopeChanged

  const loadRules = useCallback(async () => {
    setLoading(true)
    setError('')
    try {
      const data = await service.api('automation/rules')
      setState(data)
      setDraftRev(data.draft || null)
      setActiveRev(data.active || null)
      const initialText = data.draft?.text ?? data.active?.text ?? ''
      setText(initialText)
      setSavedText(initialText)
      const saved = data.draft || data.active
      if (saved?.connectionId && saved.familyId) {
        const { connectionId, familyId, effort } = saved
        setSurfaceState((prev) => ({ ...prev, selection: { connectionId, familyId, effort } }))
      }
      setModelChanged(false)
      if (data.timezone) setTimezone(data.timezone)
      setAllowFlag(false)
      setAllowCreateFolders(false)
      setScope(saved?.scopeAccountIds ?? null)
      setScopeChanged(false)
      setAcceptExposure(false)
    } catch (e) {
      setError(e.message || 'Could not load automation rules.')
    } finally {
      setLoading(false)
    }
  }, [service])

  useEffect(() => {
    loadRules()
  }, [loadRules])

  useEffect(() => {
    const dlg = dialogRef.current
    if (dlg && !dlg.open) dlg.showModal()
    textareaRef.current?.focus()
  }, [])

  function requestClose() {
    if (dirty && !confirm('Discard unsaved rule changes?')) return
    onClose()
  }

  async function pollJob(jobId, onDone) {
    for (let i = 0; i < 90; i++) {
      const job = await service.api('automation/jobs/' + encodeURIComponent(jobId))
      if (job.state === 'done' || job.state === 'failed' || job.state === 'cancelled') {
        await onDone(job)
        return
      }
      await new Promise((r) => setTimeout(r, 250))
    }
    throw new Error('Timed out waiting for rule check.')
  }

  async function handleSave() {
    if (loading || checking) return
    setError('')
    setNotice('')
    setPreview(null)
    const sel = resolved?.status === 'ready' ? resolved.selection : null
    try {
      const res = await service.api('automation/rules', {
        method: 'PUT',
        body: {
          expectedVersion: draftRev?.version ?? undefined,
          text,
          connectionId: sel?.connectionId || undefined,
          familyId: sel?.familyId || undefined,
          effort: sel?.effort || undefined,
          timezone,
          accountIds: accounts.filter((a) => a.enabled && (!scope || scope.includes(a.id))).map((a) => a.id),
        },
      })
      setSavedText(text)
      if (res.empty) {
        setDraftRev({
          id: res.revisionId,
          version: res.version,
          text,
          status: 'empty',
          errors: [],
          summaries: [],
        })
        if (state?.enabled && confirm('Your rules document is empty. Pause automation now?')) {
          await handlePause()
        } else {
          setNotice('Empty draft saved.')
        }
        return
      }
      setChecking(true)
      setNotice('Checking rules…')
      await pollJob(res.jobId, async (job) => {
        setChecking(false)
        await loadRules()
        if (job.state === 'failed') {
          setError(job.error || 'Compilation failed.')
        } else if (job.result?.status === 'valid') {
          setNotice('Rules compiled. Review permissions, test, then enable.')
        } else {
          setNotice('')
        }
      })
    } catch (e) {
      setChecking(false)
      if (e.status === 409) {
        setError('Rules draft was modified elsewhere. Reload before saving again.')
      } else {
        setError(e.message || 'Could not save rules.')
      }
    }
  }

  async function handlePreview() {
    if (!draftRev?.id) return
    setError('')
    setPreviewing(true)
    setPreview(null)
    try {
      const res = await service.api('automation/preview', {
        method: 'POST',
        body: { revisionId: draftRev.id, acceptDataExposure: acceptExposure },
      })
      await pollJob(res.jobId, (job) => {
        setPreviewing(false)
        if (job.state === 'failed') {
          setError(job.error || 'Preview failed.')
        } else {
          setPreview(job.result || { empty: true, sampled: 0, items: [], warnings: [] })
        }
      })
    } catch (e) {
      setPreviewing(false)
      setError(e.message || 'Could not run preview.')
    }
  }

  async function handleActivate() {
    if (!draftRev?.id) return
    setError('')
    setNotice('')
    try {
      await service.api('automation/activate', {
        method: 'POST',
        body: {
          revisionId: draftRev.id,
          expectedActiveVersion: activeRev?.version ?? 0,
          allowFlag,
          allowCreateFolders,
          acceptDataExposure: acceptExposure,
        },
      })
      await loadRules()
      onChanged?.()
      setNotice('Rules enabled. Existing Inbox mail is baselined and will not be replayed.')
    } catch (e) {
      setError(e.message || 'Could not enable rules.')
    }
  }

  async function handlePause() {
    setError('')
    setNotice('')
    try {
      const res = await service.api('automation/pause', { method: 'POST' })
      await loadRules()
      onChanged?.()
      setNotice(
        res?.inFlight > 0
          ? `Paused. ${res.inFlight} in-flight operation(s) are finishing or reconciling.`
          : 'Automation paused.',
      )
    } catch (e) {
      setError(e.message || 'Could not pause automation.')
    }
  }

  function handleSelectModel(next) {
    setSurfaceState(persistSurfaceSelection('automation', next))
    setModelChanged(true)
    setAcceptExposure(false)
  }

  function handleKeyDown(e) {
    if (e.key === 'Escape') {
      e.preventDefault()
      requestClose()
    } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
      e.preventDefault()
      handleSave()
    }
  }

  const canTest =
    acceptExposure && !dirty && !checking && !previewing && draftRev && ['valid', 'active'].includes(draftRev.status)
  const canEnable =
    !dirty && !checking && draftRev && ['valid', 'active'].includes(draftRev.status)

  const requiresFlag = draftRev?.summaries?.some((s) =>
    s.writes?.some((w) => w.toLowerCase().includes('flag')),
  )
  const requiresFolders = draftRev?.summaries?.some((s) =>
    s.writes?.some((w) => w.toLowerCase().includes('folder')),
  )
  const requiresTrash = draftRev?.summaries?.some((s) =>
    s.writes?.some((w) => w.toLowerCase().includes('trash')),
  )
  const statusLabel = state?.enabled
    ? state.baselinePending
      ? 'Active · Baseline pending'
      : 'Active'
    : activeRev
      ? 'Paused'
      : 'Disabled'

  return (
    <dialog
      ref={dialogRef}
      className="ai-rules-dialog"
      aria-label="AI Rules"
      onCancel={(e) => {
        e.preventDefault()
        requestClose()
      }}
      onKeyDown={handleKeyDown}
    >
      <div className="ai-rules-header">
        <div className="ai-rules-title">
          <Sparkle />
          <h2>AI Rules</h2>
          <span className={'ai-rules-badge ' + (state?.enabled ? 'active' : '')}>
            {statusLabel}
          </span>
        </div>
        <div className="ai-rules-picker">
          <AiModelPicker
            surface="automation"
            disabled={checking || loading}
            catalog={catalog}
            loading={catalogLoading}
            resolved={resolved}
            recents={surfaceState.recents}
            effortByModel={surfaceState.effortByModel}
            onSelect={handleSelectModel}
            onEffortChange={(effort) => {
              if (!resolved?.selection) return
              handleSelectModel({ ...resolved.selection, effort })
            }}
            onManageProviders={onManageProviders}
            onRetry={reloadCatalog}
            onAddManualModel={addManualModel}
            label="Automation model"
          />
        </div>
        <div className="ai-rules-header-actions">
          <button
            type="button"
            className="ai-rules-pause"
            onClick={handlePause}
            disabled={!state?.enabled && !loading}
            title="Pause automation immediately"
          >
            <Pause />
            Pause
          </button>
          <button
            type="button"
            title="Close rules"
            aria-label="Close"
            onClick={requestClose}
          >
            <X />
          </button>
        </div>
      </div>

      {state?.enabled && activeRev && (dirty || (draftRev && draftRev.id !== activeRev.id)) && (
        <div className="ai-rules-banner" role="status">
          Previous revision (v{activeRev.version}) remains active until you replace it or pause.
        </div>
      )}

      {resolved?.status === 'empty' && (
        <div className="ai-rules-banner warn" role="status">
          {resolved.reason}
        </div>
      )}

      {error && (
        <div className="ai-rules-banner error" role="alert">
          {error}
        </div>
      )}
      {notice && !error && (
        <div className="ai-rules-banner ok" role="status">
          {notice}
        </div>
      )}

      <div className="ai-rules-body">
        <div className="ai-rules-editor-pane">
          <details>
            <summary>Accounts included when saving rules</summary>
            {accounts.filter((a) => a.enabled).map((a) => (
              <label key={a.id} className="grant-row">
                <input type="checkbox" disabled={loading || checking}
                  checked={!scope || scope.includes(a.id)}
                  onChange={(e) => {
                    const selected = scope ?? accounts.filter((item) => item.enabled).map((item) => item.id)
                    setScope(e.target.checked ? [...selected, a.id] : selected.filter((id) => id !== a.id))
                    setScopeChanged(true)
                    setAcceptExposure(false)
                  }}
                />
                {a.email}
              </label>
            ))}
            <small>Saving sends your instructions and selected account names, addresses and provider IDs to the chosen model.</small>
          </details>
          <label htmlFor="ai-rules-textarea">
            Rules document (one instruction per line; lines starting with # are comments)
          </label>
          <textarea
            id="ai-rules-textarea"
            readOnly={checking || loading}
            ref={textareaRef}
            value={text}
            onChange={(e) => setText(e.target.value)}
            placeholder={
              'Put ad mails in Ad\nDelete spam\nHighlight work\nHighlight upstream updates and GitHub comments\nArchive mail older than a year into yearXXXX\nSummarise my unread work mail every day at 9'
            }
            spellCheck={false}
          />
          <div className="ai-rules-footer-bar">
            <small>Time zone: {timezone}</small>
            <div className="ai-rules-actions">
              <button
                type="button"
                onClick={handleSave}
                disabled={checking || loading}
                className="primary"
              >
                {checking ? <RefreshCw className="spin" /> : null}
                {checking ? 'Checking rules…' : 'Save'}
              </button>
              <button
                type="button"
                onClick={handlePreview}
                disabled={!canTest}
                title="Preview proposed actions on a bounded sample without modifying mail"
              >
                <TestTube2 />
                {previewing ? 'Testing…' : 'Test'}
              </button>
              <button
                type="button"
                onClick={handleActivate}
                disabled={!canEnable}
                className="primary"
              >
                <Play />
                {state?.enabled ? 'Replace active rules' : 'Enable'}
              </button>
            </div>
          </div>
        </div>

        <aside className="ai-rules-feedback" aria-label="Rule interpretation and review">
          <h3>Review &amp; Permissions</h3>
          {draftRev?.status === 'compiling' || checking ? (
            <p className="muted">Checking rules…</p>
          ) : null}

          {draftRev?.errors?.length > 0 && (
            <div className="ai-rules-errors" role="alert">
              <h4>Issues to fix</h4>
              {draftRev.errors.map((err, i) => (
                <div key={i} className="ai-rules-error-item">
                  <strong>{err.line > 0 ? `Line ${err.line}` : 'Document'}:</strong>{' '}
                  {err.message}
                  {err.suggestion && <div className="suggestion">{err.suggestion}</div>}
                </div>
              ))}
            </div>
          )}

          {draftRev?.summaries?.length > 0 && (
            <div className="ai-rules-summaries">
              {draftRev.summaries.map((s) => (
                <div key={s.ruleId} className="ai-rules-card">
                  <div className="ai-rules-card-head">
                    <strong>Line {s.line}</strong>
                    <small>{s.scope}</small>
                  </div>
                  <p>{s.summary}</p>
                  {s.nextLocalRun && <small>Next run: {s.nextLocalRun}</small>}
                  {s.folders?.length > 0 && (
                    <small>Folders: {s.folders.join(', ')}</small>
                  )}
                  {s.writes?.length > 0 && (
                    <small>Actions: {s.writes.join('; ')}</small>
                  )}
                  {s.clarification && (
                    <small className="clarify">Note: {s.clarification}</small>
                  )}
                </div>
              ))}
            </div>
          )}

          {['valid', 'active'].includes(draftRev?.status) && (
            <div className="ai-rules-grants">
              <h4>Permissions</h4>
              <p>{accounts.filter((a) => draftRev.scopeAccountIds?.includes(a.id)).map((a) => a.email).join(', ')}</p>
              {draftRev.grants?.dataExposure && (
                <p className="exposure">{draftRev.grants.dataExposure}</p>
              )}
              {requiresFlag && (
                <label className="grant-row">
                  <input
                    type="checkbox"
                    checked={allowFlag}
                    onChange={(e) => setAllowFlag(e.target.checked)}
                  />
                  <span>Allow flagging matching messages</span>
                </label>
              )}
              {requiresFolders && (
                <label className="grant-row">
                  <input
                    type="checkbox"
                    checked={allowCreateFolders}
                    onChange={(e) => setAllowCreateFolders(e.target.checked)}
                  />
                  <span>Allow creating target folders and moving mail</span>
                </label>
              )}
              {requiresTrash && (
                <p>Suspected spam stays in your Inbox. Review the linked messages in AI Activity.</p>
              )}
              <label className="grant-row">
                <input
                  type="checkbox"
                  checked={acceptExposure}
                  onChange={(e) => setAcceptExposure(e.target.checked)}
                />
                <span>I understand what data is sent to the selected AI provider</span>
              </label>
            </div>
          )}

          {preview && (
            <div className="ai-rules-preview">
              <h4>Preview ({preview.sampled} sampled · No mail changed)</h4>
              {preview.warnings?.map((w, i) => (
                <p key={i} className="clarify">
                  {w}
                </p>
              ))}
              {preview.items?.length === 0 ? (
                <p className="muted">No actions proposed for the sampled messages.</p>
              ) : (
                preview.items.map((item, i) => (
                  <div key={i} className="ai-rules-card">
                    <strong>{item.proposedAction}</strong>
                    <div>{item.subject || '(No subject)'}</div>
                    <small>{item.from}</small>
                    <small>{item.reason}</small>
                  </div>
                ))
              )}
            </div>
          )}
        </aside>
      </div>
    </dialog>
  )
}
