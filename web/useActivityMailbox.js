import { useCallback, useEffect, useRef, useState } from 'react'

export function useActivityMailbox(service, active, { q, unread, sort, remoteUnread }) {
  const [list, setList] = useState({ activities: [], more: false, unreadCount: 0 })
  const [offset, setOffset] = useState(0)
  const [selectedId, setSelectedId] = useState(null)
  const [detail, setDetail] = useState(null)
  const [detailError, setDetailError] = useState(false)
  const [loading, setLoading] = useState(false)
  const [failed, setFailed] = useState(false)
  const [tick, bump] = useState(0)

  const refresh = useCallback(() => bump((t) => t + 1), [])

  // Reset pagination when filters change.
  const filterKey = JSON.stringify([q, unread, sort])
  const previousFilter = useRef(filterKey)
  useEffect(() => {
    if (!active || previousFilter.current === filterKey) return
    previousFilter.current = filterKey
    setOffset(0)
  }, [active, filterKey])

  // Load local report list only when AI Activity view is open.
  useEffect(() => {
    if (!service || !active) return
    const controller = new AbortController()
    const { signal } = controller
    const params = new URLSearchParams({
      q: q || '',
      unread: unread ? 'true' : 'false',
      sort: sort || 'By date',
      offset: String(offset),
    })
    setLoading(true)
    service
      .api('automation/activities?' + params.toString(), { signal })
      .then((res) => {
        if (signal.aborted) return
        setList({
          activities: Array.isArray(res?.activities) ? res.activities : [],
          more: !!res?.more,
          unreadCount: Number.isFinite(res?.unreadCount) ? res.unreadCount : 0,
        })
        setFailed(false)
      })
      .catch(() => {
        if (!signal.aborted) setFailed(true)
      })
      .finally(() => {
        if (!signal.aborted) setLoading(false)
      })
    return () => controller.abort()
  }, [service, active, q, unread, sort, offset, tick, remoteUnread])

  const row = list.activities.find((a) => a.id === selectedId) || list.activities[0] || null
  const currentId = row?.id || null

  // Fetch detail and mark read locally when opened.
  useEffect(() => {
    if (!service || !active || !currentId) {
      setDetail(null)
      setDetailError(false)
      return
    }
    const controller = new AbortController()
    const { signal } = controller
    setDetailError(false)
    service
      .api('automation/activities/' + encodeURIComponent(currentId), { signal })
      .then((res) => {
        if (signal.aborted) return
        setDetail(res)
        if (res?.unread) {
          service
            .api('automation/activities/' + encodeURIComponent(currentId), {
              method: 'PATCH',
              body: { unread: false },
            })
            .then(() => {
              if (signal.aborted) return
              setList((old) => ({
                ...old,
                unreadCount: Math.max(0, old.unreadCount - 1),
                activities: old.activities.map((a) =>
                  a.id === currentId ? { ...a, unread: false } : a,
                ),
              }))
              setDetail((d) => (d?.id === currentId ? { ...d, unread: false } : d))
            })
            .catch(() => {})
        }
      })
      .catch(() => {
        if (!signal.aborted) setDetailError(true)
      })
    return () => controller.abort()
  }, [service, active, currentId, tick])

  const patchActivity = useCallback(
    async (id, fields) => {
      if (!service || !id) return
      await service.api('automation/activities/' + encodeURIComponent(id), {
        method: 'PATCH',
        body: fields,
      })
      refresh()
    },
    [service, refresh],
  )

  const deleteActivity = useCallback(
    async (id) => {
      if (!service || !id) return
      await service.api('automation/activities/' + encodeURIComponent(id), {
        method: 'DELETE',
      })
      if (selectedId === id) setSelectedId(null)
      setDetail(null)
      refresh()
    },
    [service, selectedId, refresh],
  )

  return {
    activities: list.activities,
    more: list.more,
    unreadCount: list.unreadCount,
    offset,
    setOffset,
    selectedId,
    setSelectedId,
    current: row ? (detail?.id === row.id ? detail : row) : null,
    ready: !!row && detail?.id === row.id,
    detailError,
    loading,
    failed,
    refresh,
    patchActivity,
    deleteActivity,
  }
}
