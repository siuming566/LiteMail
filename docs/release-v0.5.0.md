# LiteMail 0.5.0

- LiteMail opens its mailbox layout while the local service starts. The Windows startup window uses the saved theme, and the app name and sender names are black in light mode.
- Incoming mail refreshes the list while keeping the current email open.
- Links in AI Assist and AI Activities open the exact email, including messages outside the current page. **Back to AI Activities** restores the report you were viewing.
- AI Assist can inspect existing automation rules and prepare changes for review, including new rules and enable or pause actions.
- Automation supports recurring schedules such as every 30 minutes, weekdays at 9 am, and the last day of the month. The review shows the next run and its time zone. A missed schedule runs once after the service restarts.

## Upgrade and try it

Close LiteMail and its service before backing up the data directory. Extract the new ZIP to a writable folder. Keep your data separate from the replacement binaries. The first upgraded launch saves your existing theme for the native opening window on subsequent launches.

The unsigned Windows x64 package includes the .NET runtimes and requires Microsoft Edge WebView2. Run `bin\LiteMail.exe --demo` to try fictional mail. See the [user guide](guide.md) for setup and automation details.
