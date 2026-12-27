import React, { useState } from 'react'

export default function AiExecutionSettings({ service }) {
  const [open, setOpen] = useState(false)
  const [status, setStatus] = useState(null)
  const [config, setConfig] = useState(null)
  const [busy, setBusy] = useState(false)
  const [note, setNote] = useState('')

  async function refreshStatus() {
    setBusy(true)
    setNote('')
    try {
      const data = await service.api('ai/execution/status')
      setStatus(data)
      setConfig(data.config)
    } catch (e) {
      setNote(e.message || 'Could not inspect execution environment.')
    } finally {
      setBusy(false)
    }
  }

  async function save(next) {
    setBusy(true)
    setNote('')
    try {
      const saved = await service.api('ai/execution/config', {
        method: 'PUT',
        body: next,
      })
      setConfig(saved)
      setNote('Execution settings saved.')
      await refreshStatus()
    } catch (e) {
      setNote(e.message || 'Could not save execution settings.')
      setBusy(false)
    }
  }

  async function setupImage() {
    setBusy(true)
    setNote('Building litemail-runner:local image…')
    try {
      const res = await service.api('ai/execution/setup', { method: 'POST' })
      setStatus(res.status)
      setNote(res.message || 'Runner image ready.')
    } catch (e) {
      setNote(e.message || 'Runner setup failed.')
    } finally {
      setBusy(false)
    }
  }

  async function testEnv() {
    setBusy(true)
    setNote('Running isolated sandbox test…')
    try {
      const res = await service.api('ai/execution/test', { method: 'POST' })
      if (res.status) setStatus(res.status)
      setNote(res.ok ? `${res.message} (${res.python})` : res.message)
    } catch (e) {
      setNote(e.message || 'Environment test failed.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <details
      className="ai-exec-section"
      open={open}
      onToggle={(e) => {
        const next = e.currentTarget.open
        setOpen(next)
        if (next && !status) refreshStatus()
      }}
    >
      <summary>Execution environment (optional Docker)</summary>
      <small>
        LiteMail stays lightweight with no bundled Python. Python and shell
        tools run only inside on-demand disposable Docker containers with no
        network access.
      </small>
      {status && (
        <div className="ai-exec-status" role="status">
          <strong>{status.usable ? 'Ready' : 'Unavailable'}</strong> ·{' '}
          {status.message}
          {status.dockerVersion && ` (Docker ${status.dockerVersion})`}
        </div>
      )}
      {config && (
        <>
          <label>
            Environment
            <select
              value={config.mode}
              disabled={busy}
              onChange={(e) => setConfig({ ...config, mode: e.target.value })}
            >
              <option value="auto">Automatic (Docker when ready)</option>
              <option value="docker">Docker</option>
              <option value="disabled">Disabled</option>
            </select>
          </label>
          <div className="ai-exec-grid">
            <label>
              CPU cores
              <input
                type="number"
                min={1}
                max={8}
                value={config.cpuCores}
                onChange={(e) =>
                  setConfig({
                    ...config,
                    cpuCores: Number(e.target.value) || 1,
                  })
                }
              />
            </label>
            <label>
              Memory (MB)
              <input
                type="number"
                min={128}
                max={8192}
                value={config.memoryMb}
                onChange={(e) =>
                  setConfig({
                    ...config,
                    memoryMb: Number(e.target.value) || 512,
                  })
                }
              />
            </label>
            <label>
              Workspace (MB)
              <input
                type="number"
                min={64}
                max={4096}
                value={config.workspaceMb}
                onChange={(e) =>
                  setConfig({
                    ...config,
                    workspaceMb: Number(e.target.value) || 512,
                  })
                }
              />
            </label>
            <label>
              Timeout (s)
              <input
                type="number"
                min={10}
                max={600}
                value={config.timeoutSeconds}
                onChange={(e) =>
                  setConfig({
                    ...config,
                    timeoutSeconds: Number(e.target.value) || 120,
                  })
                }
              />
            </label>
          </div>
          <label>
            <input
              type="checkbox"
              checked={config.autoCleanup}
              onChange={(e) =>
                setConfig({ ...config, autoCleanup: e.target.checked })
              }
            />{' '}
            Automatically clean up containers after tasks
          </label>
          <label>
            <input
              type="checkbox"
              checked={config.allowAttachments}
              onChange={(e) =>
                setConfig({ ...config, allowAttachments: e.target.checked })
              }
            />{' '}
            Allow AI to process attachments
          </label>
          <label>
            <input
              type="checkbox"
              checked={config.allowOutputs}
              onChange={(e) =>
                setConfig({ ...config, allowOutputs: e.target.checked })
              }
            />{' '}
            Allow AI to generate downloadable files
          </label>
          <div className="ai-actions">
            <button type="button" disabled={busy} onClick={() => save(config)}>
              Save execution settings
            </button>
            <button
              type="button"
              disabled={busy || status?.containerHost}
              onClick={setupImage}
            >
              Build runner image
            </button>
            <button type="button" disabled={busy} onClick={testEnv}>
              Test environment
            </button>
          </div>
        </>
      )}
      {note && <small role="status">{note}</small>}
    </details>
  )
}
