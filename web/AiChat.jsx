import AiMarkdown from './AiMarkdown'
import React, { useEffect, useMemo, useRef, useState } from 'react'
import {
  Sparkle,
  Plus,
  History,
  X,
  ArrowUp,
  Square,
  Copy,
  Check,
  Mail,
  FileText,
  Download,
  Trash2,
} from 'lucide-react'
import {
  loadAiState,
  loadSurfaceState,
  persistSurfaceSelection,
  resolveSurfaceSelection,
  useAiCatalog,
} from './aiState'
import AiModelPicker from './AiModelPicker'
import { useAiChat } from './useAiChat'
import AiActivity from './AiActivity'
import './ai-chat.css'

function AutomationAction({ proposal, service, onUiAction }) {
  const [status, setStatus] = useState('')
  const [busy, setBusy] = useState(false)
  const { id, version, name, requestedEnabled } = proposal
  if (typeof requestedEnabled !== 'boolean') {
    return (
      <button className="primary"
        onClick={() => onUiAction({ kind: 'review_automation', proposal })}>
        {id ? 'Review changes' : 'Review new rule'}{name && ' · ' + name}
      </button>
    )
  }
  async function apply() {
    setBusy(true)
    try {
      await service.api('automation/toggle', {
        method: 'POST', body: { id, version, enabled: requestedEnabled },
      })
      setStatus((requestedEnabled ? 'Enabled' : 'Paused') + ' · ' + name)
    } catch (error) {
      setStatus(error.status === 409 ? 'Rule changed. Ask for its current status.' : error.message)
    } finally {
      setBusy(false)
    }
  }
  return status ? <div role="status">{status}</div> : (
    <button className="primary" disabled={busy} onClick={apply}>
      {requestedEnabled ? 'Enable' : 'Pause'} · {name}
    </button>
  )
}

