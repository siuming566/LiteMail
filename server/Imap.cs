using System.Security.Cryptography;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

sealed partial class Imap(Account account)
{
    static readonly string[] Reserved = ["Inbox", "Sent", "Archive", "Trash", "Drafts", "Flagged"];

    async Task<ImapClient> Connect(CancellationToken ct)
    {
        var client = new ImapClient { Timeout = 30000 };
        try
        {
            await client.ConnectAsync(account.ImapHost, account.ImapPort,
                account.Test ? SecureSocketOptions.None : account.Servers?.Incoming.Mode() ?? SecureSocketOptions.SslOnConnect, ct);
            await account.AuthenticateAsync(client, ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task Check(CancellationToken ct)
    {
        using var client = await Connect(ct);
        await client.DisconnectAsync(true, ct);
    }

    static bool Gmail(ImapClient client) => client.Capabilities.Contains(ImapCapability.GMailExt1);

    public async Task Watch(Action changed, CancellationToken ct)
    {
        using var client = await Connect(ct);
        if (!client.Capabilities.Contains(ImapCapability.Idle)) return;
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
        var dirty = false;
        CancellationTokenSource? wake = null;
        void Notify(object? sender, EventArgs args)
        {
            dirty = true;
            wake?.Cancel();
        }
        inbox.CountChanged += Notify;
        inbox.MessageFlagsChanged += Notify;
        while (client.IsConnected && !ct.IsCancellationRequested)
        {
            // Finish IDLE with DONE before disconnecting. Renew periodically even without events.
            using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
            done.CancelAfter(TimeSpan.FromMinutes(8));
            wake = done;
            try { await client.IdleAsync(done.Token, ct); }
            catch (IOException) when (!client.IsConnected) { return; }
            finally { wake = null; }
            if (dirty && !ct.IsCancellationRequested) changed();
            dirty = false;
        }
    }

    async Task<Dictionary<string, IMailFolder>> Map(ImapClient client, CancellationToken ct)
    {
        var all = await client.GetFoldersAsync(client.PersonalNamespaces[0], false, ct);
        var selectable = all.Where(f => (f.Attributes & (FolderAttributes.NonExistent | FolderAttributes.NoSelect)) == 0).ToList();
        var map = new Dictionary<string, IMailFolder> { ["Inbox"] = client.Inbox };
        selectable.RemoveAll(f => f.FullName == client.Inbox.FullName);
        var overrides = new Dictionary<string, string?>
        {
            ["Sent"] = account.Servers?.Sent, ["Trash"] = account.Servers?.Trash, ["Archive"] = account.Servers?.Archive
        };
        foreach (var (name, path) in overrides)
        {
            if (string.IsNullOrEmpty(path)) continue;
            var folder = selectable.FirstOrDefault(f => f.FullName == path)
                ?? throw new InvalidOperationException("Check custom folder mapping.");
            map.Add(name, folder);
            selectable.Remove(folder);
        }
        void Take(string name, FolderAttributes attribute)
        {
            if (map.ContainsKey(name)) return;
            var folder = selectable.FirstOrDefault(f => f.Attributes.HasFlag(attribute))
                ?? selectable.FirstOrDefault(f => f.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (folder == null && account.Microsoft != null)
            {
                var alias = name switch { "Sent" => "Sent Items", "Trash" => "Deleted Items", _ => null };
                folder = selectable.FirstOrDefault(f => f.FullName.Equals(alias, StringComparison.OrdinalIgnoreCase));
            }
            if (folder == null) return;
            map.Add(name, folder);
            selectable.Remove(folder);
        }
        Take("Sent", FolderAttributes.Sent);
        Take("Trash", FolderAttributes.Trash);
        Take("Archive", Gmail(client) ? FolderAttributes.All : FolderAttributes.Archive);

        const FolderAttributes hidden = FolderAttributes.Drafts | FolderAttributes.Flagged |
            FolderAttributes.Important | FolderAttributes.All | FolderAttributes.Junk;
        foreach (var f in selectable)
            if ((f.Attributes & hidden) == 0 && !Reserved.Contains(f.FullName, StringComparer.OrdinalIgnoreCase))
                map.Add(f.FullName, f);
        return map;
    }

    static IMailFolder Root(ImapClient client) => client.GetFolder(client.PersonalNamespaces[0]);

    static void CheckName(string name, IMailFolder parent)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 150 || name.Any(char.IsControl) ||
            name.Contains(parent.DirectorySeparator) || Reserved.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid custom folder name.");
    }

    public async Task Create(string folder, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var root = Root(client);
        CheckName(folder, root);
        await root.CreateAsync(folder, true, ct);
    }

    async Task<IMailFolder> CustomFolder(ImapClient client, string name, CancellationToken ct)
    {
        if (Reserved.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException();
        var folder = (await Map(client, ct))[name];
        if ((await folder.GetSubfoldersAsync(false, ct)).Count != 0) throw new InvalidOperationException();
        return folder;
    }

    public async Task Rename(string folder, string newName, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var old = await CustomFolder(client, folder, ct);
        var parent = old.ParentFolder ?? Root(client);
        CheckName(newName, parent);
        await old.RenameAsync(parent, newName, ct);
    }

    public async Task Delete(string folder, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var old = await CustomFolder(client, folder, ct);
        await old.StatusAsync(StatusItems.Count, ct);
        if (old.Count != 0) throw new InvalidOperationException("Only empty folders can be removed.");
        await old.DeleteAsync(ct);
    }

    async Task<IMailFolder> Target(ImapClient client, Dictionary<string, IMailFolder> map, string name, CancellationToken ct)
    {
        if (map.TryGetValue(name, out var folder)) return folder;
        // GreenMail starts with just INBOX. Never guess or create a special mailbox on a real provider.
        if (account.Test && name is "Archive" or "Sent" or "Trash")
            return await Root(client).CreateAsync(name, true, ct) ?? throw new InvalidOperationException();
        throw new InvalidOperationException("Destination unavailable.");
    }

    public async Task Append(MimeMessage message, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var sent = await Target(client, await Map(client, ct), "Sent", ct);
        await sent.OpenAsync(FolderAccess.ReadWrite, ct);
        if (string.IsNullOrEmpty(message.MessageId)) throw new InvalidOperationException();
        var duplicates = await sent.SearchAsync(SearchQuery.HeaderContains("Message-ID", message.MessageId), ct);
        if (duplicates.Count == 0) await sent.AppendAsync(message, MessageFlags.Seen, ct);
    }

    string Identity(IMailFolder folder, uint uid)
    {
        var key = $"{account.Id}\n{folder.FullName}\n{folder.UidValidity}\n{uid}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    async Task<IMailFolder> Open(Dictionary<string, IMailFolder> map, Mail mail, FolderAccess access, CancellationToken ct)
    {
        var folder = map[mail.Folder];
        await folder.OpenAsync(access, ct);
        if (folder.UidValidity != mail.Validity || mail.Id != Identity(folder, mail.Uid))
            throw new InvalidOperationException("Mailbox changed. Refresh before retrying.");
        return folder;
    }

    static readonly HashSet<string> DestructiveFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Trash", "Deleted", "Deleted Items", "Deleted Messages", "Bin",
        "Junk", "Spam", "Bulk", "Drafts"
    };

    internal static bool IsProtectedDestination(string? name, Account account)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        var trimmed = name.Trim();
        if (DestructiveFolderNames.Contains(trimmed)) return true;
        if (!string.IsNullOrWhiteSpace(account.Servers?.Trash) &&
            trimmed.Equals(account.Servers.Trash.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;
        var leaf = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? trimmed;
        return DestructiveFolderNames.Contains(leaf);
    }

    public async Task Change(Mail mail, Change change, CancellationToken ct, bool allowDestructive = true)
    {
        if (!allowDestructive && change.Folder is { } requested && IsProtectedDestination(requested, account))
            throw new InvalidOperationException("Moving messages to Trash, Deleted, Junk, Spam or Drafts is blocked for AI Assist.");
        using var client = await Connect(ct);
        var map = await Map(client, ct);
        var folder = await Open(map, mail, FolderAccess.ReadWrite, ct);
        var uid = new UniqueId(mail.Validity, mail.Uid);
        if ((await folder.FetchAsync([uid], new FetchRequest(MessageSummaryItems.UniqueId), ct))
            .All(m => m.UniqueId != uid)) throw new InvalidOperationException("Message no longer exists.");

        async Task Set(MessageFlags flag, bool? enabled)
        {
            if (enabled == true) await folder.AddFlagsAsync(uid, flag, true, ct);
            if (enabled == false) await folder.RemoveFlagsAsync(uid, flag, true, ct);
        }
        await Set(MessageFlags.Seen, !change.Unread);
        await Set(MessageFlags.Flagged, change.Flagged);
        if (change.Folder is not { } destination || destination == mail.Folder) return;
        var target = await Target(client, map, destination, ct);
        if (!allowDestructive && (target.Attributes.HasFlag(FolderAttributes.Trash) ||
            target.Attributes.HasFlag(FolderAttributes.Junk) ||
            target.Attributes.HasFlag(FolderAttributes.Drafts) ||
            IsProtectedDestination(target.FullName, account)))
            throw new InvalidOperationException("Moving messages to Trash, Deleted, Junk, Spam or Drafts is blocked for AI Assist.");
        if (target == folder) throw new InvalidOperationException();
        if (Gmail(client) && destination == "Archive" && mail.Folder == "Inbox")
            await folder.RemoveLabelsAsync(uid, [@"\Inbox"], true, ct);
        else
        {
            // Never permit a fallback that might expunge unrelated deleted messages.
            if (!client.Capabilities.Contains(ImapCapability.Move) && !client.Capabilities.Contains(ImapCapability.UidPlus))
                throw new NotSupportedException("Safe moves unavailable.");
            await folder.MoveToAsync(uid, target, ct);
        }
    }

    // --- Automation helpers (explicitly gated, never expunge, never mark seen) ---
    public async Task<bool> HasVerifiedTrashRoleAsync(CancellationToken ct)
    {
        using var client = await Connect(ct);
        var map = await Map(client, ct);
        return map.ContainsKey("Trash");
    }

    public async Task<string?> AutomationEnsureFolderAsync(string folderName, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var map = await Map(client, ct);
        if (map.ContainsKey(folderName)) return null;
        var existing = map.Keys.FirstOrDefault(k => k.Equals(folderName, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;
        var root = Root(client);
        CheckName(folderName, root);
        try
        {
            await root.CreateAsync(folderName, true, ct);
        }
        catch (ImapCommandException)
        {
            // Handle concurrent folder creation race idempotently by re-checking folders.
            var refreshed = await Map(client, ct);
            if (!refreshed.Keys.Any(k => k.Equals(folderName, StringComparison.OrdinalIgnoreCase)))
                throw;
        }
        return folderName;
    }

    public async Task<string?> AutomationMoveAsync(Mail mail, string destination, bool allowVerifiedTrash, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var map = await Map(client, ct);
        if (destination.Equals("Trash", StringComparison.OrdinalIgnoreCase))
        {
            if (!allowVerifiedTrash)
                throw new InvalidOperationException("Trash permission has not been granted.");
            if (!map.ContainsKey("Trash"))
                throw new InvalidOperationException("Verified Trash folder role unavailable on this account.");
            destination = "Trash";
        }
        else if (IsProtectedDestination(destination, account))
        {
            throw new InvalidOperationException($"Protected destination '{destination}' is blocked.");
        }

        var folder = await Open(map, mail, FolderAccess.ReadWrite, ct);
        var uid = new UniqueId(mail.Validity, mail.Uid);
        if ((await folder.FetchAsync([uid], new FetchRequest(MessageSummaryItems.UniqueId), ct))
            .All(m => m.UniqueId != uid))
            throw new InvalidOperationException("Message no longer exists in source folder.");

        IMailFolder target;
        if (map.TryGetValue(destination, out var found))
            target = found;
        else if (destination == "Trash")
            throw new InvalidOperationException("Verified Trash folder role unavailable.");
        else
            target = await Target(client, map, destination, ct);

        if (target == folder) return mail.Id;
        if (destination != "Trash" && (target.Attributes.HasFlag(FolderAttributes.Trash) ||
            target.Attributes.HasFlag(FolderAttributes.Junk) ||
            target.Attributes.HasFlag(FolderAttributes.Drafts)))
            throw new InvalidOperationException("Destination folder is protected.");

        if (!client.Capabilities.Contains(ImapCapability.Move) && !client.Capabilities.Contains(ImapCapability.UidPlus))
            throw new NotSupportedException("Safe moves unavailable.");

        var movedUid = await folder.MoveToAsync(uid, target, ct);
        if (movedUid.HasValue && movedUid.Value.IsValid)
        {
            await target.OpenAsync(FolderAccess.ReadOnly, ct);
            return $"{destination}:{target.UidValidity}:{movedUid.Value.Id}";
        }
        return null;
    }

    // Read-only bounded excerpt (never marks message seen).
    public async Task<string> AutomationPeekExcerptAsync(Mail mail, int maxBytes, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var folder = await Open(await Map(client, ct), mail, FolderAccess.ReadOnly, ct);
        var uid = new UniqueId(mail.Validity, mail.Uid);
        var items = await folder.FetchAsync([uid], new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure), ct);
        var summary = items.FirstOrDefault(m => m.UniqueId == uid && m.Body != null);
        if (summary == null) return "";
        var part = summary.TextBody ?? summary.HtmlBody;
        if (part == null || part.IsAttachment) return "";
        var section = string.IsNullOrEmpty(part.PartSpecifier) ? "TEXT" : part.PartSpecifier;
        var cap = Math.Min(maxBytes * 4, 65536);
        using var raw = await folder.GetStreamAsync(uid, section, 0, cap, ct);
        MimeKit.Utils.MimeUtils.TryParse(part.ContentTransferEncoding ?? "binary", out ContentEncoding encoding);
        using var entity = new TextPart(part.ContentType.MediaSubtype) { Content = new MimeContent(raw, encoding) };
        if (part.ContentType.Charset != null) entity.ContentType.Charset = part.ContentType.Charset;
        var text = MailText.Decode(entity);
        if (summary.TextBody == null && summary.HtmlBody != null)
            text = AiWebTools.StripHtml(text);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        return Encoding.UTF8.GetString(bytes, 0, maxBytes);
    }

    public async Task<(bool Found, bool Flagged)> AutomationCheckStateAsync(Mail mail, string? checkFolder, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var map = await Map(client, ct);
        var folderName = checkFolder ?? mail.Folder;
        if (!map.TryGetValue(folderName, out var folder)) return (false, false);
        await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        if (checkFolder == null && folder.UidValidity == mail.Validity)
        {
            var uid = new UniqueId(mail.Validity, mail.Uid);
            var hit = (await folder.FetchAsync([uid], new FetchRequest(Flags), ct)).FirstOrDefault(m => m.UniqueId == uid);
            return hit == null ? (false, false) : (true, hit.Flags?.HasFlag(MessageFlags.Flagged) == true);
        }
        if (!string.IsNullOrWhiteSpace(mail.MessageId))
        {
            var cleanId = mail.MessageId.Trim('<', '>');
            var hits = await folder.SearchAsync(SearchQuery.HeaderContains("Message-ID", cleanId), ct);
            if (hits.Count > 0)
            {
                var summary = (await folder.FetchAsync([hits[0]], new FetchRequest(Flags), ct)).FirstOrDefault();
                return (true, summary?.Flags?.HasFlag(MessageFlags.Flagged) == true);
            }
        }
        return (false, false);
    }

    // Read-only provider-side historical enumeration (no bodies fetched).
    public async Task<(List<Mail> Messages, uint? NextBeforeUid, uint Epoch)> AutomationEnumerateOlderAsync(
        string folderName, DateTimeOffset beforeUtc, uint? beforeUid, int pageSize, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var map = await Map(client, ct);
        if (!map.TryGetValue(folderName, out var folder))
            return ([], null, 0);
        await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        var epoch = folder.UidValidity;
        if (epoch == 0) throw new InvalidDataException("Missing UID validity.");
        // Pad by +1 day for server-side date search, then caller applies exact timezone cutoff.
        var query = Membership(client, folderName).And(SearchQuery.DeliveredBefore(beforeUtc.UtcDateTime.AddDays(1)));
        var ids = (await folder.SearchAsync(query, ct))
            .Where(u => !beforeUid.HasValue || u.Id < beforeUid.Value)
            .OrderByDescending(u => u.Id)
            .ToArray();
        var page = ids.Take(pageSize).ToArray();
        if (page.Length == 0) return ([], null, epoch);
        var headers = new FetchRequest(Gmail(client) ? Header | MessageSummaryItems.GMailMessageId : Header);
        var result = new List<Mail>();
        foreach (var item in await folder.FetchAsync(page, headers, ct))
        {
            if (!page.Contains(item.UniqueId) || item.Envelope == null || item.Flags is not { } flags) continue;
            result.Add(Summary(folderName, folder, item) with
            {
                Flagged = flags.HasFlag(MessageFlags.Flagged),
                Unread = !flags.HasFlag(MessageFlags.Seen)
            });
        }
        uint? next = ids.Length > pageSize ? page[^1].Id : null;
        return (result, next, epoch);
    }
}
