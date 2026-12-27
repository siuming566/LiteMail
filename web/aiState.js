import { useCallback, useEffect, useState } from 'react'

const LEGACY_DEFAULTS_KEY = 'aiDefaults'
const STATE_PREFIX = 'aiState:v1:'
const MIGRATION_FLAG_PREFIX = 'aiMigrated:v1:'
const MAX_RECENTS = 3

const DEFAULT_PREFERENCES = {
  rememberModel: true,
  includeConversation: true,
  persistHistory: true,
}

function emptySurface() {
  return {
    selection: null,
    effortByModel: {},
    recents: [],
  }
}

export function serviceScope() {
  try {
    return window.location.origin || 'default'
  } catch {
    return 'default'
  }
}

function stateKey(scope) {
  return STATE_PREFIX + scope
}

function migrationKey(scope) {
  return MIGRATION_FLAG_PREFIX + scope
}

export function selectionKey(connectionId, familyId) {
  return `${connectionId}::${familyId}`
}

export function formatEffort(level) {
  if (!level) return ''
  if (level === 'xhigh') return 'Extra High'
  return level[0].toUpperCase() + level.slice(1)
}

export function providerLabel(kind) {
  switch (kind) {
    case 'codex':
      return 'Codex CLI'
    case 'agy':
      return 'Antigravity CLI'
    case 'claude':
      return 'Claude Code CLI'
    case 'ollama':
      return 'Ollama'
    case 'anthropic':
      return 'Claude API (Anthropic)'
    case 'compatible':
      return 'OpenAI-compatible API'
    case 'custom-cli':
      return 'Local CLI'
    default:
      return kind || 'AI provider'
  }
}

export function readLegacyDefaults() {
  try {
    const raw = localStorage.getItem(LEGACY_DEFAULTS_KEY)
    if (!raw) return null
    const parsed = JSON.parse(raw)
    return parsed && typeof parsed === 'object' ? parsed : null
  } catch {
    return null
  }
}

function loadRawState(scope) {
  try {
    const raw = localStorage.getItem(stateKey(scope))
    if (!raw) return null
    const parsed = JSON.parse(raw)
    return parsed && typeof parsed === 'object' ? parsed : null
  } catch {
    return null
  }
}

function normalizeSurface(raw) {
  if (!raw || typeof raw !== 'object') return emptySurface()
  const sel =
    raw.selection &&
    typeof raw.selection === 'object' &&
    typeof raw.selection.connectionId === 'string' &&
    typeof raw.selection.familyId === 'string'
      ? {
          connectionId: raw.selection.connectionId,
          familyId: raw.selection.familyId,
          effort: typeof raw.selection.effort === 'string' ? raw.selection.effort : '',
          displayName: typeof raw.selection.displayName === 'string' ? raw.selection.displayName : '',
          connectionName: typeof raw.selection.connectionName === 'string' ? raw.selection.connectionName : '',
          legacyModel: typeof raw.selection.legacyModel === 'string' ? raw.selection.legacyModel : '',
        }
      : null
  const effortByModel = {}
  if (raw.effortByModel && typeof raw.effortByModel === 'object') {
    for (const [k, v] of Object.entries(raw.effortByModel)) {
      if (typeof v === 'string' && v) effortByModel[k] = v
    }
  }
  const recents = Array.isArray(raw.recents)
    ? raw.recents
        .filter(
          (r) =>
            r &&
            typeof r === 'object' &&
            typeof r.connectionId === 'string' &&
            typeof r.familyId === 'string',
        )
        .slice(0, MAX_RECENTS)
        .map((r) => ({
          connectionId: r.connectionId,
          familyId: r.familyId,
          effort: typeof r.effort === 'string' ? r.effort : '',
          displayName: typeof r.displayName === 'string' ? r.displayName : '',
          connectionName: typeof r.connectionName === 'string' ? r.connectionName : '',
        }))
    : []
  return { selection: sel, effortByModel, recents }
}

function seedSelectionFromLegacy(legacy) {
  if (!legacy || typeof legacy.model !== 'string' || !legacy.model) return null
  if (legacy.model.startsWith('profile:')) {
    return {
      connectionId: '',
      familyId: '',
      legacyModel: legacy.model,
      effort: typeof legacy.effort === 'string' ? legacy.effort : '',
      displayName: '',
      connectionName: '',
    }
  }
  return {
    connectionId: 'builtin-codex',
    familyId: legacy.model,
    effort: typeof legacy.effort === 'string' ? legacy.effort : 'low',
    displayName: '',
    connectionName: 'Codex CLI',
  }
}

