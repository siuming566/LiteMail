import AiMarkdown from './AiMarkdown'
import { applyTheme, useTheme } from './useTheme.js'
import React, {
  Suspense,
  lazy,
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react'
import { createRoot } from 'react-dom/client'
import { get, set } from 'idb-keyval'
import {
  Sun,
  Moon,
  Palette,
  Search,
  Plus,
  ChevronDown,
  ChevronRight,
  Reply,
  ReplyAll,
  Forward,
  Trash2,
  Archive,
  Folder,
  RefreshCw,
  Sparkle,
  Bot,
  Settings,
  Inbox,
  Flag,
  FileText,
  Send,
  Star,
  Ellipsis,
  Paperclip,
  CircleCheck,
  ArrowLeft,
  X,
  Menu,
} from 'lucide-react'
import {
  accounts as samples,
  folders,
  address as demoAddress,
  sample,
} from './sample'
import { Login, Mailbox, useService } from './Mailbox'
import AccountSettings from './Settings'
import { splitAddresses } from './Recipients'
import { Panes, ContextMenu } from './Panes'
import { useComposeWindows } from './ComposeWindows'
import Attachment, { InlineImage } from './Attachment'
import { SaveAll } from './AttachmentExport'
import { Body } from './MessageBody'
import Drop from './Drop'
import { useActivityMailbox } from './useActivityMailbox'
import AiRulesDialog from './AiRulesDialog'
import './style.css'

const AiChat = lazy(() => import('./AiChat'))

applyTheme(localStorage.getItem('theme') === 'dark' ? 'dark' : 'light')

const icons = {
  Inbox,
  Sent: Send,
  Drafts: FileText,
  Flagged: Flag,
  Archive,
  Trash: Trash2,
}
const day = (date) => new Date(date).toDateString()
const time = (date) =>
  new Date(date).toLocaleTimeString('en-GB', {
    hour: '2-digit',
    minute: '2-digit',
  })
const recipient = (m) => ['Sent', 'Drafts'].includes(m.folder)
const sender = (m) => (recipient(m) ? m.to || 'No recipient' : m.name)
const title = (m) => m.subject || '(No subject)'
function ActivityReport({ body = '', hasLinks }) {
  const lines = body.replaceAll('\r\n', '\n').split('\n')
  const details = []
  const sections = []
  let current
  let limited = false
  for (const line of lines) {
    if (!current?.title && line === 'At least one search returned only its first 30 matches.') {
      limited = true
      continue
    }
    if (!current && line === 'This run started late.') {
      details.push(['Timing', 'Started late'])
      continue
    }
    const field = !current?.title && line.match(/^(Mailbox|Trigger|Scheduled for|Messages considered|Distinct messages considered|Cached Inbox searches|Rule|Task|Message|Failed step): (.*)$/)
    if (field) {
      details.push([field[1], field[2]])
      continue
    }
    if (current?.title === 'Findings' && line !== 'Inbox references (up to 5)') {
      current.lines.push(line)
      continue
    }
    const heading = line.match(/^(Findings|What to do|Completed actions|Inbox references \(up to 5\))$/)
    if (heading || (!current && line.trim())) {
      current = { title: heading?.[1] || '', lines: [] }
      sections.push(current)
    }
    if (!heading && current) current.lines.push(line)
  }
  return (
    <div className="activity-report">
      {sections.map(({ title, lines }, index) => {
        const text = lines.join('\n').trim()
        if (!text || (hasLinks && title.startsWith('Inbox references'))) return null
        if (title === 'Findings') return <AiMarkdown key={index} text={text} />
        const items = text.split('\n').filter(item => item.trim())
        return (
          <div key={index} className={title === 'What to do' ? 'activity-next' : undefined}>
            <h3>{title || (text.startsWith('Error: ') ? 'What went wrong' : 'Summary')}</h3>
            {items.every(item => item.startsWith('- ')) ? (
              <ul>{items.map((item, i) => <li key={i}>{item.slice(2)}</li>)}</ul>
            ) : <p className="activity-body-text">{text}</p>}
          </div>
        )
      })}
      {limited && <small>Partial results · At least one search showed only the 30 most recent matches.</small>}
      {details.length > 0 && (
        <details open={details.some(([label]) => label === 'Failed step')}>
          <summary>Run details</summary>
          <dl>{details.map(([label, value], index) => (
            <div key={index}><dt>{label}</dt><dd>{value}</dd></div>
          ))}</dl>
        </details>
      )}
    </div>
  )
}

function MessagePreview({ row }) {
  const text =
    row.preview ?? row.body?.replace(/[\s\u200B\uFEFF]+/g, ' ').trim()
  return text ? (
    <bdi className="preview" dir="auto">
      {text}
    </bdi>
  ) : null
}

function AddressRow({ label, value, self }) {
  const [expanded, setExpanded] = useState(false)
  const addresses = splitAddresses(value)
  if (!addresses.length) return null
  const limit = 3
  const visible = expanded ? addresses : addresses.slice(0, limit)
  return (
    <div className="address-row">
      <span>{label}</span>
      <div role="list" aria-label={label}>
        {visible.map((email, i) => (
          <bdi
            role="listitem"
            key={i}
            className={
              email.toLowerCase() === self?.toLowerCase() ? 'self' : ''
            }
          >
            {email}
          </bdi>
        ))}
        {addresses.length > limit && (
          <button
            aria-expanded={expanded}
            onClick={() => setExpanded(!expanded)}
          >
            {expanded
              ? 'Show less'
              : '+' + (addresses.length - limit) + ' more'}
          </button>
        )}
      </div>
    </div>
  )
}

const sorts = ['By date', 'Oldest first', 'By sender']
function restoreView(records) {
  try {
    const saved = JSON.parse(localStorage.getItem('mailView'))
    if (!saved) return {}
    const account = records.findIndex((r) => r.id === saved.account)
    const choices =
      account < 0
        ? ['Inbox', 'Flagged', 'Drafts', 'Sent']
        : [...folders, ...(records[account].folders || [])]
    return {
      ...saved,
      account,
      folder: choices.includes(saved.folder) ? saved.folder : 'Inbox',
    }
  } catch {
    return {}
  }
}

function App({ initial, service, records = [], test }) {
  const appearanceTheme = useTheme()
  const customTheme = appearanceTheme.active.id.startsWith('custom:')
  const dark = appearanceTheme.active.base === 'dark'
  const [data, change] = useState(initial)
  const [settings, configure] = useState(
    !!service &&
      (!records.length || records.every((r) => r.configured === false)),
  )
  const [settingsTab, setSettingsTab] = useState(0)
  const [saved] = useState(() => (service ? restoreView(records) : {}))
  const [account, choose] = useState(saved.account ?? -1),
    [folder, open] = useState(saved.folder ?? 'Inbox')
  const [activityView, setActivityView] = useState(false)
  const [rulesOpen, setRulesOpen] = useState(false)
  const [returnToActivity, setReturnToActivity] = useState(null)
  const [linkedUnavailable, setLinkedUnavailable] = useState(null)
  const [linkedMessage, setLinkedMessage] = useState(null)
  const linkRequest = useRef(null)
  const rowsRef = useRef(null)
  const restoreScrollRef = useRef(null)
  const [expanded, expand] = useState(() =>
      saved.expanded ? records.map((r) => !!saved.expanded[r.id]) : [true],
    ),
    [fav, favourites] = useState(saved.fav !== false)
  const keepUnread = useRef(null)
  const [selected, setSelected] = useState([])
  const anchor = useRef(null)
  const [id, select] = useState(null),
    [query, search] = useState(''),
    [unread, filter] = useState(saved.unread === true)
  const [sort, order] = useState(
      sorts.includes(saved.sort) ? saved.sort : sorts[0],
    ),
    [collapsed, collapse] = useState([])
  const { write, render } = useComposeWindows(flash)
  const [context, menu] = useState(null)
  const [aiOpen, setAiOpen] = useState(
    () => !!service && localStorage.getItem('aiChatOpen') === 'true',
  )
  const [aiLoaded, setAiLoaded] = useState(
    () => !!service && localStorage.getItem('aiChatOpen') === 'true',
  )
  const [aiWidth, setAiWidth] = useState(() => {
    const saved = Number(localStorage.getItem('aiChatWidth'))
    return Number.isFinite(saved) && saved >= 300 && saved <= 640 ? saved : 380
  })
  const [aiRunning, setAiRunning] = useState(false)
  const [notice, notify] = useState(''),
    [error, fail] = useState(false),
    [pane, view] = useState('list')
  const input = useRef(),
    timer = useRef()
  const q = query.trim().toLowerCase()
  const remote = useService(
    service,
    records,
    { account, folder, q, unread, sort },
    id,
    activityView,
  )
  const activity = useActivityMailbox(service, activityView, {
    remoteUnread: remote.activityUnread,
    q,
    unread,
    sort,
  })
  const activityUnread = activityView
    ? activity.unreadCount
    : remote.activityUnread || 0
  const identity = service
    ? remote.identity
    : { accounts: samples, address: demoAddress }
  const { accounts, address, accountId } = identity
  function accountAccent(i) {
    if (
      remote.records[i]?.provider?.startsWith('yahoo') ||
      /yahoo/i.test(accounts[i])
    )
      return 'violet'
    return /@gmail\.com$|gmail personal/i.test(accounts[i]) ? 'mint' : 'sky'
  }
  useEffect(() => {
    if (!service) return
    localStorage.setItem(
      'mailView',
      JSON.stringify({
        account: remote.records[account]?.id,
        folder,
        fav,
        unread,
        sort,
        expanded: Object.fromEntries(
          remote.records.map((r, i) => [r.id, !!expanded[i]]),
        ),
      }),
    )
  }, [service, remote.records, account, folder, fav, unread, sort, expanded])
  const messages = service ? remote.messages : data.messages
  const visible = activityView
    ? activity.activities
    : service
      ? messages
      : messages
          .filter((m) => {
            if (unread && !m.unread) return false
            if (q)
              return [
                m.name,
                m.from,
                m.to,
                m.subject,
                m.body,
                m.cc,
                m.bcc,
                ...m.files.map((f) => f.name),
              ]
                .join(' ')
                .toLowerCase()
                .includes(q)
            if (account !== -1 && m.account !== account) return false
            return folder === 'Flagged'
              ? m.flagged && m.folder !== 'Trash'
              : m.folder === folder
          })
          .sort((a, b) =>
            sort === 'By sender'
              ? sender(a).localeCompare(sender(b))
              : sort === 'Oldest first'
                ? a.date - b.date
                : b.date - a.date,
          )
  const linked = linkedMessage?.id === id ? linkedMessage : null
  const linkedFallback = remote.current?.id !== id || !remote.ready ? linked : null
  const current = activityView
    ? activity.current
    : service
      ? linkedFallback || remote.current
      : visible.find((m) => m.id === id) || visible[0]
  const ready = activityView
    ? activity.ready
    : service
      ? !!linkedFallback || remote.ready
      : !!current
  const draft = !activityView && service && current?.folder === 'Drafts'
  const count = service
    ? remote.count
    : (i) =>
        messages.filter(
          (m) =>
            m.unread && m.folder === 'Inbox' && (i === -1 || m.account === i),
        ).length
  useEffect(() => {
    if (!service) return
    service.api('ai/catalog').catch(() => {})
  }, [service])
  const unreadTotal = count(-1)
  useEffect(() => {
    window.chrome?.webview?.postMessage('unread:' + unreadTotal)
  }, [unreadTotal])
  const heading = activityView
    ? 'AI Activities'
    : q
      ? 'Search results'
      : account === -1 && folder === 'Inbox'
        ? 'All inboxes'
        : folder
  const [folderOrders, setFolderOrders] = useState(() => {
    try {
      return JSON.parse(localStorage.getItem('folderOrders')) || {}
    } catch {
      return {}
    }
  })
  const orderKey = (i) => (service ? accountId(i) : 'demo:' + accounts[i])
  function customFolders(i) {
    const names = service ? remote.records[i]?.folders || [] : data.custom[i]
    const saved = folderOrders[orderKey(i)]
    const ranks = new Map(Array.isArray(saved) ? saved.map((f, n) => [f, n]) : [])
    return [...names].sort((a, b) =>
      (ranks.get(a) ?? ranks.size) - (ranks.get(b) ?? ranks.size) ||
      a.localeCompare(b, undefined, { numeric: true, sensitivity: 'base' }),
    )
  }
  const folderLists = new Map()
  function allFolders(i) {
    if (!folderLists.has(i)) folderLists.set(i, [...folders, ...customFolders(i)])
    return folderLists.get(i)
  }
  function saveOrder(i, names) {
    const next = { ...folderOrders, [orderKey(i)]: names }
    setFolderOrders(next)
    try {
      localStorage.setItem('folderOrders', JSON.stringify(next))
    } catch {
      flash('Folder order changed for this session only')
    }
  }
  function flash(text) {
    notify(text)
    clearTimeout(timer.current)
    timer.current = setTimeout(() => notify(''), 3000)
  }
  useEffect(() => {
    if (service) return
    set('mail', data)
      .then(() => fail(false))
      .catch(() => fail(true))
  }, [data])
  function focusSearch() {
    input.current.focus()
    input.current.select()
  }
  useEffect(() => {
    function key(e) {
      if (document.querySelector('dialog[open]')) return
      if (e.ctrlKey && e.key.toLowerCase() === 'k') {
        e.preventDefault()
        focusSearch()
      }
      if (e.key === 'Escape') {
        search('')
      }
    }
    window.addEventListener('keydown', key)
    return () => window.removeEventListener('keydown', key)
  }, [])
  function clearMailLink() {
    linkRequest.current?.abort()
    setLinkedUnavailable(null)
    setLinkedMessage(null)
  }
  function go(i, f) {
    clearMailLink()
    setActivityView(false)
    setReturnToActivity(null)
    choose(i)
    open(f)
    select(null)
    setSelected([])
    anchor.current = null
    search('')
    filter(false)
    collapse([])
    view('list')
  }
  function openActivityView(restore = null) {
    clearMailLink()
    setActivityView(true)
    setReturnToActivity(null)
    setSelected([])
    anchor.current = null
    collapse(restore?.collapsed ?? [])
    if (restore) {
      activity.setSelectedId(restore.activityId)
      search(restore.query ?? '')
      filter(!!restore.unread)
      order(restore.sort || sorts[0])
      view(restore.pane)
      restoreScrollRef.current = restore.scrollTop ?? 0
    } else {
      search('')
      filter(false)
      view('list')
    }
    activity.refresh()
  }
  async function openMailLink(link) {
    if (!service || !link?.messageId) return
    linkRequest.current?.abort()
    const controller = new AbortController()
    linkRequest.current = controller
    const snapshot = activityView
      ? {
          activityId: activity.current?.id || null,
          scrollTop: rowsRef.current?.scrollTop || 0,
          query,
          unread,
          sort,
          collapsed,
          pane,
        }
      : returnToActivity
    let message
    try {
      message = await service.detail(link.messageId, controller.signal)
    } catch {
      // The link may refer to mail that has since been deleted.
    }
    if (controller.signal.aborted) return
    const accountId = message?.account || link.account
    const idx = remote.records.findIndex((r) => r.id === accountId)
    if (idx < 0) message = null
    setReturnToActivity(snapshot)
    setActivityView(false)
    choose(idx)
    open(message?.folder || link.folder || 'Inbox')
    search('')
    filter(false)
    collapse([])
    setLinkedMessage(message ? { ...message, account: idx } : null)
    setLinkedUnavailable(
      message ? null : { fallbackQuery: link.fallbackQuery || link.label || '' },
    )
    select(message ? link.messageId : null)
    setSelected(message ? [link.messageId] : [])
    anchor.current = message ? link.messageId : null
    view('reader')
  }
  useEffect(() => {
    if (activityView && restoreScrollRef.current !== null && rowsRef.current) {
      rowsRef.current.scrollTop = restoreScrollRef.current
      restoreScrollRef.current = null
    }
  }, [activityView, activity.activities])
  async function command(path, body, msg, method = 'POST') {
    try {
      await service.api(path, { method, body })
      remote.refresh()
      if (msg) flash(msg)
      return true
    } catch (e) {
      flash(e.message || 'Mailbox action failed')
    }
  }
  async function patch(m, fields) {
    if (service) {
      const updated = await command(
        'messages/' + encodeURIComponent(m.id),
        fields,
        fields.unread === false ? '' : 'Mailbox updated',
        'PATCH',
      )
      if (updated && linked?.id === m.id) {
        setLinkedMessage((old) =>
          old?.id === m.id ? (fields.folder ? null : { ...old, ...fields }) : old,
        )
      }
      return
    }
    change((old) => ({
      ...old,
      messages: old.messages.map((row) =>
        row.id === m.id ? { ...row, ...fields } : row,
      ),
    }))
  }
  function move(f) {
    patch(current, { folder: f })
    if (!service) flash('Moved to ' + f)
    view('list')
  }
  function newFolder(i) {
    if (!accounts.length) return configure(true)
    const name = prompt('New folder in ' + accounts[i])?.trim()
    if (!name) return
    if (
      [...allFolders(i), 'Flagged'].some(
        (f) => f.toLowerCase() === name.toLowerCase(),
      )
    )
      return flash('Folder already exists')
    if (service)
      return command(
        'folders',
        { account: accountId(i), folder: name },
        'Created ' + name,
      )
    change({
      ...data,
      custom: data.custom.map((list, j) => (i === j ? [...list, name] : list)),
    })
    expand({ ...expanded, [i]: true })
    flash('Created ' + name)
  }
  function start(mode, from = account) {
    if (!accounts.length) return configure(true)
    const m = current
    if (mode === 'Draft') return write(m)
    if (!mode)
      return write({
        account: Math.max(0, from),
        to: '',
        subject: '',
        files: [],
      })
    const forward = mode === 'Forward'
    const {
      name,
      from: senderAddress,
      to,
      cc,
      date,
      subject,
      html,
      body,
      quote,
      account: originalAccount,
    } = m
    const target = forward ? '' : recipient(m) ? m.to : m.replyTo || m.from
    const sender =
      service && !forward
        ? remote.identity
            .senders(m.account)
            .find((identity) =>
              splitAddresses([to, cc, m.bcc].filter(Boolean).join(', ')).some(
                (recipient) =>
                  recipient.toLowerCase() === identity.email.toLowerCase(),
              ),
            )
        : null
    const exclude = new Set(
      [
        ...accounts.flatMap((_, i) => [
          address(i),
          ...(identity.senders?.(i) || []).map((s) => s.email),
        ]),
        ...splitAddresses(target),
      ].map((s) => s.toLowerCase()),
    )
    const others = splitAddresses([to, cc].join(',')).filter(
      (s) => !exclude.has(s.toLowerCase()),
    )
    write({
      account: m.account,
      identity: sender?.id,
      to: target,
      cc:
        mode === 'Reply all'
          ? service
            ? [...new Set(others)].join(', ')
            : m.cc || ''
          : '',
      quote: {
        id: m.id,
        name,
        from: senderAddress,
        to,
        cc,
        date,
        subject,
        html,
        body,
        quote,
        account: service ? accountId(originalAccount) : originalAccount,
        messageId: forward ? undefined : m.messageId,
        references: forward ? undefined : m.references,
      },
      subject:
        (forward ? 'Fwd: ' : 'Re: ') +
        title(m).replace(forward ? /^Fwd: /i : /^Re: /i, ''),
      files: forward ? m.files : [],
    })
  }
  async function save(next, action) {
    if (service) {
      const send = next.folder === 'Sent'
      const receipt = await service.save(
        { ...next, account: accountId(next.account) },
        action === 'discard' ? 'discard' : send ? 'send' : 'save',
      )
      remote.refresh()
      if (action === 'finish') {
        if (!send) {
          go(-1, 'Drafts')
          select(next.id)
        }
        flash(send ? 'Queued · See Settings for status' : 'Draft saved')
      }
      return receipt
    }
    // Keep file reads in the mailbox window after the composer closes.
    if (next.files) next = { ...next, files: structuredClone(next.files) }
    change((old) => {
      const rest = old.messages.filter((m) => m.id !== next.id)
      return {
        ...old,
        messages: action === 'discard' ? rest : [next, ...rest],
      }
    })
    if (action !== 'finish') return
    go(-1, next.folder)
    select(next.id)
    flash(
      next.folder === 'Sent'
        ? 'Saved in Sent · No email delivered'
        : 'Draft saved locally',
    )
  }
  // Mark a loaded message as read when its reader is visible.
  useEffect(() => {
    if (
      activityView ||
      !ready ||
      !current?.unread ||
      current.folder === 'Drafts' ||
      keepUnread.current === current.id
    )
      return
    let marked = false
    function markVisible() {
      if (marked) return
      const reader = document.querySelector('article')
      if (
        document.visibilityState !== 'visible' ||
        !reader?.getClientRects().length
      )
        return
      marked = true
      patch(current, { unread: false })
    }
    markVisible()
    document.addEventListener('visibilitychange', markVisible)
    window.addEventListener('resize', markVisible)
    return () => {
      document.removeEventListener('visibilitychange', markVisible)
      window.removeEventListener('resize', markVisible)
    }
  }, [activityView, current?.id, current?.unread, current?.folder, ready, pane])
  const read = () => {
    if (activityView) {
      if (current)
        activity
          .patchActivity(current.id, { unread: !current.unread })
          .catch(() => flash('Could not update report'))
      return
    }
    if (!current.unread) keepUnread.current = current.id
    patch(current, { unread: !current.unread })
  }
  const flag = () => {
    if (activityView) {
      if (current)
        activity
          .patchActivity(current.id, { flagged: !current.flagged })
          .catch(() => flash('Could not update report'))
      return
    }
    patch(current, { flagged: !current.flagged })
  }
  const removeActivity = () => {
    if (!current) return
    activity
      .deleteActivity(current.id)
      .then(() => flash('Report deleted'))
      .catch(() => flash('Could not delete report'))
  }
  const edit =
    draft
      ? []
      : [
          [current?.unread ? 'Mark as read' : 'Mark as unread', current && read],
          [current?.flagged ? 'Remove flag' : 'Flag message', current && flag],
        ]
  const actions = ['Reply', 'Reply all', 'Forward'].map((s) => [
    s,
    !activityView && ready && !draft ? () => start(s) : undefined,
  ])
  const sync = async () => {
    if (activityView) {
      activity.refresh()
      return flash('Activity refreshed')
    }
    if (service) return command('sync', undefined, 'Sync requested')
    try {
      const saved = await get('mail')
      if (saved && !error) change(saved)
      flash('Local mailbox refreshed')
    } catch {
      fail(true)
    }
  }
  function contextAt(e, row, i, custom) {
    e.preventDefault()
    e.stopPropagation()
    let ids = selected
    if (row && !ids.includes(row.id)) {
      ids = [row.id]
      setSelected(ids)
      anchor.current = row.id
      select(row.id)
    }
    menu({ x: e.clientX, y: e.clientY, account: i, custom, ids })
  }
  function contextItems() {
    if (activityView && !context.account && !context.custom) {
      if (!current) return [['Open automation', () => setRulesOpen(true)]]
      return [
        [current.unread ? 'Mark as read' : 'Mark as unread', read],
        [current.flagged ? 'Remove flag' : 'Flag report', flag],
        ['Delete report', removeActivity],
      ]
    }
    const i = context.account
    const custom = context.custom
    if (custom) {
      const names = customFolders(i)
      const index = names.indexOf(custom)
      function reposition(to) {
        if (index < 0 || to < 0 || to >= names.length || to === index) return
        return () => {
          names.splice(index, 1)
          names.splice(to, 0, custom)
          saveOrder(i, names)
        }
      }
      const ordering = [
        ['Move to top', reposition(0)],
        ['Move up', reposition(index - 1)],
        ['Move down', reposition(index + 1)],
        ['Move to bottom', reposition(names.length - 1)],
        ['Sort folders A–Z', () => saveOrder(i, null)],
      ]
      if (!service)
        return [['Open folder', () => go(i, custom)], ...ordering]
      const request = { account: accountId(i), folder: custom }
      return [
        ...ordering,
        [
          'Rename folder',
          () => {
            const newName = prompt('Rename folder', custom)?.trim()
            if (newName && newName !== custom)
              command('folders', { ...request, newName }, 'Folder renamed')
          },
        ],
        [
          'Delete empty folder',
          () => {
            if (
              confirm('Delete empty folder “' + custom + '” from this account?')
            )
              command('folders', { ...request, delete: true }, 'Folder deleted')
          },
        ],
      ]
    }
    if (i !== undefined)
      return [
        ['New mail', () => start(null, i)],
        ['Open inbox', () => go(i, 'Inbox')],
        ['New folder', () => newFolder(Math.max(0, i))],
      ]
    const targets = visible.filter(
      (row) => context.ids?.includes(row.id) && row.folder !== 'Drafts',
    )
    if (targets.length) {
      const apply = (fields) => {
        if (
          fields.unread === true &&
          targets.some((row) => row.id === current?.id)
        )
          keepUnread.current = current.id
        targets.forEach((row) => patch(row, fields))
      }
      const markRead = targets.some((row) => row.unread)
      const setFlag = targets.some((row) => !row.flagged)
      const common = allFolders(targets[0].account).filter(
        (f) =>
          !['Sent', 'Drafts'].includes(f) &&
          targets.every((row) => allFolders(row.account).includes(f)),
      )
      return [
        ...(targets.length === 1 ? actions : []),
        [
          markRead ? 'Mark as read' : 'Mark as unread',
          () => apply({ unread: !markRead }),
        ],
        [
          setFlag ? 'Flag message' : 'Remove flag',
          () => apply({ flagged: setFlag }),
        ],
        ...common
          .filter((f) => targets.some((row) => row.folder !== f))
          .map((f) => [
            f === 'Trash'
              ? 'Delete'
              : f === 'Archive'
                ? 'Archive'
                : 'Move to ' + f,
            () => {
              apply({ folder: f })
              setSelected([])
              view('list')
            },
          ]),
      ]
    }
    if (!current) return [['New mail', () => start()]]
    if (draft) return [['Edit draft', ready && (() => write(current))]]
    return [
      ...(current.folder === 'Drafts'
        ? [['Edit draft', () => write(current)]]
        : actions),
      ...edit,
      ...allFolders(current.account)
        .filter((f) => !['Sent', 'Drafts', current.folder].includes(f))
        .map((f) => [
          f === 'Trash'
            ? 'Delete'
            : f === 'Archive'
              ? 'Archive'
              : 'Move to ' + f,
          () => move(f),
        ]),
    ]
  }
  const accountOrderKey = service ? 'accountOrder' : 'demoAccountOrder'
  const [accountOrder, setAccountOrder] = useState(() => {
    try {
      const saved = JSON.parse(localStorage.getItem(accountOrderKey))
      return Array.isArray(saved) ? saved : []
    } catch {
      return []
    }
  })
  const accountRanks = new Map(accountOrder.map((id, rank) => [id, rank]))
  const rank = (i) => accountRanks.get(orderKey(i)) ?? accountRanks.size
  const sidebarAccounts = accounts.map((_, i) => i).sort((a, b) => rank(a) - rank(b))
  function saveAccountOrder(ids) {
    setAccountOrder(ids)
    try {
      localStorage.setItem(accountOrderKey, JSON.stringify(ids))
    } catch {
      flash('Account order changed for this session only')
    }
  }
  const sidebarDrag = useRef(null)
  function dragProps(key, name, getItems, save) {
    return {
      draggable: true,
      onDragStart(e) {
        sidebarDrag.current = { key, name }
        e.dataTransfer.effectAllowed = 'move'
        e.dataTransfer.setData('application/x-litemail-sidebar', 'move')
      },
      onDragOver(e) {
        const source = sidebarDrag.current
        if (source?.key !== key || source.name === name) return
        e.preventDefault()
        e.dataTransfer.dropEffect = 'move'
        const row = e.currentTarget
        const { top, height } = row.getBoundingClientRect()
        row.dataset.insert = e.clientY < top + height / 2 ? 'before' : 'after'
      },
      onDragLeave(e) {
        if (!e.currentTarget.contains(e.relatedTarget))
          delete e.currentTarget.dataset.insert
      },
      onDrop(e) {
        const source = sidebarDrag.current
        const { insert } = e.currentTarget.dataset
        delete e.currentTarget.dataset.insert
        if (!insert || source?.key !== key || source.name === name) return
        e.preventDefault()
        const names = getItems()
        const from = names.indexOf(source.name)
        if (from < 0) return
        names.splice(from, 1)
        names.splice(names.indexOf(name) + Number(insert === 'after'), 0, source.name)
        save(names)
      },
      onDragEnd() {
        sidebarDrag.current = null
      },
    }
  }
  const [mailDrag, setMailDrag] = useState(null)
  function startMailDrag(e, row) {
    const rows = selected.includes(row.id)
      ? visible.filter((item) => selected.includes(item.id))
      : [row]
    if (rows.some((item) => item.account !== row.account || item.folder === 'Drafts')) {
      e.preventDefault()
      flash('Select messages from one account, excluding drafts')
      return
    }
    e.dataTransfer.effectAllowed = 'move'
    e.dataTransfer.setData('application/x-litemail-messages', 'move')
    setMailDrag({ key: orderKey(row.account), rows })
  }
  function mailDropProps(i, folder) {
    if (
      i < 0 || orderKey(i) !== mailDrag.key ||
      ['Sent', 'Drafts'].includes(folder) ||
      mailDrag.rows.every((row) => row.folder === folder)
    ) return {}
    return {
      onDragOver(e) {
        if (!e.dataTransfer.types.includes('application/x-litemail-messages')) return
        e.preventDefault()
        e.dataTransfer.dropEffect = 'move'
        e.currentTarget.dataset.mailDrop = 'true'
      },
      onDragLeave(e) {
        if (!e.currentTarget.contains(e.relatedTarget))
          delete e.currentTarget.dataset.mailDrop
      },
      onDrop(e) {
        if (!e.dataTransfer.types.includes('application/x-litemail-messages')) return
        e.preventDefault()
        delete e.currentTarget.dataset.mailDrop
        setMailDrag(null)
        for (const row of mailDrag.rows) {
          if (row.folder !== folder) patch(row, { folder })
        }
        setSelected([])
        if (!service) flash('Moved to ' + folder)
        view('list')
      },
    }
  }
  function nav(i, f) {
    const Icon = Object.hasOwn(icons, f) ? icons[f] : Folder
    const custom = i >= 0 && !Object.hasOwn(icons, f)
    return (
      <button
        key={f}
        {...(mailDrag
          ? mailDropProps(i, f)
          : custom && dragProps(orderKey(i), f, () => customFolders(i), (names) => saveOrder(i, names)))}
        onContextMenu={(e) => contextAt(e, null, i, custom && f)}
        className={
          !activityView && !q && account === i && folder === f ? 'selected' : ''
        }
        onClick={() => go(i, f)}
      >
        <Icon data-folder={f} />
        <span>{i === -1 && f === 'Inbox' ? 'All inboxes' : f}</span>
        {f === 'Inbox' && count(i) > 0 && <b>{count(i)}</b>}
      </button>
    )
  }
  const groups = Object.groupBy(visible, (m) => {
    const stamp = activityView ? m.created : m.date
    return sort === 'By sender'
      ? activityView
        ? 'Reports'
        : 'Messages'
      : day(stamp) === day(Date.now())
        ? 'Today'
        : day(stamp)
  })
  const m = current
  const [appearance, setAppearance] = useState({})
  const [newsletter, setNewsletter] = useState(null)
  const readerDark =
    appearance.id === m?.id
      ? (appearance.dark ?? dark)
      : dark && newsletter !== m?.id
  useEffect(() => {
    setAppearance({})
  }, [dark])
  const aiContext = useMemo(
    () => ({
      account: account >= 0 ? remote.records[account]?.id || null : null,
      folder,
      selectedIds: selected.length ? selected : current?.id ? [current.id] : [],
      searchQuery: q || null,
      unreadOnly: unread,
      sort,
    }),
    [account, remote.records, folder, selected, current?.id, q, unread, sort],
  )
  const handleAiAction = useCallback(
    async (action) => {
      if (!service || !action?.kind) return
      if (action.kind === 'review_automation' && action.proposal) {
        setRulesOpen(action.proposal)
        return
      }
      if (action.kind === 'refresh') {
        remote.refresh()
        return
      }
      if (action.kind === 'open_folder' && action.folder) {
        const idx = action.account
          ? remote.records.findIndex((r) => r.id === action.account)
          : account
        go(idx, action.folder)
        return
      }
      if (action.kind === 'show_results') {
        const idx = action.folder
          ? remote.records.findIndex((r) => r.id === action.account)
          : account
        go(idx, action.folder || folder)
        search(action.query || '')
        return
      }
      if (action.kind === 'show_mail' && action.messageId) {
        return openMailLink(action)
      }
      if (action.kind === 'open_draft' && action.draftId) {
        try {
          const draftMail = await service.detail(action.draftId)
          const idx = remote.records.findIndex((r) => r.id === draftMail.account)
          write({ ...draftMail, account: Math.max(0, idx) })
        } catch (e) {
          flash(e.message || 'Could not open draft')
        }
      }
    },
    [service, remote, account, folder, openMailLink, write],
  )
  const toggleAi = () => {
    const next = !aiOpen
    setAiOpen(next)
    if (next) setAiLoaded(true)
    localStorage.setItem('aiChatOpen', next ? 'true' : 'false')
  }
  const resizeAi = (next) => {
    setAiWidth(next)
    localStorage.setItem('aiChatWidth', String(Math.round(next)))
  }
  return (
    <Mailbox.Provider value={{ ...identity, dark }}>
      <main className={pane}>
        <header className="title">
          <svg className="logo" viewBox="0 0 36 29" aria-hidden="true">
            <path
              d="M0 4 18 17 36 4"
              fill="none"
              stroke="white"
              strokeWidth="2.5"
            />
          </svg>
          <strong>LiteMail</strong>
          <div className="search">
            <Search />
            <input
              ref={input}
              placeholder="Search all mailboxes"
              value={query}
              onChange={(e) => {
                clearMailLink()
                search(e.target.value)
                select(null)
                collapse([])
                view('list')
              }}
            />
            {query ? (
              <button title="Clear search" onClick={() => search('')}>
                <X />
              </button>
            ) : (
              <small>Ctrl+K</small>
            )}
          </div>
          <small className="push">
            {!service ? 'Local sample' : test ? 'Test server' : ''}
          </small>
          <button
            title={`Use ${appearanceTheme.next.id.startsWith('custom:') ? appearanceTheme.next.name : appearanceTheme.next.id} theme`}
            onClick={() => appearanceTheme.select(appearanceTheme.next.id)}
            aria-label={`Current theme: ${appearanceTheme.active.name}. Switch to ${appearanceTheme.next.name}.`}
            disabled={appearanceTheme.disabled}
          >
            {customTheme ? (
              <>
                <Palette />
                <span className="theme-button-name">{appearanceTheme.active.name}</span>
              </>
            ) : dark ? <Sun /> : <Moon />}
          </button>
        </header>

        <div className="tools">
          <button
            className="mobile"
            title="Folders"
            onClick={() => view(pane === 'folders' ? 'list' : 'folders')}
          >
            <Menu />
          </button>
          <div className="split">
            <button onClick={() => start()}>
              <Plus />
              New mail
            </button>
            <Drop
              label="Choose sending mailbox"
              disabled={!accounts.length}
              items={accounts.map((name, i) => [name, () => start(null, i)])}
            >
              <ChevronDown />
            </Drop>
          </div>
          <i />
          {activityView && (
            <button onClick={() => setRulesOpen(true)}>
              <Bot className="auto-bot" />
              Automation
            </button>
          )}
          {!activityView &&
            actions.map(([label, fn], i) => {
              const Icon = [Reply, ReplyAll, Forward][i]
              return (
                <button key={label} title={label} disabled={!fn} onClick={fn}>
                  <Icon />
                  <span>{label}</span>
                </button>
              )
            })}
          <i />
          <button
            disabled={
              activityView ? !current : !m || draft || m.folder === 'Trash'
            }
            title={activityView ? 'Delete report' : 'Delete'}
            onClick={() => (activityView ? removeActivity() : move('Trash'))}
          >
            <Trash2 />
            <span>Delete</span>
          </button>
          {!activityView && (
            <>
              <button
                disabled={!m || m.folder === 'Archive' || m.folder === 'Drafts'}
                title="Archive"
                onClick={() => move('Archive')}
              >
                <Archive />
                <span>Archive</span>
              </button>
              <Drop
                label="Move"
                disabled={!m || draft}
                items={
                  m
                    ? allFolders(m.account)
                        .filter((f) => f !== m.folder && f !== 'Drafts')
                        .map((f) => [f, () => move(f)])
                    : []
                }
              >
                <Folder />
                <span>Move</span>
                <ChevronDown />
              </Drop>
            </>
          )}
          <i />
          <button
            title={activityView ? 'Refresh activity' : 'Refresh local mail'}
            onClick={sync}
          >
            <RefreshCw className="sync-icon" />
            <span>Sync</span>
          </button>
          <i />
          <button
            className={service ? 'ai-toggle' : 'placeholder'}
            disabled={!service}
            aria-pressed={service ? aiOpen : undefined}
            title={
              service
                ? aiOpen
                  ? 'Hide AI Assist'
                  : 'Show AI Assist'
                : 'AI · Coming later'
            }
            aria-label="AI"
            onClick={toggleAi}
          >
            <Sparkle />
            <span>AI</span>
            {aiRunning && !aiOpen && <span className="ai-toggle-dot" />}
          </button>
          <button
            className={service ? '' : 'placeholder'}
            disabled={!service}
            title={service ? 'Settings' : 'Settings · Coming later'}
            onClick={() => configure(true)}
            aria-label="Settings"
          >
            <Settings />
          </button>
        </div>
        <div className="main-area">
          <Panes>
          <aside className={appearanceTheme.active.illustrated ? 'illustrated' : ''}>
            <div className="folder-list">
              <button className="section" onClick={() => favourites(!fav)}>
                {fav ? <ChevronDown /> : <ChevronRight />}Favourites
              </button>
              {fav && (
                <>
                  {['Inbox', 'Flagged', 'Drafts', 'Sent'].map((f) => nav(-1, f))}
                  {service && (
                    <button
                      key="__ai_activity__"
                      className={activityView ? 'selected' : ''}
                      onClick={() => openActivityView()}
                    >
                      <Sparkle className="activity-icon" />
                      <span>AI Activities</span>
                      {activityUnread > 0 && <b>{activityUnread}</b>}
                    </button>
                  )}
                </>
              )}
              {sidebarAccounts.map((i) => (
                <div
                  className="account"
                  data-accent={accountAccent(i)}
                  key={orderKey(i)}
                  title={remote.records[i]?.status}
                  onContextMenu={(e) => contextAt(e, null, i)}
                >
                  <button
                    className="section"
                    {...dragProps(null, orderKey(i), () => sidebarAccounts.map(orderKey), saveAccountOrder)}
                    aria-expanded={!!expanded[i]}
                    onClick={() => expand({ ...expanded, [i]: !expanded[i] })}
                  >
                    {expanded[i] ? <ChevronDown /> : <ChevronRight />}
                    <span>{accounts[i]}</span>
                  </button>
                  {expanded[i] && (
                    <div className="sub">
                      {allFolders(i).map((f) => nav(i, f))}
                      <button
                        onClick={() => newFolder(i)}
                      >
                        <Plus />
                        New folder
                      </button>
                    </div>
                  )}
                </div>
              ))}
            </div>
          </aside>
          <section className="messages">
            <div className="filters">
              <h2>{heading}</h2>
              <div>
                <button
                  className={!unread ? 'active' : ''}
                  onClick={() => filter(false)}
                >
                  All
                </button>
                <button
                  className={unread ? 'active' : ''}
                  onClick={() => filter(true)}
                >
                  Unread
                </button>
                <Drop
                  label="Sort messages"
                  items={sorts.map((s) => [s, () => order(s)])}
                >
                  {sort}
                  <ChevronDown />
                </Drop>
              </div>
            </div>
            {service &&
              !activityView &&
              (remote.online.status || remote.online.label) && (
              <div className="discovery">
                <small role="status">{remote.online.status}</small>
                {remote.online.label && (
                  <button onClick={remote.online.load}>
                    {remote.online.label}
                  </button>
                )}
              </div>
            )}
            <div className="rows" ref={rowsRef}>
              {Object.entries(groups).map(([label, rows]) => (
                <div key={label}>
                  <button
                    className="group"
                    onClick={() =>
                      collapse(
                        collapsed.includes(label)
                          ? collapsed.filter((g) => g !== label)
                          : [...collapsed, label],
                      )
                    }
                  >
                    {collapsed.includes(label) ? (
                      <ChevronRight />
                    ) : (
                      <ChevronDown />
                    )}
                    {label}
                  </button>
                  {!collapsed.includes(label) &&
                    rows.map((row) => (
                      <button
                        draggable={!activityView && row.folder !== 'Drafts'}
                        onDragStart={(e) => startMailDrag(e, row)}
                        onDragEnd={() => setMailDrag(null)}
                        onContextMenu={(e) => contextAt(e, row)}
                        className={
                          'row ' +
                          ((
                            !activityView && selected.length
                              ? selected.includes(row.id)
                              : row.id === m?.id
                          )
                            ? 'selected'
                            : '')
                        }
                        key={row.id}
                        onClick={(e) => {
                          if (activityView) {
                            activity.setSelectedId(row.id)
                            view('reader')
                            return
                          }
                          if (e.ctrlKey || e.metaKey || e.shiftKey) {
                            if (e.shiftKey && anchor.current) {
                              const a = visible.findIndex(
                                (item) => item.id === anchor.current,
                              )
                              const b = visible.findIndex(
                                (item) => item.id === row.id,
                              )
                              if (a >= 0)
                                setSelected(
                                  visible
                                    .slice(Math.min(a, b), Math.max(a, b) + 1)
                                    .map((item) => item.id),
                                )
                            } else {
                              setSelected((old) =>
                                old.includes(row.id)
                                  ? old.filter((id) => id !== row.id)
                                  : [...old, row.id],
                              )
                              anchor.current = row.id
                            }
                            return
                          }
                          setSelected([row.id])
                          clearMailLink()
                          anchor.current = row.id
                          keepUnread.current = null
                          select(row.id)
                          view('reader')
                          if (row.folder === 'Drafts') {
                            if (!service) write(row)
                            else if (ready && row.id === m.id) write(m)
                          }
                        }}
                      >
                        <span className={row.unread ? 'dot' : ''} />
                        <strong>
                          {activityView ? 'LiteMail AI' : sender(row)}
                        </strong>
                        <small>
                          {day(activityView ? row.created : row.date) ===
                          day(Date.now())
                            ? time(activityView ? row.created : row.date)
                            : new Date(
                                activityView ? row.created : row.date,
                              ).toLocaleDateString('en-GB', {
                                day: 'numeric',
                                month: 'short',
                                year: 'numeric',
                              })}
                        </small>
                        <span>{title(row)}</span>
                        <div>
                          {row.flagged && <Star fill="var(--flag-color, gold)" />}
                          {!activityView && row.files?.length > 0 && (
                            <Paperclip />
                          )}
                        </div>
                        <MessagePreview row={row} />
                      </button>
                    ))}
                </div>
              ))}
              {!m && (
                <p className="empty">
                  {activityView
                    ? activity.loading
                      ? activity.failed
                        ? 'Service unavailable'
                        : 'Loading…'
                      : q
                        ? 'No matching reports'
                        : 'No AI activity yet'
                    : service && remote.loading
                      ? remote.failed
                        ? 'Service unavailable'
                        : 'Loading…'
                      : q
                        ? 'No matching mail'
                        : 'No messages here'}
                </p>
              )}
            </div>
            {activityView && (activity.offset > 0 || activity.more) && (
              <div className="page">
                <button
                  disabled={!activity.offset}
                  onClick={() => activity.setOffset(Math.max(0, activity.offset - 50))}
                >
                  Previous
                </button>
                {activity.offset / 50 + 1}
                <button
                  disabled={!activity.more}
                  onClick={() => activity.setOffset(activity.offset + 50)}
                >
                  Next
                </button>
              </div>
            )}
            {!activityView && service && (remote.offset > 0 || remote.more) && (
              <div className="page">
                <button
                  disabled={!remote.offset}
                  onClick={() => remote.page(remote.offset - 50)}
                >
                  Previous
                </button>
                {remote.offset / 50 + 1}
                <button
                  disabled={!remote.more}
                  onClick={() => remote.page(remote.offset + 50)}
                >
                  Next
                </button>
              </div>
            )}
          </section>
          <article
            key={activityView ? 'activity-' + (m?.id || 'empty') : m?.id}
            onContextMenu={(e) => {
              if (!window.getSelection()?.toString()) contextAt(e, m)
            }}
          >
            <button className="mobile" onClick={() => view('list')}>
              <ArrowLeft />
              {activityView ? 'Activity' : 'Messages'}
            </button>
            {!activityView && returnToActivity && (
              <div className="activity-return-bar">
                <button type="button" onClick={() => openActivityView(returnToActivity)}>
                  <ArrowLeft />
                  Back to AI Activities
                </button>
              </div>
            )}
            {activityView ? (
              m && !ready ? (
                <p>
                  {activity.detailError
                    ? 'Could not load report. Try Sync.'
                    : 'Loading…'}
                </p>
              ) : m ? (
                <>
                  <div className="subject">
                    <h1>{m.subject || '(No subject)'}</h1>
                    <button
                      title={m.flagged ? 'Remove flag' : 'Flag report'}
                      onClick={flag}
                    >
                      <Star fill={m.flagged ? 'var(--flag-color, gold)' : 'none'} />
                    </button>
                    <button title="Delete report" onClick={removeActivity}>
                      <Trash2 />
                    </button>
                  </div>
                  <div className="person">
                    <div className="avatar">AI</div>
                    <strong>LiteMail AI</strong>
                    <small className="push">
                      {new Date(m.created).toLocaleString('en-GB', {
                        dateStyle: 'medium',
                        timeStyle: 'short',
                      })}
                    </small>
                  </div>
                  <div className={'body ' + (readerDark ? 'dark-paper' : 'light-paper')}>
                    <ActivityReport key={m.id} body={m.body} hasLinks={m.links?.length > 0} />
                    {m.links?.length > 0 && (
                      <div className="activity-links">
                        {m.links.map((link, idx) => (
                          <button
                            key={idx}
                            type="button"
                            className="activity-link-btn"
                            onClick={() => openMailLink(link)}
                          >
                            {link.label}
                          </button>
                        ))}
                      </div>
                    )}
                  </div>
                </>
              ) : (
                <p className="empty">No report selected</p>
              )
            ) : linkedUnavailable ? (
                <div className="empty">
                  <p>Message unavailable</p>
                  {linkedUnavailable.fallbackQuery && (
                    <button
                      type="button"
                      className="activity-link-btn"
                      onClick={() => {
                        setLinkedUnavailable(null)
                        search(linkedUnavailable.fallbackQuery)
                        view('list')
                      }}
                    >
                      Search for “{linkedUnavailable.fallbackQuery}”
                    </button>
                  )}
                </div>
            ) : m && !ready ? (
              <p>
                {remote.detailError
                  ? 'Could not open message. Try Sync.'
                  : 'Loading…'}
              </p>
            ) : m ? (
              <>
                <div className="subject">
                  <h1>{title(m)}</h1>
                  {!draft && (
                    <button
                      title={
                        readerDark
                          ? 'Show original message colors'
                          : 'Use dark message colors'
                      }
                      onClick={() =>
                        setAppearance({ id: m.id, dark: !readerDark })
                      }
                    >
                      {readerDark ? <Sun /> : <Moon />}
                    </button>
                  )}
                  {!draft && (
                    <>
                      <button title={edit[1][0]} onClick={flag}>
                        <Star fill={m.flagged ? 'var(--flag-color, gold)' : 'none'} />
                      </button>
                      <button title="Reply" onClick={() => start('Reply')}>
                        <Reply />
                      </button>
                      <button title="Forward" onClick={() => start('Forward')}>
                        <Forward />
                      </button>
                      <Drop label="More" items={[...edit, ...actions]}>
                        <Ellipsis />
                      </Drop>
                    </>
                  )}
                </div>
                <div className="person" data-accent={accountAccent(m.account)}>
                  <div className="avatar">{m.name?.[0]}</div>
                  <strong title={m.from}>
                    {m.name || m.from}
                    {m.name && m.from && m.name !== m.from && (
                      <span className="sender-email"> &lt;{m.from}&gt;</span>
                    )}
                  </strong>
                  <small
                    className="push"
                    title={new Date(m.date).toLocaleString()}
                  >
                    {new Date(m.date).toLocaleString('en-GB', {
                      dateStyle: 'medium',
                      timeStyle: 'short',
                    })}
                  </small>
                  <div className="address-lines">
                    <AddressRow
                      label="To"
                      value={
                        !service && m.to === address(m.account)
                          ? 'Taylor'
                          : m.to
                      }
                      self={address(m.account)}
                    />
                    <AddressRow
                      label="Cc"
                      value={m.cc}
                      self={address(m.account)}
                    />
                    {recipient(m) && (
                      <AddressRow
                        label="Bcc"
                        value={m.bcc}
                        self={address(m.account)}
                      />
                    )}
                  </div>
                </div>
                {m.folder === 'Drafts' && (
                  <button className="primary" onClick={() => start('Draft')}>
                    Edit draft
                  </button>
                )}
                <div
                  className={
                    'body ' + (readerDark ? 'dark-paper' : 'light-paper')
                  }
                >
                  <Body
                    message={m}
                    reader
                    dark={readerDark}
                    onLayout={(complex) => setNewsletter(complex ? m.id : null)}
                  />
                </div>
                {m.files.map((file, i) => (
                  <InlineImage key={i} file={file} />
                ))}
                {m.files.length > 0 && (
                  <SaveAll files={m.files} flash={flash} />
                )}
                {m.files.map((file, i) => (
                  <Attachment key={i} file={file} flash={flash} />
                ))}
              </>
            ) : (
              <p className="empty">No message selected</p>
            )}
          </article>
          </Panes>
          {service && aiLoaded && (
            <Suspense fallback={null}>
              <AiChat
                service={service}
                visible={aiOpen}
                width={aiWidth}
                onResize={resizeAi}
                onHide={() => {
                  setAiOpen(false)
                  localStorage.setItem('aiChatOpen', 'false')
                }}
                context={aiContext}
                onUiAction={handleAiAction}
                onRunning={setAiRunning}
                onManageProviders={() => {
                  setSettingsTab(2)
                  configure(true)
                }}
              />
            </Suspense>
          )}
        </div>
        <footer>
          <small>
            {service ? accounts.length + ' accounts' : '5 sample accounts'}
            <span className="unread-count">{count(-1)} unread</span>
          </small>
          <small className="push">
            <CircleCheck
              className={!error && !remote.failed ? 'sync-icon' : ''}
            />
            {error
              ? 'Storage failed · Changes in memory only'
              : notice ||
                (!service
                  ? 'Local mailbox'
                  : remote.failed
                    ? 'Service unavailable · Retrying'
                    : q
                      ? 'All mailboxes'
                      : remote.records.length
                        ? remote.records.map((r, i) => (
                            <React.Fragment key={r.id}>
                              {i > 0 && ' · '}
                              <span
                                className="account-status"
                                data-accent={accountAccent(i)}
                                title={accounts[i]}
                              >
                                {r.enabled ? r.status : 'Disconnected'}
                              </span>
                            </React.Fragment>
                          ))
                        : 'Add an account in Settings')}
          </small>
        </footer>
        {render(
          save,
          Object.fromEntries(
            messages
              .filter((m) => m.name !== 'Me')
              .map((m) => [m.from, m.name]),
          ),
          error,
        )}
        {context && (
          <ContextMenu
            position={context}
            close={() => menu(null)}
            items={contextItems()}
          />
        )}
        {rulesOpen && service && (
          <AiRulesDialog
            proposal={rulesOpen === true ? null : rulesOpen}
            service={service}
            accounts={remote.records}
            onClose={() => setRulesOpen(false)}
            onManageProviders={() => {
              setRulesOpen(false)
              setSettingsTab(2)
              configure(true)
            }}
          />
        )}
        {settings && (
          <AccountSettings
            service={service}
            model={remote}
            initialTab={settingsTab}
            close={() => {
              setSettingsTab(0)
              configure(false)
            }}
            appearanceTheme={appearanceTheme}
            test={test}
          />
        )}
      </main>
    </Mailbox.Provider>
  )
}
const root = createRoot(document.getElementById('root'))

function Startup({ failed = false }) {
  return (
    <main>
      <div className="tools">LiteMail</div>
      <Panes>
        <aside aria-label="Folders">Folders</aside>
        <section className="messages" aria-label="Inbox">
          <div className="filters">Inbox</div>
          <div className="rows">
            <div className="empty" role={failed ? 'alert' : 'status'}>
              {failed ? (
                <div>
                  <p>LiteMail service unavailable.</p>
                  <button className="primary" onClick={() => location.reload()}>
                    Retry
                  </button>
                </div>
              ) : (
                'Opening mailbox…'
              )}
            </div>
          </div>
        </section>
        <article aria-label="Message reader" />
      </Panes>
    </main>
  )
}

async function boot() {
  const mode = new URLSearchParams(location.search)
  const demo =
    import.meta.env.DEV || location.origin === 'https://litemail.example'
  const health =
    mode.has('demo') ||
    (demo && !mode.has('service') && !window.liteMailService)
      ? { mode: 'demo' }
      : await fetch('/health', { cache: 'no-store' }).then((response) => {
          if (!response.ok) throw new Error('Service unavailable')
          return response.json()
        })
  if (
    health.mode === 'service' ||
    mode.has('service') ||
    window.liteMailService
  )
    return root.render(
      <Login
        loading={<Startup />}
        failed={<Startup failed />}
        connect={(service, records) =>
          root.render(
            <App service={service} records={records} test={health.test} />,
          )
        }
      />,
    )
  if (health.mode !== 'demo') throw new Error()
  const saved = await get('mail').catch(() => null)
  root.render(<App initial={saved || sample()} />)
}
root.render(<Startup />)
boot().catch(() => root.render(<Startup failed />))
