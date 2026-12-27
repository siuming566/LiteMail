import React, { useState, useRef, useEffect } from 'react'
import { research } from './research'
import { clean } from './MessageBody'
import { Maximize2, Minimize2, Settings, Sparkles } from 'lucide-react'
import { AiSettings } from './AiSettings'
import AiModelPicker from './AiModelPicker'
import {
  loadAiState,
  loadSurfaceState,
  persistSurfaceSelection,
  resolveSurfaceSelection,
  useAiCatalog,
} from './aiState'
import { splitAddresses, valid } from './Recipients'

const fields = ['To', 'Cc', 'Bcc']
const key = (s) => s.toLowerCase()

function context(mail, pending, accounts, instruction, include) {
  const draft = { from: accounts[mail.account], subject: mail.subject }
  for (const field of fields) {
    const list = splitAddresses([mail[key(field)], pending[field]].join(','))
    if (!list.every(valid))
      throw Error('Finish entering the ' + field + ' address first.')
    draft[key(field)] = list
  }
  const conversation = []
  for (let m = include && mail.quote; m; m = m.quote) {
    const { from, to, cc, date, subject, body, html } = m
    conversation.unshift({
      from,
      to,
      cc,
      date,
      subject,
      body: body || clean(html || ''),
    })
  }
  return { instruction, draft, accounts, conversation }
}

function validate(result, request, addresses) {
  if (result?.error) throw Error(String(result.error))
  const { accounts, draft, instruction, conversation } = request
  const known = new Set(
    [
      ...accounts,
      ...addresses,
      ...draft.to,
      ...draft.cc,
      ...draft.bcc,
      ...conversation.flatMap((m) =>
        [m.from, m.to, m.cc].flatMap(splitAddresses),
      ),
      ...(instruction.match(/[\w.+%-]+@[\w.-]+\.[a-z]+/gi) || []),
    ].map(key),
  )
  const changes = {}
  for (const [name, value] of Object.entries(result || {})) {
    if (name === 'from' && accounts.includes(value))
      changes.account = accounts.indexOf(value)
    else if (
      name === 'subject' &&
      typeof value === 'string' &&
      !/[\r\n]/.test(value)
    )
      changes.subject = value
    else if (
      ['to', 'cc', 'bcc'].includes(name) &&
      Array.isArray(value) &&
      value.every((v) => typeof v === 'string' && valid(v) && known.has(key(v)))
    )
      changes[name] = [...new Set(value)].join(', ')
    else if (
      (name === 'bodyHtml' || (name === 'insertHtml' && !request.selection)) &&
      typeof value === 'string' &&
      (!value || clean(value))
    )
      changes[name] = clean(value)
    else
      throw Error(
        name === 'insertHtml'
          ? 'Cannot insert here. Clear the selection or request a replacement.'
          : 'Could not verify ' +
              name +
              '. Check the instruction and addresses.',
      )
  }
  if (!Object.keys(changes).length) throw Error('No changes suggested.')
  if ('insertHtml' in changes && 'bodyHtml' in changes)
    throw Error('Conflicting body edits. Try again.')
  return changes
}

function bodyTarget(editor) {
  const selection = editor.ownerDocument.getSelection()
  if (!selection.rangeCount) return null
  const range = selection.getRangeAt(0)
  if (!editor.contains(range.commonAncestorContainer)) return null
  return {
    field: 'Message body',
    range: range.cloneRange(),
    html: editor.innerHTML,
  }
}