export function loadAiState(scope = serviceScope()) {
  let saved = loadRawState(scope)
  const migrated = localStorage.getItem(migrationKey(scope)) === '1'
  if (!saved && !migrated) {
    const legacy = readLegacyDefaults()
    const seededSelection = seedSelectionFromLegacy(legacy)
    const preferences = {
      rememberModel: true,
      includeConversation: legacy?.include !== false,
      persistHistory: legacy?.persistHistory !== false,
    }
    const seedSurface = seededSelection
      ? {
          selection: seededSelection,
          effortByModel:
            seededSelection.connectionId && seededSelection.effort
              ? {
                  [selectionKey(seededSelection.connectionId, seededSelection.familyId)]:
                    seededSelection.effort,
                }
              : {},
          recents: [],
        }
      : emptySurface()
    const initial = {
      preferences,
      surfaces: {
        chat: seedSurface,
        composer: JSON.parse(JSON.stringify(seedSurface)),
        automation: emptySurface(),
      },
    }
    try {
      localStorage.setItem(stateKey(scope), JSON.stringify(initial))
      localStorage.setItem(migrationKey(scope), '1')
    } catch {}
    return initial
  }

  const prefs = {
    rememberModel: saved?.preferences?.rememberModel !== false,
    includeConversation: saved?.preferences?.includeConversation !== false,
    persistHistory: saved?.preferences?.persistHistory !== false,
  }
  if (!prefs.rememberModel) {
    return {
      preferences: prefs,
      surfaces: {
        chat: emptySurface(),
        composer: emptySurface(),
        automation: emptySurface(),
      },
    }
  }
  return {
    preferences: prefs,
    surfaces: {
      chat: normalizeSurface(saved?.surfaces?.chat),
      composer: normalizeSurface(saved?.surfaces?.composer),
      automation: normalizeSurface(saved?.surfaces?.automation),
    },
  }
}

export function savePreferences(nextPrefs, scope = serviceScope()) {
  const current = loadAiState(scope)
  const preferences = {
    rememberModel: nextPrefs.rememberModel !== false,
    includeConversation: nextPrefs.includeConversation !== false,
    persistHistory: nextPrefs.persistHistory !== false,
  }
  const next = preferences.rememberModel
    ? { preferences, surfaces: current.surfaces }
    : {
        preferences,
        surfaces: {
          chat: emptySurface(),
          composer: emptySurface(),
          automation: emptySurface(),
        },
      }
  try {
    localStorage.setItem(stateKey(scope), JSON.stringify(next))
    localStorage.setItem(migrationKey(scope), '1')
  } catch {}
  window.dispatchEvent(new Event('ai-preferences-changed'))
  return next
}

export function loadSurfaceState(surface, scope = serviceScope()) {
  const state = loadAiState(scope)
  return state.surfaces[surface] || emptySurface()
}

export function persistSurfaceSelection(
  surface,
  { connectionId, familyId, effort, displayName, connectionName },
  scope = serviceScope(),
) {
  const state = loadAiState(scope)
  const prev = state.surfaces[surface] || emptySurface()
  const key = selectionKey(connectionId, familyId)
  const nextEffort = effort || ''
  const nextSelection = {
    connectionId,
    familyId,
    effort: nextEffort,
    displayName: displayName || '',
    connectionName: connectionName || '',
  }
  const nextEffortByModel = { ...prev.effortByModel }
  if (nextEffort) nextEffortByModel[key] = nextEffort
  const nextRecents = [
    nextSelection,
    ...prev.recents.filter(
      (r) => !(r.connectionId === connectionId && r.familyId === familyId),
    ),
  ].slice(0, MAX_RECENTS)
  const updatedSurface = {
    selection: nextSelection,
    effortByModel: nextEffortByModel,
    recents: nextRecents,
  }
  if (state.preferences.rememberModel) {
    const nextState = {
      ...state,
      surfaces: {
        ...state.surfaces,
        [surface]: updatedSurface,
      },
    }
    try {
      localStorage.setItem(stateKey(scope), JSON.stringify(nextState))
      localStorage.setItem(migrationKey(scope), '1')
    } catch {}
  }
  return updatedSurface
}

export function resolveAliasSelection(catalog, sel) {
  if (!sel || sel.connectionId || !sel.legacyModel?.startsWith('profile:'))
    return sel
  const profileId = sel.legacyModel.slice('profile:'.length).toLowerCase()
  const alias = catalog?.aliases?.find(
    (a) => a.profileId?.toLowerCase() === profileId,
  )
  if (!alias) return sel
  return {
    connectionId: alias.connectionId,
    familyId: alias.familyId,
    effort: sel.effort && sel.effort !== 'default' ? sel.effort : alias.effort || '',
    displayName: alias.legacyName || sel.displayName || '',
    connectionName: sel.connectionName || '',
  }
}

