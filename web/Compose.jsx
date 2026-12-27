import React, { useState, useRef, useEffect } from 'react'
import {
  SendHorizontal,
  Save,
  Paperclip,
  Sparkles,
  Trash2,
  X,
} from 'lucide-react'
import { useMailbox } from './Mailbox'
import { clean, Quote } from './MessageBody'
import Drop from './Drop'
import Format from './Format'
import { useAssist } from './Assist'
import { LastUsage } from './AiSettings'
import Recipients, { valid, splitAddresses } from './Recipients'
import './compose.css'

const fields = ['To', 'Cc', 'Bcc']
const zoomLevels = [75, 90, 100, 110, 125, 150, 200]
export default function Compose({ id, initial, contacts, save, error, close }) {
  const { accounts, address, service, accountId, senders } = useMailbox()
  const [history, setHistory] = useState({})
  useEffect(() => {
    if (!service) return
    const controller = new AbortController()
    service
      .api('contacts', { signal: controller.signal })
      .then(setHistory)
      .catch(() => {}) // Current-page suggestions still work offline.
    return () => controller.abort()
  }, [service])
  const directory = React.useMemo(
    () => ({ ...history, ...contacts }),
    [history, contacts],
  )
  const signatureKey = (i) =>
    'signature-' + (service ? 'service-' + accountId(i) : i)
  const defaultSignature = service ? '' : 'Kind regards,\nTaylor'
  const [mail, set] = useState(initial)
  const choices = accounts.flatMap((label, account) => {
    const identities = senders?.(account) || []
    return identities.length
      ? identities.map((identity) => ({
          ...identity,
          account,
          label: identity.name + ' · ' + identity.email,
        }))
      : [
          {
            account,
            id: '',
            label: service ? label : label + ' · ' + address(account),
          },
        ]
  })
  const selected =
    choices.find((s) => s.account === mail.account && s.id === mail.identity) ||
    choices.find((s) => s.account === mail.account && s.default) ||
    choices.find((s) => s.account === mail.account)
  const [pending, type] = useState({ To: '', Cc: '', Bcc: '' })
  const [bcc, toggle] = useState(!!initial.bcc)
  const [zoom, scale] = useState(() => {
    const value = Number(localStorage.getItem('composeZoom'))
    return zoomLevels.includes(value) ? value : 100
  })
  const [status, report] = useState(
    initial.id ? 'Draft saved' : service ? 'New draft' : 'Local only',
  )
  const [busy, freeze] = useState(false)
  const writes = useRef(Promise.resolve())
  const revision = useRef(initial.revision ?? 0)
  const edit = useRef(0)
  const finishing = useRef(false)
  const [version, bump] = useState(0)
  const [spell, check] = useState(
    () => localStorage.getItem('spellCheck') !== 'false',
  )
  const editor = useRef(),
    picker = useRef(),
    to = useRef(),
    dirty = useRef(false)
  const doc = () => editor.current.ownerDocument
  const win = () => doc().defaultView
  const startingHTML = useRef(null)
  if (startingHTML.current === null)
    startingHTML.current = clean(initial.html || '')
  function touched() {
    edit.current++
    dirty.current = true
    report('Unsaved changes')
    bump((n) => n + 1)
  }
  function update(values) {
    set((m) => ({ ...m, ...values }))
    touched()
  }
  function run(command, arg) {
    if (
      /^(undo|redo)$/i.test(command) &&
      assist.history(command.toLowerCase() === 'redo')
    )
      return
    editor.current.focus()
    doc().execCommand(command, false, arg)
  }
  function attach(files) {
    if (files.length) update({ files: [...mail.files, ...files] })
  }
  function signature() {
    if (selected?.signature) {
      run('insertHTML', '<br>' + clean(selected.signature))
      return
    }
    run(
      'insertText',
      '\n' +
        (localStorage.getItem(signatureKey(mail.account)) || defaultSignature),
    )
  }
  function configure() {
    const key = signatureKey(mail.account)
    const text = win().prompt(
      'Signature for ' + accounts[mail.account] + ' (use | for line breaks)',
      (localStorage.getItem(key) || defaultSignature).replaceAll('\n', ' | '),
    )
    if (text !== null)
      localStorage.setItem(
        key,
        text
          .split('|')
          .map((s) => s.trim())
          .join('\n'),
      )
  }
  function enqueue(next, action) {
    if (finishing.current) return
    const snapshot = edit.current
    if (action !== 'auto') {
      finishing.current = true
      freeze(true)
    }
    dirty.current = true
    report(action === 'discard' ? 'Discarding…' : 'Saving…')
    writes.current = writes.current
      .then(async () => {
        if (service && action === 'finish' && next.folder === 'Sent') {
          report('Checking automation…')
          const { warnings } = await service.api('automation/before-send', {
            method: 'POST',
            body: {
              account: accountId(next.account),
              to: next.to, cc: next.cc, subject: next.subject || '',
              body: next.body, files: next.files.map(file => file.name),
            },
          })
          if (warnings.length && !win().confirm(warnings.join('\n\n') + '\n\nSend anyway?')) {
            finishing.current = false
            freeze(false)
            report('Send cancelled')
            return
          }
        }
        const result = await save(
          { ...next, revision: revision.current },
          action,
        )
        if (result) revision.current = result.revision
        if (
          snapshot === edit.current &&
          (!finishing.current || action !== 'auto')
        ) {
          dirty.current = false
          report('Draft saved')
        }
        if (action !== 'auto') close()
      })
      .catch((e) => {
        if (action !== 'auto') {
          finishing.current = false
          freeze(false)
        }
        dirty.current = true
        report(
          e.status === 409 || e.status === 400
            ? e.message
            : 'Save failed · Retry or copy your changes',
        )
      })
  }
  function persist(action) {
    const recipients = {}
    for (const field of fields) {
      const name = field.toLowerCase()
      const emails = splitAddresses([mail[name], pending[field]].join(','))
      if (
        action === 'send' &&
        (!emails.every(valid) || (field === 'To' && !emails.length))
      ) {
        report('Enter a valid ' + field + ' address')
        doc()
          .querySelector('input[aria-label="' + field + '"]')
          .focus()
        return
      }
      recipients[name] = [...new Set(emails)].join(', ')
    }
    const body = editor.current.innerText
    if (
      action === 'send' &&
      !mail.files.length &&
      /\battach(?:ed|ment|ments|ing)?\b/i.test(body) &&
      !win().confirm(
        service
          ? 'No file is attached. Send anyway?'
          : 'No file is attached. Save in Sent anyway?',
      )
    )
      return
    const next = {
      ...mail,
      ...recipients,
      id,
      name: 'Me',
      from: selected?.email || address(mail.account),
      identity: mail.identity || selected?.id || undefined,
      date: Date.now(),
      unread: false,
      folder: action === 'send' ? 'Sent' : 'Drafts',
      body,
      html: clean(editor.current.innerHTML),
    }
    enqueue(next, action === 'auto' ? 'auto' : 'finish')
  }
  function discard() {
    if (
      (version || initial.id) &&
      !win().confirm('Discard this draft and its attachments?')
    )
      return
    enqueue({ id }, 'discard')
  }
  useEffect(() => {
    const child = win()
    function warn(e) {
      if (dirty.current) {
        e.preventDefault()
        e.returnValue = true
      }
    }
    child.addEventListener('beforeunload', warn)
    if (initial.to) editor.current.focus()
    else to.current.querySelector('input').focus()
    return () => child.removeEventListener('beforeunload', warn)
  }, [])
  useEffect(() => {
    if (!version) return
    const timer = setTimeout(() => {
      if (dirty.current && editor.current) persist('auto')
    }, 1200)
    return () => clearTimeout(timer)
  }, [version])
  const pick = () => picker.current.click()
  const assist = useAssist({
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
  })
  const draft = () => persist('draft')
  const menus = {
    File: [
      ['Save draft', draft],
      [service ? 'Send' : 'Send locally', () => persist('send')],
      ['Discard', discard],
    ],
    Edit: [
      ['Undo', () => run('undo')],
      ['Redo', () => run('redo')],
      [
        'Select reply',
        () => {
          editor.current.focus()
          doc().getSelection().selectAllChildren(editor.current)
        },
      ],
    ],
    Insert: [
      ['Attach files', pick],
      ['Signature', signature],
      ['Horizontal line', () => run('insertHorizontalRule')],
    ],
    Format: [
      ['Bold', () => run('bold')],
      ['Italic', () => run('italic')],
      ['Underline', () => run('underline')],
      ['Clear formatting', () => run('removeFormat')],
    ],
    Options: [
      [bcc ? 'Hide Bcc' : 'Show Bcc', () => toggle(!bcc)],
      ...(!service || !selected?.id ? [['Edit signature', configure]] : []),
      [
        spell ? 'Disable spell check' : 'Enable spell check',
        () => {
          localStorage.setItem('spellCheck', String(!spell))
          check(!spell)
        },
      ],
    ],
  }
  return (
    <div
      className="compose"
      inert={busy}
      lang="en-GB"
      onDragOver={(e) => e.preventDefault()}
      onDrop={(e) => {
        e.preventDefault()
        attach(e.dataTransfer.files)
      }}
      onKeyDown={(e) => {
        assist.keyboard(e)
        if (e.ctrlKey && e.key.toLowerCase() === 's') {
          e.preventDefault()
          if (dirty.current) persist('auto')
        }
      }}
    >
      <div className="compose-menu">
        {Object.entries(menus).map(([name, items]) => (
          <Drop key={name} label={name} items={items}>
            {name}
          </Drop>
        ))}
      </div>
      <div className="commands">
        <button
          className="send"
          title={
            service ? 'Queue for sending' : 'Send locally · No email delivered'
          }
          onClick={() => persist('send')}
        >
          <SendHorizontal />
          Send
        </button>
        <button onClick={draft}>
          <Save />
          Save draft
        </button>
        <i />
        <button onClick={pick}>
          <Paperclip />
          Attach
        </button>
        <input
          hidden
          type="file"
          multiple
          ref={picker}
          onChange={(e) => {
            attach(e.target.files)
            e.target.value = ''
          }}
        />
        <button onClick={signature}>Signature</button>
        <button
          disabled={!service}
          title={service ? 'AI Assist (Ctrl+K)' : 'Requires mail service'}
          onMouseDown={(e) => e.preventDefault()}
          onClick={assist.show}
        >
          <Sparkles />
          AI Assist
        </button>
        <button className="push" onClick={discard}>
          <Trash2 />
          Discard
        </button>
      </div>
      {assist.bar}
      <div className="field sender-field">
        <span>From</span>
        <select
          aria-label="From"
          title={address(mail.account)}
          value={
            mail.identity &&
            !choices.some(
              (s) => s.account === mail.account && s.id === mail.identity,
            )
              ? 'missing'
              : choices.indexOf(selected)
          }
          onChange={(e) => {
            const sender = choices[Number(e.target.value)]
            update({ account: sender.account, identity: sender.id })
          }}
        >
          {mail.identity &&
            !choices.some(
              (s) => s.account === mail.account && s.id === mail.identity,
            ) && (
              <option value="missing" disabled>
                Choose a sender identity
              </option>
            )}
          {choices.map((s, i) => (
            <option key={s.account + ':' + s.id} value={i}>
              {s.label}
            </option>
          ))}
        </select>
      </div>
      <div ref={to}>
        {fields
          .filter((f) => f !== 'Bcc' || bcc)
          .map((f) => (
            <Recipients
              key={f}
              label={f}
              contacts={directory}
              value={mail[f.toLowerCase()] || ''}
              pending={pending[f]}
              onChange={(value, text) => {
                type((old) => ({ ...old, [f]: text }))
                update({ [f.toLowerCase()]: value })
              }}
            >
              {f === 'To' && (
                <button
                  className="bcc-toggle"
                  aria-expanded={bcc}
                  onClick={() => toggle(!bcc)}
                >
                  Bcc
                </button>
              )}
            </Recipients>
          ))}
      </div>
      <div className="field">
        <span>Subject</span>
        <input
          placeholder="Add a subject"
          aria-label="Subject"
          value={mail.subject}
          onChange={(e) => update({ subject: e.target.value })}
        />
      </div>
      {!!mail.files.length && (
        <div className="files">
          {mail.files.map((file, i) => (
            <button
              key={i}
              title={'Remove ' + file.name}
              onClick={() =>
                update({ files: mail.files.filter((_, j) => i !== j) })
              }
            >
              <Paperclip />
              {file.name}　({Math.ceil(file.size / 1024)} KB)
              <X />
            </button>
          ))}
        </div>
      )}
      <Format run={run} />
      <div className="writing">
        <div className="paper">
          <div style={{ zoom: zoom / 100 }}>
            <div
              className="editor"
              role="textbox"
              aria-label="Message body"
              contentEditable
              suppressContentEditableWarning
              spellCheck={spell}
              ref={editor}
              onInput={touched}
              onPaste={(e) => {
                e.preventDefault()
                const clip = e.clipboardData
                const html = clip.getData('text/html')
                const text = clip.getData('text/plain').trim()
                const parsed =
                  html && new DOMParser().parseFromString(html, 'text/html')
                const copiedLink = parsed?.body.querySelector('a[href]')
                const url = /^https?:\/\/[^\s]+$/i.test(text)
                  ? text
                  : copiedLink &&
                      parsed.body.textContent.trim() ===
                        copiedLink.textContent.trim()
                    ? copiedLink.href
                    : ''
                if (url && /^https?:\/\//i.test(url)) {
                  const link = doc().createElement('a')
                  link.href = url
                  link.textContent = url
                  run('insertHTML', link.outerHTML)
                } else if (html) run('insertHTML', clean(html))
                else if (clip.files.length) attach(clip.files)
                else run('insertText', clip.getData('text/plain'))
              }}
              dangerouslySetInnerHTML={{ __html: startingHTML.current }}
            />
            <Quote message={mail.quote} />
          </div>
        </div>
      </div>
      <footer role="status">
        {error ? 'Storage failed · Changes in memory only' : status} · HTML
        format
        {!service && status !== 'Local only' && !error ? ' · Local only' : ''}
        <LastUsage request={assist.lastRequest} onClick={assist.openSettings} />
        <select
          aria-label="Zoom"
          value={zoom}
          onChange={(e) => {
            localStorage.setItem('composeZoom', e.target.value)
            scale(+e.target.value)
          }}
        >
          {zoomLevels.map((n) => (
            <option value={n} key={n}>
              {n}%
            </option>
          ))}
        </select>
      </footer>
    </div>
  )
}
