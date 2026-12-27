# LiteMail v0.2.0 release notes

LiteMail v0.2.0 expands mailbox setup, sender identities and AI Assist. The portable Windows x64 package includes the .NET runtimes and requires Microsoft Edge WebView2.

- Connect custom IMAP and SMTP servers with TLS or required STARTTLS, separate credentials, and optional folder mapping.
- Connect Outlook.com or Microsoft 365 with OAuth on Windows. An Entra public client registration is required. Organization policy can restrict IMAP or SMTP AUTH.
- Manage sender identities with a default From address, Reply-To and rich-text signatures. Sending from aliases depends on provider permissions.
- Use the redesigned Settings dialog and first-run wizard to connect, personalize and test an account.
- Use Codex, OpenAI-compatible API profiles, Ollama, or a locally configured CLI adapter. Pick the provider per draft or save a default.

## Upgrade and privacy

Back up the entire data directory with LiteMail stopped and extract the package to a separate writable folder. Custom IMAP requires database version 2 or later, and Microsoft accounts upgrade the database to version 3. Older builds require the pre-upgrade backup. Keep the original Windows user profile for DPAPI-protected credentials.

Cached mail is readable on disk. Remote search sends search terms to the relevant enabled mailbox provider. When you submit an AI instruction, LiteMail sends draft content, including Bcc, sender addresses, matching contacts and any included conversation, to the provider selected in the composer. Review the destination and history option before submitting. The selected provider may process this content off-device.

Try fictional mail with `.\bin\LiteMail.exe --demo`. Normal mode can send mail and change your mailbox. The portable ZIP is unsigned and Windows may display a download warning. Verify its SHA-256 before use.

See the [user guide](guide.md) for provider registration, storage and AI configuration.
