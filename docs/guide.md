# LiteMail

LiteMail is a single-user mail client with a React interface, Windows desktop host and a shared ASP.NET Core service for standalone and Docker deployments. The demo starts with five fictional accounts. It runs locally without credentials.

**Mail service mode is the default.** Send queues real SMTP mail and mailbox actions affect the provider. Explicit demo mode changes only local browser data. The two modes do not share drafts or messages.

## Outgoing mail

Settings → Outgoing mail shows unresolved messages first. Accepted messages keep only the latest 100 status records for up to seven days. LiteMail removes local outgoing bodies and attachments after acceptance and any required Sent copy. Older accepted records are cleaned up on startup using their stored update times. Clear completed removes all accepted records without changing Sent.

Failed and uncertain messages retain their contents until dismissed or resolved. Check Sent before resolving an uncertain delivery. Neither action resends mail.

## AI Assist

Ask a question or request a draft edit in the same box. Answers appear below the prompt. **Copy** copies plain text. **Ask follow-up** includes the last question and answer with your next request. **Insert into draft** inserts at the saved cursor or appends when no cursor was saved. With selected text, **Replace selection** replaces it. Closing AI Assist clears the answer.

In service mode, use **Ctrl+K** in the composer. Enter inserts a new line and **Ctrl+Enter** applies the instruction. Escape cancels. Ctrl+Z reverses a completed AI edit across all six fields and Ctrl+Y reapplies it. Check recipients and content before sending.

