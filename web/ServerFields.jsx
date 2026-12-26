import React, { useState } from 'react'

export function readServers(data) {
  function endpoint(prefix) {
    return {
      host: data[prefix + 'Host'].trim(),
      port: Number(data[prefix + 'Port']),
      security: data[prefix + 'Security'],
      username: data[prefix + 'Username'].trim() || null,
    }
  }
  return {
    servers: {
      incoming: endpoint('incoming'),
      outgoing: endpoint('outgoing'),
      separate: !!data.separate,
      saveSent: !!data.saveSent,
      sent: data.sent || null,
      archive: data.archive || null,
      trash: data.trash || null,
    },
    smtpPassword: data.smtpPassword,
  }
}

function Connection({ title, prefix, server, port, security }) {
  return (
    <fieldset className="mail-server">
      <legend>{title}</legend>
      <label>
        Host
        <input required name={prefix + 'Host'} defaultValue={server?.host} />
      </label>
      <div className="policy">
        <label>
          Port
          <input
            required
            name={prefix + 'Port'}
            type="number"
            min="1"
            max="65535"
            defaultValue={server?.port ?? port}
          />
        </label>
        <label>
          Encryption
          <select
            name={prefix + 'Security'}
            defaultValue={server?.security ?? security}
          >
            <option value="tls">SSL/TLS</option>
            <option value="starttls">STARTTLS</option>
          </select>
        </label>
      </div>
      <label>
        Username
        <input
          name={prefix + 'Username'}
          defaultValue={server?.username}
          placeholder="Defaults to email address"
        />
      </label>
    </fieldset>
  )
}

export default function ServerFields({ servers }) {
  const [separate, setSeparate] = useState(servers?.separate ?? false)
  return (
    <>
      <small>
        Use an app password if available. Re-enter passwords when changing
        servers or usernames.
      </small>
      <Connection
        title="Incoming (IMAP)"
        prefix="incoming"
        server={servers?.incoming}
        port={993}
        security="tls"
      />
      <Connection
        title="Outgoing (SMTP)"
        prefix="outgoing"
        server={servers?.outgoing}
        port={587}
        security="starttls"
      />
      <label>
        <input
          type="checkbox"
          name="separate"
          checked={separate}
          onChange={(e) => setSeparate(e.target.checked)}
        />{' '}
        Use a different SMTP password
      </label>
      {separate && (
        <label>
          SMTP password
          <input
            name="smtpPassword"
            type="password"
            required={!servers?.separate}
            placeholder={
              servers?.separate ? 'Leave blank to keep current password' : ''
            }
          />
        </label>
      )}
      <label>
        <input
          type="checkbox"
          name="saveSent"
          defaultChecked={servers?.saveSent ?? true}
        />{' '}
        Save a copy in Sent
      </label>
      <small>Turn this off if your provider already saves sent mail.</small>
      <details className="mail-server">
        <summary>Folder mapping</summary>
        <small>
          Enter exact IMAP paths or leave blank for automatic detection.
        </small>
        {['Sent', 'Archive', 'Trash'].map((label) => (
          <label key={label}>
            {label}
            <input
              name={label.toLowerCase()}
              defaultValue={servers?.[label.toLowerCase()]}
            />
          </label>
        ))}
      </details>
    </>
  )
}
