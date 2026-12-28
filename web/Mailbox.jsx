import React, { createContext, useContext, useEffect, useState } from 'react'
import { accounts, address } from './sample'

export const Mailbox = createContext({ accounts, address })
export const useMailbox = () => useContext(Mailbox)

function client(token) {
  async function request(path, { method = 'GET', body, signal } = {}) {
    const headers = token ? { Authorization: 'Bearer ' + token } : {}
    if (body && !(body instanceof FormData)) {
      headers['Content-Type'] = 'application/json'
      body = JSON.stringify(body)
    }
    const response = await fetch('/api/v1/' + path, {
      headers,
      method,
      body,
      signal,
      cache: 'no-store',
      redirect: 'error',
    })
    if (!response.ok) {
      const data = await response.json().catch(() => null)
      const error = new Error(data?.error || 'Mailbox request failed')
      error.status = response.status
      throw error
    }
    return response
  }
  async function api(path, options) {
    const result = await request(path, options)
    if (
      result.status !== 204 &&
      result.headers.get('Content-Type')?.includes('json')
    )
      return result.json()
  }
  async function detail(id, signal) {
    const path = 'messages/' + encodeURIComponent(id)
    const message = await api(path, { signal })
    message.files = message.files.map((file, i) => {
      const fetchPart = () => request(path + '/parts/' + i)
      return {
        ...file,
        stream: async () => (await fetchPart()).body,
        load: async () =>
          new File([await (await fetchPart()).blob()], file.name, {
            type: file.type,
          }),
      }
    })
    return message
  }
  async function save(mail, action) {
    const { files = [], ...fields } = mail
    const form = new FormData()
    form.set('mail', JSON.stringify(fields))
    form.set('action', action)
    for (const file of files)
      form.append('files', file.load ? await file.load() : file, file.name)
    const receipt = await api('drafts/' + encodeURIComponent(mail.id), {
      method: 'PUT',
      body: form,
    })
    if (!Number.isInteger(receipt?.revision) || !receipt.state)
      throw new Error('No draft receipt')
    return receipt
  }
  return { api, detail, save, stream: request }
}

export function Login({ connect, loading, failed }) {
  const [error, fail] = useState('')
  const [busy, wait] = useState(!!window.liteMailAuthorized)
  async function login(token) {
    wait(true)
    try {
      const service = client(token)
      const records = await service.api('accounts')
      if (!Array.isArray(records)) throw new Error()
      connect(service, records)
    } catch (e) {
      fail(
        e.status === 401
          ? 'Access denied. Check the service token.'
          : 'Service unavailable. Check your connection.',
      )
      wait(false)
    }
  }
  useEffect(() => {
    if (window.liteMailAuthorized) login('')
  }, [])
  if (window.liteMailAuthorized) return error ? failed : loading
  return (
    <main className="login">
      <form
        className="settings"
        autoComplete="off"
        onSubmit={(e) => {
          e.preventDefault()
          login(e.currentTarget.token.value.trim())
          e.currentTarget.reset()
        }}
      >
        <h2>Connect to LiteMail</h2>
        <label>
          Service token
          <input name="token" type="password" autoComplete="off" required />
        </label>
        {error && <span role="alert">{error}</span>}
        <button disabled={busy} className="primary">
          Connect
        </button>
      </form>
    </main>
  )
}

// Keep remote body-only matches for the lifetime of this search, even across
// local refreshes. A new query aborts outstanding provider requests.
const noHits = []
function useDiscovery(service, records, { account, folder, q, unread }) {
  const targets = records
    .filter(
      (r, i) =>
        r.enabled && (q || (i === account && r.folders?.includes(folder))),
    )
    .map((r) => r.id)
  const key = JSON.stringify([targets, q, q ? null : folder, unread])
  const [request, start] = useState({})
  const [result, finish] = useState({})
  const page =
    request.key === key ? request : { skip: 0, targets, hits: noHits }
  const active = service && targets.length > 0
  const done = result.key === key && result.request === request
  useEffect(() => {
    if (!active) return
    const controller = new AbortController()
    const { signal } = controller
    const timer = setTimeout(
      async () => {
        const hits = new Set(page.hits)
        const more = [],
          failed = []
        let remaining = page.targets.length
        await Promise.all(
          page.targets.map(async (account) => {
            try {
              const batch = await service.api('discover', {
                method: 'POST',
                body: { account, folder, q, unread, skip: page.skip },
                signal,
              })
              for (const id of batch.hits) hits.add(id)
              if (batch.more) more.push(account)
            } catch {
              failed.push(account)
            }
            remaining--
            if (!signal.aborted)
              finish({
                key,
                request,
                hits: [...hits],
                more: [...more],
                failed: [...failed],
                remaining,
              })
          }),
        )
      },
      q ? 700 : 0,
    )
    return () => {
      clearTimeout(timer)
      controller.abort()
    }
  }, [service, key, request])
  if (!active) return { status: q ? 'Cached results only' : '' }
  if (!done || result.remaining)
    return {
      status: q ? 'Searching mail servers…' : 'Checking older mail…',
      hits: done ? result.hits : page.hits,
    }
  const retry = result.failed.length > 0
  return {
    hits: result.hits,
    status: retry
      ? 'Some servers unavailable'
      : q
        ? 'Local + connected mailbox results'
        : '',
    label: retry ? 'Retry' : result.more.length ? 'Load more from server' : '',
    load: () =>
      start({
        key,
        hits: result.hits,
        targets: retry ? page.targets : result.more,
        skip: page.skip + (retry ? 0 : 100),
      }),
  }
}