Use **Settings → AI Assist** to manage your **Providers** and preferences. Connect each provider once — no model or effort selector lives in provider setup. Choose the model and effort directly where you work in mailbox AI chat or the composer; LiteMail remembers each surface's choice and recent models automatically when **Remember last model and effort** is enabled. The expand button switches between five and twelve lines and remembers your choice. Codex models and effort levels come from the service user's Codex cache. [Other AI providers](#other-ai-providers) appear in the same grouped model menu. LiteMail starts with GPT-6.1 Terra and Low when available, falling back to the CLI default with Low.

Install Codex CLI and sign in with `codex login` as the user running the mail service. The service runs `codex exec` on that machine. Set `LITEMAIL_CODEX` to the native executable path if needed. The stock Docker image does not include Codex.

The first request sends your instruction, draft (including Bcc), sender addresses and optional conversation to the selected provider. The provider can request contacts, indexed mail, attachment names and specific message text in follow-up rounds. Cloud providers may process these off-device. Choose **Search this account** (default), **Search all accounts** or **Mail search off** before applying. Turning off **Include conversation** only omits the initial quoted thread. Turn off mail search too to prevent later lookups.

AI Assist shows the current activity. **Stop** cancels pending work and keeps the instruction for editing. Completed requests may still count toward usage. Repeated identical searches stop automatically. Review newly discovered recipients when prompted. Edits use normal draft autosave and never send automatically.

For public web research, review the displayed query for private information before choosing **Search web**. Only that query goes to a separate Codex CLI session, even when a different provider edits the draft. This requires a signed-in Codex CLI with live search on the mail server. Results return to the chosen editing provider. Choose **Decline** to proceed without that search.

The composer footer shows the last request's input plus output tokens. Hover for the cached input and reasoning breakdown. **Settings → AI Assist** shows today's total (mail server time), all-time totals and usage by model. LiteMail stores daily counts per model in its database when Codex reports usage, including clarification responses and edits you undo. Tracking starts with this version and excludes other Codex activity. Token counts do not indicate remaining subscription quota.

### Main-screen AI Assist chat

In mail service mode, click **AI** in the main toolbar to show or hide the right-hand chat panel. The panel is lazy-loaded on first open, starts hidden, remembers its visibility and width (380 px default, resizable by dragging its left edge), and switches to an overlay on narrow windows. Hiding the panel keeps any running task active; reopening reconnects to the live progress stream.

Use the free-form multiline box (**Enter** to submit, **Shift+Enter** for newline) to ask questions, search and read mail, inspect attachments, organise folders, archive/flag/mark messages, research public web information, or create and update unsent drafts. Sending, scheduling, deleting, discarding, purging, removing folders, and moving messages to Trash, Deleted, Junk, Spam or Drafts are permanently blocked in server code. Click evidence chips to jump to messages, open drafts in the composer, or download exported files.

Local CLI profiles (`config/ai-cli.json`) are excluded from mailbox AI Assist because they may expose host tools outside LiteMail's permission boundary. **Settings → AI Assist → Save mailbox AI chat history locally** controls whether conversations persist in the local database (bounded to the 100 latest conversations) or stay in memory only. What reaches your chosen provider includes your instruction, captured view context (account, folder, selection, search query, local time/timezone), and any mail, contact, attachment, or web data retrieved by tools during that task.

### Optional Docker execution environment

LiteMail ships no bundled Python or background execution service and never starts Docker or pulls images automatically. All mailbox, draft, web, and text-file tasks work without Docker. When Docker is installed and running on the mail server host, open **Settings → AI Assist → Execution environment (optional Docker)** to build the reusable `litemail-runner:local` image once (from `docker/runner/Dockerfile`) and configure CPU, memory, workspace, timeout, and cleanup limits.

When ready, `python` and `shell` tools run inside a per-task disposable Linux container with `--network none`, read-only root filesystem, non-root user, dropped capabilities, `no-new-privileges`, process limits, and bounded writable `/workspace`. No host folders, mail database, tokens, or Docker socket are mounted. Exported outputs are copied into LiteMail's managed output storage before the container is removed on completion, cancellation, error, or idle expiry. Inside a containerised LiteMail server, isolated execution remains disabled unless a separate runner is configured.

## Deployment choices

Both options serve the same built UI at [http://127.0.0.1:8080](http://127.0.0.1:8080). Check [GET /health](http://127.0.0.1:8080/health) for status `ok` and mode `service`. Pick one instance per data root. Keep both modes on loopback. Service mode requires an access key.

### Standalone

Use Node.js 24 and a .NET 10 compatible SDK to build. This example publishes a Windows x64 executable with its own runtime. Run from the repository root.

```powershell
npm.cmd ci
npm.cmd run build
dotnet publish server -c Release -r win-x64 --self-contained true -o artifacts/bin/server
$env:LITEMAIL_DATA_DIR = Join-Path $HOME 'LiteMailData'
.\artifacts\bin\server\LiteMail.Server.exe
```

Stop with Ctrl+C. The root must be absolute and outside the application. A release installed as `bin/server/` also supports a default sibling `data/` alongside `bin/`. Set `LITEMAIL_PORT` to change the listener. The Windows desktop application automatically starts or reuses the local service.

### Docker

Use a Linux container engine with Docker Compose. Build from the repository root. No host npm or .NET runtime is required.

```powershell
docker compose up -d --build
docker compose logs server
Invoke-RestMethod http://127.0.0.1:8080/health
docker compose down
```

Compose publishes the port on host loopback only. Set `LITEMAIL_PORT` for a different host port or `LITEMAIL_IMAGE` for a custom image tag. A named volume persists at `/data` by default. To use a bind mount set `LITEMAIL_STORAGE` to an absolute host directory writable by the container user. Avoid volume deletion when stopping the service.

Both modes initialise `config`, `database`, `mail`, `attachments`, `drafts`, `outbox`, `cache` and `logs`. A process holds `config/server.lock` while running. The lock file can remain after shutdown. No browser mailbox data is migrated. Clients using the same browser origin may see the same demo data even when switching deployment modes.

## Browser

From the repository root with Node.js 24 and npm installed, run these commands in PowerShell.

```powershell
npm.cmd ci
npm.cmd run dev -- --host 127.0.0.1 --port 5173 --strictPort
```

Open [LiteMail](http://127.0.0.1:5173) and allow separate compose windows. Use one mailbox tab at a time. Mail and attachments live in the browser's IndexedDB for the current origin. Clearing site data removes local changes. Use Ctrl+K to search, right-click a row for actions and drag the pane dividers to resize.

## Windows

Install the .NET 10 SDK or a compatible newer SDK, the .NET 10 Desktop Runtime and WebView2 Runtime. Build the web assets first. Run from the same directory after installing npm dependencies.

```powershell
npm.cmd run build
dotnet publish desktop -c Release -o artifacts/windows
dotnet publish server -c Release -r win-x64 --self-contained true -o artifacts/windows/server
$env:LITEMAIL_DATA_DIR = Join-Path $HOME 'LiteMailData'
Start-Process -FilePath .\artifacts\windows\LiteMail.exe
```

Keep the output folder together. This framework-dependent build includes its own web assets. Publish the server into the sibling server subdirectory before launching. The desktop mailbox uses a separate application profile. Open an attachment by name, drag it to Explorer or choose Save As. Save all attachments keeps both copies if names collide.

## Tests

Use Microsoft Edge on Windows. The browser suite starts its own server on loopback port 5174. For the desktop smoke test, build the web assets first.

```powershell
npm.cmd test
npm.cmd run build
dotnet build desktop -c Debug -p:SmokeTest=true -p:OutputType=Exe -p:DisableWinExeOutputInference=true
dotnet .\desktop\bin\Debug\net10.0-windows\LiteMail.dll
```

The smoke test uses a temporary profile, captures application launches and checks the Windows drag payload. It does not drive third-party viewers or Explorer. The browser tests simulate file picker writes.

## Code map

- `web/` contains the React UI, sample data, browser persistence, composer and attachment controls.
- `desktop/` hosts the built UI with WinForms and WebView2. It handles native windows and file operations.
- `server/` is the shared .NET 10 service. The root Dockerfile builds the web assets and publishes this same project. Compose provides the persistent storage and host binding.
- `tests/` contains Playwright and Windows regression tests.
- The root npm lockfile pins the web dependencies. The npm package is private to prevent accidental npm publication.

The demo stores the whole mailbox as one record. It is unsuitable for real accounts, concurrent updates or large mailboxes. Do not commit mail, profiles, tokens, local settings or build results.


## Mail service preview

Standalone and Compose start in service mode by default. Open the loopback UI and enter the generated key from `config/access.key` inside the selected data root. For named Docker volumes, read that file privately inside the container. A random `LITEMAIL_TOKEN` of at least 32 characters can override it. Keep keys and all data private. Restart with a different key to revoke access. Use `/?demo` for synthetic mail only.

For a combined Windows package, publish desktop to `artifacts/bin` and the self-contained service to `artifacts/bin/server` as above. Run `.\artifacts\bin\LiteMail.exe` for automatic local startup, authenticated reuse and shutdown of a managed child when its owner exits. Stop any demo server on the same port first. Only `--demo` uses bundled sample mail. The optional `--local` flag is equivalent to normal startup. The experimental `--remote https://host` client requires a separately secured HTTPS endpoint and manual key entry. Public hosting is unsupported.

In Settings, add a Gmail, Google Workspace or Yahoo mailbox. Use the full email address and a provider-issued app password where allowed. Never enter your regular password. The Windows standalone service also supports interactive Google sign-in. Register a Google OAuth Desktop client, enable the mail scope and configure consent and test users. Place the downloaded installed-app JSON at `config/google-client.json` under the private data root. Select Gmail, fill in your address and sender name and choose Sign in with Google. Use the default browser on the service computer. Provider policies and consent restrictions may prevent access.

For another provider, choose **Other IMAP / SMTP**. Enter the provider's incoming and outgoing hosts, ports and required encryption. SSL/TLS starts encrypted and STARTTLS requires a successful upgrade before login. Blank usernames default independently to your email address. The incoming password is used for both servers unless you select a different SMTP password. Use only trusted servers. Passwords are never displayed on edit. Re-enter the relevant password after changing a connection.

Under **Folder mapping**, optionally supply exact IMAP paths for Sent, Trash and Archive. LiteMail otherwise uses special-use flags and standard names. Drafts stay local. Turn off **Save a copy in Sent** if the provider already files sent messages. A pending copy retries without submitting the message again. Disconnect before changing incoming settings or mappings. These changes clear downloaded messages for that account and trigger a new sync when enabled. Check queued mail before reconnecting.

**Back up your data directory before upgrading.** Custom IMAP requires database version 2 or later. Adding Microsoft mail upgrades it to version 3. Older servers cannot reopen it. Existing Gmail and Yahoo credentials keep their original format. ASP.NET Core Data Protection encrypts account passwords, Google grants, Microsoft token caches and custom server settings in SQLite. The account API returns server settings to authenticated clients and omits both passwords. Windows protects key material with the current user's DPAPI. Keep the same Windows profile. On Linux the key directory is owner-only and the keys are unencrypted. Keep the entire volume private and use encrypted storage. Protect the access key, Google client file and backups separately. Cached mail and account metadata remain readable on disk.

Optional first-run `config/accounts.json` is a JSON array such as `[{"email":"owner@example.test","provider":"gmail"}]`. Presets create disconnected entries only on an empty store. Disable an account to stop background work while retaining local mail. Re-enabling it resumes queued submissions. Check Settings for outgoing status. An uncertain submission requires manual verification with the provider before sending again.

The service uses SQLite WAL and FTS5, IMAP over TLS, and SMTP over TLS. Defaults are 365 days of headers, 90 days of bounded body prefetch, on-demand parts, and a soft 5 GB decoded content target per account. Search shows cached text and header matches first. After a short pause, the search terms are also sent to every enabled direct IMAP account. Results include provider text matches even when the body is not cached. Gmail uses All Mail alongside Inbox, Sent and Trash when available.

Opening a custom IMAP folder retrieves older headers outside the sync window. Both discovery modes fetch up to 100 matches per folder at a time. Use **Load more from server** to extend the set and **Next** to page through it. Retrieved headers remain cached and are checked on sync. Bodies and attachments load on demand.

A loaded unread message can be marked read after two seconds in the visible reader. Use the moon or sun in the header to switch themes. Use the sun or moon beside the subject to override adaptive message colors. Complex newsletters open in original colors.

The Windows desktop app shows native toasts while running, including when minimized to the tray. Use **Test notification** in the tray menu. Windows notification settings and Do Not Disturb control banner visibility. The server supplies arrivals and does not post notifications from a background service.

Online mailbox changes require provider access. Drafts and outgoing attachments are durable, subject to the HTTP request limit of approximately 30 MB. Desktop Open retains its separate size limit. Gmail and Yahoo are expected to create their own Sent copies. Live provider compatibility remains unverified.

Back up the entire data root with the server stopped. Never share a live SQLite file. Windows protects account secrets with user-scoped DPAPI. On Linux protect the data volume and key ring using filesystem permissions and encrypted storage. Database contents and cached messages are not encrypted by LiteMail. Restore on the same OS and under the same identity. Cross-platform credential transfer is unsupported.

## Additional tests

Build the web UI first. Run `dotnet run --project tests/Storage -c Release` for a generated mailbox test. With Docker Desktop and Edge installed, run `./tests/Test-Mail.ps1 -Executable ./artifacts/bin/server/LiteMail.Server.exe -Image litemail:local` after building the server and image. This starts GreenMail on loopback ports 3025 and 3143, creates isolated test roots and checks real protocol flows and restarts on both hosts. Never set `LITEMAIL_TEST=1` on a real store. It enables plaintext synthetic mail on those test endpoints only.

## Microsoft 365 and Outlook.com

Use the local Windows service or desktop app. Sign-in opens the default browser on the service computer. Docker and headless sign-in are unsupported. This build requires a Microsoft Entra public client registration. One registration can serve multiple accounts.

1. In [Microsoft Entra](https://entra.microsoft.com/), open **App registrations** and create an application for accounts in any organizational directory and personal Microsoft accounts.
2. Under **Authentication**, add the **Mobile and desktop applications** platform. Register exactly [http://localhost](https://learn.microsoft.com/en-us/entra/msal/dotnet/how-to/default-reply-uri) for the system browser. MSAL chooses a temporary loopback port. Leave client secrets unset.
3. Under **API permissions**, add delegated Office 365 Exchange Online permissions for [IMAP.AccessAsUser.All and SMTP.Send](https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth). MSAL requests offline access for renewal. Some organizations require administrator approval.
4. Copy the **Application (client) ID** GUID into a plain text file named `config/microsoft-client-id.txt` inside the LiteMail data directory. Use only the GUID. The app reads it at sign-in.
5. In **Settings → Add account → Microsoft 365 / Outlook.com**, enter the Microsoft sign-in address and sender name. Choose **Sign in with Microsoft** and complete consent within three minutes. Use the matching primary login. Aliases, shared mailboxes, sovereign clouds and separate sign-in and mailbox addresses are unsupported.

If consent is revoked, select the account and choose **Reconnect Microsoft** with the same identity. Saving sync preferences keeps the protected token cache. Disconnecting pauses work and retains credentials. To revoke access, remove consent in Microsoft account or organization settings.

**Check IMAP access** means the IMAP login was rejected. For personal accounts, [enable IMAP in Outlook.com](https://support.microsoft.com/en-us/outlook/pop-imap-and-smtp-settings-for-outlook-com). For work accounts, check mailbox policy with the administrator. **Check SMTP AUTH** means outgoing authentication was rejected. Ask the administrator to check [SMTP AUTH policy](https://learn.microsoft.com/en-us/Exchange/clients-and-mobile-in-exchange-online/authenticated-client-smtp-submission). SMTP is first used when a message is queued. Pending mail may send automatically once access is restored. LiteMail uses IMAP and SMTP with OAuth and has no Graph fallback.

### Other AI providers

In **Settings → AI Assist → Providers**, click **+ Add provider** to add an HTTP connection or enable a detected local CLI. Configure each connection once, then choose models from the grouped picker in mailbox chat or the composer. **Test connection** checks reachability or model discovery without running a model prompt. **Refresh models** updates all enabled providers in parallel without blocking the rest of Settings.

- **OpenAI-compatible API** uses the Chat Completions endpoint. Enter the API base URL through the version segment (for example `https://api.openai.com/v1`) and an optional API key. LiteMail discovers chat models from `GET /models`. If an endpoint does not list models, use **Enter model ID…** under that provider in the model picker.
- **Ollama** uses the native API. Enter the server origin (such as `http://localhost:11434`). LiteMail discovers installed tags from `GET /api/tags` and supports multiple separate Ollama servers. Models are never pulled automatically.
- Remote origins require HTTPS. Loopback endpoints may use HTTP. API keys are encrypted with a separate Data Protection purpose and are never returned to the browser. Editing an unrelated field keeps the saved key; changing the provider type or URL never forwards the previous key. Use the explicit Keep / Replace / Clear options when editing.
- **Claude API (Anthropic)** uses the Messages API and discovers models from `GET /models`. Enter the base URL through `/v1` and your Anthropic API key.
- **Codex CLI** uses the existing server login and model cache as a single built-in connection.
- **Antigravity CLI (agy)** parses the models available to your signed-in AGY account via `agy models` (including Claude when offered) and groups effort variants (Low, Medium, High, Extra High) under each model family while dispatching the exact advertised variant ID. Sign in with `agy login`. AGY may keep its own session history even if LiteMail history is off.
- **Claude Code CLI** uses the standalone Claude executable and its login, exposing Sonnet, Opus and Haiku aliases. This is separate from Claude through AGY and the Anthropic API.

Removing a connection only removes its LiteMail configuration — it never uninstalls a CLI, signs out, deletes models, or erases chat history. Disabling or removing an auto-discovered CLI is remembered across restarts. If a previously selected provider or effort variant becomes unavailable, LiteMail keeps that choice visible and prompts you to reconnect, retry, or switch instead of silently submitting mail elsewhere. Web search still requires Codex.

#### Custom local CLI profiles

On the machine running the LiteMail service, create `config/ai-cli.json` in the data directory. Use a unique GUID for each profile and an absolute executable path. On Windows, use an executable such as a trusted Node or Python interpreter with your adapter as a fixed argument. The adapter reads the full prompt from stdin and writes one JSON edit object to stdout. Send diagnostics to stderr. Profiles appear in the model picker when reopened.

~~~json
[
  {
    "id": "b9d19365-1949-4a2c-af03-10a629669755",
    "name": "Local assistant",
    "executable": "C:/Tools/node.exe",
    "arguments": ["C:/Tools/litemail-ai-adapter.cjs"]
  }
]
~~~

The CLI runs with the mail service user's privileges and uses its own login and configuration. Use only executables and adapters you trust. Disable tools and shell access in the selected CLI where supported. LiteMail passes the prompt through stdin and starts the configured executable directly. Adapters for other CLI output formats belong in the local configuration.

### AI Activity and AI Rules

In mail service mode, **AI Activity** appears after Sent in Favourites with its own unread badge (even while paused). Reports are stored locally in SQLite and never synced to mail providers. Flagging, deleting and searching inside AI Activity affect local reports only; reply, forward, archive and move actions are hidden. Clicking a report's link opens the source message in the normal reader, with a **Back to AI Activity** button that restores report selection, scroll position and filters. If the source message is missing or moved, LiteMail shows **Message unavailable** with a scoped search option. A real IMAP folder named `AI Activity` under an account continues to work normally.

Click the blue **Rules** button inside AI Activity to open the resizable rules editor. Select an HTTP (OpenAI-compatible, Anthropic) or Ollama model independently of chat and composer selections; CLI providers are unavailable for unattended automation.

- **Save & review**: Saving persists the draft immediately and checks each line without sending any mailbox content to the provider. Inline feedback shows the interpretation, scope, next local run, folders, potential writes and provider data exposure. Invalid edits keep the previous active revision running.
- **Preview & enable**: **Test** runs the same planner in read-only mode on a bounded sample (no flags, moves, folder creation or notifications). **Enable** activates the reviewed revision after explicit permission checks.
- **Permissions & Trash**: Fresh installs start disabled. Moving likely spam to Trash requires explicit Trash permission and a calibrated spam policy; until calibrated, spam candidates stay in Inbox for review only. Protected work/update matches suppress automatic Ad and spam moves. Ordinary AI Assist chat restrictions remain unchanged.
- **Data exposure**: Compilation sends only rule text and account metadata. At run time, semantic classification sends up to 2 KiB of plain text per message in batches of 20 (30-second timeout). Deterministic archive rules (`yearXXXX`) make zero model calls after compilation.
- **Pause, offline & limits**: **Pause** cancels active model calls and queued work immediately, including during provider outages. Resuming establishes a fresh Inbox baseline without replaying mail received while paused. Defaults limit moves to 25 per account per run and 100 per account per day. Automation runs only while the mail service process is running.
- **Recovery**: Remote moves record intent before mutation and confirmed destinations afterward. After a crash or restart, LiteMail reconciles pending effects against both folders and publishes one review report for uncertain operations instead of blindly retrying. Because database restores cannot undo remote moves, verify destinations using the logged links.
