import React, { useEffect, useState } from 'react'
import { createPortal } from 'react-dom'
import Compose from './Compose'
import { themeStyle } from './useTheme'

export function useComposeWindows(flash) {
  const [windows, update] = useState([])
  function write(initial) {
    const existing =
      initial.id && windows.find((w) => w.key === initial.id && !w.child.closed)
    if (existing) return existing.child.focus()
    const [width, height] = JSON.parse(
      localStorage.getItem('composeSize') || '[770,798]',
    )
    const child = window.open(
      '/compose.html',
      '_blank',
      `popup=yes,resizable=yes,width=${width},height=${height}`,
    )
    if (!child) return flash('Allow pop-ups for LiteMail to open the composer')
    function ready(event) {
      if (
        event.origin !== location.origin ||
        event.source !== child ||
        event.data !== 'compose-ready'
      )
        return
      window.removeEventListener('message', ready)
      mount(child, initial)
    }
    window.addEventListener('message', ready)
    setTimeout(() => window.removeEventListener('message', ready), 15000)
  }
  function mount(child, initial) {
    child.addEventListener('resize', () => {
      if (child.innerWidth >= 450 && child.innerHeight >= 400)
        localStorage.setItem(
          'composeSize',
          JSON.stringify([child.innerWidth, child.innerHeight]),
        )
    })
    const doc = child.document
    const customStyle = doc.createElement('style')
    const syncTheme = () => {
      doc.documentElement.dataset.theme = document.documentElement.dataset.theme
      customStyle.textContent = themeStyle.textContent
    }
    syncTheme()
    const observer = new MutationObserver(syncTheme)
    observer.observe(document.documentElement, {
      attributes: true,
      attributeFilter: ['data-theme'],
    })
    observer.observe(themeStyle, { childList: true })
    child.addEventListener('pagehide', () => observer.disconnect(), {
      once: true,
    })
    doc.title = (initial.subject || 'New Message') + ' · LiteMail'
    doc.body.style.margin = '0'
    document
      .querySelectorAll('style:not(#appearance-theme),link[rel="stylesheet"]')
      .forEach((node) => doc.head.append(node.cloneNode(true)))
    doc.head.append(customStyle)
    const root = doc.createElement('div')
    doc.body.replaceChildren(root)
    const key = initial.id || crypto.randomUUID()
    child.addEventListener(
      'pagehide',
      () => update((list) => list.filter((w) => w.key !== key)),
      { once: true },
    )
    update((list) => [...list, { initial, root, child, key }])
  }
  useEffect(() => {
    if (!windows.length) return
    const warn = (e) => {
      e.preventDefault()
      e.returnValue = true
    }
    const cleanup = () => windows.forEach((w) => w.child.close())
    window.addEventListener('beforeunload', warn)
    window.addEventListener('pagehide', cleanup)
    return () => {
      window.removeEventListener('beforeunload', warn)
      window.removeEventListener('pagehide', cleanup)
    }
  }, [windows])
  function render(save, contacts, error) {
    return windows.map(({ initial, root, child, key }) =>
      createPortal(
        <Compose
          initial={initial}
          contacts={contacts}
          id={key}
          error={error}
          save={save}
          close={() => child.close()}
        />,
        root,
        key,
      ),
    )
  }
  return { write, render }
}
