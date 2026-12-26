import React, { useEffect, useRef, useState } from 'react'
import DOMPurify from 'dompurify'

// Keep sender CSS in a scriptless document, away from the mailbox and native host.
// Only the reader may retain presentation markup. The editor uses its own allowlist.
function renderMail(frame, html, loadImages, setBlocked) {
  const doc = frame.contentDocument
  if (!doc || doc.location.pathname !== '/message.html') return
  if (!loadImages) {
    // Also blocks CSS background images, including escaped URLs and image-set().
    const policy = doc.createElement('meta')
    policy.httpEquiv = 'Content-Security-Policy'
    policy.content = 'img-src data:'
    doc.head.append(policy)
  }

  const root = DOMPurify.sanitize(html, {
    WHOLE_DOCUMENT: true,
    RETURN_DOM: true,
    ALLOWED_TAGS: (
      'html head body style div span p br center a img font b strong i em u s strike small big ' +
      'blockquote hr sub sup table colgroup col thead tbody tfoot caption tr td th ul ol li ' +
      'h1 h2 h3 h4 h5 h6 pre code address dl dt dd section header footer article main figure figcaption'
    ).split(' '),
    ALLOWED_ATTR: (
      'class id style lang dir hidden align valign color bgcolor face size width height ' +
      'border cellspacing cellpadding colspan rowspan nowrap alt title src href'
    ).split(' '),
    ALLOW_DATA_ATTR: false,
    ALLOW_ARIA_ATTR: false,
  })

  let blocked = false
  for (const node of root.querySelectorAll('[src]')) {
    const src = node.getAttribute('src').trim()
    if (node.localName === 'img') {
      if (/^data:image\/(png|gif|jpe?g|webp|avif);base64,/i.test(src)) continue
      if (/^https:\/\//i.test(src)) {
        if (loadImages) {
          node.referrerPolicy = 'no-referrer'
          continue
        }
        blocked = true
      }
      // Keep the sender's alternative text without a broken-image icon or empty box.
      node.replaceWith(doc.createTextNode(node.alt || ''))
      continue
    }
    node.removeAttribute('src')
  }
  for (const node of root.querySelectorAll('[href]')) {
    const href = node.getAttribute('href')
    node.removeAttribute('href')
    if (node.localName !== 'a' || !URL.canParse(href)) continue
    const url = new URL(href)
    if (
      !['https:', 'http:'].includes(url.protocol) ||
      url.username ||
      url.password
    )
      continue
    node.title = url.href
    node.setAttribute('role', 'link')
    node.tabIndex = 0
    node.style.cursor = 'pointer'
    function open(event) {
      if (event.isTrusted)
        window.open(url.href, '_blank', 'noopener,noreferrer')
    }
    node.addEventListener('click', open)
    node.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') open(e)
    })
  }
  setBlocked(!loadImages && (blocked || /url\s*\(/i.test(html)))
  for (const style of root.querySelectorAll('head style'))
    doc.head.append(style)
  const body = root.querySelector('body')
  if (!body) return
  frame.classList.toggle(
    'newsletter',
    !!body.querySelector('table table') &&
      (!!body.querySelector('img, [bgcolor], [style*="background" i]') ||
        !!root.querySelector('style') ||
        doc.styleSheets.length > 1),
  )
  doc.body.replaceWith(body)
  // Prevent full-height newsletter wrappers from feeding back into iframe sizing.
  for (const el of [doc.documentElement, body]) {
    el.style.setProperty('height', 'auto', 'important')
    el.style.setProperty('min-height', '0', 'important')
  }
  const resize = () => {
    if (!frame.isConnected || frame.contentDocument !== doc) return
    const height = Math.ceil(doc.documentElement.getBoundingClientRect().height)
    frame.style.height = Math.min(60000, Math.max(24, height)) + 'px'
  }
  const observer = new frame.contentWindow.ResizeObserver(() =>
    requestAnimationFrame(resize),
  )
  observer.observe(doc.documentElement)
  resize()
  return observer
}

function applyTheme(frame, adapt) {
  frame.contentDocument.documentElement.classList.toggle('dark-paper', !!adapt)
  frame.classList.toggle('adapted', !!adapt)
}

export default function ReceivedHtml({ html, account, from, dark, onLayout }) {
  const sender = from?.trim().toLowerCase()
  const key =
    account && /^[^\s<>@,;]+@[^\s<>@,;]+$/.test(sender)
      ? 'images:' + account + ':' + sender
      : null
  const [always, remember] = useState(
    () => key && localStorage.getItem(key) === 'yes',
  )
  function toggle() {
    if (always) localStorage.removeItem(key)
    else localStorage.setItem(key, 'yes')
    load(null)
    remember(!always)
  }
  const [blocked, setBlocked] = useState(false)
  const [loaded, load] = useState(null)
  const observer = useRef()
  const show = always || loaded === html
  useEffect(() => () => observer.current?.disconnect(), [])
  return (
    <>
      {always ? (
        <div className="image-policy">
          <span>
            Images allowed from <bdi>{sender}</bdi>
          </span>
          <button onClick={toggle}>Stop automatic loading</button>
        </div>
      ) : (
        blocked &&
        !show && (
          <div className="image-policy">
            <span>Remote images blocked for privacy</span>
            <button
              onClick={() => load(html)}
              title="The sender may learn you opened this message"
            >
              Load images
            </button>
            {key && (
              <button
                onClick={toggle}
                title="Images can reveal when you open mail. Sender addresses can be spoofed."
              >
                Always load from <bdi>{sender}</bdi>
              </button>
            )}
          </div>
        )
      )}
      <iframe
        key={show ? 'images' : 'private'}
        className="mail-document"
        ref={(node) => {
          if (node?.contentDocument?.body) applyTheme(node, dark)
        }}
        title="Email content"
        src="/message.html"
        sandbox="allow-same-origin"
        referrerPolicy="no-referrer"
        onLoad={(e) => {
          observer.current?.disconnect()
          observer.current = renderMail(e.currentTarget, html, show, setBlocked)
          onLayout?.(e.currentTarget.classList.contains('newsletter'))
          applyTheme(e.currentTarget, dark)
        }}
      />
    </>
  )
}