// Use the popup's highlight registry. Never add markers to the saved HTML.
function BodyMarker({ range, editor }) {
  const caret = useRef()
  useEffect(() => {
    const doc = editor.current.ownerDocument
    const win = doc.defaultView
    if (!range.collapsed) {
      if (!win.CSS.highlights) return
      win.CSS.highlights.set('assist', new win.Highlight(range))
      return () => win.CSS.highlights.delete('assist')
    }
    const paper = editor.current.closest('.paper')
    const marker = caret.current
    function position() {
      const bounds = paper.getBoundingClientRect()
      const rect =
        range.getClientRects()[0] ??
        range.startContainer.getBoundingClientRect?.()
      marker.hidden =
        !rect ||
        rect.top < bounds.top ||
        rect.top >= bounds.bottom ||
        doc.activeElement === editor.current
      if (!marker.hidden)
        Object.assign(marker.style, {
          left: rect.left + 'px',
          top: rect.top + 'px',
          height: Math.min(rect.height || 18, 24) + 'px',
        })
    }
    const observer = new win.ResizeObserver(position)
    observer.observe(paper)
    doc.addEventListener('scroll', position, true)
    doc.addEventListener('focusin', position)
    position()
    return () => {
      observer.disconnect()
      doc.removeEventListener('scroll', position, true)
      doc.removeEventListener('focusin', position)
    }
  }, [range, editor])
  return (
    <small>
      {range.collapsed ? 'Cursor saved' : 'Selected text'}
      <i hidden ref={caret} className="ai-caret" />
    </small>
  )
}

