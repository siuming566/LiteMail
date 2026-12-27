using MailKit;
using System.Net;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using MimeKit.Utils;

sealed class Outgoing(Store store)
{
    public async Task<IResult> Save(Guid id, HttpRequest request, CancellationToken ct)
    {
        var form = await request.ReadFormAsync(ct);
        string key = id.ToString();
        string action = form["action"].ToString();
        var input = Mail.Parse(form["mail"].ToString());
        var account = store.Accounts().SingleOrDefault(a => a.Id == input.Account);
        if (action is not ("send" or "save" or "discard") || (action != "discard" && account == null))
            return Results.BadRequest(new { error = "Check draft account and action." });
        if (action == "send" && !account!.Enabled) return Results.Conflict(new { error = "Account disabled." });
        var identities = account == null ? [] : store.Identities(account);
        var sender = input.Identity == null ? identities.SingleOrDefault(i => i.Default) :
            identities.SingleOrDefault(i => i.Id == input.Identity);
        if (action != "discard" && sender == null)
            return Results.BadRequest(new { error = "Choose an available sender identity." });
        var files = new List<byte[]>();
        var parts = new List<Part>();
        foreach (var file in form.Files)
        {
            using var stream = new MemoryStream();
            await file.CopyToAsync(stream, ct);
            files.Add(stream.ToArray());
            parts.Add(new Part(Path.GetFileName(file.FileName.Replace('\\', '/')), file.ContentType, file.Length));
        }
        var mail = new Mail
        {
            Id = key,
            Account = account?.Id ?? "",
            Identity = sender?.Id,
            Name = sender?.Name ?? "",
            From = sender?.Email ?? "",
            ReplyTo = sender?.ReplyTo ?? "",
            To = input.To,
            Cc = input.Cc,
            Bcc = input.Bcc,
            Subject = input.Subject,
            Body = input.Body ?? "",
            Html = input.Html,
            Quote = input.Quote,
            Folder = "Drafts",
            Date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Files = parts.ToArray(),
            Revision = checked(input.Revision + 1),
            MessageId = MimeUtils.GenerateMessageId("litemail.local")
        };
        if (action == "send")
        {
            try { using var validated = Build(mail, out _); }
            catch { return Results.BadRequest(new { error = "Check message headers and recipient addresses." }); }
        }
        var state = action switch { "send" => "queued", "discard" => "discarded", _ => "draft" };
        IResult result = Results.Conflict(new { error = "Draft changed or closed. Check Drafts and Outgoing mail before retrying." });
        store.Atomic(() =>
        {
            var old = store.Query("SELECT revision,state FROM drafts WHERE id=@0", r => (revision: r.GetInt32(0), state: r.GetString(1)), key).SingleOrDefault();
            if (old.revision != input.Revision || old.state is not (null or "draft")) return;
            store.Exec("""
                INSERT INTO drafts VALUES (@0,@1,@2,@3,@4,@5,@6)
                ON CONFLICT(id) DO UPDATE SET revision=@1,state=@2,account=@3,subject=@4,payload=@5,updated=@6
                """, key, mail.Revision, state, mail.Account, action == "discard" ? "" : mail.Subject,
                action == "discard" ? null : mail.Encode(), mail.Date);
            store.Exec("DELETE FROM parts WHERE draft=@0", key);
            if (action != "discard")
                for (int i = 0; i < files.Count; i++) store.Exec("INSERT INTO parts VALUES(@0,@1,@2)", key, i, files[i]);
            if (state == "draft") store.Save(mail);
            else store.Exec("DELETE FROM messages WHERE id=@0 AND folder='Drafts'", key);
            result = Results.Ok(new { mail.Revision, state });
        });
        return result;
    }

    internal record DraftFile(string Name, string Type, byte[] Bytes);
    internal record DraftSaveInput(
        string Account,
        string? Identity,
        string To,
        string Cc,
        string Bcc,
        string Subject,
        string Body,
        string? Html,
        Mail? Quote,
        int Revision,
        DraftFile[]? Files);