export default function AiChat({
  service,
  visible,
  width,
  onResize,
  onHide,
  context,
  onUiAction,
  onRunning,
  onManageProviders,
}) {
  const [prefs, setPrefs] = useState(() => loadAiState().preferences)
  const [surfaceState, setSurfaceState] = useState(() => loadSurfaceState('chat'))
  const { catalog, loading, refreshAll, addManualModel } = useAiCatalog(
    service,
    true,
  )
  const [input, setInput] = useState('')
  const [showHistory, setShowHistory] = useState(false)
  const [copiedId, setCopiedId] = useState(null)
  const listRef = useRef(null)
  const textareaRef = useRef(null)
  const persistHistory = prefs.persistHistory !== false

  useEffect(() => {
    function updatePrefs() {
      const state = loadAiState()
      setPrefs(state.preferences)
    }
    window.addEventListener('ai-preferences-changed', updatePrefs)
    window.addEventListener('ai-defaults-changed', updatePrefs)
    return () => {
      window.removeEventListener('ai-preferences-changed', updatePrefs)
      window.removeEventListener('ai-defaults-changed', updatePrefs)
    }
  }, [])

  const resolved = useMemo(
    () => resolveSurfaceSelection(catalog, surfaceState, 'chat'),
    [catalog, surfaceState],
  )

  const chat = useAiChat({
    service,
    persistHistory,
    onUiAction,
    onRunning,
  })

  useEffect(() => {
    if (visible) textareaRef.current?.focus()
  }, [visible])

  useEffect(() => {
    if (listRef.current)
      listRef.current.scrollTop = listRef.current.scrollHeight
  }, [chat.messages, chat.liveActivity, chat.progress])

  function handleSelectModel(nextSel) {
    const updated = persistSurfaceSelection('chat', nextSel)
    setSurfaceState(updated)
  }

  function handleEffortChange(nextEffort) {
    if (!resolved?.selection) return
    const nextSel = { ...resolved.selection, effort: nextEffort }
    const updated = persistSurfaceSelection('chat', nextSel)
    setSurfaceState(updated)
  }

  async function handleSubmit() {
    if (!input.trim() || chat.running || resolved.status !== 'ready') return
    const text = input
    setInput('')
    const ok = await chat.submit({
      instruction: text,
      connectionId: resolved.selection.connectionId,
      familyId: resolved.selection.familyId,
      effort: resolved.selection.effort,
      connectionRevision: resolved.connection?.revision,
      context,
    })
    if (!ok) setInput(text)
  }

  function handleCopy(msg) {
    navigator.clipboard?.writeText(msg.text || '').catch(() => {})
    setCopiedId(msg.id)
    setTimeout(() => setCopiedId((cur) => (cur === msg.id ? null : cur)), 1500)
  }

  function startResize(e) {
    if (e.button !== 0) return
    e.preventDefault()
    e.currentTarget.setPointerCapture(e.pointerId)
  }
  function moveResize(e) {
    if (!e.currentTarget.hasPointerCapture(e.pointerId)) return
    const next = Math.max(300, Math.min(640, window.innerWidth - e.clientX))
    onResize(next)
  }

  const canSubmit =
    !!input.trim() && !chat.running && resolved.status === 'ready'

  return (
    <section
      className="ai-chat-panel"
      aria-label="AI Assist chat"
      hidden={!visible}
      style={{ '--ai-width': width + 'px' }}
    >
      <div
        className="ai-chat-resizer"
        role="separator"
        aria-label="Resize AI Assist panel"
        aria-orientation="vertical"
        tabIndex={0}
        onPointerDown={startResize}
        onPointerMove={moveResize}
        onKeyDown={(e) => {
          if (e.key === 'ArrowLeft') onResize(Math.min(640, width + 16))
          if (e.key === 'ArrowRight') onResize(Math.max(300, width - 16))
        }}
      />
      <header className="ai-chat-header">
        <strong>
          <Sparkle size={16} /> AI Assist
        </strong>
        <button
          type="button"
          title="New conversation"
          aria-label="New conversation"
          onClick={() => {
            chat.newChat()
            setShowHistory(false)
            textareaRef.current?.focus()
          }}
        >
          <Plus size={16} />
        </button>
        <button
          type="button"
          title="Conversation history"
          aria-label="Conversation history"
          aria-pressed={showHistory}
          onClick={() => {
            const next = !showHistory
            setShowHistory(next)
            if (next) chat.loadHistory()
          }}
        >
          <History size={16} />
        </button>
        <button
          type="button"
          title="Hide AI Assist"
          aria-label="Hide AI Assist"
          onClick={onHide}
        >
          <X size={16} />
        </button>
      </header>

      {showHistory && (
        <div className="ai-chat-history" aria-label="Saved conversations">
          {!persistHistory && (
            <small>
              History saving is off in AI Assist settings. Current chat stays in
              memory only.
            </small>
          )}
          {chat.conversations.length === 0 ? (
            <small>No saved conversations yet.</small>
          ) : (
            chat.conversations.map((item) => (
              <div className="ai-chat-history-item" key={item.id}>
                <button
                  type="button"
                  className={item.id === chat.conversationId ? 'active' : ''}
                  onClick={() => {
                    chat.openConversation(item.id)
                    setShowHistory(false)
                  }}
                >
                  {item.title}
                </button>
                <button
                  type="button"
                  title="Delete conversation"
                  aria-label={'Delete ' + item.title}
                  onClick={() => chat.deleteConversation(item.id)}
                >
                  <Trash2 size={14} />
                </button>
              </div>
            ))
          )}
        </div>
      )}

      <div className="ai-chat-messages" ref={listRef}>
        {chat.messages.length === 0 && !chat.running && (
          <div className="ai-chat-empty">
            <strong>Ask LiteMail to help</strong>
            <span>
              Search mail, prepare drafts, organise folders and review automation rules.
              Sending and deletion remain under your control.
            </span>
            <ul>
              <li>
                “Find the earlier discussion, summarise decisions and draft a
                reply.”
              </li>
              <li>“Move newsletters from this week into Archive.”</li>
              <li>“List attachments from the selected message.”</li>
            </ul>
          </div>
        )}

        {chat.messages.map((msg) => (
          <div
            key={msg.id}
            className={
              msg.role === 'user'
                ? 'ai-msg ai-msg-user'
                : 'ai-msg ai-msg-assistant'
            }
          >
            {msg.role === 'assistant' && msg.activity?.length > 0 && (
              <AiActivity steps={msg.activity} />
            )}
            {msg.role === 'assistant' ? (
              <AiMarkdown text={msg.text || ''} />
            ) : (
              <div className="ai-msg-text">{msg.text}</div>
            )}
            {msg.role === 'assistant' && msg.activity?.filter(step => step.ok && step.proposal).map(step => (
              <AutomationAction key={step.id} proposal={step.proposal}
                service={service} onUiAction={onUiAction} />
            ))}
            {msg.statusNote && msg.stopped && (
              <div className="ai-msg-note">{msg.statusNote}</div>
            )}
            {msg.refs?.length > 0 && (
              <div className="ai-msg-refs">
                {msg.refs.map((ref) => {
                  if (ref.kind === 'mail')
                    return (
                      <button
                        type="button"
                        key={'m:' + ref.id}
                        className="ai-ref-chip"
                        onClick={() =>
                          onUiAction?.({
                            kind: 'show_mail',
                            messageId: ref.id,
                            account: ref.account,
                            folder: ref.folder,
                            label: ref.label,
                          })
                        }
                      >
                        <Mail size={12} /> {ref.label}
                      </button>
                    )
                  if (ref.kind === 'draft')
                    return (
                      <button
                        type="button"
                        key={'d:' + ref.id}
                        className="ai-ref-chip"
                        onClick={() =>
                          onUiAction?.({
                            kind: 'open_draft',
                            draftId: ref.id,
                            account: ref.account,
                          })
                        }
                      >
                        <FileText size={12} /> Open draft: {ref.label}
                      </button>
                    )
                  return null
                })}
              </div>
            )}
            {msg.files?.length > 0 && (
              <div className="ai-msg-refs">
                {msg.files.map((file) => (
                  <button
                    type="button"
                    key={file.id}
                    className="ai-ref-chip"
                    onClick={() => chat.downloadFile(chat.conversationId, file)}
                  >
                    <Download size={12} /> {file.name}
                  </button>
                ))}
              </div>
            )}
            {msg.role === 'assistant' && (
              <div className="ai-msg-meta">
                <button
                  type="button"
                  title="Copy response"
                  aria-label="Copy response"
                  onClick={() => handleCopy(msg)}
                >
                  {copiedId === msg.id ? (
                    <Check size={12} />
                  ) : (
                    <Copy size={12} />
                  )}
                  {copiedId === msg.id ? 'Copied' : 'Copy'}
                </button>
                {msg.usage && (
                  <span>
                    {(msg.usage.input + msg.usage.output).toLocaleString(
                      'en-GB',
                    )}{' '}
                    tokens
                  </span>
                )}
              </div>
            )}
          </div>
        ))}

        {chat.running && (
          <div className="ai-msg ai-msg-assistant" role="status">
            {chat.liveActivity.length > 0 && (
              <AiActivity steps={chat.liveActivity} defaultOpen />
            )}
            <div className="ai-progress">{chat.progress || 'Working…'}</div>
          </div>
        )}

        {chat.error && (
          <div className="ai-chat-error" role="alert">
            {chat.error}
          </div>
        )}
      </div>

      <form
        className="ai-chat-composer"
        onSubmit={(e) => {
          e.preventDefault()
          handleSubmit()
        }}
      >
        {(resolved.status === 'unavailable' || resolved.status === 'empty') && (
          <div className="ai-picker-warning" role="alert">
            <span>{resolved.reason}</span>
            {resolved.action === 'retry' && (
              <button type="button" onClick={refreshAll}>
                Retry
              </button>
            )}
            {onManageProviders && (
              <button type="button" onClick={onManageProviders}>
                Manage providers
              </button>
            )}
          </div>
        )}
        <textarea
          ref={textareaRef}
          rows={3}
          aria-label="Ask AI Assist"
          placeholder="Ask anything about your mail…"
          value={input}
          onChange={(e) => setInput(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === 'Enter' && !e.shiftKey) {
              e.preventDefault()
              handleSubmit()
            }
          }}
        />
        <div className="ai-chat-controls">
          <AiModelPicker
            surface="chat"
            label="AI chat model"
            catalog={catalog}
            loading={loading}
            resolved={resolved}
            recents={surfaceState.recents}
            effortByModel={surfaceState.effortByModel}
            disabled={chat.running}
            onSelect={handleSelectModel}
            onEffortChange={handleEffortChange}
            onManageProviders={onManageProviders}
            onRetry={refreshAll}
            onAddManualModel={addManualModel}
          />
          {chat.running ? (
            <button
              type="button"
              className="ai-chat-submit stop"
              aria-label="Stop"
              onClick={chat.stop}
            >
              <Square size={14} /> Stop
            </button>
          ) : (
            <button
              type="submit"
              className="ai-chat-submit"
              aria-label="Send instruction"
              disabled={!canSubmit}
            >
              <ArrowUp size={15} />
            </button>
          )}
        </div>
        <div className="ai-chat-hint">
          <span>Enter to submit · Shift+Enter newline</span>
          <span>No send · No delete</span>
        </div>
      </form>
    </section>
  )
}
