using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;
using MimeKit.IO;
using MimeKit.IO.Filters;

sealed partial class Imap
{
    const MessageSummaryItems Flags = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags;
    const MessageSummaryItems Header = Flags | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate |
        MessageSummaryItems.BodyStructure | MessageSummaryItems.References;

    static SearchQuery Membership(ImapClient client, string name) =>
        Gmail(client) && name == "Archive"
            ? SearchQuery.NotDeleted.And(SearchQuery.GMailRawSearch("-in:inbox -in:sent -in:drafts"))
            : SearchQuery.NotDeleted;

    public async Task<(List<Mail> Messages, bool More)> Discover(string? folderName, string text, int skip,
        bool unread, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var map = await Map(client, ct);
        var gmail = Gmail(client);
        var headers = new FetchRequest(gmail ? Header | MessageSummaryItems.GMailMessageId : Header);
        List<Mail> messages = [];
        var more = false;
        foreach (var (name, folder) in map)
        {
            // Gmail All Mail (Archive) already covers personal labels.
            if (text.Length == 0 ? name != folderName :
                gmail && map.ContainsKey("Archive") && !Reserved.Contains(name)) continue;
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            if (folder.UidValidity == 0) throw new InvalidDataException();
            var query = Membership(client, name);
            if (unread) query = query.And(SearchQuery.NotSeen);
            if (text.Length == 0)
                query = query.And(SearchQuery.DeliveredBefore(DateTime.UtcNow.AddDays(-account.Days)));
            else
                foreach (var term in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    query = query.And(SearchQuery.MessageContains(term));
            var ids = await folder.SearchAsync(query, ct);
            const int limit = 100;
            more |= ids.Count > skip + limit;
            var page = ids.Reverse().Skip(skip).Take(limit).ToArray();
            if (page.Length == 0) continue;
            foreach (var item in await folder.FetchAsync(page, headers, ct))
                if (page.Contains(item.UniqueId) && item.Envelope != null && item.Flags is { } flags)
                    messages.Add(Summary(name, folder, item) with
                    {
                        Flagged = flags.HasFlag(MessageFlags.Flagged),
                        Unread = !flags.HasFlag(MessageFlags.Seen)
                    });
        }
        return (messages, more);
    }

    public async Task Sync(Action<Mail[]> saveBatch, Action<string, uint, uint[]> reconcile, Action<string[]> folders,
        CancellationToken ct, Func<string, uint, Dictionary<uint, Mail>> cached, bool full)
    {
        using var client = await Connect(ct);
        var map = full ? await Map(client, ct)
            : new Dictionary<string, IMailFolder> { ["Inbox"] = client.Inbox };
        if (full) folders(map.Keys.Except(Reserved).ToArray());
        var cutoff = DateTime.UtcNow.AddDays(-account.Days);
        var bodyCutoff = DateTimeOffset.UtcNow.AddDays(-account.BodyDays).ToUnixTimeMilliseconds();
        var budget = account.BodyDays > 0 ? 24 : 0;
        var headers = new FetchRequest(Gmail(client) ? Header | MessageSummaryItems.GMailMessageId : Header);

        foreach (var (name, folder) in map)
        {
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            var epoch = folder.UidValidity;
            if (epoch == 0) throw new InvalidDataException("Missing UID validity.");
            var membership = Membership(client, name);
            var ids = await folder.SearchAsync(membership.And(SearchQuery.DeliveredAfter(cutoff)), ct);
            var known = cached(name, epoch);
            // Recheck older on-demand hits without downloading the rest of the mailbox.
            var recent = ids.Select(uid => uid.Id).ToHashSet();
            var history = known.Keys.Where(uid => !recent.Contains(uid)).Select(uid => new UniqueId(uid));
            var all = ids.ToList();
            foreach (var batch in history.Chunk(200))
                all.AddRange(await folder.SearchAsync(batch, membership, ct));
            var present = all.Select(uid => uid.Id).ToArray();

            // Publish each header page before fetching any of its bodies. Never reconcile an interrupted scan.
            foreach (var page in all.AsEnumerable().Reverse().Chunk(200))
            {
                ct.ThrowIfCancellationRequested();
                bool NeedsBody(Mail m) => budget > 0 && m.Date >= bodyCutoff && m.Html == null && m.Body == null;
                bool NeedsHeader(UniqueId uid) => !known.TryGetValue(uid.Id, out var m) ||
                    m.Id != Identity(folder, uid.Id) || NeedsBody(m);

                foreach (var group in page.GroupBy(NeedsHeader))
                {
                    var selected = group.ToArray();
                    var result = await folder.FetchAsync(selected, group.Key ? headers : new FetchRequest(Flags), ct);
                    var changed = new List<Mail>();
                    var bodies = new List<(Mail, IMessageSummary)>();
                    foreach (var summary in result.Reverse())
                    {
                        // Unsolicited FETCH responses need not include all requested fields.
                        if (!selected.Contains(summary.UniqueId) || summary.Flags is not { } flags) continue;
                        var unread = !flags.HasFlag(MessageFlags.Seen);
                        var flagged = flags.HasFlag(MessageFlags.Flagged);
                        var existing = known.GetValueOrDefault(summary.UniqueId.Id);
                        if (existing == null || existing.Id != Identity(folder, summary.UniqueId.Id))
                        {
                            if (summary.Envelope == null) continue;
                            existing = Summary(name, folder, summary) with { Flagged = flagged, Unread = unread };
                            changed.Add(existing);
                        }
                        else if (existing.Unread != unread || existing.Flagged != flagged)
                        {
                            existing = existing with { Flagged = flagged, Unread = unread, Html = null, Body = null };
                            changed.Add(existing);
                        }
                        if (group.Key && NeedsBody(existing) && summary.Body != null && bodies.Count < budget &&
                            (summary.TextBody?.Octets ?? 0) + (long)(summary.HtmlBody?.Octets ?? 0) <= 1024 * 1024)
                            bodies.Add((existing, summary));
                    }
                    if (changed.Count != 0) saveBatch(changed.ToArray());
                    foreach (var (mail, summary) in bodies)
                    {
                        budget--;
                        try { saveBatch([await Body(mail, folder, summary, ct)]); }
                        catch (MessageNotFoundException) { /* Expunged after SEARCH. Recheck on next sync. */ }
                    }
                }
            }
            reconcile(name, epoch, present);
        }
    }

    static string Addresses(InternetAddressList list) => string.Join(", ", list.Mailboxes.Select(a => a.Address));

    Mail Summary(string name, IMailFolder folder, IMessageSummary summary)
    {
        var envelope = summary.Envelope!;
        var from = envelope.From.Mailboxes.FirstOrDefault();
        return new Mail
        {
            Id = Identity(folder, summary.UniqueId.Id),
            Account = account.Id,
            Folder = name,
            Validity = folder.UidValidity,
            Uid = summary.UniqueId.Id,
            GmailId = summary.GMailMessageId?.ToString(),
            Name = string.IsNullOrWhiteSpace(from?.Name) ? from?.Address ?? "(unknown)" : from.Name,
            From = from?.Address ?? "",
            To = Addresses(envelope.To),
            Cc = Addresses(envelope.Cc),
            Bcc = name == "Sent" ? Addresses(envelope.Bcc) : "",
            ReplyTo = Addresses(envelope.ReplyTo),
            Subject = envelope.Subject ?? "",
            MessageId = envelope.MessageId ?? "",
            References = summary.References == null ? "" : string.Join(" ", summary.References),
            Date = (summary.InternalDate ?? envelope.Date ?? DateTimeOffset.UnixEpoch).ToUnixTimeMilliseconds(),
            Files = Files(summary).Select(p => new Part(FileName(p), p.ContentType.MimeType, p.Octets)).ToArray()
        };
    }

    static IEnumerable<BodyPartBasic> Files(IMessageSummary summary) => summary.BodyParts.Where(p =>
        p.IsAttachment || p != summary.TextBody && p != summary.HtmlBody &&
        (!string.IsNullOrWhiteSpace(p.FileName) || p is not BodyPartText));

    static string FileName(BodyPartBasic p)
    {
        var raw = p.FileName ?? (p is BodyPartMessage ? "message.eml" : "attachment");
        var name = new string(raw.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '_' : c).ToArray()).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(name) ? "attachment" : name;
    }

