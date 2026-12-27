using System.Collections.Concurrent;
using System.Text.Json;
using MailKit.Security;
using MimeKit;

sealed class Mailbox(Store store, Outgoing outgoing, string data, bool test) : BackgroundService
{
    readonly ConcurrentDictionary<string, string> status = new();
    readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new();
    readonly ConcurrentDictionary<string, DateTime> due = new();
    readonly ConcurrentDictionary<string, DateTime> fullDue = new();
    readonly ConcurrentDictionary<string, int> failures = new();
    readonly SemaphoreSlim wake = new(0, 1);
    readonly Lock editing = new();
    readonly ConcurrentDictionary<string, InboxCursor> inboxes = new();
    Action<Account, string, uint, uint[]>? automationArrivalSink;
    Action<string>? automationDisconnected;
    internal void SetAutomationHooks(Action<Account, string, uint, uint[]> arrivalSink, Action<string>? disconnected = null)
    {
        automationArrivalSink = arrivalSink;
        automationDisconnected = disconnected;
    }
    internal Func<int>? ActivityUnreadProvider { get; set; }
    record Arrival(long Count, string Sender, string Subject);
    volatile Arrival arrivals = new(0, "", "");
    SemaphoreSlim Gate(string id) => locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
    Account Active(string id) => store.Accounts().Single(a => a.Id == id && a.Enabled && a.Test == test);
    void Refresh(string? account = null)
    {
        if (account == null)
        {
            fullDue.Clear();
            due.Clear();
        }
        else
        {
            fullDue.TryRemove(account, out _);
            due.TryRemove(account, out _);
        }
        lock (editing) if (wake.CurrentCount == 0) wake.Release();
    }
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var active = new Dictionary<string, (Account Account, CancellationTokenSource Stop, Task Work)>();
        var nextCleanup = DateTime.MinValue;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (DateTime.UtcNow >= nextCleanup)
                {
                    outgoing.Cleanup();
                    nextCleanup = DateTime.UtcNow.AddMinutes(1);
                }
                foreach (var a in store.Accounts())
                {
                    if (active.TryGetValue(a.Id, out var current))
                    {
                        if (current.Account != a) current.Stop.Cancel();
                        if (!current.Work.IsCompleted) continue;
                        current.Stop.Dispose();
                        active.Remove(a.Id);
                    }
                    if (!a.Enabled || a.Test != test) continue;
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    active.Add(a.Id, (a, stop, RunAccount(a, stop.Token)));
                }
                await wake.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
        }
        finally
        {
            foreach (var item in active.Values) item.Stop.Cancel();
            await Task.WhenAll(active.Values.Select(x => x.Work));
            foreach (var item in active.Values) item.Stop.Dispose();
        }
    }

    async Task RunAccount(Account account, CancellationToken ct)
    {
        Task? watch = null;
        var retry = DateTime.MinValue;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (due.GetValueOrDefault(account.Id) <= DateTime.UtcNow)
                    await Poll(account, ct);
                if (status.GetValueOrDefault(account.Id) == "Synced" && watch?.IsCompleted != false && DateTime.UtcNow >= retry)
                {
                    retry = DateTime.UtcNow.AddSeconds(30);
                    watch = WatchInbox(account, ct);
                }
                await Task.Delay(750, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (watch != null && ct.IsCancellationRequested) await watch;
            lock (editing) if (wake.CurrentCount == 0) wake.Release();
        }
    }

    async Task WatchInbox(Account account, CancellationToken ct)
    {
        try { await new Imap(account).Watch(() => due.TryRemove(account.Id, out _), ct); }
        catch (Exception) { /* Polling continues when IDLE is unavailable. */ }
    }

    async Task Poll(Account a, CancellationToken ct)
    {
        var gate = Gate(a.Id);
        await gate.WaitAsync(ct);
        try
        {
            if (!store.Accounts().Contains(a)) return;
            status[a.Id] = "Syncing";
            due[a.Id] = DateTime.MaxValue;
            var deadline = fullDue.GetOrAdd(a.Id, DateTime.MinValue);
            var full = deadline <= DateTime.UtcNow;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var token = timeout.Token;
            Exception? submission = null;
            try { await outgoing.Deliver(a, token); }
            catch (Exception ex) { submission = ex; }
            var inbox = inboxes.GetOrAdd(a.Id, _ => new InboxCursor());
            await new Imap(a).Sync(
                batch =>
                {
                    store.Atomic(() => { foreach (var mail in batch) store.Save(mail); });
                    foreach (var mail in batch) inbox.Observe(mail);
                },
                (folder, epoch, uids) =>
                {
                    store.Reconcile(a.Id, folder, epoch, uids);
                    if (folder != "Inbox") return;
                    // Durable automation arrival capture runs separately from desktop notifications.
                    if (automationArrivalSink != null)
                    {
                        try { automationArrivalSink(a, folder, epoch, uids); }
                        catch (Exception ex) { Console.Error.WriteLine("Automation capture failed ({0})", ex.GetType().Name); }
                    }
                    var batch = inbox.Complete(epoch, uids);
                    if (batch.Count > 0)
                        lock (inboxes) arrivals = new(arrivals.Count + batch.Count, batch.Sender, batch.Subject);
                },
                names => store.Atomic(() =>
                {
                    foreach (var old in store.Folders(a.Id).Except(names))
                        store.Exec("DELETE FROM messages WHERE account=@0 AND folder=@1 AND uid>0", a.Id, old);
                    store.Exec("UPDATE accounts SET folders=@1 WHERE id=@0", a.Id, JsonSerializer.Serialize(names));
                }), token, (folder, epoch) => store.Cached(a.Id, folder, epoch), full);
            if (full)
            {
                TrimCache(a.Id);
                var next = DateTime.UtcNow.AddMinutes(30);
                fullDue.TryUpdate(a.Id, next, deadline);
                deadline = next;
            }
            if (submission != null) throw submission;
            status[a.Id] = "Synced";
            failures[a.Id] = 0;
            var fallback = DateTime.UtcNow.AddSeconds(120);
            due.TryUpdate(a.Id, fallback < deadline ? fallback : deadline, DateTime.MaxValue);
        }
        catch (Exception ex)
        {
            var auth = ex is AuthenticationException or Google.Apis.Auth.OAuth2.Responses.TokenResponseException;
            auth |= ex is Microsoft.Identity.Client.MsalUiRequiredException or MicrosoftSmtpException;
            status[a.Id] = ex switch
            {
                Microsoft.Identity.Client.MsalUiRequiredException => "Reconnect Microsoft",
                MicrosoftSmtpException => "Check SMTP AUTH",
                AuthenticationException when a.Microsoft != null => "Check IMAP access",
                _ => auth ? "Check sign-in" : "Sync failed · Retrying"
            };
            Console.Error.WriteLine("Mail sync failed ({0})", ex.GetType().Name);
            var n = failures.AddOrUpdate(a.Id, 1, (_, v) => Math.Min(6, v + 1));
            due.TryUpdate(a.Id, DateTime.UtcNow.AddSeconds(auth ? 900 : 5 << n), DateTime.MaxValue);
        }
        finally { gate.Release(); }
    }

    IResult Configure(Account input, MicrosoftLogin.Grant? grant = null)
    {
        lock (editing)
        {
            var all = store.Accounts();
            var old = all.SingleOrDefault(a => a.Id == input.Id);
            // A removed preset can be configured again without creating a duplicate.
            if (string.IsNullOrEmpty(input.Id))
                old = all.SingleOrDefault(a => !a.Enabled && a.Secret.Length == 0 && a.Email == input.Email);
            if (old == null && !string.IsNullOrEmpty(input.Id)) return Results.BadRequest();
            var id = old?.Id ?? Guid.NewGuid().ToString();
            if (input.Provider == "microsoft")
            {
                if (!string.IsNullOrEmpty(input.Secret) || (grant == null && old?.Microsoft == null))
                    return Results.BadRequest(new { error = "Use Sign in with Microsoft." });
                if (grant != null && old?.Microsoft != null && old.Microsoft.HomeId != grant.HomeId)
                    return Results.BadRequest(new { error = "Reconnect the original Microsoft account." });
                input = input with { Secret = "msal", Microsoft = grant == null ? old!.Microsoft : new MicrosoftLogin(store, id, grant) };
            }
            if (input.Provider == "imap")
            {
                var resolved = MailCredentials.Resolve(input, old);
                if (resolved == null)
                    return Results.BadRequest(new { error = "Check servers and folders. Re-enter passwords when changing connection settings." });
                input = resolved;
            }
            else if (input.Servers != null || input.SmtpPassword != null) return Results.BadRequest();
            var secret = input.Servers != null ? input.Secret :
                string.IsNullOrWhiteSpace(input.Secret) ? old?.Secret : input.Secret.Trim();
            if ((old != null && (old.Email != input.Email || old.Provider != input.Provider)) ||
                (test ? !input.Test || !input.Email.EndsWith("@example.test", StringComparison.OrdinalIgnoreCase)
                      : input.Provider is not ("gmail" or "yahoo" or "imap" or "microsoft")) ||
                !MailboxAddress.TryParse(input.Email, out var address) || address.Address != input.Email ||
                input.Days is < 1 or > 3650 || input.BodyDays < 0 || input.BodyDays > input.Days ||
                string.IsNullOrWhiteSpace(input.Name) || input.Name.Any(char.IsControl) || string.IsNullOrWhiteSpace(secret))
                return Results.BadRequest(new { error = "Check account, app password and sync windows." });
            if (all.Any(a => a.Id != old?.Id && a.Email.Equals(input.Email, StringComparison.OrdinalIgnoreCase)))
                return Results.Conflict(new { error = "This address already exists." });
            var record = input with { Id = id, Secret = input.Test || input.Servers != null ? secret : secret.Replace(" ", "") };
            if (old?.Servers is { } previous && record.Servers is { } next &&
                (previous.Incoming != next.Incoming || previous.Sent != next.Sent ||
                 previous.Archive != next.Archive || previous.Trash != next.Trash))
            {
                // UIDs and validity numbers can overlap between different mailboxes.
                var gate = Gate(record.Id);
                if (!gate.Wait(0)) return Results.Conflict(new { error = "Sync in progress. Disconnect before changing mailbox settings." });
                try
                {
                    store.Atomic(() =>
                    {
                        store.Exec("DELETE FROM messages WHERE account=@0 AND uid>0", record.Id);
                        store.Exec("UPDATE accounts SET folders='[]' WHERE id=@0", record.Id);
                        store.SaveAccount(record);
                    });
                    inboxes.TryRemove(record.Id, out _);
                    automationDisconnected?.Invoke(record.Id);
                }
                finally { gate.Release(); }
            }
            else
            {
                store.SaveAccount(record);
                if (old?.Enabled == true && !record.Enabled) automationDisconnected?.Invoke(record.Id);
            }
            status[record.Id] = record.Enabled ? "Waiting" : "Disconnected";
            Refresh(record.Id);
            return Results.Ok(new { record.Id });
        }
    }

    internal static IEnumerable<Account> VisibleAccounts(List<Account> accounts, Preset[]? presets)
    {
        if (presets == null) return accounts;
        // Presets control display order. Only unconfigured placeholders can disappear.
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in presets) order.TryAdd(preset.Email, order.Count);
        return accounts.Where(a => a.Enabled || a.Secret.Length > 0 || order.ContainsKey(a.Email))
            .OrderBy(a => order.GetValueOrDefault(a.Email, int.MaxValue));
    }

    public void Map(RouteGroupBuilder api, Preset[]? presets)
    {
        api.MapGet("/arrivals", () => arrivals);
        api.MapGet("/accounts", (HttpResponse response) =>
        {
            if (ActivityUnreadProvider != null)
                response.Headers["X-LiteMail-Activity-Unread"] = ActivityUnreadProvider().ToString(System.Globalization.CultureInfo.InvariantCulture);
            return VisibleAccounts(store.Accounts(), presets).Select(a => new
            {
                a.Id,
                a.Email,
                a.Name,
                a.Provider,
                a.Enabled,
                a.Days,
                a.BodyDays,
                a.Servers,
                identities = store.Identities(a),
                configured = a.Secret.Length > 0,
                a.OAuth,
                status = status.GetValueOrDefault(a.Id, "Waiting"),
                folders = store.Folders(a.Id),
                unread = store.Value("SELECT count(*) FROM messages WHERE account=@0 AND folder='Inbox' AND unread", a.Id)
            });
        });
        api.MapPost("/accounts", (Account input) => input.Provider == "gmail" && input.Secret?.Trim().Replace(" ", "").StartsWith(GoogleLogin.Prefix, StringComparison.Ordinal) == true
            ? Results.BadRequest() : Configure(input));
        api.MapPost("/accounts/microsoft", async (Account input, CancellationToken ct) =>
        {
            if (test || !OperatingSystem.IsWindows() || input.Provider != "microsoft" ||
                !MailboxAddress.TryParse(input.Email, out var address) || address.Address != input.Email ||
                input.Servers != null || input.SmtpPassword != null || !string.IsNullOrEmpty(input.Secret))
                return Results.BadRequest(new { error = "Use the local Windows service and your Microsoft sign-in address." });
            var file = Path.Combine(data, "config", "microsoft-client-id.txt");
            if (!File.Exists(file) || !Guid.TryParse((await File.ReadAllTextAsync(file, ct)).Trim(), out var clientId) || clientId == Guid.Empty)
                return Results.BadRequest(new { error = "Put your Microsoft application (client) ID in config/microsoft-client-id.txt first." });
            try
            {
                var grant = await MicrosoftLogin.Authorize(clientId.ToString(), input.Email, ct);
                ct.ThrowIfCancellationRequested();
                return Configure(input, grant);
            }
            catch (InvalidDataException) { return Results.BadRequest(new { error = "Choose the matching Microsoft sign-in address, not an alias." }); }
            catch (OperationCanceledException) { return Results.BadRequest(new { error = "Microsoft sign-in cancelled or timed out." }); }
            catch { return Results.BadRequest(new { error = "Microsoft sign-in failed. Check registration, mail consent and organization policy." }); }
        });
        api.MapPost("/accounts/google", async (Account input, CancellationToken ct) =>
        {
            var file = Path.Combine(data, "config", "google-client.json");
            if (test || !OperatingSystem.IsWindows() || input.Provider != "gmail" || !MailboxAddress.TryParse(input.Email, out _))
                return Results.BadRequest(new { error = "Use the local Windows service and a Gmail account." });
            if (!File.Exists(file))
                return Results.BadRequest(new { error = "Install the Google Desktop OAuth client file in config/google-client.json first." });
            try
            {
                var grant = await GoogleLogin.Authorize(file, input.Email, ct);
                return Configure(input with { Secret = grant, Enabled = true });
            }
            catch { return Results.BadRequest(new { error = "Sign-in failed or cancelled. Select the matching Google account and grant mail access." }); }
        });
        api.MapPost("/accounts/{id}/check/{protocol}", async (string id, string protocol, CancellationToken ct) =>
        {
            var account = store.Accounts().SingleOrDefault(a => a.Id == id && a.Test == test);
            if (account == null || string.IsNullOrEmpty(account.Secret) ||
                account.Provider is not ("gmail" or "yahoo" or "imap" or "microsoft" or "test"))
                return Results.BadRequest(new { error = "Use a configured direct mail account." });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                switch (protocol)
                {
                    case "imap": await new Imap(account).Check(timeout.Token); break;
                    case "smtp": await Outgoing.Check(account, timeout.Token); break;
                    default: return Results.BadRequest();
                }
                return Results.Ok();
            }
            catch (Microsoft.Identity.Client.MsalUiRequiredException)
            { return Results.BadRequest(new { error = "Reconnect Microsoft before testing." }); }
            catch (AuthenticationException)
            { return Results.BadRequest(new { error = protocol == "smtp" ? "SMTP login rejected. Check credentials and SMTP AUTH." : "IMAP login rejected. Check credentials and IMAP access." }); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Console.Error.WriteLine("Connection check failed ({0})", ex.GetType().Name);
                return Results.BadRequest(new { error = "Connection failed. Check the host, port, and encryption." });
            }
        });
        api.MapPut("/accounts/{id}/identities", (string id, SenderIdentity[] identities) =>
        {
            var account = store.Accounts().SingleOrDefault(a => a.Id == id);
            if (account == null) return Results.NotFound();
            if (identities.Length is < 1 or > 50 || identities.Any(i => i == null ||
                    !i.Valid() || (i.Id == "primary" && i.Email != account.Email)) ||
                identities.Count(i => i.Id == "primary") != 1 || identities.Count(i => i.Default) != 1 ||
                identities.Select(i => i.Id).Distinct().Count() != identities.Length ||
                identities.Select(i => i.Email).Distinct(StringComparer.OrdinalIgnoreCase).Count() != identities.Length)
                return Results.BadRequest(new { error = "Check identity names, addresses and the default sender." });
            store.SaveIdentities(account, identities);
            return Results.Ok(identities);
        });
        api.MapPost("/sync", () => { Refresh(); return Results.Accepted(); });
        api.MapGet("/contacts", store.Contacts);
        api.MapGet("/messages", (string? account, string? folder, string? q, bool? unread, string? sort, int? offset) =>
            store.Page(account, folder, q, unread, sort, offset));
        api.MapPost("/results", (string q, bool unread, string sort, int offset, string[] hits) =>
            store.Page(null, null, q, unread, sort, offset, hits));
        api.MapPost("/discover", Discover);
        api.MapGet("/messages/{id}", Detail);
        api.MapGet("/messages/{id}/parts/{index:int}", Download);
        api.MapPatch("/messages/{id}", Update);
        api.MapPost("/folders", Folder);
        api.MapPut("/drafts/{id:guid}", async (Guid id, HttpRequest request, CancellationToken ct) =>
        {
            var result = await outgoing.Save(id, request, ct);
            if (request.Form["action"] == "send" &&
                store.Value("SELECT account FROM drafts WHERE id=@0", id.ToString()) is string account)
                Refresh(account);
            return result;
        });
        api.MapGet("/outbox", () => store.Query("""
            SELECT id,subject,state,account,updated FROM drafts WHERE state NOT IN ('draft','discarded')
            ORDER BY state='accepted', updated DESC, rowid DESC
            """, r => new { id = r.GetString(0), subject = r.GetString(1), state = r.GetString(2), account = r.GetString(3), updated = r.GetInt64(4) }));
        api.MapDelete("/outbox/completed", outgoing.ClearCompleted);
        api.MapDelete("/outbox/{id:guid}", outgoing.Dismiss);
    }

    record Discovery(string Account, string? Folder, string? Q, bool Unread, int Skip);
    async Task<IResult> Discover(Discovery request, CancellationToken ct)
    {
        var account = Active(request.Account);
        var text = request.Q?.Trim() ?? "";
        if (request.Skip is < 0 or > 10000000 || text.Length > 256 || text.Any(char.IsControl) ||
            (text.Length == 0 && !store.Folders(account.Id).Contains(request.Folder)))
            return Results.BadRequest();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var gate = Gate(account.Id);
        await gate.WaitAsync(timeout.Token);
        try
        {
            if (Active(account.Id) != account) return Results.Conflict();
            var (messages, more) = await new Imap(account).Discover(request.Folder, text, request.Skip, request.Unread, timeout.Token);
            store.Atomic(() => { foreach (var mail in messages) store.Save(mail); });
            return Results.Ok(new { hits = messages.Select(m => m.Id), more });
        }
        finally { gate.Release(); }
    }

    async Task<IResult> Detail(string id, CancellationToken ct)
    {
        var mail = store.Find(id);
        if (mail == null) return Results.NotFound();
        if (mail.Body != null || mail.Html != null)
        {
            var preview = MailText.Repair(mail);
            if (!ReferenceEquals(preview, mail))
                store.Atomic(() =>
                {
                    if (store.Find(id) is { } current && current.Html == mail.Html)
                        store.Save(current with { Html = preview.Html, Body = preview.Body });
                });
            return Results.Ok(preview);
        }
        var fetched = await new Imap(Active(mail.Account)).Read(mail, null, null, ct);
        store.Atomic(() =>
        {
            if (store.Find(id) is { } current)
                store.Save(current with { Body = fetched.Body, Html = fetched.Html });
        });
        return Results.Ok(fetched);
    }

    string AttachmentDirectory(string account) =>
        Directory.CreateDirectory(Path.Combine(data, "attachments", Guid.Parse(account).ToString())).FullName;

    void TrimCache(string account)
    {
        // Only downloaded parts and provider bodies are disposable. Never touch the draft/outbox tables.
        const long budget = 5_000_000_000;
        var files = new DirectoryInfo(AttachmentDirectory(account)).EnumerateFiles().Where(f => f.Extension == "").ToArray();
        var bytes = files.Sum(f => f.Length);
        var bodyBytes = (long)store.Value("SELECT coalesce(sum(length(CAST(detail AS BLOB))),0) FROM messages WHERE account=@0 AND uid>0", account)!;
        if (bytes + bodyBytes <= budget) return;
        foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
        {
            if (bytes + bodyBytes <= budget) break;
            try { var length = file.Length; file.Delete(); bytes -= length; }
            catch (IOException) { /* A reader may still hold the file. */ }
        }
        if (bodyBytes <= budget) return;
        store.Atomic(() =>
        {
            var oldest = store.Query("""
                SELECT rowid,length(CAST(detail AS BLOB)) FROM messages
                WHERE account=@0 AND uid>0 AND detail IS NOT NULL ORDER BY stamp
                """, r => (row: r.GetInt64(0), size: r.GetInt64(1)), account);
            foreach (var item in oldest)
            {
                store.Exec("UPDATE messages SET detail=NULL WHERE rowid=@0; UPDATE search SET body=NULL WHERE rowid=@0", item.row);
                bodyBytes -= item.size;
                if (bodyBytes < budget * 0.95) break;
            }
        });
    }

    async Task<IResult> Download(string id, int index, CancellationToken ct)
    {
        var mail = store.Find(id);
        if (mail == null || index < 0 || index >= mail.Files.Length) return Results.NotFound();
        var file = mail.Files[index];
        if (mail.Folder == "Drafts")
            return Results.File((byte[])store.Value("SELECT bytes FROM parts WHERE draft=@0 AND position=@1", id, index)!,
                "application/octet-stream", file.Name);
        var path = Path.Combine(AttachmentDirectory(mail.Account), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(id + "-" + index))));
        if (!File.Exists(path))
        {
            var temp = path + "." + Guid.NewGuid() + ".tmp";
            try
            {
                await using (var stream = File.Create(temp))
                    await new Imap(Active(mail.Account)).Read(mail, index, stream, ct);
                try { File.Move(temp, path); } catch (IOException) when (File.Exists(path)) { }
            }
            finally { File.Delete(temp); }
        }
        return Results.File(path, "application/octet-stream", file.Name, enableRangeProcessing: true);
    }

    async Task<IResult> Update(string id, Change change, CancellationToken ct)
    {
        if (store.Find(id) is not { } original || original.Folder == "Drafts" || change.Folder == "Drafts")
            return Results.NotFound();
        var gate = Gate(original.Account);
        await gate.WaitAsync(ct);
        try
        {
            if (store.Find(id) is not { } mail) return Results.Conflict();
            await new Imap(Active(mail.Account)).Change(mail, change, ct);
            if (change.Folder != null && change.Folder != mail.Folder)
            {
                store.Exec("DELETE FROM messages WHERE id=@0", id);
                Refresh(mail.Account);
            }
            else store.Atomic(() =>
            {
                // Gmail exposes one message through multiple label UIDs.
                var copies = mail.GmailId == null ? [mail] : store.Query(
                    "SELECT summary FROM messages WHERE account=@0 AND gmail=@1",
                    r => Mail.Parse(r.GetString(0)), mail.Account, mail.GmailId);
                foreach (var copy in copies)
                    store.Save(copy with { Unread = change.Unread ?? copy.Unread, Flagged = change.Flagged ?? copy.Flagged });
            });
            return Results.NoContent();
        }
        finally { gate.Release(); }
    }

    async Task<IResult> Folder(FolderEdit edit, CancellationToken ct)
    {
        var account = Active(edit.Account);
        var gate = Gate(account.Id);
        await gate.WaitAsync(ct);
        try
        {
            var imap = new Imap(account);
            if (edit.Delete) await imap.Delete(edit.Folder, ct);
            else if (edit.NewName != null) await imap.Rename(edit.Folder, edit.NewName, ct);
            else await imap.Create(edit.Folder, ct);
            Refresh(account.Id);
            return Results.NoContent();
        }
        finally { gate.Release(); }
    }

    // --- Narrow, safe helpers for mailbox AI Assist ---
    internal List<Account> AgentAccounts() =>
        store.Accounts().Where(a => a.Test == test && a.Enabled && a.Secret.Length > 0).ToList();

    internal Account? AgentAccount(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null :
        store.Accounts().SingleOrDefault(a => a.Id == id && a.Test == test);

    internal string[] AgentFolders(string accountId)
    {
        var standard = new[] { "Inbox", "Sent", "Drafts", "Flagged", "Archive" };
        var custom = store.Folders(accountId)
            .Where(f => !f.Equals("Trash", StringComparison.OrdinalIgnoreCase) &&
                        !f.Equals("Deleted", StringComparison.OrdinalIgnoreCase) &&
                        !f.Equals("Deleted Items", StringComparison.OrdinalIgnoreCase) &&
                        !f.Equals("Bin", StringComparison.OrdinalIgnoreCase));
        return standard.Concat(custom).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal Dictionary<string, string> AgentContacts(string? accountId) => store.Contacts(accountId);

    internal (Mail[] Messages, bool More) AgentSearch(string? accountId, string? folder, string? q,
        bool? unread, string? sort, int offset = 0, int limit = 20)
    {
        limit = Math.Clamp(limit, 1, 50);
        offset = Math.Max(0, offset);
        var terms = (q ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var order = sort switch
        {
            "By sender" => "sender COLLATE NOCASE",
            "Oldest first" => "stamp",
            _ => "stamp DESC"
        };
        var scope = terms.Length > 0
            ? "rowid IN (SELECT rowid FROM search WHERE search MATCH @3)"
            : folder == "Flagged"
                ? "flagged AND folder<>'Trash'"
                : string.IsNullOrWhiteSpace(folder) ? "folder<>'Trash'" : "folder=@0";
        var match = string.Join(" ", terms.Select(t => "\"" + t.Replace("\"", "\"\"") + "\"*"));
        var dedup = terms.Length > 0 || folder == "Flagged"
            ? "GROUP BY account,coalesce(gmail,id) HAVING max(stamp) IS NOT NULL" : "";
        var rows = store.Query($"""
            SELECT summary, (SELECT substr(body,1,512) FROM search WHERE search.rowid=messages.rowid)
            FROM messages WHERE {scope} AND (@1='' OR account=@1) AND (@2=0 OR unread)
            {dedup} ORDER BY {order},id LIMIT @5 OFFSET @4
            """, r => Mail.Parse(r.GetString(0)) with
            {
                Preview = r.IsDBNull(1) ? null : MailText.Preview(r.GetString(1))
            }, folder ?? "", accountId ?? "", unread ?? false, match, offset, limit + 1);
        return (rows.Take(limit).ToArray(), rows.Count > limit);
    }

    internal Mail? AgentPeekMessage(string id) => store.Find(id);

    internal async Task<Mail?> AgentReadMessage(string id, CancellationToken ct)
    {
        var mail = store.Find(id);
        if (mail == null) return null;
        if (mail.Body != null || mail.Html != null)
        {
            var preview = MailText.Repair(mail);
            if (!ReferenceEquals(preview, mail))
                store.Atomic(() =>
                {
                    if (store.Find(id) is { } current && current.Html == mail.Html)
                        store.Save(current with { Html = preview.Html, Body = preview.Body });
                });
            return preview;
        }
        var fetched = await new Imap(Active(mail.Account)).Read(mail, null, null, ct);
        store.Atomic(() =>
        {
            if (store.Find(id) is { } current)
                store.Save(current with { Body = fetched.Body, Html = fetched.Html });
        });
        return fetched;
    }

    internal async Task<(Part? Part, byte[]? Bytes, string? Error)> AgentReadAttachment(string id, int index, CancellationToken ct)
    {
        var mail = store.Find(id);
        if (mail == null || index < 0 || index >= mail.Files.Length)
            return (null, null, "Attachment not found.");
        var file = mail.Files[index];
        if (file.Size > AiConversations.MaxFileBytes)
            return (file, null, $"Attachment exceeds {AiConversations.MaxFileBytes / (1024 * 1024)} MB limit.");
        if (mail.Folder == "Drafts")
        {
            var bytes = (byte[]?)store.Value("SELECT bytes FROM parts WHERE draft=@0 AND position=@1", id, index);
            return bytes == null ? (file, null, "Draft attachment missing.") : (file, bytes, null);
        }
        var path = Path.Combine(AttachmentDirectory(mail.Account), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(id + "-" + index))));
        if (!File.Exists(path))
        {
            var temp = path + "." + Guid.NewGuid() + ".tmp";
            try
            {
                await using (var stream = File.Create(temp))
                    await new Imap(Active(mail.Account)).Read(mail, index, stream, ct);
                try { File.Move(temp, path); } catch (IOException) when (File.Exists(path)) { }
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        var info = new FileInfo(path);
        if (info.Length > AiConversations.MaxFileBytes)
            return (file, null, $"Attachment exceeds {AiConversations.MaxFileBytes / (1024 * 1024)} MB limit.");
        return (file, await File.ReadAllBytesAsync(path, ct), null);
    }

    internal async Task<(bool Ok, string? Error)> AgentUpdateMessage(string id, bool? unread, bool? flagged, string? folder, CancellationToken ct)
    {
        var original = store.Find(id);
        if (original == null) return (false, "Message not found.");
        if (original.Folder == "Drafts") return (false, "Cannot move or modify drafts with mailbox organization tools.");
        var account = store.Accounts().SingleOrDefault(a => a.Id == original.Account && a.Test == test);
        if (account == null || !account.Enabled) return (false, "Account unavailable.");
        if (folder != null && Imap.IsProtectedDestination(folder, account))
            return (false, "Blocked: AI Assist cannot move messages to Trash, Deleted, Junk, Spam or Drafts.");
        var gate = Gate(original.Account);
        await gate.WaitAsync(ct);
        try
        {
            if (store.Find(id) is not { } mail) return (false, "Message no longer exists.");
            await new Imap(Active(mail.Account)).Change(mail, new Change(unread, flagged, folder), ct, allowDestructive: false);
            if (folder != null && folder != mail.Folder)
            {
                store.Exec("DELETE FROM messages WHERE id=@0", id);
                Refresh(mail.Account);
            }
            else store.Atomic(() =>
            {
                var copies = mail.GmailId == null ? [mail] : store.Query(
                    "SELECT summary FROM messages WHERE account=@0 AND gmail=@1",
                    r => Mail.Parse(r.GetString(0)), mail.Account, mail.GmailId);
                foreach (var copy in copies)
                    store.Save(copy with { Unread = unread ?? copy.Unread, Flagged = flagged ?? copy.Flagged });
            });
            return (true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
        finally { gate.Release(); }
    }

    internal async Task<(bool Ok, string? Error)> AgentCreateFolder(string accountId, string folderName, CancellationToken ct)
    {
        var account = store.Accounts().SingleOrDefault(a => a.Id == accountId && a.Test == test && a.Enabled);
        if (account == null) return (false, "Account unavailable.");
        if (Imap.IsProtectedDestination(folderName, account))
            return (false, "Blocked: cannot create a reserved or destructive folder name.");
        var gate = Gate(account.Id);
        await gate.WaitAsync(ct);
        try
        {
            await new Imap(account).Create(folderName.Trim(), ct);
            Refresh(account.Id);
            return (true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
        finally { gate.Release(); }
    }

    internal (int Revision, string State, Mail? Mail) AgentGetDraft(string id)
    {
        var row = store.Query("SELECT revision,state,payload FROM drafts WHERE id=@0",
            r => (rev: r.GetInt32(0), state: r.GetString(1), payload: r.IsDBNull(2) ? null : r.GetString(2)), id)
            .SingleOrDefault();
        if (row.state == null) return (0, "", null);
        return (row.rev, row.state, row.payload == null ? null : Mail.Parse(row.payload));
    }

    internal Outgoing.DraftFile[] AgentGetDraftFiles(string id, Mail draft)
    {
        var list = new List<Outgoing.DraftFile>();
        for (int i = 0; i < draft.Files.Length; i++)
        {
            if (store.Value("SELECT bytes FROM parts WHERE draft=@0 AND position=@1", id, i) is byte[] bytes)
                list.Add(new Outgoing.DraftFile(draft.Files[i].Name, draft.Files[i].Type, bytes));
        }
        return list.ToArray();
    }

    internal (bool Ok, string? Error, Mail? Mail, int StatusCode) AgentSaveDraft(Guid id, Outgoing.DraftSaveInput input) =>
        outgoing.SaveDraftOnly(id, input);

    internal SenderIdentity[] AgentIdentities(Account account) => store.Identities(account);
    internal void AgentRefresh(string? accountId = null) => Refresh(accountId);

    // --- Automation gate-aware safe operations ---
    internal async Task<string> AutomationPeekExcerptAsync(Mail mail, int maxBytes, CancellationToken ct)
    {
        // Use cached body if present (either passed directly or stored in SQLite) to avoid
        // any remote round-trip or seen flag mutation.
        var full = (mail.Body != null || mail.Html != null) ? mail : store.Find(mail.Id) ?? mail;
        if (full.Body != null || full.Html != null)
        {
            var text = full.Body ?? AiWebTools.StripHtml(full.Html!);
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            return bytes.Length <= maxBytes ? text : System.Text.Encoding.UTF8.GetString(bytes, 0, maxBytes);
        }
        var account = store.Accounts().SingleOrDefault(a => a.Id == full.Account && a.Test == test && a.Enabled);
        if (account == null) return "";
        return await new Imap(account).AutomationPeekExcerptAsync(full, maxBytes, ct);
    }

    internal async Task<(bool Ok, bool Skipped, string? Error)> AutomationFlagAsync(
        string accountId, string mailId, bool flagged, CancellationToken ct)
    {
        var gate = Gate(accountId);
        await gate.WaitAsync(ct);
        try
        {
            var account = store.Accounts().SingleOrDefault(a => a.Id == accountId && a.Test == test && a.Enabled);
            if (account == null) return (false, true, "Account unavailable.");
            var mail = store.Find(mailId);
            if (mail == null || mail.Account != accountId || mail.Folder == "Drafts")
                return (false, true, "Message no longer available in expected location.");
            if (mail.Flagged == flagged)
                return (true, true, null);
            await new Imap(account).Change(mail, new Change(null, flagged, null), ct, allowDestructive: false);
            store.Atomic(() =>
            {
                var copies = mail.GmailId == null ? [mail] : store.Query(
                    "SELECT summary FROM messages WHERE account=@0 AND gmail=@1",
                    r => Mail.Parse(r.GetString(0)), mail.Account, mail.GmailId);
                foreach (var copy in copies)
                    store.Save(copy with { Flagged = flagged });
            });
            return (true, false, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, false, ex.Message);
        }
        finally { gate.Release(); }
    }

    internal async Task<(bool Ok, string? Error)> AutomationEnsureFolderAsync(
        string accountId, string folderName, CancellationToken ct)
    {
        var account = store.Accounts().SingleOrDefault(a => a.Id == accountId && a.Test == test && a.Enabled);
        if (account == null) return (false, "Account unavailable.");
        if (Imap.IsProtectedDestination(folderName, account))
            return (false, $"Blocked: '{folderName}' is a protected folder name.");
        var gate = Gate(accountId);
        await gate.WaitAsync(ct);
        try
        {
            await new Imap(account).AutomationEnsureFolderAsync(folderName.Trim(), ct);
            var existing = store.Folders(accountId);
            if (!existing.Contains(folderName.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                var next = existing.Append(folderName.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                store.Exec("UPDATE accounts SET folders=@1 WHERE id=@0", accountId, JsonSerializer.Serialize(next));
            }
            return (true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
        finally { gate.Release(); }
    }

    internal async Task<(bool Ok, bool Skipped, string? DestId, string? Error)> AutomationMoveAsync(
        string accountId, string mailId, string expectedSourceFolder, string targetFolder,
        bool allowVerifiedTrash, CancellationToken ct)
    {
        var gate = Gate(accountId);
        await gate.WaitAsync(ct);
        try
        {
            var account = store.Accounts().SingleOrDefault(a => a.Id == accountId && a.Test == test && a.Enabled);
            if (account == null) return (false, true, null, "Account unavailable.");
            var mail = store.Find(mailId);
            if (mail == null || mail.Account != accountId || mail.Folder == "Drafts")
                return (false, true, null, "Message no longer exists.");
            if (!mail.Folder.Equals(expectedSourceFolder, StringComparison.OrdinalIgnoreCase))
                return (false, true, null, "Message moved manually before automation ran.");
            if (mail.Folder.Equals(targetFolder, StringComparison.OrdinalIgnoreCase))
                return (true, true, mail.Id, null);

            var destId = await new Imap(account).AutomationMoveAsync(mail, targetFolder, allowVerifiedTrash, ct);
            store.Exec("DELETE FROM messages WHERE id=@0", mailId);
            Refresh(accountId);
            return (true, false, destId, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, false, null, ex.Message);
        }
        finally { gate.Release(); }
    }

    internal async Task<(bool Ok, bool HasTrash)> AutomationCheckTrashRoleAsync(string accountId, CancellationToken ct)
    {
        var account = store.Accounts().SingleOrDefault(a => a.Id == accountId && a.Test == test && a.Enabled);
        if (account == null) return (false, false);
        try
        {
            var has = await new Imap(account).HasVerifiedTrashRoleAsync(ct);
            return (true, has);
        }
        catch { return (false, false); }
    }

    internal async Task<(bool Found, bool Flagged)> AutomationCheckMessageStateAsync(
        string accountId, Mail mail, string? checkFolder, CancellationToken ct)
    {
        var account = store.Accounts().SingleOrDefault(a => a.Id == accountId && a.Test == test && a.Enabled);
        if (account == null) return (false, false);
        try
        {
            return await new Imap(account).AutomationCheckStateAsync(mail, checkFolder, ct);
        }
        catch { return (false, false); }
    }

    internal async Task<(List<Mail> Messages, uint? NextBeforeUid, uint Epoch, string[] ScannedIds)> AutomationEnumerateOlderAsync(
        Account account, string folderName, DateTimeOffset beforeUtc, uint? beforeUid,
        HashSet<string> excludeIds, int pageSize, CancellationToken ct)
    {
        // An overlapping sync could reconcile away newly discovered historical rows.
        var gate = Gate(account.Id);
        await gate.WaitAsync(ct);
        try
        {
            return await ReadHistoryPageAsync(account, folderName, beforeUtc, beforeUid, excludeIds, pageSize, ct);
        }
        finally { gate.Release(); }
    }

    async Task<(List<Mail>, uint?, uint, string[])> ReadHistoryPageAsync(
        Account account, string folderName, DateTimeOffset beforeUtc, uint? beforeUid,
        HashSet<string> excludeIds, int pageSize, CancellationToken ct)
    {
        var (imapMsgs, nextUid, epoch) = await new Imap(account).AutomationEnumerateOlderAsync(folderName, beforeUtc, beforeUid, pageSize, ct);
        store.Atomic(() =>
        {
            foreach (var m in imapMsgs) store.Save(m);
        });
        return (imapMsgs, nextUid, epoch, imapMsgs.Select(m => m.Id).ToArray());
    }
}
