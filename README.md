# LiteMail

LiteMail is a free, open-source email client for Windows and the web. It brings multiple accounts into a single inbox, supports offline access to cached messages, and includes optional AI tools for searching, drafting replies, and organizing mail.

You can run AI models locally with Ollama or connect to a hosted provider. All standard email features work without an AI account.

[![Download LiteMail for Windows x64](docs/download-windows.svg)](https://github.com/siuming566/LiteMail/releases/download/v0.3.0/LiteMail-0.3.0-win-x64.zip)

[Release notes and checksums](https://github.com/siuming566/LiteMail/releases/tag/v0.3.0) · [Getting started](#getting-started) · [User guide](docs/guide.md) · [MIT license](LICENSE)

## AI Assist

AI Assist opens alongside the message you’re reading. It can find related conversations, summarize decisions, and prepare a reply. Links to the original messages let you verify the details before sending.

In the example below, AI Assist identifies the agreed budget and the proposed meeting time, then prepares a draft for review.

![AI Assist beside a budget discussion, with links to the original message and a draft reply](docs/screenshots/ai-chat.png)

The message editor also includes tools for shortening a draft, adjusting its tone, and translating text. You can select different models for chat, writing, and automation.

## Mail automation

In **Favourites → AI Activities → Rules**, you can describe how LiteMail should handle incoming mail and scheduled tasks. Select the accounts and model, then enter one instruction per line.

```text
Flag GitHub comments that need my attention.
Move promotional emails to the Promotions folder.
Summarize unread work email every weekday at 09:00.
Archive Inbox messages older than one year into folders by year.
```

When you save the rules, LiteMail shows how it interpreted each instruction, when it will run, and which permissions it needs. **Test** previews the proposed changes on a sample of messages without modifying your mailbox. Rules remain inactive until you enable them.

![AI Rules showing how a GitHub notification rule would flag a sample message](docs/screenshots/ai-rules.png)

LiteMail uses the model to interpret rules when you save them. Tasks based on dates or other explicit criteria can then run without a model request for each message. Scheduled tasks require the mail service to be running.

### Briefings and activity reports

**AI Activities** is a local mailbox for scheduled briefings, automation summaries, and items that need your review. A morning briefing can group outstanding decisions and link directly to the relevant conversations. You can search and flag reports without adding messages to your email account.

![A morning briefing with links to the original conversations and a list of earlier activity reports](docs/screenshots/ai-activity.png)

*The screenshots above use fictional messages and simulated AI responses.*

## Getting started

### Windows

[Download LiteMail for Windows x64](https://github.com/siuming566/LiteMail/releases/download/v0.3.0/LiteMail-0.3.0-win-x64.zip) and extract the entire ZIP to a writable folder. The portable application requires Microsoft Edge WebView2. The current release is unsigned.

Open `bin\LiteMail.exe` to connect a mailbox. To explore the interface first, run the following command in PowerShell from the extracted folder.

```powershell
.\bin\LiteMail.exe --demo
```

### Browser demo

With Node.js 24 installed, run the following commands from the repository root.

```powershell
npm.cmd ci
npm.cmd run dev -- --host 127.0.0.1 --port 5173 --strictPort
```

Open the [local demo](http://127.0.0.1:5173/?demo) to explore five fictional accounts. Demo changes stay on your device. Connecting real accounts and using AI features require the mail service.

<details>
<summary>Inbox screenshots in light and dark modes</summary>

| Light | Dark |
| --- | --- |
| [![Light inbox](docs/screenshots/light.png)](docs/screenshots/light.png) | [![Dark inbox](docs/screenshots/dark.png)](docs/screenshots/dark.png) |

</details>

### Mail service and accounts

The [Windows application](docs/guide.md#windows) starts the mail service locally. For browser access, you can run the service [as a standalone application](docs/guide.md#standalone) or [in Docker](docs/guide.md#docker).

LiteMail supports [Gmail, Google Workspace, Yahoo, and custom IMAP/SMTP accounts](docs/guide.md#mail-service-preview). On Windows, [Microsoft 365 and Outlook.com](docs/guide.md#microsoft-365-and-outlookcom) sign-in requires a Microsoft Entra application ID.

### AI providers

Open **Settings → AI Assist** to [configure a provider](docs/guide.md#other-ai-providers). Automated rules support Codex CLI, Ollama, Anthropic, and OpenAI-compatible APIs. Antigravity and Claude Code are available for interactive use. Hosted providers may charge for usage.

## Privacy and permissions

- **Local storage.** LiteMail stores cached mail and activity reports unencrypted on disk. Keep the service bound to the loopback interface and stop LiteMail before backing up the data directory.
- **Search and AI Assist.** Searches may reach enabled mail providers. Depending on the task, [AI Assist](docs/guide.md#ai-assist) may send messages, drafts, recipient addresses including Bcc, contacts, and conversation history to the selected AI provider.
- **Rule processing.** Saving rules sends the instructions and selected account metadata to the model. Previews and active rules that require AI analysis may also send message excerpts.
- **Mailbox changes.** Automation is disabled by default. Once enabled, rules can flag or move messages in your mail account. Suspected spam stays in the Inbox for review. Rules cannot send email or permanently delete messages.

## Development

LiteMail uses React, Windows WebView2, ASP.NET Core, and SQLite. The [architecture overview](docs/architecture.md) describes the application and its API. See the [contribution guide](CONTRIBUTING.md) for build and test instructions and the [security policy](SECURITY.md) for reporting vulnerabilities.
