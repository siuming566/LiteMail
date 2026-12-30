# LiteMail

LiteMail is a free, open-source email client for Windows and the web. It brings multiple accounts into a single inbox, supports offline access to cached messages, and includes optional AI tools for searching, drafting replies, and organizing mail.

You can run AI models locally with Ollama or connect to a hosted provider. All standard email features work without an AI account.

[![Download LiteMail for Windows x64](docs/download-windows.svg)](https://github.com/siuming566/LiteMail/releases/download/v0.6.0/LiteMail-0.6.0-win-x64.zip)

[Release notes and checksums](https://github.com/siuming566/LiteMail/releases/tag/v0.6.0) · [Getting started](#getting-started) · [User guide](docs/guide.md) · [MIT license](LICENSE)

## Custom themes

Open **Settings → Appearance** to import a CSS file or a theme ZIP. Import the ZIP directly, with no extraction. Use the top-right theme button to cycle through Light, Dark, and your imported themes. LiteMail remembers your selection locally.

Select a screenshot to see LiteMail with sample mail at full size. Frozen, Demon Slayer, and Midgar let folders scroll over the sidebar artwork. Midgar also adds a softly shaded cityscape to the reading pane. To update an installed theme, import the latest ZIP with the same filename.

| Light themes | Dark themes |
| --- | --- |
| [![Minions in LiteMail](docs/screenshots/theme-minions.png)](docs/screenshots/theme-minions.png) | [![Demon Slayer in LiteMail](docs/screenshots/theme-demon-slayer.png)](docs/screenshots/theme-demon-slayer.png) |
| [Minions ZIP](https://github.com/siuming566/LiteMail/releases/download/v0.6.0/Minions.zip) | [Demon Slayer ZIP](https://github.com/siuming566/LiteMail/releases/download/v0.6.0/Demon-Slayer.zip) |
| [![Frozen in LiteMail](docs/screenshots/theme-frozen.png)](docs/screenshots/theme-frozen.png) | [![Midgar in LiteMail](docs/screenshots/theme-midgar.png)](docs/screenshots/theme-midgar.png) |
| [Frozen ZIP](https://github.com/siuming566/LiteMail/releases/download/v0.6.0/Frozen.zip) | [Midgar ZIP](https://github.com/siuming566/LiteMail/releases/download/v0.6.0/Midgar.zip) |

To create a theme, download the Light or Dark template from Appearance, rename it, and uncomment just the settings you want to change. You can customize fonts, gradients, toolbar and date bar colors, and read or unread message styles. To include artwork or fonts, put `theme.css` at the root of a ZIP and reference bundled files with relative paths. Importing the same filename updates the existing theme.

## AI Assist

AI Assist opens alongside the message you’re reading. It can find related conversations, summarize decisions, and prepare a reply. Links to the original messages let you verify the details before sending.

In the example below, AI Assist identifies the agreed budget and the proposed meeting time, then prepares a draft for review.

![AI Assist beside a budget discussion, with links to the original message and a draft reply](docs/screenshots/ai-chat.png)

The message editor also includes tools for shortening a draft, adjusting its tone, and translating text. You can select different models for chat, writing, and automation.

## Mail automation

You can give LiteMail different instructions for each mailbox. For example, you might want a weekday invoice summary for work and a separate rule that files travel receipts in your personal account.

### Describe what you want

In mail service mode, open **Favourites → AI Activities**, select **Automation** in the toolbar, then choose **New rule set**. Select one or more mailboxes and a model. You can combine several instructions in the same text box.

> Move promotional emails to Promotions. Create the folder if necessary. Keep receipts in my Inbox.
>
> Every weekday at 9 am, summarize unread invoices.
>
> Before sending, warn me if I forgot to include a currency in a quote.

![Automation editor with three independent rule sets, two mailbox choices, and a model and effort selector](docs/screenshots/automation-editor.png)

### Review before you confirm

Choose **Save** to see how the model understood your instructions. LiteMail groups them by when they run and lists the actions and folders each one can use. Check the schedule, time zone, and selected model, then choose **Confirm** to save the rule set or **Edit again** to revise it.

![Review automation showing a folder action on arrival, a weekday briefing at 9 am, and a warning before sending](docs/screenshots/ai-review.png)

Each rule set has its own switch. You can pause or resume a saved set immediately, even while editing it. **Save** and **Cancel** become available when you change the name, mailboxes, instructions, model, or reasoning effort.

When an event occurs, the selected model decides which approved actions to take. A before-send check can warn you about a draft, and you decide whether to send it. The mail service must be running to process new messages and schedules.

### Briefings and activity reports

**AI Activities** is a local mailbox for scheduled briefings, automation summaries, and items that need your review. A morning briefing can group outstanding decisions and link directly to the relevant conversations. You can search and flag reports without adding messages to your email account.

![A morning briefing with links to the original conversations and a list of earlier activity reports](docs/screenshots/ai-activity.png)

*The screenshots above use fictional messages and simulated AI responses.*

## Getting started

### Windows

[Download LiteMail for Windows x64](https://github.com/siuming566/LiteMail/releases/download/v0.6.0/LiteMail-0.6.0-win-x64.zip) and extract the entire ZIP to a writable folder. The portable application requires Microsoft Edge WebView2. The current release is unsigned.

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
- **Rule processing.** The model receives your instructions for review. Each enabled arrival rule set processes each new message individually. Scheduled checks may search cached Inbox mail. Before-send checks share draft text, To and Cc recipients and attachment names. Model usage may incur charges.
- **Mailbox changes.** Confirmed rules can create folders, move mail, flag messages and change read status. Automation cannot send or permanently delete mail.

## Development

LiteMail uses React, Windows WebView2, ASP.NET Core, and SQLite. The [architecture overview](docs/architecture.md) describes the application and its API. See the [contribution guide](CONTRIBUTING.md) for build and test instructions and the [security policy](SECURITY.md) for reporting vulnerabilities.