export function useService(service, initial, criteria, selected, paused = false) {
  const [records, update] = useState(initial)
  const [activityUnread, setActivityUnread] = useState(0)
  const online = useDiscovery(paused ? null : service, records, criteria)
  const [outbox, pending] = useState([])
  const [tick, bump] = useState(0)
  const refresh = () => bump((t) => t + 1)
  const [position, jump] = useState({})
  const [page, show] = useState({})
  const [reading, remember] = useState(null)
  const [detail, read] = useState({})
  const [failed, fail] = useState(false)
  const key = new URLSearchParams({
    ...criteria,
    account: criteria.q ? '' : records[criteria.account]?.id || '',
  }).toString()
  const offset = position.key === key ? position.offset : 0
  const query = key + '&offset=' + offset
  const loading = !paused && page.query !== query
  const messages = loading ? [] : page.messages || []
  const previous =
    reading?.query === query && reading.selected === selected ? reading : null
  const row =
    messages.find((m) => m.id === (selected ?? previous?.row.id)) ||
    // A background refresh can push the open message outside the current page.
    (!loading &&
    previous &&
    previous.tick === page.tick &&
    (page.more || offset > 0)
      ? previous.row
      : messages[0])
  if (row && (previous?.row !== row || previous.tick !== page.tick)) {
    remember({ query, selected, row, tick: page.tick })
  } else if (!previous && reading) {
    remember(null)
  }
  const id = row?.id
  const revision = row?.revision
  const ready = !!id && detail.id === id && detail.revision === revision
  const current = ready
    ? {
        ...row,
        ...detail.message,
        account: row.account,
        unread: row.unread,
        flagged: row.flagged,
        folder: row.folder,
      }
    : row
  useEffect(() => {
    if (!service) return
    const controller = new AbortController()
    const { signal } = controller
    let timer
    async function poll() {
      try {
        const accountsPromise = service.stream('accounts', { signal }).then(async (res) => {
          const hdr = res.headers.get('X-LiteMail-Activity-Unread')
          if (hdr !== null && Number.isFinite(Number(hdr))) setActivityUnread(Number(hdr))
          return res.json()
        })
        if (paused) {
          const [next, queue] = await Promise.all([
            accountsPromise,
            service.api('outbox', { signal }),
          ])
          if (signal.aborted) return
          update(next)
          pending(queue)
          fail(false)
        } else {
          const [next, list, queue] = await Promise.all([
            accountsPromise,
            criteria.q && online.hits?.length
              ? service.api('results?' + query, {
                  signal,
                  method: 'POST',
                  body: online.hits,
                })
              : service.api('messages?' + query, { signal }),
            service.api('outbox', { signal }),
          ])
          if (signal.aborted) return
          if (offset && !list.messages.length)
            jump({ key, offset: Math.max(0, offset - 50) })
          update(next)
          pending(queue)
          show({
            query,
            tick,
            more: list.more,
            messages: list.messages
              .map((m) => ({
                ...m,
                account: next.findIndex((r) => r.id === m.account),
              }))
              .filter((m) => m.account >= 0),
          })
          fail(false)
        }
      } catch {
        if (!signal.aborted) fail(true)
      }
      if (!signal.aborted) timer = setTimeout(poll, 12000)
    }
    timer = setTimeout(poll, criteria.q ? 200 : 0)
    return () => {
      clearTimeout(timer)
      controller.abort()
    }
  }, [service, query, tick, online.hits, paused])
  useEffect(() => {
    if (!service || paused || !id || ready) return
    const controller = new AbortController()
    const { signal } = controller
    read({})
    service
      .detail(id, signal)
      .then((message) => {
        if (!signal.aborted) read({ id, revision, message })
      })
      .catch(() => {
        if (!signal.aborted) read({ error: true })
      })
    return () => controller.abort()
  }, [service, id, revision, tick])
  const count = (i) =>
    i < 0 ? records.reduce((sum, a) => sum + a.unread, 0) : records[i]?.unread
  const identity = {
    service,
    accounts: records.map((r) => r.email),
    address: (i) => records[i].email,
    accountId: (i) => records[i]?.id,
    senders: (i) => records[i]?.identities || [],
  }
  return {
    records,
    activityUnread,
    online,
    outbox,
    count,
    identity,
    current,
    messages,
    ready,
    refresh,
    failed,
    loading,
    detailError: detail.error,
    more: !loading && page.more,
    offset,
    page: (next) => jump({ key, offset: next }),
  }
}
