import React from 'react'
import DOMPurify from 'dompurify'
import { useMailbox } from './Mailbox'
import ReceivedHtml from './ReceivedHtml'

const allowedStyles = [
  'font-family',
  'font-size',
  'font-weight',
  'font-style',
  'text-decoration',
  'color',
  'background-color',
  'text-align',
  'vertical-align',
]
export function clean(html) {
  const fragment = DOMPurify.sanitize(html, {
    RETURN_DOM_FRAGMENT: true,
    ALLOWED_TAGS:
      'p br b i s strike u strong em ul ol li div blockquote span font table thead tbody tr td th hr sub sup a'.split(
        ' ',
      ),
    ALLOWED_ATTR: 'style color face size align colspan rowspan href'.split(' '),
    ALLOW_DATA_ATTR: false,
    ALLOW_ARIA_ATTR: false,
  })
  for (const node of fragment.querySelectorAll('[style]')) {
    const css = allowedStyles.map((k) => [k, node.style.getPropertyValue(k)])
    node.removeAttribute('style')
    for (const [key, value] of css)
      if (value && !value.includes('var(')) node.style.setProperty(key, value)
  }
  const box = document.createElement('div')
  box.append(fragment)
  return box.innerHTML
}

export function Quote({ message: m, dark: override }) {
  const { service, address, dark: appDark } = useMailbox()
  const dark = override ?? appDark
  if (!m) return null
  return (
    <blockquote
      className={dark ? 'original dark-paper' : 'original'}
      aria-label="Original message"
    >
      <div>
        <b>From:</b> {m.name} &lt;{m.from}&gt;
      </div>
      <div>
        <b>Sent:</b>{' '}
        {new Date(m.date).toLocaleString('en-GB', {
          dateStyle: 'full',
          timeStyle: 'short',
        })}
      </div>
      <div>
        <b>To:</b> {!service && m.to === address(m.account) ? 'Taylor' : m.to}
      </div>
      {m.cc && (
        <div>
          <b>Cc:</b> {m.cc}
        </div>
      )}
      <div>
        <b>Subject:</b> {m.subject}
      </div>
      <br />
      <Body message={m} dark={dark} />
    </blockquote>
  )
}
export function Body({ message, reader = false, dark, onLayout }) {
  const { service, accountId } = useMailbox()
  return (
    <>
      {message.html && service && message.folder !== 'Drafts' ? (
        <ReceivedHtml
          dark={dark}
          onLayout={onLayout}
          key={message.id || message.messageId}
          html={message.html}
          account={reader && accountId(message.account)}
          from={message.from}
        />
      ) : message.html ? (
        <div
          className="rich"
          dangerouslySetInnerHTML={{ __html: clean(message.html) }}
        />
      ) : (
        <div className="plain">{message.body}</div>
      )}
      <Quote message={message.quote} dark={dark} />
    </>
  )
}