export function getEligibleEntries(catalog, surface) {
  const connections = catalog?.connections || []
  const byId = new Map(connections.map((c) => [c.id, c]))
  return (catalog?.entries || []).filter((entry) => {
    const conn = byId.get(entry.connectionId)
    if (!conn || !conn.enabled) return false
    if (surface === 'automation') return entry.automationEligible === true
    return surface === 'chat'
      ? entry.chatEligible !== false
      : entry.composerEligible !== false
  })
}

export function resolveSurfaceSelection(catalog, surfaceState, surface) {
  const connections = catalog?.connections || []
  const byConnId = new Map(connections.map((c) => [c.id, c]))
  const eligible = getEligibleEntries(catalog, surface)
  const rawSel = surfaceState?.selection
  const sel = catalog ? resolveAliasSelection(catalog, rawSel) : rawSel

  if (!sel || (!sel.connectionId && !sel.legacyModel)) {
    if (!catalog) return { status: 'loading' }
    if (surface === 'automation') {
      if (eligible.length === 0) {
        return {
          status: 'empty',
          reason:
            'No HTTP or Ollama models available. Add an OpenAI-compatible, Anthropic, or Ollama provider in Settings. CLI providers are unavailable for unattended automation.',
        }
      }
      return {
        status: 'needs_choice',
        reason: 'Choose an HTTP or Ollama model for automation.',
      }
    }
    const codex = byConnId.get('builtin-codex')
    if (codex?.enabled) {
      const codexEntries = eligible.filter((e) => e.connectionId === 'builtin-codex')
      const preferred =
        codexEntries.find((e) => e.familyId === 'gpt-6.1-terra') || codexEntries[0]
      if (preferred) {
        const eff = preferred.efforts?.includes('low')
          ? 'low'
          : preferred.efforts?.[0] || ''
        return {
          status: 'ready',
          connection: codex,
          entry: preferred,
          selection: {
            connectionId: codex.id,
            familyId: preferred.familyId,
            effort: eff,
            displayName: preferred.displayName,
            connectionName: codex.name,
          },
          isDefault: true,
        }
      }
      if (codex.status === 'ready' || codex.status === 'detected') {
        return {
          status: 'ready',
          connection: codex,
          entry: null,
          selection: {
            connectionId: codex.id,
            familyId: '',
            effort: 'low',
            displayName: 'Codex default',
            connectionName: codex.name,
          },
          isDefault: true,
        }
      }
    }
    if (eligible.length === 0) {
      return {
        status: 'empty',
        reason: 'No AI models available yet. Add or enable a provider in settings.',
      }
    }
    return {
      status: 'needs_choice',
      reason: 'Choose a model to start.',
    }
  }

  if (!catalog) {
    return {
      status: 'loading',
      selection: sel,
    }
  }

  if (!sel.connectionId && sel.legacyModel) {
    return {
      status: 'unavailable',
      selection: sel,
      reason: 'Previously saved AI profile is no longer available. Choose another model.',
      action: 'manage',
    }
  }

  const conn = byConnId.get(sel.connectionId)
  if (!conn) {
    return {
      status: 'unavailable',
      selection: sel,
      reason: `${sel.connectionName || 'Selected provider'} was removed. Choose another model.`,
      action: 'manage',
    }
  }
  if (!conn.enabled) {
    return {
      status: 'unavailable',
      selection: sel,
      connection: conn,
      reason: `${conn.name} is disabled. Re-enable it in settings or switch models.`,
      action: 'manage',
    }
  }
  if (conn.needsRepair) {
    return {
      status: 'unavailable',
      selection: sel,
      connection: conn,
      reason: `${conn.name} needs its API key re-entered in settings.`,
      action: 'manage',
    }
  }
  if (conn.status === 'auth_required') {
    return {
      status: 'unavailable',
      selection: sel,
      connection: conn,
      reason: `${conn.name} requires sign-in or a valid API key.`,
      action: 'manage',
    }
  }

  if (!sel.familyId && conn.kind === 'codex') {
    return {
      status: 'ready',
      connection: conn,
      entry: null,
      selection: {
        connectionId: conn.id,
        familyId: '',
        effort: 'low',
        displayName: 'Codex default',
        connectionName: conn.name,
      },
    }
  }

  const entry = eligible.find(
    (e) => e.connectionId === conn.id && e.familyId === sel.familyId,
  )
  if (!entry) {
    if (conn.status === 'offline' || conn.status === 'error') {
      return {
        status: 'unavailable',
        selection: sel,
        connection: conn,
        reason: `${conn.name} is ${conn.status === 'offline' ? 'offline' : 'having discovery issues'}. Retry refresh or switch models.`,
        action: 'retry',
      }
    }
    return {
      status: 'unavailable',
      selection: sel,
      connection: conn,
      reason: `${sel.displayName || sel.familyId} is not available under ${conn.name}. Choose another model or refresh.`,
      action: 'retry',
    }
  }

  const efforts = entry.efforts || []
  if (efforts.length > 0 && sel.effort && !efforts.includes(sel.effort)) {
    return {
      status: 'unavailable',
      selection: sel,
      connection: conn,
      entry,
      reason: `${formatEffort(sel.effort)} effort is no longer available for ${entry.displayName}. Choose another effort.`,
      action: 'reselect_effort',
    }
  }

  const rememberedEffort =
    surfaceState?.effortByModel?.[selectionKey(conn.id, entry.familyId)]
  const effectiveEffort =
    efforts.length === 0
      ? ''
      : sel.effort && efforts.includes(sel.effort)
        ? sel.effort
        : rememberedEffort && efforts.includes(rememberedEffort)
          ? rememberedEffort
          : efforts.includes('medium')
            ? 'medium'
            : efforts.includes('low')
              ? 'low'
              : efforts[0]

  return {
    status: 'ready',
    connection: conn,
    entry,
    selection: {
      connectionId: conn.id,
      familyId: entry.familyId,
      effort: effectiveEffort,
      displayName: entry.displayName,
      connectionName: conn.name,
    },
  }
}

