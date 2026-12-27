import React, { useRef, useState } from 'react'
import { Bold, Italic, Underline, Plus } from 'lucide-react'
import { clean } from './MessageBody'

export default function IdentitySettings({ account, service, refresh, done }) {
  const [rows, setRows] = useState(
    account.identities?.length
      ? account.identities
      : [
          {
            id: 'primary',
            name: account.name || account.email,
            email: account.email,
            default: true,
          },
        ],
  )
  const [selected, select] = useState(rows[0].id)
  const [busy, wait] = useState(false)
  const [error, report] = useState('')
  const signature = useRef(null)
  const sender = rows.find((row) => row.id === selected)
  function edit(patch) {
    setRows((current) =>
      current.map((row) => (row.id === selected ? { ...row, ...patch } : row)),
    )
  }
  async function save(event) {
    event.preventDefault()
    wait(true)
    report('')
    try {
      await service.api('accounts/' + account.id + '/identities', {
        method: 'PUT',
        body: rows,
      })
      refresh()
      if (done) done()
      else report('Sender identities saved.')
    } catch (error) {
      report(error.message)
    } finally {
      wait(false)
    }
  }
  return (
    <form className="identity-settings" onSubmit={save}>
      <div className="settings-section-title">
        <h3>Sender identities</h3>
        <button
          type="button"
          disabled={busy}
          onClick={() => {
            const id = crypto.randomUUID()
            setRows([
              ...rows,
              { id, name: '', email: '', replyTo: '', signature: '' },
            ])
            select(id)
          }}
        >
          <Plus size={16} /> Add identity
        </button>
      </div>
      <div className="identity-list">
        {rows.map((row) => (
          <button
            type="button"
            key={row.id}
            aria-pressed={selected === row.id}
            onClick={() => select(row.id)}
          >
            <span className="identity-avatar">
              {(row.name || '?')
                .split(/\s+/)
                .slice(0, 2)
                .map((word) => word[0])
                .join('')
                .toUpperCase()}
            </span>
            <span>
              <strong>{row.name || 'New identity'}</strong>
              {row.default && (
                <small className="identity-default">Default</small>
              )}
              <small>{row.email}</small>
            </span>
          </button>
        ))}
      </div>
      <div className="identity-fields">
        <label>
          Display name
          <input
            required
            maxLength={200}
            value={sender.name}
            onChange={(e) => edit({ name: e.target.value })}
          />
        </label>
        <label>
          Email address
          <input
            required
            type="email"
            readOnly={sender.id === 'primary'}
            value={sender.email}
            onChange={(e) => edit({ email: e.target.value })}
          />
        </label>
      </div>
      <label>
        Reply-To
        <input
          type="email"
          placeholder="Same as sender"
          value={sender.replyTo || ''}
          onChange={(e) => edit({ replyTo: e.target.value })}
        />
      </label>
      <div>
        <span id="signature-label">Signature</span>
        <div className="signature-box">
          <div className="signature-tools">
            {[
              [Bold, 'bold'],
              [Italic, 'italic'],
              [Underline, 'underline'],
            ].map(([Icon, command]) => (
              <button
                key={command}
                type="button"
                aria-label={command}
                onMouseDown={(e) => e.preventDefault()}
                onClick={() => {
                  signature.current.focus()
                  document.execCommand(command)
                  edit({ signature: clean(signature.current.innerHTML) })
                }}
              >
                <Icon size={16} />
              </button>
            ))}
          </div>
          <Signature
            key={selected}
            editor={signature}
            initial={sender.signature}
            change={(value) => edit({ signature: value })}
          />
        </div>
      </div>
      <div className="settings-section-title">
        <button
          type="button"
          disabled={sender.default || busy}
          onClick={() =>
            setRows(
              rows.map((row) => ({ ...row, default: row.id === selected })),
            )
          }
        >
          Make default
        </button>
        {sender.id !== 'primary' && (
          <button
            type="button"
            disabled={busy}
            onClick={() => {
              setRows(
                rows
                  .filter((row) => row.id !== selected)
                  .map((row) =>
                    sender.default
                      ? { ...row, default: row.id === 'primary' }
                      : row,
                  ),
              )
              select('primary')
            }}
          >
            Remove identity
          </button>
        )}
      </div>
      {error && (
        <span role={error.endsWith('saved.') ? 'status' : 'alert'}>
          {error}
        </span>
      )}
      <div className="policy">
        {done && (
          <button type="button" disabled={busy} onClick={done}>
            Skip for now
          </button>
        )}
        <button className="primary push" disabled={busy}>
          {done ? 'Continue' : 'Save changes'}
        </button>
      </div>
    </form>
  )
}

function Signature({ editor, initial, change }) {
  const [html] = useState(() => clean(initial || ''))
  React.useLayoutEffect(() => {
    editor.current.innerHTML = html
  }, [editor, html])
  return (
    <div
      ref={editor}
      role="textbox"
      aria-labelledby="signature-label"
      aria-multiline="true"
      contentEditable
      onInput={(e) => change(clean(e.currentTarget.innerHTML))}
    />
  )
}
