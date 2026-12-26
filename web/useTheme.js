import { useState } from 'react'

export function useTheme() {
  const [dark, setDark] = useState(
    document.documentElement.dataset.theme === 'dark',
  )
  function toggleTheme() {
    const theme = dark ? 'light' : 'dark'
    localStorage.setItem('theme', theme)
    document.documentElement.dataset.theme = theme
    setDark(!dark)
  }
  return [dark, toggleTheme]
}
