# LiteMail 0.6.5

- AI Activities shows the unread count on Windows and follows the message reader theme. Reports group findings, completed actions and next steps.
- Scheduled Inbox summaries with search permission now prompt the model to search when it skips the Inbox. LiteMail limits retries and reports incomplete runs.
- Review entries include the mailbox, failed step and confirmed actions when available. Delayed schedules show the original due time.

## Upgrading

Exit LiteMail and back up your data directory. Extract the Windows ZIP into a separate folder and use its bin folder to replace the old bin folder. Keep your existing data directory alongside bin.

Existing reports retain their saved text. Scheduled searches cover cached Inbox messages and return up to 30 matches per search. Check the approved tools in Automation if a summary lacks search permission.
