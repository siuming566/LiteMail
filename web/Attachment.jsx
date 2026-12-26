import React, { useState, useEffect, useRef } from 'react'
import { FileText, Save, X } from 'lucide-react'
import './attachment.css'
import { dragFile } from './AttachmentExport'

function openWindows(file, extension, report) {
  const reader = new FileReader()
  reader.onload = () => {
    const payload = reader.result.slice(reader.result.indexOf(',') + 1)
    window.chrome.webview.postMessage('open:' + extension + ':' + payload)
  }
  reader.onerror = () => report('Cannot read attachment. Try Save As.')
  reader.readAsDataURL(file)
}

function openPdf(file, report) {
  const url = URL.createObjectURL(file.slice(0, file.size, 'application/pdf'))
  const child = window.open(url, '_blank')
  if (!child) report('Allow pop-ups to open this PDF.')
  else child.opener = null
  setTimeout(() => URL.revokeObjectURL(url), 60000)
}

function Viewer({ file, kind, close, saveButton, error }) {
  const dialog = useRef()
  const [content, setContent] = useState('')
  const [failed, fail] = useState(false)
  useEffect(() => {
    dialog.current.showModal()
    if (kind === 'image') {
      const url = URL.createObjectURL(file)
      setContent(url)
      return () => URL.revokeObjectURL(url)
    }
    if (kind === 'text')
      file
        .slice(0, 1024 * 1024)
        .text()
        .then(setContent)
        .catch(() => fail(true))
  }, [file, kind])
  return (
    <dialog
      className="viewer"
      aria-label={file.name}
      ref={dialog}
      onClose={close}
      onContextMenu={(e) => e.stopPropagation()}
    >
      <header>
        <FileText />
        <strong>{file.name}</strong>
        {saveButton}
        <button title="Close preview" onClick={close}>
          <X />
        </button>
      </header>
      {error && <p role="alert">{error}</p>}
      {failed ? (
        <p>
          Unable to preview this file. Use Save As to open it in another app.
        </p>
      ) : (
        <div className="file-content">
          {kind === 'image' ? (
            content && (
              <img src={content} alt={file.name} onError={() => fail(true)} />
            )
          ) : (
            <pre>
              {content}
              {file.size > 1024 * 1024 && '\n… Preview limited to 1 MB'}
            </pre>
          )}
        </div>
      )}
    </dialog>
  )
}

const imageTypes = {
  png: 'image/png', jpg: 'image/jpeg', jpeg: 'image/jpeg', gif: 'image/gif',
  webp: 'image/webp', bmp: 'image/bmp', avif: 'image/avif',
}

export function InlineImage({ file }) {
  const [url, setUrl] = useState('')
  const [failed, fail] = useState(false)
  const extension = file.name.match(/\.([a-z0-9]+)$/i)?.[1].toLowerCase()
  const type = imageTypes[extension]
  useEffect(() => {
    if (!type) return
    let active = true
    let objectUrl
    Promise.resolve().then(() => file.load ? file.load() : file).then((data) => {
      if (!active) return
      objectUrl = URL.createObjectURL(data.slice(0, data.size, type))
      setUrl(objectUrl)
    }).catch(() => { if (active) fail(true) })
    return () => {
      active = false
      if (objectUrl) URL.revokeObjectURL(objectUrl)
    }
  }, [file, type])
  if (!type || failed || !url) return null
  return <img className="inline-attachment" src={url} alt={file.name} onError={() => fail(true)} />
}

export default function Attachment({ file, flash }) {
  const [open, show] = useState(false)
  const [saving, busy] = useState(false)
  const [error, report] = useState('')
  const extension = file.name.match(/\.([a-z0-9]+)$/i)?.[1].toLowerCase()
  const desktop = !!window.chrome?.webview
  const gesture = useRef(null)
  const dragProps = desktop
    ? {
        onPointerDown(e) {
          if (e.button !== 0) return
          gesture.current = { x: e.clientX, y: e.clientY }
          e.currentTarget.setPointerCapture(e.pointerId)
        },
        onPointerMove(e) {
          const start = gesture.current
          if (!start || start.dragging || !(e.buttons & 1)) return
          if (Math.hypot(e.clientX - start.x, e.clientY - start.y) < 5) return
          start.dragging = true
          e.currentTarget.releasePointerCapture(e.pointerId)
          report('')
          dragFile(file, report)
        },
        onClickCapture(e) {
          if (e.detail && gesture.current?.dragging) e.stopPropagation()
          gesture.current = null
        },
      }
    : {}
  const windowsOpen = desktop && window.liteMailExtensions?.includes(extension)
  const kind = desktop
    ? windowsOpen && file.size <= 64 * 1024 * 1024
      ? 'windows'
      : null
    : /\.pdf$/i.test(file.name) || file.type === 'application/pdf'
      ? 'pdf'
      : /\.(png|jpe?g|gif|webp|bmp|avif)$/i.test(file.name)
        ? 'image'
        : /\.(txt|csv|log|md|json)$/i.test(file.name) ||
            file.type === 'text/plain'
          ? 'text'
          : null
  async function save() {
    busy(true)
    report('')
    try {
      const handle = await window.showSaveFilePicker({
        suggestedName: file.name,
      })
      const stream = await handle.createWritable()
      await (await file.stream()).pipeTo(stream)
      flash('Saved ' + handle.name)
    } catch (e) {
      if (e.name !== 'AbortError')
        report('Could not save this file. Try another location.')
    } finally {
      busy(false)
    }
  }
  const saveButton = (
    <button
      className="save-file"
      disabled={saving}
      onClick={save}
      title={'Save As · ' + file.name}
    >
      <Save />
      {saving ? 'Saving…' : 'Save As'}
    </button>
  )
  const details = (
    <>
      <FileText />
      <span>
        {file.name}
        <small>
          {Math.ceil(file.size / 1024)} KB
          {kind === 'windows'
            ? extension === 'pdf'
              ? ' · Open in browser'
              : ' · Open in default app'
            : kind === 'pdf'
              ? ' · Open in browser'
              : kind
                ? ''
                : ' · Save As only'}
        </small>
      </span>
    </>
  )
  return (
    <div className="attachment" onContextMenu={(e) => e.stopPropagation()}>
      {kind ? (
        <button
          className="open-file"
          {...dragProps}
          title={'Open ' + file.name}
          onClick={async () => {
            report('')
            try {
              const data = file.load ? await file.load() : file
              if (kind === 'windows') openWindows(data, extension, report)
              else if (kind === 'pdf') openPdf(data, report)
              else show(data)
            } catch {
              report('Attachment unavailable. Try Sync.')
            }
          }}
        >
          {details}
        </button>
      ) : (
        <div className="open-file" {...dragProps}>
          {details}
        </div>
      )}
      {saveButton}
      {open && (
        <Viewer
          file={open}
          kind={kind}
          close={() => show(false)}
          saveButton={saveButton}
          error={error}
        />
      )}
      {!open && error && <small role="alert">{error}</small>}
    </div>
  )
}
