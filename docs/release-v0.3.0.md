# LiteMail 0.3.0

## AI Activity and Rules

Open **Favourites → AI Activity → Rules** in service mode. Choose accounts and a model, enter one instruction per line and save. Review the proposed actions and data sharing before testing a sample. Enable only the actions you want. Rules start disabled.

Example instructions

- Highlight GitHub comments.
- Move promotional emails into Ad.
- Archive Inbox messages older than a year into yearXXXX.
- Summarize unread messages every weekday at 09:00.

AI Activity contains local reports and links to related messages. Disconnecting a selected account pauses automation. The service must be running to process arrivals and schedules. Simultaneous use of more than one service on the same database is unsupported.

## Other changes

The mailbox assistant can search mail, prepare drafts and export files. Chat and composition share a grouped model picker with separate selections. Code execution is optional. Review the [guide](guide.md) before enabling tools or configuring an external provider.

## Upgrade and limitations

Back up the entire data directory with LiteMail stopped. Extract the new application separately and preserve the original data directory. Mail and reports in the local database are readable on disk.

Saving rules sends instructions and selected account metadata to the configured model. Semantic previews and enabled rules can transmit mail excerpts. AI can misclassify messages. Automatic moves change the remote mailbox. Suspected spam stays in the Inbox for review. Automation cannot send mail or permanently delete messages. A paused rule cannot undo completed remote changes.

Testing used synthetic mail, local model fixtures and GreenMail. Live provider behaviour may vary. The Windows ZIP is unsigned and requires WebView2.
