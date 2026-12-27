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

MailAutomation holds proposed events in memory for 15 minutes. Confirmation writes a versioned rule set and its timers in one SQLite transaction. Inbox reconciliation advances a cursor and queues individual events atomically. Scheduled events run per mailbox. The composer requests warnings before submitting a draft.

The selected model decides which reviewed tools to call. The service validates scope, message identity, connection revision and permitted folders. Interrupted events generate a local warning and are never replayed automatically.
