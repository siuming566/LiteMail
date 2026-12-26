import React, { useState } from 'react'

export const splitAddresses = (value) =>
  (value || '')
    .split(/[,;\n]/)
    .map((s) => s.trim())
    .filter(Boolean)
export const valid = (email) => /^[^\s@,;]+@[^\s@,;]+\.[^\s@,;]+$/.test(email)

export default function Recipients({
  label,
  value,
  pending,
  contacts,
  onChange,
  children,
}) {
  const [active, highlight] = useState(0)
  const [focused, focus] = useState(false)
  const list = splitAddresses(value)
  const query = pending.trim().toLowerCase()
  const choices = React.useMemo(() => {
    if (!focused || !query) return []
    const selected = new Set(splitAddresses(value.toLowerCase()))
    const seen = new Set()
    const prefix = [],
      other = []
    for (const [email, name] of Object.entries(contacts)) {
      const key = email.toLowerCase()
      if (!valid(email) || selected.has(key) || seen.has(key)) continue
      seen.add(key)
      const text = (name || '').toLowerCase()
      if (key.startsWith(query) || text.startsWith(query)) prefix.push(email)
      else if (key.includes(query) || text.includes(query)) other.push(email)
      if (prefix.length === 6) break
    }
    return [...prefix, ...other].slice(0, 6)
  }, [contacts, focused, query, value])
  const suggestions = focused && pending && choices.length > 0
  function add(text) {
    const emails = splitAddresses(text)
    if (!emails.every(valid)) return
    onChange([...new Set([...list, ...emails])].join(', '), '')
    highlight(0)
  }
  function remove(email) {
    onChange(list.filter((x) => x !== email).join(', '), pending)
  }
  return (
    <div className="field">
      <span>{label}</span>
      <div className="addresses">
        {list.map((email) => (
          <button
            key={email}
            className="chip"
            title={email}
            aria-label={'Remove ' + email}
            onClick={() => remove(email)}
          >
            {contacts[email] || email} <span>×</span>
          </button>
        ))}
        <div className="entry">
          <input
            aria-label={label}
            autoComplete="off"
            placeholder={label === 'To' ? 'Add recipient' : 'Optional'}
            value={pending}
            onChange={(e) => {
              highlight(0)
              onChange(value, e.target.value)
            }}
            onFocus={() => focus(true)}
            onBlur={() => {
              focus(false)
              if (pending) add(pending)
            }}
            onKeyDown={(e) => {
              if (suggestions && ['ArrowUp', 'ArrowDown'].includes(e.key)) {
                e.preventDefault()
                highlight(
                  (active + (e.key === 'ArrowDown' ? 1 : -1) + choices.length) %
                    choices.length,
                )
              } else if (
                ['Enter', ',', ';'].includes(e.key) ||
                (suggestions && e.key === 'Tab')
              ) {
                e.preventDefault()
                add(
                  suggestions && !valid(pending)
                    ? choices[active] || choices[0]
                    : pending,
                )
              } else if (e.key === 'Backspace' && !pending && list.length)
                remove(list.at(-1))
              else if (e.key === 'Escape') focus(false)
            }}
          />
          {suggestions && (
            <div className="popup suggestions">
              {choices.map((email, i) => (
                <button
                  key={email}
                  className={i === active ? 'selected' : ''}
                  onMouseDown={(e) => e.preventDefault()}
                  onClick={() => add(email)}
                >
                  {contacts[email] ? contacts[email] + ' · ' : ''}
                  {email}
                </button>
              ))}
            </div>
          )}
        </div>
      </div>
      {children}
    </div>
  )
}
