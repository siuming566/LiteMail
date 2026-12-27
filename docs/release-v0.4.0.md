# LiteMail 0.4.0

Open **Favourites → AI Activities → Automation** in service mode. Each rule set has its own mailboxes, model and switch. Save asks the model to organize your instructions by event. Check the proposed actions, folders and schedule before confirming.

- On arrival, each applicable set processes one new Inbox message at a time. The first sync establishes a baseline.
- Daily and weekday schedules run in the displayed time zone. Scheduled searches use cached Inbox messages and return up to 30 matches per search.
- Before sending, the composer can warn you about a draft. You decide whether to proceed.

## Upgrading from 0.3.0

Close LiteMail and its service, back up your data directory, and extract the new ZIP to a writable folder. Keep your existing data separate from the replacement binaries. Earlier rules and drafts import paused. Open each one, review the mailbox and model selection, then choose **Review previous instructions** or edit and save. Confirm the proposed actions before switching the set on.

The service must be running for automation. Each enabled set may incur model charges. Providers receive the relevant message content, draft details or search results. Approved actions can change your remote mailbox. Pausing drops queued work. Changes already submitted may complete.

The unsigned Windows x64 package includes the .NET runtimes and requires WebView2. See the [user guide](guide.md) for setup and provider details.
