import React, { useState } from 'react'
import { FolderDown } from 'lucide-react'

function transfer() {
  const id = crypto.randomUUID()
  const host = window.chrome.webview
  return (Action, Value) =>
    new Promise((resolve, reject) => {
      function receive({ data }) {
        if (data.id !== id) return
        host.removeEventListener('message', receive)
        if (data.result === 'ok' || Action === 'abort') resolve()
        else reject(new Error(data.result))
      }
      host.addEventListener('message', receive)
      host.postMessage('export:' + JSON.stringify({ Id: id, Action, Value }))
    })
}

// Acknowledge each block before sending the next to bound WebView2 memory usage.
async function sendFile(send, file) {
  await send('file', file.name)
  const chunkSize = 1024 * 1024
  for await (const chunk of await file.stream()) {
    for (let offset = 0; offset < chunk.length; offset += chunkSize)
      await send('chunk', chunk.subarray(offset, offset + chunkSize).toBase64())
  }
  await send('end')
}

export async function dragFile(file, report) {
  const send = transfer()
  try {
    await send('drag')
    await sendFile(send, file)
  } catch (error) {
    if (error.message !== 'busy') await send('abort')
    report('Cannot drag this attachment. Try Save As.')
  }
}

async function browserSave(folder, file) {
  const index = file.name.lastIndexOf('.')
  const stem = index > 0 ? file.name.slice(0, index) : file.name
  const suffix = file.name.slice(stem.length)
  let name = file.name
  for (let i = 1; ; i++) {
    try {
      await folder.getFileHandle(name)
    } catch (error) {
      if (error.name === 'NotFoundError') break
      if (error.name !== 'TypeMismatchError') throw error
    }
    name = stem + ' (' + i + ')' + suffix
  }
  const target = await folder.getFileHandle(name, { create: true })
  await (await file.stream()).pipeTo(await target.createWritable())
}

export function SaveAll({ files, flash }) {
  const [busy, setBusy] = useState(false)
  async function save() {
    setBusy(true)
    let saved = 0
    const send = window.chrome?.webview ? transfer() : null
    try {
      const folder = send
        ? await send('save')
        : await window.showDirectoryPicker({ mode: 'readwrite' })
      for (const file of files) {
        if (send) await sendFile(send, file)
        else await browserSave(folder, file)
        saved++
      }
      if (send) await send('finish')
      flash('Saved ' + saved + (saved === 1 ? ' attachment' : ' attachments'))
    } catch (error) {
      if (error.message === 'cancel' || error.name === 'AbortError') return
      if (send && error.message !== 'busy') await send('abort')
      flash(
        'Saved ' +
          saved +
          ' of ' +
          files.length +
          '. Try Save As for the remaining files.',
      )
    } finally {
      setBusy(false)
    }
  }
  return (
    <button className="save-all" onClick={save} disabled={busy}>
      <FolderDown />
      {busy ? 'Saving…' : 'Save all attachments'}
    </button>
  )
}
