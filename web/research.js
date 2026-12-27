import { clean } from './MessageBody'
import { splitAddresses, valid } from './Recipients'

function contacts(directory, query) {
  const words = query
    .toLowerCase()
    .split(/[^\p{L}\p{N}]+/u)
    .filter(Boolean)
  if (!words.length) return []
  return Object.entries(directory)
    .filter(([email]) => valid(email))
    .map(([email, name]) => {
      const tokens = (email + ' ' + name).toLowerCase().split(/[^\p{L}\p{N}]+/u)
      const score = words.reduce(
        (n, w) =>
          n +
          (tokens.includes(w)
            ? 2
            : tokens.some((t) => t.startsWith(w))
              ? 1
              : 0),
        0,
      )
      return { email, name, score }
    })
    .filter((c) => c.score)
    .sort((a, b) => b.score - a.score)
    .slice(0, 12)
    .map(({ email, name }) => ({ email, name }))
}

export async function research({
  service,
  request,
  account,
  connectionId,
  familyId,
  connectionRevision,
  model,
  effort,
  signal,
  progress,
  ask,
}) {
  const history = []
  const seen = new Set()
  const ids = new Map()
  const addresses = new Set()
  let directory, usage
  let activity = 'Working on your draft…'
  const availableTools =
    account == null ? ['web'] : ['contacts', 'mail', 'read', 'web']
  request = { ...request, availableTools }
  function count(tokens) {
    if (!tokens) return
    usage ??= { input: 0, cached: 0, output: 0, reasoning: 0 }
    for (const key of Object.keys(usage)) usage[key] += tokens[key] || 0
  }
  async function lookup(tool, query, offset) {
    if (!availableTools.includes(tool))
      return 'Mail and contact search disabled'
    if (tool === 'contacts') {
      progress('Finding contacts · ' + query)
      directory ??= await service.api(
        'contacts?' + new URLSearchParams({ account }),
        { signal },
      )
      const matches = contacts(directory, query)
      for (const { email } of matches) addresses.add(email)
      return matches
    }
    if (tool === 'mail') {
      progress('Searching mail · ' + query)
      const params = new URLSearchParams({ account, q: query, offset })
      const { messages, more } = await service.api('messages?' + params, {
        signal,
      })
      const rows = messages.slice(0, 10).map((m) => {
        const id = String(ids.size + 1)
        ids.set(id, m.id)
        const { name, from, to, cc, subject, date, folder, preview } = m
        for (const email of [from, to, cc].flatMap(splitAddresses))
          if (valid(email)) addresses.add(email)
        return {
          id,
          name,
          from,
          to,
          cc,
          subject,
          date,
          folder,
          preview,
          files: m.files?.map((f) => f.name),
        }
      })
      return {
        rows,
        nextOffset: more || messages.length > 10 ? offset + rows.length : null,
      }
    }
    if (tool === 'read') {
      if (!ids.has(query)) return 'Choose a message ID from mail results'
      progress('Reading a matching message…')
      const m = await service.api(
        'messages/' + encodeURIComponent(ids.get(query)),
        { signal },
      )
      const body = m.body || clean(m.html || '')
      const end = offset + 12000
      return {
        body: body.slice(offset, end),
        nextOffset: body.length > end ? end : null,
      }
    }
    if (tool === 'web') {
      progress('Waiting for web search approval…')
      if (
        !(await ask(
          'Send this public query to Codex web search?',
          query,
          'Search web',
        ))
      )
        return 'Web search declined'
      progress('Searching the web · ' + query)
      try {
        const result = await service.api('ai/web', {
          method: 'POST',
          body: { query },
          signal,
        })
        count(result.usage)
        return result.edit ?? { error: 'No results' }
      } catch (err) {
        signal.throwIfAborted()
        return { error: err.message }
      }
    }
    throw Error('Unknown AI search request.')
  }

  for (;;) {
    signal.throwIfAborted()
    progress(activity)
    const body = history.length ? { ...request, research: history } : request
    const params = new URLSearchParams()
    if (connectionId) params.set('connectionId', connectionId)
    if (familyId !== undefined && familyId !== null) params.set('familyId', familyId)
    if (connectionRevision) params.set('connectionRevision', String(connectionRevision))
    if (model) params.set('model', model)
    if (effort) params.set('effort', effort)
    const result = await service.api('ai/edit?' + params.toString(), {
      method: 'POST',
      body,
      signal,
    })
    signal.throwIfAborted()
    count(result?.usage)
    let edit = result?.edit ?? result
    // Recover a premature clarification on a simple addressing request.
    // LiteMail supplies candidates, the model still proposes the edit.
    if (edit?.error && !history.length && availableTools.includes('contacts')) {
      const name = request.instruction
        .match(
          /^(?:please\s+)?(?:cc|bcc)\s+(?:to\s+)?([\p{L}\p{N} .'-]{1,80}?)(?:\s+too)?[.!]?$/iu,
        )?.[1]
        ?.trim()
      if (name) edit = { tool: 'contacts', query: name }
    }
    if (!edit?.tool) return { edit, usage, addresses }
    const { tool } = edit
    const query =
      tool === 'read' && Number.isInteger(edit.query)
        ? String(edit.query)
        : typeof edit.query === 'string'
          ? edit.query.trim()
          : ''
    if (!query || query.length > 300 || /\p{Cc}/u.test(query))
      throw Error('Invalid AI search query.')
    const offset =
      ['mail', 'read'].includes(tool) &&
      Number.isSafeInteger(edit.offset) &&
      edit.offset > 0
        ? edit.offset
        : 0
    const key = JSON.stringify([
      tool,
      query.toLowerCase().replace(/\s+/g, ' '),
      offset,
    ])
    if (seen.has(key))
      throw Error('Stopped a repeated search. Try adding more detail.')
    seen.add(key)
    const data = await lookup(tool, query, offset)
    const detail = {
      contacts: 'Contact matches · ' + (data.length ?? 0),
      mail: 'Matching messages · ' + (data.rows?.length ?? 0),
      read: 'Read message ' + query,
      web: data.error
        ? 'Web search failed · ' + data.error
        : 'Received web results',
    }
    const summary = typeof data === 'string' ? data : detail[tool]
    activity = summary + ' · Reviewing results in round ' + (seen.size + 1)
    history.push({ tool, query, offset, data })
    // Leave space for the draft and rotate older evidence on long tasks.
    const budget = 199000 - JSON.stringify(request).length
    while (history.length > 1 && JSON.stringify(history).length > budget)
      history.shift()
    if (JSON.stringify(history).length > budget)
      throw Error(
        'Search results exceed the available context. Try excluding the conversation.',
      )
  }
}
