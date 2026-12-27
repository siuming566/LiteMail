import React, { useEffect, useMemo, useRef, useState } from 'react'
import { Check, ChevronDown, Plus, RefreshCw, Search, Settings } from 'lucide-react'
import { formatEffort, getEligibleEntries, selectionKey } from './aiState'
import './ai-picker.css'

export default function AiModelPicker({
  surface,
  catalog,
  loading,
  resolved,
  recents = [],
  effortByModel = {},
  disabled = false,
  onSelect,
  onEffortChange,
  onManageProviders,
  onRetry,
  onAddManualModel,
  label = 'AI model',
}) {
  const [open, setOpen] = useState(false)
  const [query, setQuery] = useState('')
  const [highlightIndex, setHighlightIndex] = useState(0)
  const [menuStyle, setMenuStyle] = useState({})
  const [manualConnId, setManualConnId] = useState(null)
  const [manualValue, setManualValue] = useState('')
  const [manualError, setManualError] = useState('')
  const [manualBusy, setManualBusy] = useState(false)

  const wrapRef = useRef(null)
  const triggerRef = useRef(null)
  const menuRef = useRef(null)
  const searchRef = useRef(null)
  const optionRefs = useRef([])

  const connections = catalog?.connections || []
  const connById = useMemo(
    () => new Map(connections.map((c) => [c.id, c])),
    [connections],
  )
  const eligible = useMemo(
    () => getEligibleEntries(catalog, surface),
    [catalog, surface],
  )

  const duplicateNames = useMemo(() => {
    const counts = new Map()
    for (const e of eligible) {
      const k = e.displayName.toLowerCase()
      counts.set(k, (counts.get(k) || 0) + 1)
    }
    return new Set([...counts.entries()].filter(([, n]) => n > 1).map(([k]) => k))
  }, [eligible])

  const normalizedQuery = query.trim().toLowerCase()

  const filteredEntries = useMemo(() => {
    if (!normalizedQuery) return eligible
    return eligible.filter((entry) => {
      const conn = connById.get(entry.connectionId)
      const haystack = [
        entry.displayName,
        entry.familyId,
        conn?.name || '',
        conn?.kind || '',
        ...(entry.searchAliases || []),
      ]
        .join(' ')
        .toLowerCase()
      return haystack.includes(normalizedQuery)
    })
  }, [eligible, normalizedQuery, connById])

  const groupedSections = useMemo(() => {
    const sections = []
    if (!normalizedQuery && recents.length > 0) {
      const recentItems = []
      for (const r of recents.slice(0, 3)) {
        const entry = eligible.find(
          (e) => e.connectionId === r.connectionId && e.familyId === r.familyId,
        )
        if (!entry) continue
        const conn = connById.get(entry.connectionId)
        recentItems.push({
          key: `recent::${entry.connectionId}::${entry.familyId}`,
          entry,
          conn,
          recentEffort: r.effort,
          isRecent: true,
        })
      }
      if (recentItems.length > 0) {
        sections.push({ id: '__recent__', title: 'Recently used', items: recentItems })
      }
    }

    const byGroup = new Map()
    for (const entry of filteredEntries) {
      const conn = connById.get(entry.connectionId)
      if (!conn) continue
      if (!byGroup.has(conn.id)) {
        byGroup.set(conn.id, { id: conn.id, title: conn.name, conn, items: [] })
      }
      const group = byGroup.get(conn.id)
      if (!group.items.some((i) => i.entry.familyId === entry.familyId)) {
        group.items.push({
          key: `${conn.id}::${entry.familyId}`,
          entry,
          conn,
          isRecent: false,
        })
      }
    }
    for (const group of byGroup.values()) sections.push(group)

    // Also show enabled HTTP connections with no models (or unsupported discovery)
    // so users can add a manual model ID directly from the picker.
    if (!normalizedQuery && onAddManualModel) {
      for (const conn of connections) {
        if (!conn.enabled || conn.readOnly) continue
        if (!['compatible', 'anthropic', 'ollama'].includes(conn.kind)) continue
        if (!byGroup.has(conn.id)) {
          sections.push({ id: conn.id, title: conn.name, conn, items: [] })
        }
      }
    }
    return sections
  }, [normalizedQuery, recents, eligible, filteredEntries, connById, connections, onAddManualModel])

  const flatOptions = useMemo(
    () => groupedSections.flatMap((s) => s.items),
    [groupedSections],
  )

  const activeSel = resolved?.selection
  const activeEntry = resolved?.entry
  const activeConn = resolved?.connection

  const triggerText = useMemo(() => {
    if (resolved?.status === 'loading' && !activeSel) return 'Loading models…'
    if (activeSel?.displayName || activeSel?.familyId) {
      const base = activeSel.displayName || activeSel.familyId
      if (
        duplicateNames.has(base.toLowerCase()) &&
        (activeConn?.name || activeSel.connectionName)
      ) {
        return `${base} · ${activeConn?.name || activeSel.connectionName}`
      }
      return base
    }
    return 'Select model'
  }, [resolved?.status, activeSel, activeConn?.name, duplicateNames])

  const triggerTitle = useMemo(() => {
    const provider = activeConn?.name || activeSel?.connectionName
    if (!provider) return triggerText
    return `${triggerText} (${provider})`
  }, [triggerText, activeConn?.name, activeSel?.connectionName])

  const efforts = activeEntry?.efforts || []
  const showEffort = resolved?.status === 'ready' && efforts.length > 1

  function updatePosition() {
    const trigger = triggerRef.current
    if (!trigger) return
    const win = trigger.ownerDocument.defaultView
    const rect = trigger.getBoundingClientRect()
    const menuWidth = Math.min(320, win.innerWidth - 16)
    const spaceAbove = rect.top - 12
    const spaceBelow = win.innerHeight - rect.bottom - 12
    const preferAbove = spaceAbove >= 220 || spaceAbove >= spaceBelow
    const maxHeight = Math.max(140, Math.min(400, preferAbove ? spaceAbove : spaceBelow))
    let left = rect.left
    if (left + menuWidth > win.innerWidth - 8) left = Math.max(8, win.innerWidth - menuWidth - 8)
    if (left < 8) left = 8

    setMenuStyle(
      preferAbove
        ? {
            left: `${left}px`,
            bottom: `${win.innerHeight - rect.top + 6}px`,
            width: `${menuWidth}px`,
            maxHeight: `${maxHeight}px`,
          }
        : {
            left: `${left}px`,
            top: `${rect.bottom + 6}px`,
            width: `${menuWidth}px`,
            maxHeight: `${maxHeight}px`,
          },
    )
  }

  useEffect(() => {
    if (!open) return
    const trigger = triggerRef.current
    if (!trigger) return
    const doc = trigger.ownerDocument
    const win = doc.defaultView
    updatePosition()

    const initialIdx = flatOptions.findIndex(
      (opt) =>
        opt.entry.connectionId === activeSel?.connectionId &&
        opt.entry.familyId === activeSel?.familyId,
    )
    setHighlightIndex(initialIdx >= 0 ? initialIdx : 0)
    const timer = win.setTimeout(() => searchRef.current?.focus(), 0)

    function onDocMouseDown(e) {
      if (wrapRef.current?.contains(e.target) || menuRef.current?.contains(e.target)) return
      setOpen(false)
    }
    function onWinResize() {
      updatePosition()
    }
    doc.addEventListener('mousedown', onDocMouseDown)
    win.addEventListener('resize', onWinResize)
    doc.addEventListener('scroll', onWinResize, true)
    return () => {
      win.clearTimeout(timer)
      doc.removeEventListener('mousedown', onDocMouseDown)
      win.removeEventListener('resize', onWinResize)
      doc.removeEventListener('scroll', onWinResize, true)
    }
  }, [open])

  useEffect(() => {
    if (!open) return
    if (highlightIndex >= flatOptions.length) setHighlightIndex(0)
  }, [open, flatOptions.length, highlightIndex])

  useEffect(() => {
    if (!open) return
    optionRefs.current[highlightIndex]?.scrollIntoView?.({ block: 'nearest' })
  }, [open, highlightIndex])

  function closeMenu(returnFocus = true) {
    setOpen(false)
    setQuery('')
    setManualConnId(null)
    setManualValue('')
    setManualError('')
    if (returnFocus) triggerRef.current?.focus()
  }

  function chooseOption(opt) {
    const entry = opt.entry
    const conn = opt.conn
    const key = selectionKey(entry.connectionId, entry.familyId)
    const remembered = opt.recentEffort || effortByModel[key]
    const effList = entry.efforts || []
    const effort =
      effList.length === 0
        ? ''
        : remembered && effList.includes(remembered)
          ? remembered
          : effList.includes('medium')
            ? 'medium'
            : effList.includes('low')
              ? 'low'
              : effList[0]
    onSelect({
      connectionId: entry.connectionId,
      familyId: entry.familyId,
      effort,
      displayName: entry.displayName,
      connectionName: conn?.name || '',
    })
    closeMenu(true)
  }

  function handleMenuKeyDown(e) {
    if (e.key === 'Escape') {
      e.preventDefault()
      e.stopPropagation()
      closeMenu(true)
      return
    }
    if (manualConnId) return
    if (e.key === 'ArrowDown') {
      e.preventDefault()
      setHighlightIndex((i) => (flatOptions.length ? (i + 1) % flatOptions.length : 0))
    } else if (e.key === 'ArrowUp') {
      e.preventDefault()
      setHighlightIndex((i) =>
        flatOptions.length ? (i - 1 + flatOptions.length) % flatOptions.length : 0,
      )
    } else if (e.key === 'Home') {
      e.preventDefault()
      setHighlightIndex(0)
    } else if (e.key === 'End') {
      e.preventDefault()
      setHighlightIndex(Math.max(0, flatOptions.length - 1))
    } else if (e.key === 'Enter') {
      e.preventDefault()
      e.stopPropagation()
      const chosen = flatOptions[highlightIndex]
      if (chosen) chooseOption(chosen)
    } else if (e.key === 'Tab') {
      setOpen(false)
    }
  }

  async function submitManualModel(conn) {
    const id = manualValue.trim()
    if (!id || !onAddManualModel) return
    setManualBusy(true)
    setManualError('')
    try {
      await onAddManualModel(conn.id, id)
      onSelect({
        connectionId: conn.id,
        familyId: id,
        effort: '',
        displayName: id,
        connectionName: conn.name,
      })
      closeMenu(true)
    } catch (err) {
      setManualError(err.message || 'Could not add model ID.')
    } finally {
      setManualBusy(false)
    }
  }

  let optionCursor = 0
  return (
    <div className="ai-picker-wrap" ref={wrapRef}>
      <button
        type="button"
        ref={triggerRef}
        className={
          'ai-picker-trigger' + (resolved?.status === 'unavailable' ? ' is-unavailable' : '')
        }
        aria-label={`${label}: ${triggerTitle}`}
        aria-haspopup="listbox"
        aria-expanded={open}
        title={triggerTitle}
        disabled={disabled}
        onClick={() => (open ? closeMenu(false) : setOpen(true))}
        onKeyDown={(e) => {
          if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
            e.preventDefault()
            setOpen(true)
          }
        }}
      >
        <span className="ai-picker-trigger-label">{triggerText}</span>
        <ChevronDown size={14} aria-hidden="true" />
      </button>

      {showEffort && (
        <select
          className="ai-effort-select"
          aria-label={surface === 'chat' ? 'AI chat reasoning effort' : 'Reasoning effort'}
          value={activeSel.effort}
          disabled={disabled}
          onChange={(e) => onEffortChange(e.target.value)}
        >
          {efforts.map((lvl) => (
            <option key={lvl} value={lvl}>
              {formatEffort(lvl)}
            </option>
          ))}
        </select>
      )}

      {open && (
        <div
          ref={menuRef}
          className="ai-picker-menu"
          style={menuStyle}
          role="dialog"
          aria-label="Choose AI model"
          onKeyDown={handleMenuKeyDown}
        >
          <div className="ai-picker-search">
            <Search size={14} aria-hidden="true" />
            <input
              ref={searchRef}
              type="text"
              aria-label="Find a model"
              placeholder="Find a model"
              value={query}
              onChange={(e) => {
                setQuery(e.target.value)
                setHighlightIndex(0)
              }}
            />
          </div>

          <div className="ai-picker-list" role="listbox" aria-label="Models">
            {groupedSections.length === 0 && (
              <div className="ai-picker-empty">
                <span>
                  {loading
                    ? 'Loading models…'
                    : normalizedQuery
                      ? `No models match “${query.trim()}”.`
                      : 'No models available.'}
                </span>
                {onRetry && !loading && (
                  <button type="button" onClick={onRetry}>
                    <RefreshCw size={13} /> Refresh
                  </button>
                )}
              </div>
            )}

            {groupedSections.map((section) => {
              const showManualEntry =
                onAddManualModel &&
                section.conn &&
                !section.conn.readOnly &&
                ['compatible', 'anthropic', 'ollama'].includes(section.conn.kind)
              return (
                <div key={section.id} role="group" aria-label={section.title}>
                  <div className="ai-picker-group-label">{section.title}</div>
                  {section.items.map((opt) => {
                    const idx = optionCursor++
                    const isExactActive =
                      opt.entry.connectionId === activeSel?.connectionId &&
                      opt.entry.familyId === activeSel?.familyId
                    // Only show the active checkmark/fill once (in its provider group, not duplicated under Recently used).
                    const selected = isExactActive && !opt.isRecent
                    const highlighted = idx === highlightIndex
                    const showMeta = opt.isRecent || opt.entry.isAlias || opt.entry.source === 'manual'
                    return (
                      <button
                        type="button"
                        key={opt.key}
                        ref={(el) => {
                          optionRefs.current[idx] = el
                        }}
                        role="option"
                        aria-selected={selected}
                        className={
                          'ai-picker-option' +
                          (selected ? ' is-selected' : '') +
                          (highlighted ? ' is-highlighted' : '')
                        }
                        onMouseEnter={() => setHighlightIndex(idx)}
                        onClick={() => chooseOption(opt)}
                      >
                        <span className="ai-picker-option-text">
                          <span className="ai-picker-option-name">{opt.entry.displayName}</span>
                          {showMeta && (
                            <span className="ai-picker-option-meta">
                              {opt.isRecent
                                ? opt.conn?.name
                                : opt.entry.isAlias
                                  ? 'CLI alias'
                                  : opt.entry.availability === 'unlisted'
                                    ? 'Manual ID · not listed'
                                    : 'Manual ID'}
                            </span>
                          )}
                        </span>
                        {selected && <Check size={14} aria-hidden="true" />}
                      </button>
                    )
                  })}
                  {showManualEntry &&
                    (manualConnId === section.conn.id ? (
                      <div className="ai-picker-manual-form">
                        <input
                          type="text"
                          aria-label="Model ID"
                          placeholder="Enter model ID"
                          autoFocus
                          value={manualValue}
                          disabled={manualBusy}
                          onChange={(e) => setManualValue(e.target.value)}
                          onKeyDown={(e) => {
                            if (e.key === 'Enter') {
                              e.preventDefault()
                              e.stopPropagation()
                              submitManualModel(section.conn)
                            }
                          }}
                        />
                        <button
                          type="button"
                          disabled={manualBusy || !manualValue.trim()}
                          onClick={() => submitManualModel(section.conn)}
                        >
                          Add
                        </button>
                        {manualError && <small role="alert">{manualError}</small>}
                      </div>
                    ) : (
                      <button
                        type="button"
                        className="ai-picker-manual-btn"
                        onClick={() => {
                          setManualConnId(section.conn.id)
                          setManualValue('')
                          setManualError('')
                        }}
                      >
                        <Plus size={13} /> Enter model ID…
                      </button>
                    ))}
                </div>
              )
            })}
          </div>

          {onManageProviders && (
            <div className="ai-picker-footer">
              <button
                type="button"
                className="ai-picker-manage"
                onClick={() => {
                  closeMenu(false)
                  onManageProviders()
                }}
              >
                <Settings size={14} aria-hidden="true" /> Manage providers…
              </button>
            </div>
          )}
        </div>
      )}
    </div>
  )
}
