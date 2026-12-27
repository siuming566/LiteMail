import React, { useState, useEffect, useLayoutEffect, useRef } from 'react'

const defaults = [21.8, 55.5]
const clamp = (v, min, max) => Math.max(min, Math.min(max, v))

export function Panes({ children }) {
  const containerRef = useRef(null)
  const [width, resize] = useState(window.innerWidth)
  const [sizes, setSizes] = useState(() => {
    try {
      const sizes = JSON.parse(localStorage.getItem('dividers'))
      if (
        Array.isArray(sizes) &&
        sizes.length === 2 &&
        sizes.every(Number.isFinite)
      )
        return sizes
    } catch {
      /* Fall back to the default layout. */
    }
    return defaults
  })
  useEffect(() => {
    const el = containerRef.current
    if (!el || typeof ResizeObserver === 'undefined') {
      const measure = () => resize(window.innerWidth)
      window.addEventListener('resize', measure)
      return () => window.removeEventListener('resize', measure)
    }
    const ro = new ResizeObserver((entries) => {
      const w = entries[0]?.contentRect?.width
      if (w > 0) resize(w)
    })
    ro.observe(el)
    return () => ro.disconnect()
  }, [])
  const px = width / 100
  const first = clamp(sizes[0] * px, 190, width - 590)
  const second = clamp(sizes[1] * px, first + 265, width - 325)
  function persist(next) {
    setSizes(next)
    localStorage.setItem('dividers', JSON.stringify(next))
  }
  function divider(index, label, value, min, max) {
    function adjust(x) {
      const pos = clamp(x, min, max)
      persist(index ? [first / px, pos / px] : [pos / px, second / px])
    }
    return (
      <div
        className="divider"
        role="separator"
        aria-label={label}
        aria-orientation="vertical"
        aria-valuenow={Math.round(value)}
        aria-valuemin={min}
        aria-valuemax={max}
        title="Drag to resize · Double-click to reset"
        tabIndex={0}
        style={{ left: value }}
        onDoubleClick={() => persist(defaults)}
        onPointerDown={(e) => {
          if (e.button === 0) {
            e.preventDefault()
            e.currentTarget.setPointerCapture(e.pointerId)
          }
        }}
        onPointerMove={(e) => {
          if (e.currentTarget.hasPointerCapture(e.pointerId)) adjust(e.clientX)
        }}
        onKeyDown={(e) => {
          if (['ArrowLeft', 'ArrowRight'].includes(e.key)) {
            e.preventDefault()
            adjust(value + (e.key === 'ArrowLeft' ? -12 : 12))
          }
        }}
      />
    )
  }
  return (
    <div
      ref={containerRef}
      className="workspace"
      style={{ '--folders': first + 'px', '--list': second - first + 'px' }}
    >
      {children}
      {width > 900 && (
        <>
          {divider(0, 'Folder width', first, 190, second - 265)}
          {divider(1, 'Reading pane width', second, first + 265, width - 325)}
        </>
      )}
    </div>
  )
}

export function ContextMenu({ position, items, close }) {
  const ref = useRef()
  useLayoutEffect(() => {
    const el = ref.current
    el.style.left =
      Math.max(4, Math.min(position.x, innerWidth - el.offsetWidth - 6)) + 'px'
    el.style.top =
      Math.max(4, Math.min(position.y, innerHeight - el.offsetHeight - 6)) +
      'px'
    el.focus({ preventScroll: true })
  }, [position])
  useEffect(() => {
    function dismiss(e) {
      if (!ref.current?.contains(e.target)) close()
    }
    window.addEventListener('pointerdown', dismiss, true)
    window.addEventListener('scroll', dismiss, true)
    window.addEventListener('resize', close)
    window.addEventListener('blur', close)
    return () => {
      window.removeEventListener('pointerdown', dismiss, true)
      window.removeEventListener('scroll', dismiss, true)
      window.removeEventListener('resize', close)
      window.removeEventListener('blur', close)
    }
  }, [close])
  return (
    <div
      ref={ref}
      role="menu"
      tabIndex={-1}
      className="popup context"
      onBlur={(e) => {
        if (!e.currentTarget.contains(e.relatedTarget)) close()
      }}
      onKeyDown={(e) => {
        if (e.key === 'Escape') {
          e.stopPropagation()
          close()
        }
      }}
      onContextMenu={(e) => e.preventDefault()}
    >
      {items.map(([label, fn]) => (
        <button
          role="menuitem"
          key={label}
          disabled={!fn}
          onClick={() => {
            close()
            fn()
          }}
        >
          {label}
        </button>
      ))}
    </div>
  )
}