    // Strictly save-only draft persistence for mailbox AI Assist.
    // Cannot set queued/submitting/discarded state or trigger delivery.
    internal (bool Ok, string? Error, Mail? Mail, int StatusCode) SaveDraftOnly(Guid id, DraftSaveInput input)
    {
        var key = id.ToString();
        var account = store.Accounts().SingleOrDefault(a => a.Id == input.Account);
        if (account == null) return (false, "Draft account not found.", null, 400);
        var identities = store.Identities(account);
        var sender = input.Identity == null ? identities.SingleOrDefault(i => i.Default) :
            identities.SingleOrDefault(i => i.Id == input.Identity);
        if (sender == null) return (false, "Sender identity not found.", null, 400);
        if (input.Revision < 0) return (false, "Invalid draft revision.", null, 400);

        var files = input.Files ?? [];
        if (files.Length > 20) return (false, "Too many draft attachments.", null, 400);
        var parts = files.Select(f =>
            new Part(Path.GetFileName((f.Name ?? "attachment").Replace('\\', '/')),
                string.IsNullOrWhiteSpace(f.Type) ? "application/octet-stream" : f.Type,
                f.Bytes.LongLength)).ToArray();

        var mail = new Mail
        {
            Id = key,
            Account = account.Id,
            Identity = sender.Id,
            Name = sender.Name,
            From = sender.Email,
            ReplyTo = sender.ReplyTo,
            To = input.To ?? "",
            Cc = input.Cc ?? "",
            Bcc = input.Bcc ?? "",
            Subject = (input.Subject ?? "").Replace("\r", " ").Replace("\n", " ").Trim(),
            Body = input.Body ?? "",
            Html = input.Html,
            Quote = input.Quote,
            Folder = "Drafts",
            Date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Files = parts,
            Revision = checked(input.Revision + 1),
            MessageId = MimeUtils.GenerateMessageId("litemail.local")
        };

        var saved = false;
        store.Atomic(() =>
        {
            var old = store.Query("SELECT revision,state FROM drafts WHERE id=@0",
                r => (revision: r.GetInt32(0), state: r.GetString(1)), key).SingleOrDefault();
            if (old.revision != input.Revision || old.state is not (null or "draft")) return;
            store.Exec("""
                INSERT INTO drafts VALUES (@0,@1,'draft',@2,@3,@4,@5)
                ON CONFLICT(id) DO UPDATE SET revision=@1,state='draft',account=@2,subject=@3,payload=@4,updated=@5
                """, key, mail.Revision, mail.Account, mail.Subject, mail.Encode(), mail.Date);
            store.Exec("DELETE FROM parts WHERE draft=@0", key);
            for (int i = 0; i < files.Length; i++)
                store.Exec("INSERT INTO parts VALUES(@0,@1,@2)", key, i, files[i].Bytes);
            store.Save(mail);
            saved = true;
        });
        return saved
            ? (true, null, mail, 200)
            : (false, "Draft changed or closed. Reload the draft before updating.", null, 409);
    }

