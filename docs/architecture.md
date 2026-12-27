# Architecture and API

The browser demo reads a single IndexedDB record. Service mode uses a separate store. The Windows host starts or reuses the service and provides native window, notification and file operations.

## Request flow

1. The UI checks GET /health for the mode. Service requests under /api/v1 use a bearer key from the private data root.
2. GET /api/v1/accounts lists accounts. GET /api/v1/messages accepts account, folder, q, unread, sort and offset. GET /api/v1/messages/{id} opens a message.
3. The service searches the SQLite full-text index and can query upstream providers. IMAP synchronization updates the cache.
4. Outgoing messages enter a persistent queue. Check Sent before retrying uncertain delivery. See [retention rules](guide.md#outgoing-mail).

The API is internal and may change. Route definitions live in [Program.cs](../server/Program.cs) and [Mailbox.cs](../server/Mailbox.cs). POST /api/v1/ai/edit invokes the configured Codex CLI. See [data sharing](guide.md#ai-assist).

## Storage and recovery

Use one service per data root. Back up the entire root after stopping the service. Keep credentials, mail, attachments and backups private. Restore under the same operating system and user identity. See the [deployment guide](guide.md#deployment-choices).

## AI Automation

`AutomationWorker` runs as a single `BackgroundService` alongside `Mailbox` and stays idle (zero polling, zero timers, zero inference) when automation is disabled. Additive SQLite tables (`automation_state`, `automation_revision`, `automation_cursor`, `automation_schedule`, `automation_job`, `automation_effect`, `automation_suppression`, `automation_run`, `ai_activity`) store rules, cursors, schedules, durable jobs, effect journal entries and local reports outside the `messages` table.

- **Compile & validate**: `AutomationCompiler` sends only the numbered rule text, account list and timezone (never mailbox content) to an HTTP or Ollama provider, deserializing strictly to sealed C# records with `UnmappedMemberHandling.Disallow`. CLI providers are excluded from unattended automation.
- **Arrival capture**: `Mailbox` invokes `AutomationWorker.OnInboxReconciled` after headers are saved and reconciled, separately from desktop notifications (`InboxCursor`).
- **Effects & recovery**: Writes acquire the account gate, record intent in `automation_effect` before remote mutation, check suppression/generation/policy, and reconcile uncertain pending effects on restart without blind retries. Internal routes live under `/api/v1/automation` with the same bearer authentication.
