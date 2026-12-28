import { useCallback, useEffect, useRef, useState } from 'react'

function parseSseBlock(block) {
  let id = null
  let event = 'message'
  const dataLines = []
  for (const raw of block.split(/\r?\n/)) {
    if (!raw || raw.startsWith(':')) continue
    const idx = raw.indexOf(':')
    const field = idx < 0 ? raw : raw.slice(0, idx)
    const value =
      idx < 0 ? '' : raw.slice(idx + 1).replace(/^ /, '')
    if (field === 'id') id = Number(value)
    else if (field === 'event') event = value
    else if (field === 'data') dataLines.push(value)
  }
  if (!dataLines.length) return null
  try {
    return { id, event, data: JSON.parse(dataLines.join('\n')) }
  } catch {
    return null
  }
}

export function useAiChat({ service, persistHistory, onUiAction, onRunning }) {
  const [conversationId, setConversationId] = useState(null)
  const [messages, setMessages] = useState([])
  const [conversations, setConversations] = useState([])
  const [running, setRunning] = useState(false)
  const [progress, setProgress] = useState('')
  const [liveActivity, setLiveActivity] = useState([])
  const [error, setError] = useState('')
  const activeRun = useRef(null)
  const abortRef = useRef(null)
  const seqRef = useRef(0)
  const uiAction = useRef(onUiAction)

  useEffect(() => {
    uiAction.current = onUiAction
  }, [onUiAction])

  useEffect(() => {
    onRunning?.(running)
  }, [running, onRunning])

  const loadHistory = useCallback(async () => {
    if (!service) return
    try {
      const list = await service.api('ai/chat/conversations')
      setConversations(Array.isArray(list) ? list : [])
    } catch {
      /* Leave current history list as-is on transient failure. */
    }
  }, [service])

  const openConversation = useCallback(
    async (id) => {
      if (!service) return
      setError('')
      try {
        const conv = await service.api(
          'ai/chat/conversations/' + encodeURIComponent(id),
        )
        setConversationId(conv.id)
        setMessages(Array.isArray(conv.messages) ? conv.messages : [])
        setLiveActivity([])
      } catch (e) {
        setError(e.message || 'Could not load conversation.')
      }
    },
    [service],
  )

  const deleteConversation = useCallback(
    async (id) => {
      if (!service) return
      try {
        await service.api('ai/chat/conversations/' + encodeURIComponent(id), {
          method: 'DELETE',
        })
        if (conversationId === id) {
          setConversationId(null)
          setMessages([])
        }
        await loadHistory()
      } catch (e) {
        setError(e.message || 'Could not delete conversation.')
      }
    },
    [service, conversationId, loadHistory],
  )

  const newChat = useCallback(() => {
    setConversationId(null)
    setMessages([])
    setLiveActivity([])
    setProgress('')
    setError('')
  }, [])

  const connectStream = useCallback(
    async (runId) => {
      abortRef.current?.abort()
      const controller = new AbortController()
      abortRef.current = controller
      try {
        const path = `ai/chat/runs/${encodeURIComponent(runId)}/events?after=${seqRef.current}`
        const response = await service.stream(path, {
          signal: controller.signal,
        })
        if (!response.body) throw new Error('Event stream unavailable.')
        const reader = response.body.getReader()
        const decoder = new TextDecoder()
        let buffer = ''
        for (;;) {
          const { value, done } = await reader.read()
          if (done) break
          buffer += decoder.decode(value, { stream: true })
          const parts = buffer.split(/\r?\n\r?\n/)
          buffer = parts.pop() || ''
          for (const part of parts) {
            const parsed = parseSseBlock(part)
            if (!parsed) continue
            if (Number.isFinite(parsed.id) && parsed.id > seqRef.current)
              seqRef.current = parsed.id
            if (parsed.event === 'progress') {
              setProgress(parsed.data?.status || 'Working…')
            } else if (parsed.event === 'activity') {
              setLiveActivity((prev) => [...prev, parsed.data])
            } else if (parsed.event === 'ui_action') {
              uiAction.current?.(parsed.data)
            } else if (
              parsed.event === 'done' ||
              parsed.event === 'cancelled'
            ) {
              activeRun.current = null
              setRunning(false)
              setProgress('')
              setLiveActivity([])
              if (parsed.data?.conversationId)
                setConversationId(parsed.data.conversationId)
              if (parsed.data?.message)
                setMessages((prev) => [...prev, parsed.data.message])
              if (persistHistory) loadHistory()
            }
          }
        }
      } catch (e) {
        if (!controller.signal.aborted) {
          setError(e.message || 'Connection to AI run interrupted.')
          setRunning(false)
          setProgress('')
        }
      }
    },
    [service, persistHistory, loadHistory],
  )

  useEffect(() => () => abortRef.current?.abort(), [])

  const submit = useCallback(
    async ({
      instruction,
      model,
      effort,
      connectionId,
      familyId,
      connectionRevision,
      context,
    }) => {
      const text = instruction.trim()
      if (!text || running || !service) return false
      setError('')
      setLiveActivity([])
      setProgress('Starting…')
      seqRef.current = 0
      const userEntry = {
        id: 'local-' + Date.now(),
        role: 'user',
        text,
        timestamp: Date.now(),
      }
      setMessages((prev) => [...prev, userEntry])
      setRunning(true)
      try {
        const res = await service.api('ai/chat/runs', {
          method: 'POST',
          body: {
            conversationId,
            instruction: text,
            model: model || undefined,
            connectionId: connectionId || undefined,
            familyId: familyId || undefined,
            connectionRevision: connectionRevision || undefined,
            effort: effort || '',
            persistHistory,
            ...context,
            localTime: new Date().toISOString(),
            timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
          },
        })
        activeRun.current = res.runId
        setConversationId(res.conversationId)
        connectStream(res.runId)
        return true
      } catch (e) {
        setRunning(false)
        setProgress('')
        setError(e.message || 'Could not start AI Assist.')
        return false
      }
    },
    [service, running, conversationId, persistHistory, connectStream],
  )

  const stop = useCallback(async () => {
    const runId = activeRun.current
    if (!runId || !service) return
    setProgress('Stopping…')
    try {
      await service.api(`ai/chat/runs/${encodeURIComponent(runId)}/cancel`, {
        method: 'POST',
      })
    } catch {
      /* Ignore cancel race if run just finished. */
    }
  }, [service])

  const downloadFile = useCallback(
    async (convId, file) => {
      if (!service) return
      try {
        const response = await service.stream(
          `ai/chat/files/${encodeURIComponent(convId)}/${encodeURIComponent(file.id)}`,
        )
        const blob = await response.blob()
        const url = URL.createObjectURL(blob)
        const a = document.createElement('a')
        a.href = url
        a.download = file.name
        a.click()
        setTimeout(() => URL.revokeObjectURL(url), 5000)
      } catch (e) {
        setError(e.message || 'Could not download file.')
      }
    },
    [service],
  )

  return {
    conversationId,
    messages,
    conversations,
    running,
    progress,
    liveActivity,
    error,
    loadHistory,
    openConversation,
    deleteConversation,
    newChat,
    submit,
    stop,
    downloadFile,
  }
}
