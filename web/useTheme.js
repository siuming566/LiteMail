import { useEffect, useState } from 'react'
import { get, set } from 'idb-keyval'
import { readTheme } from './themeImport'

const builtIn = [
  { id: 'light', name: 'Light', base: 'light' },
  { id: 'dark', name: 'Dark', base: 'dark' },
]
const storageKey = 'appearance-themes'

export const themeStyle = document.createElement('style')
themeStyle.id = 'appearance-theme'
document.head.append(themeStyle)

export function applyTheme(base, stylesheet = '') {
  document.documentElement.dataset.theme = base
  themeStyle.textContent = stylesheet
  window.chrome?.webview?.postMessage('theme:' + base)
}

async function loadThemes() {
  // Avoid creating a local database just to use the built-in themes.
  if (indexedDB.databases) {
    const databases = await indexedDB.databases()
    if (!databases.some((db) => db.name === 'keyval-store')) return
  }
  return get(storageKey)
}

export function useTheme() {
  const [saved, update] = useState({
    selected: document.documentElement.dataset.theme,
    custom: [],
  })
  const [ready, setReady] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const themes = [...builtIn, ...saved.custom]
  const index = Math.max(
    0,
    themes.findIndex((theme) => theme.id === saved.selected),
  )
  const active = themes[index]
  const next = themes[(index + 1) % themes.length]

  useEffect(() => {
    loadThemes()
      .then((stored) => {
        if (stored?.custom.length) update(stored)
      })
      .catch(() => setError('Could not load saved themes.'))
      .finally(() => setReady(true))
  }, [])

  useEffect(() => {
    // Large data URLs exceed Chromium's custom property length limit.
    const urls = []
    const css = active.stylesheet?.replace(
      /data:(image\/[a-z]+);base64,([a-z0-9+/]+=*)/gi,
      (_, type, encoded) => {
        const bytes = Uint8Array.fromBase64
          ? Uint8Array.fromBase64(encoded)
          : Uint8Array.from(atob(encoded), (char) => char.charCodeAt(0))
        const url = URL.createObjectURL(new Blob([bytes], { type }))
        urls.push(url)
        return url
      },
    )
    applyTheme(active.base, css)
    return () => urls.forEach((url) => URL.revokeObjectURL(url))
  }, [active.base, active.stylesheet])

  async function change(edit) {
    setBusy(true)
    setError('')
    try {
      const state = await edit()
      if (state.custom.length || saved.custom.length) await set(storageKey, state)
      localStorage.setItem(
        'theme',
        [...builtIn, ...state.custom].find(
          (theme) => theme.id === state.selected,
        ).base,
      )
      update(state)
    } catch (err) {
      setError(err.message || 'Could not save the theme.')
    } finally {
      setBusy(false)
    }
  }

  function select(selected) {
    return change(() => ({ ...saved, selected }))
  }

  function remove() {
    return change(() => ({
      selected: active.base,
      custom: saved.custom.filter((theme) => theme.id !== active.id),
    }))
  }

  function importFile(file) {
    return change(async () => {
      const imported = await readTheme(file)
      const exists = saved.custom.some((theme) => theme.id === imported.id)
      const custom = exists
        ? saved.custom.map((theme) =>
            theme.id === imported.id ? imported : theme,
          )
        : [...saved.custom, imported]
      return { custom, selected: imported.id }
    })
  }

  return {
    themes,
    active,
    next,
    select,
    remove,
    importFile,
    error,
    disabled: !ready || busy,
  }
}