export function useAiCatalog(service, enabled = true) {
  const [catalog, setCatalog] = useState(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [tick, bump] = useState(0)

  const reload = useCallback(() => {
    bump((n) => n + 1)
    window.dispatchEvent(new Event('ai-catalog-changed'))
  }, [])

  useEffect(() => {
    if (!enabled || !service) return
    const onChanged = () => bump((n) => n + 1)
    window.addEventListener('ai-catalog-changed', onChanged)
    window.addEventListener('ai-profiles-changed', onChanged)
    return () => {
      window.removeEventListener('ai-catalog-changed', onChanged)
      window.removeEventListener('ai-profiles-changed', onChanged)
    }
  }, [enabled, service])

  useEffect(() => {
    if (!enabled || !service) return
    const controller = new AbortController()
    setLoading(true)
    setError('')
    service
      .api('ai/catalog', { signal: controller.signal })
      .then((data) => {
        if (controller.signal.aborted) return
        if (data && Array.isArray(data.connections) && Array.isArray(data.entries)) {
          setCatalog(data)
        } else {
          setCatalog({ connections: [], entries: [], aliases: [] })
        }
      })
      .catch((err) => {
        if (!controller.signal.aborted)
          setError(err.message || 'Could not load AI providers.')
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false)
      })
    return () => controller.abort()
  }, [service, enabled, tick])

  const refreshAll = useCallback(async () => {
    if (!service) return
    setLoading(true)
    setError('')
    try {
      const data = await service.api('ai/catalog/refresh', { method: 'POST' })
      if (data && Array.isArray(data.connections)) {
        setCatalog(data)
        window.dispatchEvent(new Event('ai-catalog-changed'))
      }
    } catch (err) {
      setError(err.message || 'Could not refresh models.')
    } finally {
      setLoading(false)
    }
  }, [service])

  const refreshConnection = useCallback(
    async (connectionId) => {
      if (!service) return null
      const res = await service.api(
        `ai/connections/${encodeURIComponent(connectionId)}/refresh`,
        { method: 'POST' },
      )
      window.dispatchEvent(new Event('ai-catalog-changed'))
      return res
    },
    [service],
  )

  const addManualModel = useCallback(
    async (connectionId, modelId) => {
      if (!service) return null
      const res = await service.api(
        `ai/connections/${encodeURIComponent(connectionId)}/models`,
        { method: 'POST', body: { modelId } },
      )
      window.dispatchEvent(new Event('ai-catalog-changed'))
      return res
    },
    [service],
  )

  return {
    catalog,
    loading,
    error,
    reload,
    refreshAll,
    refreshConnection,
    addManualModel,
  }
}

export function affectedSurfacesForConnection(connectionId, scope = serviceScope()) {
  const state = loadAiState(scope)
  const affected = []
  if (state.surfaces.chat.selection?.connectionId === connectionId)
    affected.push('mailbox chat')
  if (state.surfaces.composer.selection?.connectionId === connectionId)
    affected.push('composer')
  return affected
}