export function useAssist({
  service,
  accounts,
  accountId,
  mail,
  pending,
  bcc,
  editor,
  edit,
  finishing,
  update,
  type,
  toggle,
}) {
  const [target, open] = useState(null)
  const [surfaceState, setSurfaceState] = useState(() =>
    loadSurfaceState('composer'),
  )
  const [includePref, setIncludePref] = useState(
    () => loadAiState().preferences.includeConversation !== false,
  )
  const [settings, showSettings] = useState(false)
  const [expanded, expand] = useState(
    () => localStorage.getItem('aiExpanded') === 'true',
  )
  const { catalog, loading: loadingCatalog, refreshAll, addManualModel } =
    useAiCatalog(service, !!target)
  const resolved = React.useMemo(
    () => resolveSurfaceSelection(catalog, surfaceState, 'composer'),
    [catalog, surfaceState],
  )
  const include = includePref
  const [scope, setScope] = useState('current')
  const instructionBox = useRef(null)
  const [exchange, setExchange] = useState(null)
  const [followUp, setFollowUp] = useState(false)
  const [copied, setCopied] = useState(false)
  const [status, progress] = useState('')
  const [approval, prompt] = useState(null)
  const [working, work] = useState(false)
  const [lastRequest, setLastRequest] = useState(null)
  const [error, fail] = useState('')
  const active = useRef(null),
    past = useRef([]),
    future = useRef([])
  useEffect(() => () => active.current?.abort(), [])
  const visible = !!target
  const tracking = useRef(false)
  useEffect(() => {
    if (!visible) return
    tracking.current = true
    const body = editor.current
    const doc = body.ownerDocument
    function remember(e) {
      if (
        !tracking.current ||
        active.current ||
        (e.type !== 'blur' && doc.activeElement !== body)
      )
        return
      const next = bodyTarget(body)
      if (next) open(next)
    }
    doc.addEventListener('selectionchange', remember)
    body.addEventListener('blur', remember)
    return () => {
      doc.removeEventListener('selectionchange', remember)
      body.removeEventListener('blur', remember)
    }
  }, [visible, editor])
  function show() {
    const doc = editor.current.ownerDocument
    const body =
      doc.activeElement === editor.current ? bodyTarget(editor.current) : null
    open(
      body ?? { field: doc.activeElement.getAttribute('aria-label') || 'Body' },
    )
    fail('')
  }
  function stop() {
    prompt(null)
    active.current?.abort()
    active.current = null
    work(false)
  }
  function close(restore = target.range) {
    tracking.current = false
    stop()
    setExchange(null)
    setFollowUp(false)
    open(null)
    const body = editor.current
    if (!body) return
    body.focus()
    if (restore && body.contains(restore.commonAncestorContainer)) {
      const selection = body.ownerDocument.getSelection()
      selection.removeAllRanges()
      selection.addRange(restore)
    }
  }
  function snapshot() {
    const { account, to, cc, bcc: hidden, subject } = mail
    return {
      values: { account, to, cc, bcc: hidden, subject },
      pending,
      bcc,
      html: editor.current.innerHTML,
    }
  }
  function apply(state) {
    if (editor.current.innerHTML !== state.html)
      editor.current.innerHTML = state.html
    type(state.pending)
    toggle(state.bcc)
    update(state.values)
  }
  function history(redo) {
    const source = redo ? future.current : past.current
    const step = source.at(-1)
    // Leave newer manual edits to the browser until we reach the AI edit.
    if (
      !step ||
      JSON.stringify(snapshot()) !==
        JSON.stringify(step[redo ? 'before' : 'after'])
    )
      return false
    apply(step[redo ? 'after' : 'before'])
    ;(redo ? past.current : future.current).push(source.pop())
    return true
  }
  async function submit(e) {
    e.preventDefault()
    const instruction = e.currentTarget.elements.instruction.value.trim()
    if (!instruction || active.current || resolved.status !== 'ready') return
    const snap = {
      connectionId: resolved.selection.connectionId,
      familyId: resolved.selection.familyId,
      effort: resolved.selection.effort,
      connectionRevision: resolved.connection?.revision,
      displayName: resolved.selection.displayName,
    }
    const controller = new AbortController()
    active.current = controller
    work(true)
    fail('')
    try {
      const before = snapshot(),
        version = edit.current
      const request = context(mail, pending, accounts, instruction, include)
      if (followUp && exchange) request.previousExchange = exchange
      request.draft.bodyHtml = clean(before.html)
      request.focusedField = target.field
      const range = target.range
      if (range) {
        if (target.html !== before.html)
          throw Error('Draft changed. Reopen AI Assist.')
        const prefix = range.cloneRange()
        prefix.selectNodeContents(editor.current)
        prefix.setEnd(range.startContainer, range.startOffset)
        request.cursor = prefix.toString().length
        request.selection = range.toString()
        request.beforeCursor = prefix.toString().slice(-160)
        const suffix = range.cloneRange()
        suffix.selectNodeContents(editor.current)
        suffix.setStart(range.endContainer, range.endOffset)
        request.afterSelection = suffix.toString().slice(0, 160)
      }
      const signal = controller.signal
      function ask(title, detail, action) {
        signal.throwIfAborted()
        return new Promise((resolve) => {
          const cancel = () => resolve(false)
          signal.addEventListener('abort', cancel, { once: true })
          prompt({
            title,
            detail,
            action,
            answer(value) {
              signal.removeEventListener('abort', cancel)
              prompt(null)
              resolve(value)
            },
          })
        })
      }
      const result = await research({
        request,
        service,
        connectionId: snap.connectionId,
        familyId: snap.familyId,
        connectionRevision: snap.connectionRevision,
        effort: snap.effort,
        signal,
        progress,
        ask,
        account:
          scope === 'off'
            ? null
            : scope === 'all'
              ? ''
              : accountId(mail.account),
      })
      if (controller.signal.aborted || finishing.current) return
      setLastRequest({
        usage: result?.usage,
        model: snap.displayName || snap.familyId || 'Codex default',
        effort: snap.effort,
      })
      if (edit.current !== version)
        throw Error('Draft changed. Reopen AI Assist to try again.')
      const answer = result.edit?.answer
      if (typeof answer === 'string' && answer.trim()) {
        setExchange({ question: instruction, answer: answer.trim() })
        setCopied(false)
        setFollowUp(false)
        return
      }
      const { bodyHtml, insertHtml, ...values } = validate(
        result.edit,
        request,
        result.addresses,
      )
      const found = new Set([...result.addresses].map(key))
      const additions = fields.flatMap((field) =>
        splitAddresses(values[key(field)])
          .filter(
            (email) =>
              found.has(key(email)) &&
              !request.draft[key(field)].map(key).includes(key(email)),
          )
          .map((email) => field + ' · ' + email),
      )
      if (additions.length) {
        progress('Checking recipients…')
        if (
          !(await ask(
            'Add these recipients?',
            additions.join(', '),
            'Add recipients',
          ))
        )
          return
        if (signal.aborted || finishing.current) return
        if (edit.current !== version)
          throw Error('Draft changed. Reopen AI Assist to try again.')
      }
      commit(before, values, bodyHtml, insertHtml, !!request.selection)
    } catch (err) {
      if (!controller.signal.aborted) fail(err.message)
    } finally {
      if (active.current === controller) {
        active.current = null
        work(false)
      }
    }
  }
  function commit(before, values, bodyHtml, insertHtml, replaceSelection) {
    const next = { ...pending }
    for (const field of fields) if (key(field) in values) next[field] = ''
    const body = editor.current
    let range = target.range
    let content = bodyHtml ?? before.html
    if (
      insertHtml !== undefined ||
      (bodyHtml !== undefined && replaceSelection)
    ) {
      if (!range) {
        range = body.ownerDocument.createRange()
        range.selectNodeContents(body)
        range.collapse(false)
      }
      const fragment = range.createContextualFragment(insertHtml ?? bodyHtml)
      const last = fragment.lastChild
      range.deleteContents()
      range.insertNode(fragment)
      if (last) range.setStartAfter(last)
      range.collapse(true)
      content = body.innerHTML
    }
    const after = {
      values: { ...before.values, ...values },
      pending: next,
      bcc: bcc || !!values.bcc,
      html: content,
    }
    apply(after)
    after.html = body.innerHTML
    past.current.push({ before, after })
    if (past.current.length > 20) past.current.shift()
    future.current = []
    close(bodyHtml !== undefined && !replaceSelection ? null : range)
  }
  function selectModel(nextSel) {
    const prev = surfaceState.selection
    if (
      prev?.connectionId !== nextSel.connectionId ||
      prev?.familyId !== nextSel.familyId
    ) {
      setExchange(null)
      setFollowUp(false)
    }
    const updated = persistSurfaceSelection('composer', nextSel)
    setSurfaceState(updated)
  }
  function changeEffort(nextEffort) {
    if (!resolved?.selection) return
    const nextSel = { ...resolved.selection, effort: nextEffort }
    const updated = persistSurfaceSelection('composer', nextSel)
    setSurfaceState(updated)
  }
  function insertAnswer() {
    const before = snapshot()
    if (target.range && target.html !== before.html)
      return fail('Draft changed. Choose an insertion point in the message.')
    const text = editor.current.ownerDocument.createElement('div')
    text.textContent = exchange.answer
    const html = text.innerHTML.replace(/\r?\n/g, '<br>')
    commit(
      before,
      {},
      undefined,
      !target.range && before.html ? '<div>' + html + '</div>' : html,
      false,
    )
  }
  async function copyAnswer() {
    try {
      await editor.current.ownerDocument.defaultView.navigator.clipboard.writeText(
        exchange.answer,
      )
      setCopied(true)
    } catch {
      fail('Clipboard unavailable. Select the answer and press Ctrl+C.')
    }
  }
  function keyboard(e) {
    if (!service) return
    if (target && e.key === 'Escape') {
      e.preventDefault()
      close()
      return
    }
    if (!e.ctrlKey) return
    const k = key(e.key)
    if (k === 'k') {
      e.preventDefault()
      if (!target) show()
      else
        editor.current.ownerDocument.querySelector('.assist textarea')?.focus()
    }
    if (!target && ['z', 'y'].includes(k) && history(k === 'y' || e.shiftKey))
      e.preventDefault()
  }
  const bar = (
    <>
      {target && (
        <form className="assist" onSubmit={submit}>
          <div className="ai-prompt">
            <textarea
              rows={expanded ? 12 : 5}
              onKeyDown={(e) => {
                if (
                  e.ctrlKey &&
                  e.key === 'Enter' &&
                  !e.nativeEvent.isComposing
                ) {
                  e.preventDefault()
                  e.currentTarget.form.requestSubmit()
                }
              }}
              autoFocus
              ref={instructionBox}
              name="instruction"
              aria-label="AI instruction"
              placeholder={
                followUp
                  ? 'Ask about the previous answer…'
                  : 'Ask a question or describe a draft edit…'
              }
              readOnly={working}
            />
            <button
              type="button"
              title={expanded ? 'Collapse prompt' : 'Expand prompt'}
              onClick={() => {
                localStorage.setItem('aiExpanded', String(!expanded))
                expand(!expanded)
              }}
            >
              {expanded ? <Minimize2 /> : <Maximize2 />}
            </button>
          </div>
          {target.range && <BodyMarker range={target.range} editor={editor} />}
          <AiModelPicker
            surface="composer"
            label="Model"
            catalog={catalog}
            loading={loadingCatalog}
            resolved={resolved}
            recents={surfaceState.recents}
            effortByModel={surfaceState.effortByModel}
            disabled={working}
            onSelect={selectModel}
            onEffortChange={changeEffort}
            onManageProviders={() => showSettings(true)}
            onRetry={refreshAll}
            onAddManualModel={addManualModel}
          />
          {mail.quote && (
            <label>
              <input
                type="checkbox"
                checked={include}
                disabled={working}
                onChange={(e) => setIncludePref(e.target.checked)}
              />
              Include conversation
            </label>
          )}
          <button
            type="button"
            disabled={working}
            title="AI Assist settings"
            onClick={() => showSettings(true)}
          >
            <Settings />
          </button>
          <select
            aria-label="Mail search"
            disabled={working}
            value={scope}
            onChange={(e) => setScope(e.target.value)}
            title="Matching mail and message text may be sent to the selected AI provider"
          >
            <option value="current">Search this account</option>
            {accounts.length > 1 && (
              <option value="all">Search all accounts</option>
            )}
            <option value="off">Mail search off</option>
          </select>
          <div className="ai-actions">
            {working ? (
              <button type="button" className="ai-primary" onClick={stop}>
                Stop
              </button>
            ) : (
              <>
                <button type="button" onClick={() => close()}>
                  Cancel
                </button>
                <button
                  className="ai-primary"
                  disabled={working || resolved.status !== 'ready'}
                >
                  <Sparkles />
                  Apply <small>Ctrl ↵</small>
                </button>
              </>
            )}
          </div>
          {exchange && (
            <section className="ai-answer" aria-label="AI answer">
              <div aria-live="polite">{exchange.answer}</div>
              <div className="ai-actions">
                <button type="button" disabled={working} onClick={insertAnswer}>
                  {target.range && !target.range.collapsed
                    ? 'Replace selection'
                    : 'Insert into draft'}
                </button>
                <button type="button" onClick={copyAnswer}>
                  {copied ? 'Copied' : 'Copy'}
                </button>
                <button
                  type="button"
                  disabled={working}
                  onClick={() => {
                    setFollowUp(!followUp)
                    if (
                      instructionBox.current.value.trim() === exchange.question
                    )
                      instructionBox.current.value = ''
                    instructionBox.current.focus()
                    fail('')
                  }}
                >
                  {followUp ? 'New question' : 'Ask follow-up'}
                </button>
              </div>
            </section>
          )}
          {working && (
            <div className="ai-progress" role="status">
              {approval ? (
                <>
                  <span>
                    {approval.title} <bdi>{approval.detail}</bdi>
                  </span>
                  <button type="button" onClick={() => approval.answer(false)}>
                    Decline
                  </button>
                  <button
                    type="button"
                    className="ai-primary"
                    onClick={() => approval.answer(true)}
                  >
                    {approval.action}
                  </button>
                </>
              ) : (
                status
              )}
            </div>
          )}
          {(resolved.status === 'unavailable' ||
            resolved.status === 'empty') && (
            <div className="ai-picker-warning" role="alert">
              <span>{resolved.reason}</span>
              {resolved.action === 'retry' && (
                <button type="button" onClick={refreshAll}>
                  Retry
                </button>
              )}
              <button type="button" onClick={() => showSettings(true)}>
                Manage providers
              </button>
            </div>
          )}
          {error && <span role="alert">{error}</span>}
        </form>
      )}
      {settings && (
        <AiSettings
          service={service}
          close={(next) => {
            if (next && typeof next.include === 'boolean')
              setIncludePref(next.include)
            showSettings(false)
          }}
        />
      )}
    </>
  )
  return {
    show,
    bar,
    keyboard,
    history,
    lastRequest,
    openSettings: () => showSettings(true),
  }
}