    static MimeMessage Build(Mail m, out List<MailboxAddress> recipients)
    {
        var msg = new MimeMessage { Subject = m.Subject, MessageId = m.MessageId, Date = DateTimeOffset.FromUnixTimeMilliseconds(m.Date) };
        msg.From.Add(new MailboxAddress(m.Name, m.From));
        if (!string.IsNullOrEmpty(m.ReplyTo)) msg.ReplyTo.Add(MailboxAddress.Parse(m.ReplyTo));
        var envelope = new Dictionary<string, MailboxAddress>(StringComparer.OrdinalIgnoreCase);
        void Add(string addresses, InternetAddressList? target)
        {
            if (string.IsNullOrWhiteSpace(addresses)) return;
            foreach (var addr in InternetAddressList.Parse(addresses).Mailboxes)
                if (envelope.TryAdd(addr.Address, addr)) target?.Add(addr);
        }
        Add(m.To, msg.To);
        if (msg.To.Count == 0) throw new FormatException();
        Add(m.Cc, msg.Cc);
        Add(m.Bcc, null);
        recipients = envelope.Values.ToList();
        var text = m.Body ?? "";
        var html = m.Html ?? WebUtility.HtmlEncode(text).Replace("\n", "<br>");
        if (m.Quote is { } q)
        {
            if (!string.IsNullOrWhiteSpace(q.MessageId) && !m.Subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase))
            {
                msg.InReplyTo = q.MessageId;
                foreach (var reference in (q.References ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    msg.References.Add(reference.Trim('<', '>'));
                msg.References.Add(q.MessageId);
            }
            // Quote decoded text only. Never forward untrusted HTML or tracking URLs automatically.
            var quote = $"From: {q.Name} <{q.From}>\nSent: {DateTimeOffset.FromUnixTimeMilliseconds(q.Date):u}\nTo: {q.To}\nSubject: {q.Subject}\n\n{q.Body}";
            text += "\n\n" + quote;
            html += "<blockquote><pre>" + WebUtility.HtmlEncode(quote) + "</pre></blockquote>";
        }
        msg.Body = new BodyBuilder { TextBody = text, HtmlBody = html }.ToMessageBody();
        return msg;
    }

    internal void State(string id, string state)
    {
        store.Atomic(() =>
        {
            store.Exec("UPDATE drafts SET state=@1, updated=@2 WHERE id=@0", id, state,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (state == "accepted") TrimAccepted();
        });
    }

    // Called inside the acceptance transaction and periodically for older installations.
    void TrimAccepted()
    {
        store.Exec("DELETE FROM parts WHERE draft IN (SELECT id FROM drafts WHERE state='accepted')");
        store.Exec("UPDATE drafts SET payload=NULL WHERE state='accepted' AND payload IS NOT NULL");
        store.Exec("""
            DELETE FROM drafts WHERE state='accepted' AND (updated<=@0 OR id IN (
                SELECT id FROM drafts WHERE state='accepted' ORDER BY updated DESC,rowid DESC LIMIT -1 OFFSET 100
            ))
            """, DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds());
    }

    public void Cleanup() => store.Atomic(TrimAccepted);

    public IResult Dismiss(Guid id, string state)
    {
        if (state is not ("failed" or "uncertain")) return Results.BadRequest();
        var removed = false;
        store.Atomic(() =>
        {
            var key = id.ToString();
            if (store.Value("SELECT state FROM drafts WHERE id=@0", key) as string != state) return;
            store.Exec("DELETE FROM parts WHERE draft=@0", key);
            store.Exec("DELETE FROM drafts WHERE id=@0", key);
            removed = true;
        });
        return removed ? Results.NoContent() : Results.Conflict(new { error = "Outgoing message changed. Refresh and try again." });
    }

    public IResult ClearCompleted()
    {
        store.Atomic(() =>
        {
            store.Exec("DELETE FROM parts WHERE draft IN (SELECT id FROM drafts WHERE state='accepted')");
            store.Exec("DELETE FROM drafts WHERE state='accepted'");
        });
        return Results.NoContent();
    }

    static SecureSocketOptions SmtpSecurity(Account account) =>
        account.Test ? SecureSocketOptions.None :
        account.Microsoft != null ? SecureSocketOptions.StartTls :
        account.Servers?.Outgoing.Mode() ?? SecureSocketOptions.SslOnConnect;

    internal static async Task Check(Account account, CancellationToken ct)
    {
        using var smtp = new SmtpClient();
        await smtp.ConnectAsync(account.SmtpHost, account.SmtpPort, SmtpSecurity(account), ct);
        await account.AuthenticateAsync(smtp, ct);
        await smtp.DisconnectAsync(true, ct);
    }

    public async Task Deliver(Account a, CancellationToken ct)
    {
        var jobs = store.Query("""
            SELECT payload,state FROM drafts WHERE account=@0 AND state IN ('queued','sent-copy-pending')
            ORDER BY updated LIMIT 5
            """, r => (Mail.Parse(r.GetString(0)), r.GetString(1)), a.Id);
        foreach (var (mail, state) in jobs)
        {
            using var msg = Build(mail, out var recipients);
            if (mail.Files.Length > 0)
            {
                var mixed = new Multipart("mixed") { msg.Body! };
                for (int i = 0; i < mail.Files.Length; i++)
                {
                    var file = mail.Files[i];
                    var bytes = (byte[])store.Value("SELECT bytes FROM parts WHERE draft=@0 AND position=@1", mail.Id, i)!;
                    var type = ContentType.TryParse(file.Type, out var parsed) ? parsed : new ContentType("application", "octet-stream");
                    mixed.Add(new MimePart(type)
                    {
                        FileName = file.Name,
                        ContentDisposition = new ContentDisposition("attachment"),
                        Content = new MimeContent(new MemoryStream(bytes)),
                        ContentTransferEncoding = ContentEncoding.Base64
                    });
                }
                msg.Body = mixed;
            }
            var saveSent = a.Test || a.Servers?.SaveSent == true;
            if (state == "queued")
            {
                ct.ThrowIfCancellationRequested();
                using var smtp = new SmtpClient { Timeout = 30000 };
                await smtp.ConnectAsync(a.SmtpHost, a.SmtpPort, SmtpSecurity(a), ct);
                try { await a.AuthenticateAsync(smtp, ct); }
                catch (MailKit.Security.AuthenticationException) when (a.Microsoft != null)
                {
                    throw new MicrosoftSmtpException();
                }
                State(mail.Id, "submitting");
                try { await smtp.SendAsync(msg, msg.From.Mailboxes.Single(), recipients, ct); }
                catch (SmtpCommandException) { State(mail.Id, "failed"); continue; }
                catch { State(mail.Id, "uncertain"); throw; }
                State(mail.Id, saveSent ? "sent-copy-pending" : "accepted");
            }
            if (saveSent || state == "sent-copy-pending")
            {
                await new Imap(a).Append(msg, ct);
                State(mail.Id, "accepted");
            }
        }
    }
}
