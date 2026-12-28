using System.Text;
using System.Text.Json;

sealed class AiTools(
    Mailbox mailbox,
    Store store,
    AiConversations conversations,
    AiExecution execution,
    string? serviceToken,
    MailAutomation automation)
{
    internal record ToolDef(string Name, string Description, bool Mutating, object Schema);
    internal record RunContext(
        string ConversationId,
        string RunId,
        string? DefaultAccountId,
        string? CurrentFolder,
        string[] SelectedIds,
        string? SearchQuery,
        bool UnreadOnly,
        string? Sort,
        bool DockerUsable,
        bool AllowAttachments,
        bool AllowOutputs,
        Action<AiConversations.ChatRef> AddRef,
        Action<AiConversations.FileMeta> AddFile,
        Action<object> EmitUiAction,
        Action<string> TrackDraftId,
        Dictionary<string, byte[]> MemoryFiles);

    internal record ToolOutcome(bool Ok, string Summary, object Data, string? Error = null);

    static readonly HashSet<string> ForbiddenNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "send", "send_mail", "send_email", "send_draft", "deliver", "submit",
        "schedule", "schedule_mail", "schedule_send", "queue", "queue_mail",
        "delete", "delete_mail", "delete_email", "delete_message", "delete_messages",
        "delete_draft", "discard", "discard_draft", "purge", "expunge",
        "delete_folder", "remove_folder", "empty_trash", "move_to_trash",
        "http_request", "raw_api", "api_call", "host_shell", "host_python"
    };

    public static bool IsForbiddenTool(string name) =>
        ForbiddenNames.Contains(name.Trim()) ||
        name.StartsWith("send_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("delete_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("purge", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("discard", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("schedule", StringComparison.OrdinalIgnoreCase);

    static object Fn(string name, string description, object properties, string[]? required = null) => new
    {
        type = "function",
        function = new
        {
            name,
            description,
            parameters = new
            {
                type = "object",
                properties,
                required = required ?? []
            }
        }
    };

    static object Prop(string type, string description, object? items = null) =>
        items == null
            ? new { type, description }
            : new { type, description, items };

    public ToolDef[] ListTools(bool dockerUsable)
    {
        var list = new List<ToolDef>
        {
            new("list_automation_rules", "List automation rule sets with IDs, versions, status, mailboxes and next runs.", false,
                Fn("list_automation_rules", "List automation rule sets.", new { })),
            new("get_automation_rule", "Read one automation by id including instructions, model, effort, events and approved actions.", false,
                Fn("get_automation_rule", "Read the current automation rule set.",
                    new { id = Prop("string", "Rule set ID") }, ["id"])),
            new("create_automation_rule", "Prepare a new rule for review. Required text (complete instructions). Optional name and accounts (array of IDs from list_accounts). User chooses model and confirms.", true,
                Fn("create_automation_rule", "Prepare a new automation for user review.", new
                {
                    text = Prop("string", "Complete instructions including timing and exceptions"),
                    name = Prop("string", "Short title"),
                    accounts = Prop("array", "Selected mailbox IDs", new { type = "string" })
                }, ["text"])),
            new("set_automation_enabled", "Offer a one-click chat button to enable or pause a saved rule. Required id, version and enabled (boolean). The user clicks to apply.", true,
                Fn("set_automation_enabled", "Request an enable or pause action in chat.", new
                {
                    id = Prop("string", "Rule set ID"),
                    version = Prop("integer", "Current rule version"),
                    enabled = Prop("boolean", "True to enable, false to pause")
                }, ["id", "version", "enabled"])),
            new("edit_automation_rule", "Propose edits for review. Required: id, version from get_automation_rule. Optional: text (complete replacement instructions), name, accounts (array of account IDs), effort, connectionId and familyId. Omitted fields stay unchanged. Never saves or activates.", true,
                Fn("edit_automation_rule", "Prepare changes in the Automation editor for user confirmation.", new
                {
                    id = Prop("string", "Rule set ID"),
                    version = Prop("integer", "Current rule version"),
                    text = Prop("string", "Full revised instructions including unchanged conditions"),
                    name = Prop("string", "Revised rule name"),
                    accounts = Prop("array", "Full list of mailbox IDs", new { type = "string" }),
                    connectionId = Prop("string", "Provider connection ID"),
                    familyId = Prop("string", "Model family ID"),
                    effort = Prop("string", "Reasoning effort")
                }, ["id", "version"])),
            new("list_accounts", "List configured mail accounts available to this session.", false,
                Fn("list_accounts", "List configured mail accounts.", new { })),
            new("list_folders", "List available folders for an account (excluding Trash/Deleted).", false,
                Fn("list_folders", "List folders for an account.", new { account = Prop("string", "Account ID or email (optional).") })),
            new("get_selection", "Inspect the currently selected messages, active folder, and search filter captured when the user sent this prompt.", false,
                Fn("get_selection", "Get current UI selection and view context.", new { })),
            new("search_contacts", "Search contacts from message headers.", false,
                Fn("search_contacts", "Search contacts by name or email.", new { query = Prop("string", "Search query."), account = Prop("string", "Account ID or email (optional).") }, ["query"])),
            new("search_mail", "Search local cached emails with optional folder, query, unread filter, and pagination.", false,
                Fn("search_mail", "Search cached emails.", new
                {
                    query = Prop("string", "Search keywords (optional)."),
                    account = Prop("string", "Account ID or email (optional; omit for active account or pass 'all')."),
                    folder = Prop("string", "Folder name (optional)."),
                    unread = Prop("boolean", "Filter unread only (optional)."),
                    sort = Prop("string", "Sort order: 'By date', 'Oldest first', or 'By sender'."),
                    offset = Prop("integer", "Pagination offset (default 0)."),
                    limit = Prop("integer", "Max messages to return (1-50, default 20).")
                })),
            new("read_mail", "Read a message's full headers, body, and attachment metadata.", false,
                Fn("read_mail", "Read full message content.", new { id = Prop("string", "Message ID.") }, ["id"])),
            new("read_thread", "Find related messages in the same conversation thread.", false,
                Fn("read_thread", "Read related messages in a thread.", new { id = Prop("string", "Message ID.") }, ["id"])),
            new("list_attachments", "List attachment metadata for a message.", false,
                Fn("list_attachments", "List attachments on a message.", new { id = Prop("string", "Message ID.") }, ["id"])),
            new("read_attachment", "Extract text content from supported attachments (or stage binary attachments into the isolated workspace when Docker is ready).", false,
                Fn("read_attachment", "Read or stage an attachment.", new
                {
                    id = Prop("string", "Message ID."),
                    index = Prop("integer", "Attachment index (0-based)."),
                    stage = Prop("boolean", "If true and execution workspace is available, copy into /workspace/input/.")
                }, ["id", "index"])),

            new("create_folder", "Create a new custom mail folder.", true,
                Fn("create_folder", "Create a custom folder.", new
                {
                    name = Prop("string", "Folder name."),
                    account = Prop("string", "Account ID or email (optional).")
                }, ["name"])),
            new("move_mail", "Move one or more messages to an allowed folder. Trash, Deleted, Junk, Spam, and Drafts are blocked.", true,
                Fn("move_mail", "Move messages to an allowed folder.", new
                {
                    ids = Prop("array", "Message IDs to move (max 100).", new { type = "string" }),
                    folder = Prop("string", "Destination folder name.")
                }, ["ids", "folder"])),
            new("archive_mail", "Archive one or more messages.", true,
                Fn("archive_mail", "Archive messages.", new { ids = Prop("array", "Message IDs (max 100).", new { type = "string" }) }, ["ids"])),
            new("mark_read", "Mark one or more messages read or unread.", true,
                Fn("mark_read", "Mark messages read or unread.", new
                {
                    ids = Prop("array", "Message IDs (max 100).", new { type = "string" }),
                    read = Prop("boolean", "True for read, false for unread.")
                }, ["ids", "read"])),
            new("flag_mail", "Flag or unflag one or more messages.", true,
                Fn("flag_mail", "Flag or unflag messages.", new
                {
                    ids = Prop("array", "Message IDs (max 100).", new { type = "string" }),
                    flagged = Prop("boolean", "True to flag, false to unflag.")
                }, ["ids", "flagged"])),

            new("compose_draft", "Create a new unsent draft. Never sends email.", true,
                Fn("compose_draft", "Create an unsent draft.", new
                {
                    account = Prop("string", "Account ID or email (optional)."),
                    to = Prop("array", "Recipient email addresses.", new { type = "string" }),
                    cc = Prop("array", "Cc email addresses.", new { type = "string" }),
                    bcc = Prop("array", "Bcc email addresses.", new { type = "string" }),
                    subject = Prop("string", "Email subject."),
                    body = Prop("string", "Plain text body."),
                    bodyHtml = Prop("string", "Optional HTML body fragment.")
                }, ["subject"])),
            new("reply_draft", "Create a threaded unsent reply draft to a message.", true,
                Fn("reply_draft", "Create an unsent reply draft.", new
                {
                    messageId = Prop("string", "Original message ID to reply to."),
                    body = Prop("string", "Reply plain text body."),
                    bodyHtml = Prop("string", "Optional HTML body fragment."),
                    subject = Prop("string", "Optional override subject.")
                }, ["messageId"])),
            new("reply_all_draft", "Create a threaded unsent reply-all draft to a message.", true,
                Fn("reply_all_draft", "Create an unsent reply-all draft.", new
                {
                    messageId = Prop("string", "Original message ID to reply all to."),
                    body = Prop("string", "Reply plain text body."),
                    bodyHtml = Prop("string", "Optional HTML body fragment."),
                    subject = Prop("string", "Optional override subject.")
                }, ["messageId"])),
            new("forward_draft", "Create an unsent forward draft for a message.", true,
                Fn("forward_draft", "Create an unsent forward draft.", new
                {
                    messageId = Prop("string", "Original message ID to forward."),
                    to = Prop("array", "Recipient email addresses.", new { type = "string" }),
                    cc = Prop("array", "Cc email addresses.", new { type = "string" }),
                    body = Prop("string", "Optional intro note."),
                    bodyHtml = Prop("string", "Optional HTML intro note.")
                }, ["messageId"])),
            new("update_draft", "Update an existing unsent draft by ID using optimistic concurrency.", true,
                Fn("update_draft", "Update an existing unsent draft.", new
                {
                    draftId = Prop("string", "Draft ID."),
                    expectedRevision = Prop("integer", "Expected draft revision to prevent overwriting concurrent edits (optional)."),
                    to = Prop("array", "Updated To addresses (optional).", new { type = "string" }),
                    cc = Prop("array", "Updated Cc addresses (optional).", new { type = "string" }),
                    bcc = Prop("array", "Updated Bcc addresses (optional).", new { type = "string" }),
                    subject = Prop("string", "Updated subject (optional)."),
                    body = Prop("string", "Updated plain text body (optional)."),
                    bodyHtml = Prop("string", "Updated HTML body fragment (optional).")
                }, ["draftId"])),
            new("attach_file", "Attach an exported conversation file or task workspace file to an unsent draft.", true,
                Fn("attach_file", "Attach a generated file to a draft.", new
                {
                    draftId = Prop("string", "Draft ID."),
                    fileId = Prop("string", "Exported file ID (from export_file)."),
                    path = Prop("string", "Workspace file path (optional alternative to fileId).")
                }, ["draftId"])),
            new("open_draft", "Open an unsent draft in LiteMail's composer window for user review.", false,
                Fn("open_draft", "Open a draft in the composer.", new { draftId = Prop("string", "Draft ID.") }, ["draftId"])),

            new("web_search", "Search public web information. Never include private mail data, addresses, or tokens.", false,
                Fn("web_search", "Search public web information.", new { query = Prop("string", "Public search query.") }, ["query"])),
            new("fetch_page", "Fetch and read text from a public HTTP(S) webpage. Local and private addresses are blocked.", false,
                Fn("fetch_page", "Read text from a public webpage.", new { url = Prop("string", "Public http:// or https:// URL.") }, ["url"])),

            new("show_mail", "Display a message in LiteMail's reading pane.", false,
                Fn("show_mail", "Show a message in the reading pane.", new { id = Prop("string", "Message ID.") }, ["id"])),
            new("show_results", "Show matching messages in the message list.", false,
                Fn("show_results", "Display search results in the message list.", new
                {
                    query = Prop("string", "Search query to display."),
                    account = Prop("string", "Account ID or email (optional)."),
                    folder = Prop("string", "Folder name (optional).")
                })),
            new("open_folder", "Navigate LiteMail's main view to a folder.", false,
                Fn("open_folder", "Open a mail folder.", new
                {
                    folder = Prop("string", "Folder name."),
                    account = Prop("string", "Account ID or email (optional).")
                }, ["folder"])),

            new("list_files", "List files in the current task workspace and exported conversation files.", false,
                Fn("list_files", "List workspace and exported files.", new { })),
            new("read_file", "Read a file from the task workspace.", false,
                Fn("read_file", "Read a workspace file.", new { path = Prop("string", "Relative path inside workspace.") }, ["path"])),
            new("write_file", "Write a text file into the task workspace (e.g. report.csv, summary.md, report.html).", true,
                Fn("write_file", "Write a file into the task workspace.", new
                {
                    path = Prop("string", "Relative path (e.g. output/report.csv)."),
                    content = Prop("string", "UTF-8 file content.")
                }, ["path", "content"])),
            new("export_file", "Export a file from the task workspace into persistent downloadable output storage for the user and drafts.", true,
                Fn("export_file", "Export a workspace file for download or draft attachment.", new
                {
                    path = Prop("string", "Relative workspace file path."),
                    name = Prop("string", "Optional download filename.")
                }, ["path"]))
        };

        if (dockerUsable)
        {
            list.Add(new("python", "Execute Python code inside the isolated disposable Docker container for this task (no network, /workspace with input/, work/, output/).", true,
                Fn("python", "Run Python inside the isolated task container.", new { code = Prop("string", "Python 3 source code to run.") }, ["code"])));
            list.Add(new("shell", "Execute a Bash command inside the isolated disposable Docker container for this task (no network, /workspace).", true,
                Fn("shell", "Run Bash inside the isolated task container.", new { command = Prop("string", "Bash command line to run.") }, ["command"])));
        }

        return list.ToArray();
    }

    public bool IsMutating(string name) =>
        ListTools(dockerUsable: true).FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Mutating ?? false;

    public async Task<ToolOutcome> ExecuteAsync(string name, JsonElement args, RunContext ctx, CancellationToken ct)
    {
        if (IsForbiddenTool(name))
            return new(false, $"Blocked forbidden action: {name}",
                new { error = $"Action '{name}' is permanently disabled for AI Assist. LiteMail AI Assist cannot send, schedule, delete, discard, purge, or remove folders." },
                "Forbidden action");

        var tool = name.Trim().ToLowerInvariant();
        try
        {
            return tool switch
            {
                "list_automation_rules" or "get_automation_rule" or "edit_automation_rule" or
                "create_automation_rule" or "set_automation_enabled" => automation.ChatTool(tool, args),
                "list_accounts" => ListAccounts(),
                "list_folders" => ListFolders(args, ctx),
                "get_selection" => GetSelection(ctx),
                "search_contacts" => SearchContacts(args, ctx),
                "search_mail" => SearchMail(args, ctx),
                "read_mail" => await ReadMailAsync(args, ctx, ct),
                "read_thread" => ReadThread(args, ctx),
                "list_attachments" => ListAttachments(args),
                "read_attachment" => await ReadAttachmentAsync(args, ctx, ct),
                "create_folder" => await CreateFolderAsync(args, ctx, ct),
                "move_mail" => await MoveMailAsync(args, ctx, ct),
                "archive_mail" => await ArchiveMailAsync(args, ctx, ct),
                "mark_read" => await MarkReadAsync(args, ctx, ct),
                "flag_mail" => await FlagMailAsync(args, ctx, ct),
                "compose_draft" => ComposeDraft(args, ctx),
                "reply_draft" => await ReplyDraftAsync(args, ctx, replyAll: false, forward: false, ct),
                "reply_all_draft" => await ReplyDraftAsync(args, ctx, replyAll: true, forward: false, ct),
                "forward_draft" => await ReplyDraftAsync(args, ctx, replyAll: false, forward: true, ct),
                "update_draft" => UpdateDraft(args, ctx),
                "attach_file" => await AttachFileAsync(args, ctx, ct),
                "open_draft" => OpenDraft(args, ctx),
                "web_search" => await WebSearchAsync(args, ct),
                "fetch_page" => await FetchPageAsync(args, ct),
                "show_mail" => ShowMail(args, ctx),
                "show_results" => ShowResults(args, ctx),
                "open_folder" => OpenFolder(args, ctx),
                "list_files" => await ListFilesAsync(ctx, ct),
                "read_file" => await ReadFileAsync(args, ctx, ct),
                "write_file" => await WriteFileAsync(args, ctx, ct),
                "export_file" => await ExportFileAsync(args, ctx, ct),
                "python" => await RunPythonAsync(args, ctx, ct),
                "shell" => await RunShellAsync(args, ctx, ct),
                _ => new(false, $"Unknown tool: {name}", new { error = $"Unknown tool '{name}'. Use only tools listed in your tool definitions." }, "Unknown tool")
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new(false, $"{name} failed", new { error = ex.Message }, ex.Message);
        }
    }

    ToolOutcome ListAccounts()
    {
        var accounts = mailbox.AgentAccounts().Select(a => new { id = a.Id, email = a.Email, name = a.Name, provider = a.Provider }).ToArray();
        return new(true, $"Listed {accounts.Length} account(s)", new { accounts });
    }

    ToolOutcome ListFolders(JsonElement args, RunContext ctx)
    {
        var accountId = AiMailTools.ResolveAccountId(mailbox, AiMailTools.Str(args, "account"), ctx.DefaultAccountId);
        if (string.IsNullOrEmpty(accountId)) return new(false, "No account found", new { error = "No active account available." }, "No account");
        var folders = mailbox.AgentFolders(accountId);
        return new(true, $"Listed {folders.Length} folders", new { account = accountId, folders });
    }

    ToolOutcome GetSelection(RunContext ctx)
    {
        var messages = ctx.SelectedIds.Select(id => mailbox.AgentPeekMessage(id)).Where(m => m != null).Select(m => AiMailTools.SummarizeMail(m!)).ToArray();
        return new(true, $"Context: {messages.Length} selected", new
        {
            account = ctx.DefaultAccountId,
            folder = ctx.CurrentFolder,
            searchQuery = ctx.SearchQuery,
            unreadOnly = ctx.UnreadOnly,
            sort = ctx.Sort,
            selected = messages
        });
    }

    ToolOutcome SearchContacts(JsonElement args, RunContext ctx)
    {
        var query = AiMailTools.Str(args, "query") ?? "";
        var accountId = AiMailTools.Str(args, "account") is "all" ? null : AiMailTools.ResolveAccountId(mailbox, AiMailTools.Str(args, "account"), ctx.DefaultAccountId);
        var words = query.ToLowerInvariant().Split([' ', '\t', ',', ';', '.'], StringSplitOptions.RemoveEmptyEntries);
        var directory = mailbox.AgentContacts(string.IsNullOrEmpty(accountId) ? null : accountId);
        var matches = directory
            .Select(kv =>
            {
                var hay = (kv.Key + " " + kv.Value).ToLowerInvariant();
                var score = words.Length == 0 ? 1 : words.Count(w => hay.Contains(w));
                return new { email = kv.Key, name = kv.Value, score };
            })
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .Take(15)
            .Select(x => new { x.email, x.name })
            .ToArray();
        return new(true, $"Found {matches.Length} contact(s)", new { matches });
    }

    ToolOutcome SearchMail(JsonElement args, RunContext ctx)
    {
        var explicitAccount = AiMailTools.Str(args, "account");
        var accountId = explicitAccount?.Equals("all", StringComparison.OrdinalIgnoreCase) == true
            ? null
            : AiMailTools.ResolveAccountId(mailbox, explicitAccount, ctx.DefaultAccountId);
        var folder = AiMailTools.Str(args, "folder");
        var query = AiMailTools.Str(args, "query");
        var unread = AiMailTools.Bool(args, "unread");
        var sort = AiMailTools.Str(args, "sort");
        var offset = AiMailTools.Int(args, "offset") ?? 0;
        var limit = Math.Clamp(AiMailTools.Int(args, "limit") ?? 20, 1, 50);

        if (folder != null && folder.Equals("Trash", StringComparison.OrdinalIgnoreCase))
            return new(false, "Trash folder excluded", new { error = "Trash is excluded from AI Assist searches." }, "Blocked");

        var (messages, more) = mailbox.AgentSearch(accountId, folder, query, unread, sort, offset, limit);
        var rows = messages.Select(AiMailTools.SummarizeMail).ToArray();
        return new(true, $"Found {rows.Length} message(s){(more ? "+" : "")}", new
        {
            count = rows.Length,
            more,
            nextOffset = more ? offset + rows.Length : (int?)null,
            messages = rows
        });
    }

    async Task<ToolOutcome> ReadMailAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        var id = AiMailTools.Str(args, "id");
        if (string.IsNullOrEmpty(id)) return new(false, "Missing message id", new { error = "Provide message id." }, "Missing id");
        var mail = await mailbox.AgentReadMessage(id, ct);
        if (mail == null) return new(false, "Message not found", new { error = "Message not found." }, "Not found");
        if (mail.Folder.Equals("Trash", StringComparison.OrdinalIgnoreCase))
            return new(false, "Message in Trash", new { error = "Messages in Trash cannot be accessed by AI Assist." }, "Blocked");

        ctx.AddRef(new("mail", mail.Id, string.IsNullOrWhiteSpace(mail.Subject) ? "(No subject)" : mail.Subject, mail.Account, mail.Folder));
        var body = AiMailTools.CleanBody(mail);
        var truncated = body.Length > 20000;
        return new(true, $"Read: {mail.Subject}", new
        {
            id = mail.Id,
            account = mail.Account,
            folder = mail.Folder,
            name = mail.Name,
            from = mail.From,
            to = mail.To,
            cc = mail.Cc,
            bcc = mail.Folder == "Sent" || mail.Folder == "Drafts" ? mail.Bcc : "",
            subject = mail.Subject,
            date = DateTimeOffset.FromUnixTimeMilliseconds(mail.Date).ToString("O"),
            unread = mail.Unread,
            flagged = mail.Flagged,
            messageId = mail.MessageId,
            references = mail.References,
            body = truncated ? body[..20000] + "…" : body,
            truncated,
            attachments = mail.Files.Select((f, i) => new { index = i, name = f.Name, type = f.Type, size = f.Size }).ToArray()
        });
    }

    ToolOutcome ReadThread(JsonElement args, RunContext ctx)
    {
        var id = AiMailTools.Str(args, "id");
        if (string.IsNullOrEmpty(id)) return new(false, "Missing message id", new { error = "Provide message id." }, "Missing id");
        var mail = mailbox.AgentPeekMessage(id);
        if (mail == null) return new(false, "Message not found", new { error = "Message not found." }, "Not found");
        var normalized = System.Text.RegularExpressions.Regex.Replace(mail.Subject ?? "", @"^(?:(?:re|fwd|fw)\s*:\s*)+", "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
            return new(true, "Thread has 1 message", new { messages = new[] { AiMailTools.SummarizeMail(mail) } });
        var (matches, _) = mailbox.AgentSearch(mail.Account, null, normalized, null, "Oldest first", 0, 50);
        var thread = matches.Where(m =>
        {
            var subj = System.Text.RegularExpressions.Regex.Replace(m.Subject ?? "", @"^(?:(?:re|fwd|fw)\s*:\s*)+", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
            return m.Id == mail.Id ||
                   subj.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
                   (!string.IsNullOrEmpty(mail.MessageId) && (m.References?.Contains(mail.MessageId) == true)) ||
                   (!string.IsNullOrEmpty(m.MessageId) && (mail.References?.Contains(m.MessageId) == true));
        }).Select(AiMailTools.SummarizeMail).ToArray();
        return new(true, $"Found {thread.Length} message(s) in thread", new { subject = normalized, messages = thread });
    }

    ToolOutcome ListAttachments(JsonElement args)
    {
        var id = AiMailTools.Str(args, "id");
        if (string.IsNullOrEmpty(id)) return new(false, "Missing message id", new { error = "Provide message id." }, "Missing id");
        var mail = mailbox.AgentPeekMessage(id);
        if (mail == null) return new(false, "Message not found", new { error = "Message not found." }, "Not found");
        var attachments = mail.Files.Select((f, i) => new { index = i, name = f.Name, type = f.Type, size = f.Size }).ToArray();
        return new(true, $"{attachments.Length} attachment(s)", new { id, attachments });
    }

    async Task<ToolOutcome> ReadAttachmentAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        var id = AiMailTools.Str(args, "id");
        var index = AiMailTools.Int(args, "index") ?? -1;
        var stage = AiMailTools.Bool(args, "stage") == true;
        if (string.IsNullOrEmpty(id) || index < 0)
            return new(false, "Invalid attachment reference", new { error = "Provide message id and non-negative index." }, "Invalid args");
        var (part, bytes, error) = await mailbox.AgentReadAttachment(id, index, ct);
        if (part == null || bytes == null)
            return new(false, "Attachment unavailable", new { error = error ?? "Attachment not found." }, error);

        string? stagedPath = null;
        if (stage && ctx.AllowAttachments)
        {
            var safe = AiConversations.SanitizeFileName(part.Name);
            stagedPath = "input/" + safe;
            if (ctx.DockerUsable)
            {
                var (ok, wErr) = await execution.WriteWorkspaceFileAsync(ctx.RunId, stagedPath, bytes, ct);
                if (!ok) stagedPath = null;
            }
            else if (bytes.LongLength <= 2 * 1024 * 1024)
            {
                ctx.MemoryFiles[stagedPath] = bytes;
            }
            else stagedPath = null;
        }
        var preview = AiMailTools.ExtractTextPreview(part.Name, part.Type, bytes);
        return new(true, $"Read attachment: {part.Name}", new { stagedPath, attachment = preview });
    }

    async Task<ToolOutcome> CreateFolderAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        var name = AiMailTools.Str(args, "name");
        if (string.IsNullOrWhiteSpace(name)) return new(false, "Missing folder name", new { error = "Provide folder name." }, "Missing name");
        var accountId = AiMailTools.ResolveAccountId(mailbox, AiMailTools.Str(args, "account"), ctx.DefaultAccountId);
        if (string.IsNullOrEmpty(accountId)) return new(false, "No account found", new { error = "No active account." }, "No account");
        var (ok, err) = await mailbox.AgentCreateFolder(accountId, name, ct);
        return ok
            ? new(true, $"Created folder '{name}'", new { ok = true, account = accountId, folder = name })
            : new(false, $"Could not create folder '{name}'", new { error = err }, err);
    }

    async Task<ToolOutcome> MoveMailAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        var ids = AiMailTools.StrArray(args, "ids");
        var folder = AiMailTools.Str(args, "folder");
        if (ids.Length == 0 || string.IsNullOrWhiteSpace(folder))
            return new(false, "Invalid move arguments", new { error = "Provide ids and destination folder." }, "Invalid args");
        if (ids.Length > 100) ids = ids[..100];

        var results = new List<object>();
        int moved = 0, failed = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var mail = mailbox.AgentPeekMessage(id);
            var account = mail != null ? mailbox.AgentAccount(mail.Account) : null;
            if (account != null && Imap.IsProtectedDestination(folder, account))
            {
                failed++;
                results.Add(new { id, ok = false, error = "Blocked: AI Assist cannot move messages to Trash, Deleted, Junk, Spam or Drafts." });
                continue;
            }
            var (ok, err) = await mailbox.AgentUpdateMessage(id, null, null, folder, ct);
            if (ok) moved++;
            else failed++;
            results.Add(new { id, ok, error = err });
        }
        if (moved > 0) ctx.EmitUiAction(new { kind = "refresh" });
        return new(moved > 0 || failed == 0, $"Moved {moved} of {ids.Length} message(s) to {folder}",
            new { folder, moved, failed, results }, failed > 0 && moved == 0 ? "All moves failed" : null);
    }

    async Task<ToolOutcome> ArchiveMailAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        var ids = AiMailTools.StrArray(args, "ids");
        if (ids.Length == 0) return new(false, "No messages specified", new { error = "Provide ids." }, "Missing ids");
        if (ids.Length > 100) ids = ids[..100];
        var results = new List<object>();
        int archived = 0, failed = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var (ok, err) = await mailbox.AgentUpdateMessage(id, null, null, "Archive", ct);
            if (ok) archived++;
            else failed++;
            results.Add(new { id, ok, error = err });
        }
        if (archived > 0) ctx.EmitUiAction(new { kind = "refresh" });
        return new(archived > 0 || failed == 0, $"Archived {archived} of {ids.Length} message(s)",
            new { archived, failed, results });
    }

    async Task<ToolOutcome> MarkReadAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        var ids = AiMailTools.StrArray(args, "ids");
        var read = AiMailTools.Bool(args, "read");
        if (ids.Length == 0 || read == null) return new(false, "Invalid mark_read args", new { error = "Provide ids and read boolean." }, "Invalid args");
        if (ids.Length > 100) ids = ids[..100];
        var results = new List<object>();
        int updated = 0, failed = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var (ok, err) = await mailbox.AgentUpdateMessage(id, unread: !read.Value, flagged: null, folder: null, ct);
            if (ok) updated++;
            else failed++;
            results.Add(new { id, ok, error = err });
        }
        if (updated > 0) ctx.EmitUiAction(new { kind = "refresh" });
        return new(updated > 0, $"Marked {updated} message(s) as {(read.Value ? "read" : "unread")}",
            new { updated, failed, results });
    }

    async Task<ToolOutcome> FlagMailAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        var ids = AiMailTools.StrArray(args, "ids");
        var flagged = AiMailTools.Bool(args, "flagged");
        if (ids.Length == 0 || flagged == null) return new(false, "Invalid flag_mail args", new { error = "Provide ids and flagged boolean." }, "Invalid args");
        if (ids.Length > 100) ids = ids[..100];
        var results = new List<object>();
        int updated = 0, failed = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var (ok, err) = await mailbox.AgentUpdateMessage(id, unread: null, flagged: flagged.Value, folder: null, ct);
            if (ok) updated++;
            else failed++;
            results.Add(new { id, ok, error = err });
        }
        if (updated > 0) ctx.EmitUiAction(new { kind = "refresh" });
        return new(updated > 0, $"{(flagged.Value ? "Flagged" : "Unflagged")} {updated} message(s)",
            new { updated, failed, results });
    }

    ToolOutcome ComposeDraft(JsonElement args, RunContext ctx)
    {
        var accountId = AiMailTools.ResolveAccountId(mailbox, AiMailTools.Str(args, "account"), ctx.DefaultAccountId);
        if (string.IsNullOrEmpty(accountId)) return new(false, "No account found", new { error = "No active account." }, "No account");
        var draftId = Guid.NewGuid();
        var to = AiMailTools.FormatDraftAddresses(AiMailTools.StrArray(args, "to"));
        var cc = AiMailTools.FormatDraftAddresses(AiMailTools.StrArray(args, "cc"));
        var bcc = AiMailTools.FormatDraftAddresses(AiMailTools.StrArray(args, "bcc"));
        var subject = AiMailTools.Str(args, "subject") ?? "";
        var body = AiMailTools.Str(args, "body") ?? "";
        var html = AiMailTools.Str(args, "bodyHtml");
        var input = new Outgoing.DraftSaveInput(accountId, null, to, cc, bcc, subject, body, html, null, 0, []);
        var (ok, err, mail, _) = mailbox.AgentSaveDraft(draftId, input);
        if (!ok || mail == null) return new(false, "Failed to save draft", new { error = err }, err);
        ctx.TrackDraftId(mail.Id);
        ctx.AddRef(new("draft", mail.Id, string.IsNullOrWhiteSpace(mail.Subject) ? "New draft" : mail.Subject, mail.Account, "Drafts"));
        ctx.EmitUiAction(new { kind = "refresh" });
        return new(true, $"Created unsent draft: {mail.Subject}", new
        {
            draftId = mail.Id,
            revision = mail.Revision,
            state = "draft",
            account = mail.Account,
            to = mail.To,
            cc = mail.Cc,
            bcc = mail.Bcc,
            subject = mail.Subject
        });
    }

    async Task<ToolOutcome> ReplyDraftAsync(JsonElement args, RunContext ctx, bool replyAll, bool forward, CancellationToken ct)
    {
        var messageId = AiMailTools.Str(args, "messageId");
        if (string.IsNullOrEmpty(messageId)) return new(false, "Missing messageId", new { error = "Provide messageId." }, "Missing id");
        var original = await mailbox.AgentReadMessage(messageId, ct);
        if (original == null) return new(false, "Message not found", new { error = "Original message not found." }, "Not found");
        var account = mailbox.AgentAccount(original.Account);
        if (account == null) return new(false, "Account unavailable", new { error = "Account unavailable." }, "No account");

        var selfEmails = new HashSet<string>(
            mailbox.AgentIdentities(account).Select(i => i.Email).Append(account.Email),
            StringComparer.OrdinalIgnoreCase);

        string to, cc = "";
        if (forward)
        {
            to = AiMailTools.FormatDraftAddresses(AiMailTools.StrArray(args, "to"));
            cc = AiMailTools.FormatDraftAddresses(AiMailTools.StrArray(args, "cc"));
        }
        else
        {
            var isOutgoing = original.Folder is "Sent" or "Drafts";
            var replyTarget = isOutgoing ? original.To : (!string.IsNullOrWhiteSpace(original.ReplyTo) ? original.ReplyTo : original.From);
            to = string.Join(", ", AiMailTools.SplitEmails(replyTarget));
            if (replyAll)
            {
                var toSet = new HashSet<string>(AiMailTools.SplitEmails(to), StringComparer.OrdinalIgnoreCase);
                var others = AiMailTools.SplitEmails(original.To + ", " + original.Cc)
                    .Where(e => !selfEmails.Contains(e) && !toSet.Contains(e));
                cc = string.Join(", ", others);
            }
        }

        var subject = AiMailTools.Str(args, "subject") ?? AiMailTools.BuildReplySubject(original.Subject, forward);
        var body = AiMailTools.Str(args, "body") ?? "";
        var html = AiMailTools.Str(args, "bodyHtml");
        var quote = AiMailTools.BuildQuote(original);
        var draftId = Guid.NewGuid();
        var input = new Outgoing.DraftSaveInput(account.Id, null, to, cc, "", subject, body, html, quote, 0, []);
        var (ok, err, mail, _) = mailbox.AgentSaveDraft(draftId, input);
        if (!ok || mail == null) return new(false, "Failed to save draft", new { error = err }, err);
        ctx.TrackDraftId(mail.Id);
        var label = forward ? "Forward draft" : replyAll ? "Reply-all draft" : "Reply draft";
        ctx.AddRef(new("draft", mail.Id, mail.Subject, mail.Account, "Drafts"));
        ctx.EmitUiAction(new { kind = "refresh" });
        return new(true, $"Created {label}: {mail.Subject}", new
        {
            draftId = mail.Id,
            revision = mail.Revision,
            state = "draft",
            account = mail.Account,
            to = mail.To,
            cc = mail.Cc,
            subject = mail.Subject,
            inReplyTo = forward ? null : original.MessageId
        });
    }

    ToolOutcome UpdateDraft(JsonElement args, RunContext ctx)
    {
        var draftIdStr = AiMailTools.Str(args, "draftId");
        if (!Guid.TryParse(draftIdStr, out var draftId))
            return new(false, "Invalid draftId", new { error = "Provide a valid draftId GUID." }, "Invalid draftId");
        var (rev, state, existing) = mailbox.AgentGetDraft(draftId.ToString());
        if (state != "draft" || existing == null)
            return new(false, "Draft unavailable", new { error = "Draft does not exist or is no longer editable." }, "Not editable");

        var expectedRev = AiMailTools.Int(args, "expectedRevision");
        if (expectedRev.HasValue && expectedRev.Value != rev)
            return new(false, "Draft revision conflict", new { error = $"Draft was modified externally (current revision {rev}, expected {expectedRev.Value}). Reload before updating.", currentRevision = rev }, "Conflict");

        var to = args.TryGetProperty("to", out _) ? AiMailTools.FormatDraftAddresses(AiMailTools.StrArray(args, "to")) : existing.To;
        var cc = args.TryGetProperty("cc", out _) ? AiMailTools.FormatDraftAddresses(AiMailTools.StrArray(args, "cc")) : existing.Cc;
        var bcc = args.TryGetProperty("bcc", out _) ? AiMailTools.FormatDraftAddresses(AiMailTools.StrArray(args, "bcc")) : existing.Bcc;
        var subject = AiMailTools.Str(args, "subject") ?? existing.Subject;
        var body = args.TryGetProperty("body", out var bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString()! : (existing.Body ?? "");
        var html = args.TryGetProperty("bodyHtml", out var hEl) && hEl.ValueKind == JsonValueKind.String ? hEl.GetString() : (args.TryGetProperty("body", out _) ? null : existing.Html);
        var files = mailbox.AgentGetDraftFiles(draftId.ToString(), existing);

        var input = new Outgoing.DraftSaveInput(existing.Account, existing.Identity, to, cc, bcc, subject, body, html, existing.Quote, rev, files);
        var (ok, err, mail, _) = mailbox.AgentSaveDraft(draftId, input);
        if (!ok || mail == null) return new(false, "Failed to update draft", new { error = err }, err);
        ctx.TrackDraftId(mail.Id);
        ctx.AddRef(new("draft", mail.Id, mail.Subject, mail.Account, "Drafts"));
        ctx.EmitUiAction(new { kind = "refresh" });
        return new(true, $"Updated draft: {mail.Subject}", new
        {
            draftId = mail.Id,
            revision = mail.Revision,
            state = "draft",
            to = mail.To,
            cc = mail.Cc,
            bcc = mail.Bcc,
            subject = mail.Subject,
            attachments = mail.Files.Select(f => f.Name).ToArray()
        });
    }

    async Task<ToolOutcome> AttachFileAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        var draftIdStr = AiMailTools.Str(args, "draftId");
        if (!Guid.TryParse(draftIdStr, out var draftId))
            return new(false, "Invalid draftId", new { error = "Provide a valid draftId GUID." }, "Invalid draftId");
        var (rev, state, existing) = mailbox.AgentGetDraft(draftId.ToString());
        if (state != "draft" || existing == null)
            return new(false, "Draft unavailable", new { error = "Draft does not exist or is no longer editable." }, "Not editable");

        string? fileName = null;
        string? contentType = null;
        byte[]? fileBytes = null;

        var fileId = AiMailTools.Str(args, "fileId");
        var path = AiMailTools.Str(args, "path");
        if (!string.IsNullOrEmpty(fileId))
        {
            var found = conversations.ReadOutputFile(ctx.ConversationId, fileId);
            if (found == null) return new(false, "File not found", new { error = "Exported file not found." }, "Not found");
            fileName = found.Value.Meta.Name;
            contentType = found.Value.Meta.ContentType;
            fileBytes = found.Value.Bytes;
        }
        else if (!string.IsNullOrEmpty(path))
        {
            var read = await ReadWorkspaceBytesAsync(path, ctx, ct);
            if (!read.Ok || read.Bytes == null) return new(false, "Workspace file not found", new { error = read.Error }, read.Error);
            fileName = AiConversations.SanitizeFileName(path);
            contentType = AiConversations.GuessContentType(fileName);
            fileBytes = read.Bytes;
        }
        else return new(false, "Missing file reference", new { error = "Provide fileId or path." }, "Missing file");

        var currentFiles = mailbox.AgentGetDraftFiles(draftId.ToString(), existing).ToList();
        currentFiles.Add(new Outgoing.DraftFile(fileName, contentType, fileBytes));
        var input = new Outgoing.DraftSaveInput(existing.Account, existing.Identity, existing.To, existing.Cc, existing.Bcc,
            existing.Subject, existing.Body ?? "", existing.Html, existing.Quote, rev, currentFiles.ToArray());
        var (ok, err, mail, _) = mailbox.AgentSaveDraft(draftId, input);
        if (!ok || mail == null) return new(false, "Failed to attach file", new { error = err }, err);
        ctx.EmitUiAction(new { kind = "refresh" });
        return new(true, $"Attached {fileName} to draft", new
        {
            draftId = mail.Id,
            revision = mail.Revision,
            attached = fileName,
            attachments = mail.Files.Select(f => f.Name).ToArray()
        });
    }

    ToolOutcome OpenDraft(JsonElement args, RunContext ctx)
    {
        var draftId = AiMailTools.Str(args, "draftId");
        if (string.IsNullOrEmpty(draftId)) return new(false, "Missing draftId", new { error = "Provide draftId." }, "Missing draftId");
        var (rev, state, mail) = mailbox.AgentGetDraft(draftId);
        if (state != "draft" || mail == null)
            return new(false, "Draft not found", new { error = "Draft does not exist or is no longer editable." }, "Not found");
        ctx.AddRef(new("draft", mail.Id, string.IsNullOrWhiteSpace(mail.Subject) ? "Draft" : mail.Subject, mail.Account, "Drafts"));
        ctx.EmitUiAction(new { kind = "open_draft", draftId = mail.Id, account = mail.Account, revision = rev });
        return new(true, $"Opened draft: {mail.Subject}", new { opened = true, draftId = mail.Id });
    }

    async Task<ToolOutcome> WebSearchAsync(JsonElement args, CancellationToken ct)
    {
        var query = AiMailTools.Str(args, "query") ?? "";
        var emails = mailbox.AgentAccounts().Select(a => a.Email);
        var data = await AiWebTools.SearchAsync(query, emails, serviceToken, store, ct);
        return new(true, $"Web search: {query}", data);
    }

    async Task<ToolOutcome> FetchPageAsync(JsonElement args, CancellationToken ct)
    {
        var url = AiMailTools.Str(args, "url") ?? "";
        var data = await AiWebTools.FetchPageAsync(url, ct);
        var ok = !JsonSerializer.Serialize(data).Contains("\"error\":");
        return new(ok, ok ? $"Fetched {url}" : $"Blocked/failed {url}", data);
    }

    ToolOutcome ShowMail(JsonElement args, RunContext ctx)
    {
        var id = AiMailTools.Str(args, "id");
        if (string.IsNullOrEmpty(id)) return new(false, "Missing id", new { error = "Provide message id." }, "Missing id");
        var mail = mailbox.AgentPeekMessage(id);
        if (mail == null) return new(false, "Message not found", new { error = "Message not found." }, "Not found");
        ctx.AddRef(new("mail", mail.Id, mail.Subject, mail.Account, mail.Folder));
        ctx.EmitUiAction(new { kind = "show_mail", messageId = mail.Id, account = mail.Account, folder = mail.Folder });
        return new(true, $"Showing message: {mail.Subject}", new { shown = true, id = mail.Id });
    }

    ToolOutcome ShowResults(JsonElement args, RunContext ctx)
    {
        var query = AiMailTools.Str(args, "query") ?? "";
        var account = AiMailTools.Str(args, "account");
        var folder = AiMailTools.Str(args, "folder");
        ctx.EmitUiAction(new { kind = "show_results", query, account, folder });
        return new(true, $"Displayed results for '{query}'", new { shown = true, query, account, folder });
    }

    ToolOutcome OpenFolder(JsonElement args, RunContext ctx)
    {
        var folder = AiMailTools.Str(args, "folder");
        if (string.IsNullOrWhiteSpace(folder)) return new(false, "Missing folder", new { error = "Provide folder." }, "Missing folder");
        var accountId = AiMailTools.ResolveAccountId(mailbox, AiMailTools.Str(args, "account"), ctx.DefaultAccountId);
        ctx.EmitUiAction(new { kind = "open_folder", account = accountId, folder });
        return new(true, $"Opened folder {folder}", new { opened = true, account = accountId, folder });
    }

    async Task<ToolOutcome> ListFilesAsync(RunContext ctx, CancellationToken ct)
    {
        var exported = conversations.ListOutputFiles(ctx.ConversationId);
        string[] workspace = [];
        if (ctx.DockerUsable && execution.HasActiveSession(ctx.RunId))
        {
            var (ok, files, _) = await execution.ListWorkspaceFilesAsync(ctx.RunId, ct);
            if (ok) workspace = files;
        }
        else
        {
            workspace = ctx.MemoryFiles.Keys.OrderBy(k => k).ToArray();
        }
        return new(true, $"Listed {workspace.Length} workspace and {exported.Length} exported file(s)",
            new { workspace, exported });
    }

    async Task<(bool Ok, byte[]? Bytes, string? Error)> ReadWorkspaceBytesAsync(string relPath, RunContext ctx, CancellationToken ct)
    {
        if (!AiConversations.IsSafeRelativePath(relPath))
            return (false, null, "Invalid relative workspace path.");
        var normalized = relPath.Replace('\\', '/');
        if (ctx.DockerUsable && execution.HasActiveSession(ctx.RunId))
            return await execution.ReadWorkspaceFileAsync(ctx.RunId, normalized, AiConversations.MaxFileBytes, ct);
        if (ctx.MemoryFiles.TryGetValue(normalized, out var bytes))
            return (true, bytes, null);
        return (false, null, $"File '{normalized}' not found in workspace.");
    }

    async Task<ToolOutcome> ReadFileAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        var path = AiMailTools.Str(args, "path") ?? "";
        var (ok, bytes, err) = await ReadWorkspaceBytesAsync(path, ctx, ct);
        if (!ok || bytes == null) return new(false, "Read file failed", new { error = err }, err);
        var preview = AiMailTools.ExtractTextPreview(Path.GetFileName(path), AiConversations.GuessContentType(path), bytes);
        return new(true, $"Read file {path}", preview);
    }

    async Task<ToolOutcome> WriteFileAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        if (!ctx.AllowOutputs)
            return new(false, "File generation disabled", new { error = "File generation is disabled in execution settings." }, "Disabled");
        var path = AiMailTools.Str(args, "path") ?? "";
        var content = args.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString()! : "";
        if (!AiConversations.IsSafeRelativePath(path))
            return new(false, "Invalid file path", new { error = "Use a safe relative path (e.g. output/report.csv)." }, "Invalid path");
        var bytes = Encoding.UTF8.GetBytes(content);
        if (ctx.DockerUsable)
        {
            var (ok, err) = await execution.WriteWorkspaceFileAsync(ctx.RunId, path, bytes, ct);
            if (!ok) return new(false, "Write file failed", new { error = err }, err);
        }
        else
        {
            if (bytes.Length > 2 * 1024 * 1024) return new(false, "File too large", new { error = "File exceeds 2 MB in non-Docker workspace." }, "Too large");
            if (ctx.MemoryFiles.Count >= 20 && !ctx.MemoryFiles.ContainsKey(path.Replace('\\', '/')))
                return new(false, "Workspace file limit reached", new { error = "Maximum 20 files in non-Docker workspace." }, "Limit");
            ctx.MemoryFiles[path.Replace('\\', '/')] = bytes;
        }
        return new(true, $"Wrote {path} ({bytes.Length} bytes)", new { ok = true, path = path.Replace('\\', '/'), size = bytes.Length });
    }

    async Task<ToolOutcome> ExportFileAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        if (!ctx.AllowOutputs)
            return new(false, "File export disabled", new { error = "File generation is disabled in execution settings." }, "Disabled");
        var path = AiMailTools.Str(args, "path") ?? "";
        var name = AiMailTools.Str(args, "name") ?? Path.GetFileName(path);
        var (ok, bytes, err) = await ReadWorkspaceBytesAsync(path, ctx, ct);
        if (!ok || bytes == null) return new(false, "Export failed", new { error = err }, err);
        var meta = conversations.SaveOutputFile(ctx.ConversationId, name, bytes);
        ctx.AddFile(meta);
        ctx.AddRef(new("file", meta.Id, meta.Name));
        return new(true, $"Exported {meta.Name}", new { file = meta });
    }

    async Task<ToolOutcome> RunPythonAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        if (!ctx.DockerUsable)
            return new(false, "Python unavailable", new { error = "Isolated Docker runner is not ready. Enable it in AI Assist settings." }, "Unavailable");
        var code = args.TryGetProperty("code", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString()! : "";
        var res = await execution.ExecutePythonAsync(ctx.RunId, code, ct);
        return new(res.Ok, res.Ok ? "Ran Python" : (res.TimedOut ? "Python timed out" : $"Python exited {res.ExitCode}"),
            new { ok = res.Ok, exitCode = res.ExitCode, stdout = res.Stdout, stderr = res.Stderr, timedOut = res.TimedOut, truncated = res.Truncated, error = res.Error },
            res.Error);
    }

    async Task<ToolOutcome> RunShellAsync(JsonElement args, RunContext ctx, CancellationToken ct)
    {
        if (!ctx.DockerUsable)
            return new(false, "Shell unavailable", new { error = "Isolated Docker runner is not ready. Enable it in AI Assist settings." }, "Unavailable");
        var cmd = args.TryGetProperty("command", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString()! : "";
        var res = await execution.ExecuteShellAsync(ctx.RunId, cmd, ct);
        return new(res.Ok, res.Ok ? "Ran shell command" : (res.TimedOut ? "Shell timed out" : $"Shell exited {res.ExitCode}"),
            new { ok = res.Ok, exitCode = res.ExitCode, stdout = res.Stdout, stderr = res.Stderr, timedOut = res.TimedOut, truncated = res.Truncated, error = res.Error },
            res.Error);
    }
}
