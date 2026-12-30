import { Marked } from 'marked'
import DOMPurify from 'dompurify'
import React, { useMemo } from 'react'
import './ai-markdown.css'

const activityMarkdown = new Marked({
  breaks: true,
  renderer: { html: () => '', image: () => '' },
})

export default function AiMarkdown({ text }) {
  const html = useMemo(() => DOMPurify.sanitize(activityMarkdown.parse(text), {
    ALLOWED_TAGS: [
      'p', 'br', 'hr', 'strong', 'em', 'del', 'blockquote', 'pre', 'code',
      'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'ul', 'ol', 'li',
      'table', 'thead', 'tbody', 'tr', 'th', 'td',
    ],
    ALLOWED_ATTR: [],
    ALLOW_DATA_ATTR: false,
    ALLOW_ARIA_ATTR: false,
  }), [text])
  return <div className="activity-markdown" dangerouslySetInnerHTML={{ __html: html }} />
}
