import React, { useEffect, useState } from 'react'

const empty = {
  name: '',
  kind: 'compatible',
  endpoint: 'https://api.openai.com/v1',
  model: '',
  key: '',
}
const base = 'ai/profiles'
const cli = {
  codex: 'Codex CLI',
  agy: 'Antigravity CLI (agy)',
  claude: 'Claude Code CLI',
}

export default function AiProfiles({ service, changed }) {
  const [profiles, setProfiles] = useState([])
  const [profile, setProfile] = useState(empty)
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState('')
  const [info, setInfo] = useState(null)
  const [revision, refresh] = useState(0)
  const local = cli[profile.kind]
  useEffect(() => {
    if (!local) return
    const controller = new AbortController()
    setInfo(null)
    service
      .api('ai/cli/' + profile.kind, { signal: controller.signal })
      .then((data) => {
        if (!controller.signal.aborted) setInfo(data)
      })
      .catch((err) => {
        if (!controller.signal.aborted) setInfo({ warning: err.message })
      })
    return () => controller.abort()
  }, [service, local, profile.kind, revision])
  async function load() {
    const list = await service.api(base)
    setProfiles(Array.isArray(list) ? list : [])
    return Array.isArray(list) ? list : []
  }
  useEffect(() => {
    const controller = new AbortController()
    service
      .api(base, { signal: controller.signal })
      .then((list) => setProfiles(Array.isArray(list) ? list : []))
      .catch(() => {})
    return () => controller.abort()
  }, [service])

  async function run(action) {
    setBusy(true)
    setStatus('')
    try {
      await action()
    } catch (error) {
      setStatus(error.message)
    } finally {
      setBusy(false)
    }
  }
  const patch = (value) => setProfile((previous) => ({ ...previous, ...value }))
  return (
    <details className="ai-profiles">
      <summary>Manage AI provider profiles</summary>
      <form
        onSubmit={(event) => {
          event.preventDefault()
          run(async () => {
            const { id, name, kind, endpoint, model, key } = profile
            const saved = await service.api(base, {
              method: 'POST',
              body: {
                id,
                name,
                kind,
                endpoint: endpoint.trim(),
                model,
                key: key || undefined,
              },
            })
            const list = await load()
            setProfile(list.find((item) => item.id === saved.id) || empty)
            changed()
            setStatus('Profile saved.')
          })
        }}
      >
        <label>
          Profile
          <select
            value={profile.id || ''}
            onChange={(e) => {
              setStatus('')
              setProfile(profiles.find((p) => p.id === e.target.value) || empty)
            }}
          >
            <option value="">New profile</option>
            {profiles.map((p) => (
              <option key={p.id} value={p.id}>
                {p.name}
              </option>
            ))}
          </select>
        </label>
        <label>
          Provider
          <select
            value={profile.kind}
            onChange={(e) => {
              setStatus('')
              patch({
                kind: e.target.value,
                model: '',
                hasKey: false,
                endpoint: cli[e.target.value]
                  ? ''
                  : e.target.value === 'anthropic'
                    ? 'https://api.anthropic.com/v1'
                    : e.target.value === 'ollama'
                      ? 'http://localhost:11434'
                      : empty.endpoint,
                key: '',
              })
            }}
          >
            <option value="compatible">OpenAI-compatible API</option>
            <option value="anthropic">Claude API (Anthropic)</option>
            <option value="ollama">Ollama</option>
            {Object.entries(cli).map(([kind, label]) => (
              <option key={kind} value={kind}>
                {label}
              </option>
            ))}
          </select>
        </label>
        {local && (
          <>
            <small role="status">
              {!info
                ? 'Checking the mail server…'
                : info.warning ||
                  (info.installed
                    ? local + ' detected. Use the CLI login on the mail server.'
                    : local +
                      ' not found. Install and sign in on the mail server, then restart the service.')}
              {profile.kind === 'codex' &&
                ' Codex models are already available under Default model. Save a profile only for a named shortcut.'}
              {profile.kind === 'agy' &&
                ' The model list includes Claude when available. Antigravity may retain session history.'}
              {profile.kind === 'claude' &&
                ' You can also use Claude models through Antigravity CLI.'}
            </small>
            <button
              type="button"
              disabled={busy || !info}
              onClick={() => refresh((n) => n + 1)}
            >
              Refresh CLI models
            </button>
            <label>
              CLI model
              <select
                required
                value={profile.model}
                onChange={(e) => patch({ model: e.target.value })}
              >
                <option value="">Select a model</option>
                {profile.model &&
                  !info?.models?.some((m) => m.id === profile.model) && (
                    <option value={profile.model}>{profile.model}</option>
                  )}
                {info?.models?.map((m) => (
                  <option key={m.id} value={m.id}>
                    {m.name} · {m.id}
                  </option>
                ))}
              </select>
            </label>
            {info?.installed && !info.models?.length && (
              <small>
                No models found. Sign in and run {profile.kind} once on the mail
                server, then refresh.
              </small>
            )}
          </>
        )}
        <label>
          Name
          <input
            required
            value={profile.name}
            onChange={(e) => patch({ name: e.target.value })}
          />
        </label>
        {!local && (
          <>
            <label>
              Base URL
              <input
                type="url"
                required
                value={profile.endpoint}
                onChange={(e) => patch({ endpoint: e.target.value })}
              />
            </label>
            <label>
              Model ID
              <input
                required
                value={profile.model}
                onChange={(e) => patch({ model: e.target.value })}
              />
            </label>
            <label>
              API key
              <input
                type="password"
                autoComplete="new-password"
                value={profile.key || ''}
                placeholder={
                  profile.hasKey
                    ? 'Leave blank to keep saved key'
                    : 'If required'
                }
                onChange={(e) => patch({ key: e.target.value })}
              />
            </label>
            <small>
              Remote endpoints need HTTPS. A saved key is kept only for the same
              provider and URL.
            </small>
          </>
        )}
        <div className="ai-actions">
          {profile.id && (
            <>
              <button
                type="button"
                disabled={busy}
                onClick={() =>
                  run(async () => {
                    const result = await service.api(
                      base + '/' + profile.id + '/test',
                      { method: 'POST' },
                    )
                    if (result?.edit?.subject !== 'Connection test')
                      throw new Error(
                        'The provider did not return the expected test edit.',
                      )
                    setStatus('Connection test passed.')
                  })
                }
              >
                Test saved profile
              </button>
              <button
                type="button"
                disabled={busy}
                onClick={() =>
                  run(async () => {
                    await service.api(base + '/' + profile.id, {
                      method: 'DELETE',
                    })
                    setProfile(empty)
                    await load()
                    changed()
                    setStatus('Profile removed.')
                  })
                }
              >
                Remove profile
              </button>
            </>
          )}
          <button disabled={busy || (!!local && !info?.installed)}>
            Save profile
          </button>
        </div>
        {status && <p role="status">{status}</p>}
      </form>
    </details>
  )
}