    static async Task<Mail> Body(Mail mail, IMailFolder folder, IMessageSummary summary, CancellationToken ct)
    {
        async Task<string?> Text(BodyPartText? part)
        {
            if (part == null || part.IsAttachment) return null;
            if (part.Octets > 8 * 1024 * 1024) throw new InvalidDataException("Text body exceeds preview limit.");
            // Fetch exactly the section selected by BODYSTRUCTURE. Some servers return
            // a parent's MIME headers when asked for a nested alternative's MIME part.
            var section = string.IsNullOrEmpty(part.PartSpecifier) ? "TEXT" : part.PartSpecifier;
            using var raw = await folder.GetStreamAsync(summary.UniqueId, section, 0, 8 * 1024 * 1024, ct);
            MimeKit.Utils.MimeUtils.TryParse(part.ContentTransferEncoding ?? "binary", out ContentEncoding encoding);
            using var entity = new TextPart(part.ContentType.MediaSubtype) { Content = new MimeContent(raw, encoding) };
            if (part.ContentType.Charset != null) entity.ContentType.Charset = part.ContentType.Charset;
            return MailText.Decode(entity);
        }
        var html = await Text(summary.HtmlBody);
        var plain = await Text(summary.TextBody) ?? (html == null ? "" : new MimeKit.Text.HtmlToText().Convert(html));
        return MailText.Repair(mail with { Html = html, Body = plain });
    }

    public async Task<Mail> Read(Mail mail, int? part, Stream? output, CancellationToken ct)
    {
        using var client = await Connect(ct);
        var folder = await Open(await Map(client, ct), mail, FolderAccess.ReadOnly, ct);
        var uid = new UniqueId(mail.Validity, mail.Uid);
        var items = await folder.FetchAsync([uid], new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure), ct);
        var summary = items.Single(m => m.UniqueId == uid && m.Body != null);
        if (part == null) return await Body(mail, folder, summary, ct);

        var attachment = Files(summary).ElementAt(part.Value);
        if (FileName(attachment) != mail.Files[part.Value].Name) throw new InvalidDataException("Attachment changed.");
        using var decoded = new FilteredStream(output!);
        decoded.Add(DecoderFilter.Create(attachment.ContentTransferEncoding ?? "binary"));
        var section = string.IsNullOrEmpty(attachment.PartSpecifier) ? "TEXT" : attachment.PartSpecifier;
        long offset = 0;
        const int chunk = 1024 * 1024;
        do
        {
            using var block = await folder.GetStreamAsync(uid, section, offset, chunk, ct);
            await block.CopyToAsync(decoded, ct);
            offset += block.Length;
            if (block.Length < chunk) break;
        } while (offset < attachment.Octets);
        await decoded.FlushAsync(ct);
        return mail;
    }
}
