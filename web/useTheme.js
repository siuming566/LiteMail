import { useState } from 'react'

export function applyTheme(theme) {
  document.documentElement.dataset.theme = theme
  window.chrome?.webview?.postMessage(`theme:${theme}`)
}

export function useTheme() {
  const [dark, setDark] = useState(
    document.documentElement.dataset.theme === 'dark',
  )
  function toggleTheme() {
    const theme = dark ? 'light' : 'dark'
    localStorage.setItem('theme', theme)
    applyTheme(theme)
    setDark(!dark)
  }
  return [dark, toggleTheme]
}
