# LiteMail

**Ask your inbox a question. Turn the answer into a draft. Put repeat work on a schedule.**

LiteMail is a free, open-source email client for Windows and the browser. Search across accounts, read cached mail offline and choose your own AI provider. Run a local model with Ollama, connect a hosted model or use email without AI.

[![Download LiteMail for Windows x64](docs/download-windows.svg)](https://github.com/siuming566/LiteMail/releases/download/v0.3.0/LiteMail-0.3.0-win-x64.zip)

[Release notes and checksums](https://github.com/siuming566/LiteMail/releases/tag/v0.3.0) · [Try the demo](#try-it-without-an-account) · [Connect your mail](#connect-your-mail) · [MIT license](LICENSE)

> What did we agree on for Q4? Draft a reply confirming Thursday.

![LiteMail showing a budget email beside AI Assist, with a summary, a link to the source and an unsent reply](docs/screenshots/ai-chat.png)

## From a question to a reply

Open **AI** beside your inbox. Ask LiteMail to find a conversation, summarize a decision or prepare a reply. Follow the source link to check the details, then open the draft to edit and send it yourself.

Already writing? Use **AI Assist** in the composer to shorten a long reply, adjust the tone or translate a passage. Chat and the composer can use different models.

## Write your rules in plain English

Go to **Favourites → AI Activity → Rules** in service mode. Select the accounts and model, then write one instruction per line.

```text
Flag GitHub comments that need my attention.
Move promotional emails into Ad.
Every weekday at 09:00, summarize my unread work mail.
Archive Inbox messages older than a year into yearXXXX folders.
```

**Save** to see how LiteMail understood each instruction. **Test** previews a sample without changing mail. Review the permissions before you **Enable** the rules. You can pause them at any time.

![Rules editor showing a GitHub notification rule, its interpretation and the message it would flag](docs/screenshots/ai-rules.png)

LiteMail checks your instructions when you save them. A date-based archive can then run without spending AI tokens on each email. Rules run while the mail service is running.

## Get a briefing you can act on

Your morning briefing arrives in **AI Activity**, a local mailbox alongside Inbox and Sent. Open the original messages from the report, flag an item for later or search past briefings. Reports stay out of your mail provider’s folders.

![Morning briefing with links to a calendar fix and a design handoff, alongside previous automation reports](docs/screenshots/ai-activity.png)

*Screenshots show the LiteMail interface with fictional mail and simulated AI responses.*

## Try it without an account

**Windows** · [Download the portable ZIP](https://github.com/siuming566/LiteMail/releases/download/v0.3.0/LiteMail-0.3.0-win-x64.zip), extract the entire folder and run this command in PowerShell from the extracted directory. Windows x64 and Microsoft Edge WebView2 are required. The ZIP is unsigned.

```powershell
.\bin\LiteMail.exe --demo
```

**Browser** · With Node.js 24 installed, run these commands from the repository root.

```powershell
npm.cmd ci
npm.cmd run dev -- --host 127.0.0.1 --port 5173 --strictPort
```

Open [the local demo](http://127.0.0.1:5173/?demo). Explore five fictional accounts, press **Ctrl+K** to search and drag the dividers to resize the panes. The demo stores changes locally. AI and real mail require the mail service.

<details>
<summary>See the inbox in light and dark themes</summary>

| Light | Dark |
| --- | --- |
| [![Light inbox](docs/screenshots/light.png)](docs/screenshots/light.png) | [![Dark inbox](docs/screenshots/dark.png)](docs/screenshots/dark.png) |

</details>

## Connect your mail

1. Exit the demo. Open [LiteMail for Windows](docs/guide.md#windows) normally or run the service [standalone](docs/guide.md#standalone) or in [Docker](docs/guide.md#docker).
2. [Add a mailbox](docs/guide.md#mail-service-preview). LiteMail supports Gmail, Google Workspace, Yahoo and custom IMAP/SMTP. [Microsoft 365 and Outlook.com](docs/guide.md#microsoft-365-and-outlookcom) sign-in on Windows requires an Entra application ID.
3. Optionally open **Settings → AI Assist** to [connect a provider](docs/guide.md#other-ai-providers). Choose an OpenAI-compatible API, Anthropic or Ollama for unattended rules. Supported CLI profiles are available for interactive use. Hosted providers may charge for usage.

## What stays local and what gets shared

- Keep the service on loopback. Cached mail and activity reports are readable on disk. Back up the data directory with LiteMail stopped.
- Mail searches can reach enabled mail providers. [AI Assist](docs/guide.md#ai-assist) can share message content, drafts, recipients including Bcc, contacts and conversation history with your selected AI provider.
- Saving rules shares instructions and selected account metadata. Semantic previews and active rules can share message excerpts. Check the destination before granting access.
- Automation starts disabled. Moving or flagging mail affects the real mailbox. Suspected spam stays in the Inbox for review. Rules cannot send mail or permanently delete messages.

## Build and contribute

LiteMail uses React, Windows WebView2, ASP.NET Core and SQLite. Start with the [architecture and API](docs/architecture.md), [development and testing guide](CONTRIBUTING.md) or [security policy](SECURITY.md).
