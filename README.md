# LiteMail

A single-user email client for Windows and the browser. Search across accounts, read cached mail offline, and reply in a separate compose window. Run the mail service locally or in Docker.

[![Download LiteMail for Windows x64](docs/download-windows.svg)](https://github.com/siuming566/LiteMail/releases/download/v0.3.0/LiteMail-0.3.0-win-x64.zip)

[v0.3.0 · Release notes and checksums](https://github.com/siuming566/LiteMail/releases/tag/v0.3.0) · Portable ZIP · Requires WebView2

Extract the ZIP and run `.\bin\LiteMail.exe --demo` in PowerShell to try fictional mail. Normal launch enables real mail, including delivery and mailbox changes.

| Light theme | Dark theme |
| --- | --- |
| [![LiteMail demo inbox in light mode](docs/screenshots/light.png)](docs/screenshots/light.png) | [![LiteMail demo inbox in dark mode](docs/screenshots/dark.png)](docs/screenshots/dark.png) |

Select either screenshot to view it at full size.

In service mode, open **Favourites → AI Activity → Rules** to preview optional mailbox automation. See the [v0.3.0 release notes](docs/release-v0.3.0.md) for new features and limitations.

## Try it without an account

From the repository root with Node.js 24 installed, run the following in PowerShell.

```powershell
npm.cmd ci
npm.cmd run dev -- --host 127.0.0.1 --port 5173 --strictPort
```

Open [the demo](http://127.0.0.1:5173/?demo). Pick one of five fictional accounts, press Ctrl+K to search, or drag the dividers to resize the panes. Demo changes stay in this browser. Clearing site data resets them.

## Connect a mailbox

| Setup | What to expect |
| --- | --- |
| [Windows desktop](docs/guide.md#windows) | Native notifications, attachment drag and drop, and a local service |
| [Standalone](docs/guide.md#standalone) or [Docker](docs/guide.md#docker) | Browser UI with a private data directory and access key |
| [Provider setup](docs/guide.md#mail-service-preview) | Gmail, Google Workspace, Yahoo, custom IMAP/SMTP and [Microsoft 365 or Outlook.com](docs/guide.md#microsoft-365-and-outlookcom) on Windows. Provider policies may limit sign-in. |

Keep the service on loopback. Cached messages are stored unencrypted. Search terms can reach enabled providers. [AI Assist](docs/guide.md#ai-assist) can send draft content, Bcc, addresses, contacts, retrieved messages and quoted mail to the AI provider selected in the composer when you submit an instruction. Depending on the provider, this data may leave your device. Review the destination and conversation-history setting before submitting.

## Development

The React UI runs in a browser or Windows WebView2. The ASP.NET Core service owns SQLite storage, IMAP sync and SMTP delivery. See the [architecture and API](docs/architecture.md), [testing guide](CONTRIBUTING.md) and [security policy](SECURITY.md).

The next priorities are reproducible provider tests, recovery after interrupted sync or delivery, and a tested Windows installation and upgrade path.

LiteMail is available under the [MIT License](LICENSE).
