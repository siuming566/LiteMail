import React, { useState } from 'react'
export default function Drop({ label, children, items, disabled }) {
  const [open, toggle] = useState(false)
  return (
    <div
      className="drop"
      onBlur={(e) => {
        if (!e.currentTarget.contains(e.relatedTarget)) toggle(false)
      }}
      onKeyDown={(e) => {
        if (e.key === 'Escape') toggle(false)
      }}
    >
      <button
        title={label}
        aria-expanded={open}
        disabled={disabled}
        onClick={() => toggle(!open)}
      >
        {children}
      </button>
      {open && (
        <div className="popup">
          {items.map(([text, fn]) => (
            <button
              key={text}
              disabled={!fn}
              onClick={() => {
                toggle(false)
                fn()
              }}
            >
              {text}
            </button>
          ))}
        </div>
      )}
    </div>
  )
}
