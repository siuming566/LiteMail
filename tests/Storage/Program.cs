using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

var root = Directory.CreateTempSubdirectory("mail-storage-").FullName;
Directory.CreateDirectory(Path.Combine(root, "database"));
var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
static void Check(bool ok) { if (!ok) throw new Exception("Storage invariant failed"); }
var timer = Stopwatch.StartNew();
using (var store = new Store(root, protector))
{
    store.Initialize();
    const string markup = "<STYLE>hidden</STYLE><p>Dates &amp; venues</p><script>ignore()</script><svg>icon</svg><noscript>hidden</noscript>Thursday";
    Check(AiWebTools.StripHtml(markup) == "Dates & venues Thursday");
    Check(AiMailTools.CleanBody(new Mail { Html = markup }).Replace("\n ", "\n") == "Dates & venues\nThursday");
    Console.WriteLine("AI web and HTML-only mail extraction passed");
    {
        var chats = new AiConversations(store, root);
        var saved = chats.CreateOrGet(null, null, true, "Saved");
        var temporary = chats.CreateOrGet(null, null, false, "Temporary");
        var output = chats.SaveOutputFile(saved.Id, "report.txt", [42]);
        var cache = Path.Combine(root, "cache", "ai-outputs");
        chats.SaveOutputFile(temporary.Id, "temporary.txt", [1]);
        Check(Directory.Exists(Path.Combine(cache, temporary.Id)));
        chats.CleanupTemporaryOutputs();
        Check(!Directory.Exists(Path.Combine(cache, temporary.Id)));

        var interrupted = chats.CreateOrGet(null, null, false, "Interrupted");
        var leftover = chats.SaveOutputFile(interrupted.Id, "partial.txt", [2]);
        var folder = Path.Combine(cache, interrupted.Id);
        File.WriteAllText(Path.Combine(folder, "unrelated.txt"), "keep");
        var restarted = new AiConversations(store, root);
        restarted.CleanupTemporaryOutputs();
        Check(!File.Exists(Path.Combine(folder, leftover.Id)));
        Check(File.Exists(Path.Combine(folder, "unrelated.txt")));
        Check(restarted.ReadOutputFile(saved.Id, output.Id)?.Bytes is [42]);
        Check(restarted.Delete(saved.Id) && !Directory.Exists(Path.Combine(cache, saved.Id)));
        Console.WriteLine("Temporary output cleanup, crash recovery and saved report retention passed");
    }
    const string events = """
        {"type":"thread.started"}
        {"type":"item.completed","item":{"type":"agent_message","text":"first"}}
        {"type":"item.completed","item":{"type":"agent_message","text":"final"}}
        {"type":"turn.completed","usage":{"input_tokens":100,"cached_input_tokens":75,"output_tokens":20,"reasoning_output_tokens":5}}
        """;
    var parsed = AiAssist.ReadEvents(events, store, "terra");
    Check(!parsed.Searched);
    Check(AiAssist.ReadEvents("""{"type":"item.completed","item":{"type":"web_search","query":"public"}}""",
        store, "terra").Searched);
    Check(parsed.Message == "final" && parsed.Tokens == new AiAssist.Usage(100,75,20,5));
    AiAssist.ReadEvents(events, store, "terra");
    AiAssist.ReadEvents(events, store, "luna");
    Check(AiAssist.ReadEvents("""{"type":"turn.completed"}""", store, "luna").Tokens == null);
    store.SaveAccount(new Account("a", "reader@example.test", "Fixture", "test", "sample"));
    store.Atomic(() =>
    {
        for (uint i = 1; i <= 20000; i++)
            store.Save(new Mail
            {
                Id = i.ToString(),
                Account = "a",
                Uid = i,
                Validity = 1,
                Folder = "Inbox",
                Date = i,
                Name = "Sender",
                Subject = "Fixture " + i,
                Body = i % 100 == 0 ? "Orchid" : "Other"
            });
        store.Exec("INSERT INTO drafts VALUES('id',1,'submitting','a','test',NULL,1)");
    });
}
Console.WriteLine($"20,000 generated rows inserted in {timer.ElapsedMilliseconds} ms");
timer.Restart();
using var db = new Store(root, protector);
db.Initialize();
var usage = JsonSerializer.SerializeToElement(AiAssist.Totals(db));
Check(usage.GetArrayLength() == 2 && usage[0].GetProperty("requests").GetInt32() == 2
    && usage[0].GetProperty("today").GetInt32() == 240 && usage[1].GetProperty("today").GetInt32() == 120);
Console.WriteLine("AI usage aggregation and persistence passed");
Check((string)db.Value("SELECT state FROM drafts") == "uncertain");
Check(db.Accounts().Single().Secret == "sample");
Console.WriteLine($"Reopen and recover in {timer.Elapsed.TotalMilliseconds:F2} ms");
foreach (var query in new[] { "", "Orchid" })
{
    timer.Restart();
    for (int i = 0; i < 20; i++)
    {
        var page = JsonSerializer.SerializeToElement(db.Page(null, "Inbox", query, false, null, 0));
        Check(page.GetProperty("more").GetBoolean());
        var rows = page.GetProperty("messages");
        Check(rows.GetArrayLength() == 50 && rows[0].GetProperty("Id").GetString() == "20000");
        Check(rows[0].GetProperty("Preview").GetString() == "Orchid");
        Check(rows[0].GetProperty("Body").ValueKind == JsonValueKind.Null);
        if (query != "") Check(rows[1].GetProperty("Id").GetString() == "19900");
    }
    Console.WriteLine($"Mean first page '{query}' with serialization {timer.Elapsed.TotalMilliseconds / 20:F2} ms");
}
db.Atomic(() => db.Save(new Mail { Id = "draft", Account = "a", Folder = "Drafts", Body = "Unsynced" }));
db.Reconcile("a", "Inbox", 2, [1]);
Check(db.Find("1") == null && db.Find("draft")?.Body == "Unsynced");
Check((long)db.Value("SELECT count(*) FROM search") == 1);
Console.WriteLine("Epoch change, FTS cleanup and draft retention passed");

System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
foreach (var charset in new[] { "ks_c_5601-1987", "big5", "gb2312", "utf-8" })
{
    var encoding = System.Text.Encoding.GetEncoding(charset);
    const string chinese = "中文保險";
    var words = charset == "gb2312" ? "中文保险" : chinese;
    var html = $"<html><head><meta content=\"text/html; charset={charset}\" /></head><body>{words}</body></html>";
    var bytes = encoding.GetBytes(html);
    using var part = new MimeKit.TextPart("html") { Content = new MimeKit.MimeContent(new MemoryStream(bytes)) };
    part.ContentType.Charset = charset;
    Check(MailText.Decode(part) == html);
    var old = new Mail { Uid=2, Html=System.Text.Encoding.Latin1.GetString(bytes), Body=System.Text.Encoding.Latin1.GetString(encoding.GetBytes(words)) };
    if (charset != "utf-8")
    {
        var repaired = MailText.Repair(old);
        Check(repaired.Html == html && repaired.Body == words);
        Check(ReferenceEquals(repaired, MailText.Repair(repaired)));
        Check(MailText.Repair(old with { Uid=0 }).Html == old.Html);
    }
}
Console.WriteLine("Legacy Chinese text, cached previews and UTF-8 passed");

var personal = new Account("p", "personal@example.test", "Personal", "gmail", "sample");
var work = personal with { Id = "w", Email = "work@example.test" };
var unused = personal with { Id = "u", Email = "unused@example.test", Secret = "", Enabled = false };
List<Account> accounts = [personal, unused, work];
Check(Mailbox.VisibleAccounts(accounts, null).SequenceEqual(accounts));
Check(Mailbox.VisibleAccounts(accounts, [new(work.Email, "gmail"), new(personal.Email, "gmail")])
    .SequenceEqual([work, personal]));
Check(Mailbox.VisibleAccounts(accounts, []).SequenceEqual([personal, work]));
Console.WriteLine("Account order and removal of unused presets passed");

db.Save(new Mail { Id = "old", Account = "a", Folder = "Inbox", Uid = 90000,
    Name = "Jane", From = "jane@example.test", To = "past@example.test", Cc = "other@example.test" });
var contacts = db.Contacts();
Check(db.Contacts("a").ContainsKey("jane@example.test") && !db.Contacts("other").ContainsKey("jane@example.test"));
Check(contacts["jane@example.test"] == "Jane" && contacts.ContainsKey("past@example.test") &&
    contacts.ContainsKey("other@example.test"));
Console.WriteLine("Cached sender and recipient lookup passed");

var cursor = new InboxCursor();
var incoming = new Mail { Folder = "Inbox", Validity = 1, Uid = 8, Unread = true, Name = "Sender", Subject = "中文" };
cursor.Observe(incoming);
Check(cursor.Complete(1, [8]).Count == 0);
cursor.Observe(incoming);
cursor.Observe(incoming with { Uid = 9 });
cursor.Observe(incoming with { Uid = 9 });
cursor.Observe(incoming with { Uid = 10, Subject = "Latest" });
cursor.Observe(incoming with { Uid = 11, Unread = false });
Check(cursor.Complete(1, [8,9,10,11]) == (2, "Sender", "Latest"));
cursor.Observe(incoming with { Uid = 12 });
Check(cursor.Complete(2, [12]).Count == 0);
Console.WriteLine("Inbox notification baseline, deduplication, grouping and UID reset passed");

var outgoing = new Outgoing(db);
var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
Guid SeedJob(string state, long updated)
{
    var key = Guid.NewGuid();
    db.Exec("INSERT INTO drafts VALUES(@0,1,@1,'a','Subject','body',@2)", key.ToString(), state, updated);
    db.Exec("INSERT INTO parts VALUES(@0,0,@1)", key.ToString(), new byte[] { 1 });
    return key;
}
long CountJobs(string where) => (long)db.Value("SELECT count(*) FROM drafts WHERE " + where);
SeedJob("accepted", now - 8L*86400000);
var pendingCopy = SeedJob("sent-copy-pending", 0);
var failed = SeedJob("failed", 0);
var uncertain = SeedJob("uncertain", 0);
SeedJob("queued", 0);
SeedJob("submitting", 0);
SeedJob("draft", 0);
outgoing.Cleanup();
Check(CountJobs("state='accepted'")==0);
db.Atomic(() => {
    for (var i=0;i<110;i++) SeedJob("accepted", now-1000-i);
});
outgoing.Cleanup();
Check(CountJobs("state='accepted'")==100 && CountJobs("payload IS NOT NULL")==6);
Check((long)db.Value("SELECT count(*) FROM parts")==6);
outgoing.Dismiss(pendingCopy, "failed");
outgoing.Dismiss(uncertain, "failed");
outgoing.ClearCompleted();
Check(CountJobs("subject='Subject'")==6 && (long)db.Value("SELECT count(*) FROM parts")==6);
outgoing.State(pendingCopy.ToString(),"accepted");
Check(CountJobs("state='accepted' AND payload IS NULL")==1);
outgoing.Dismiss(failed,"failed");
outgoing.Dismiss(uncertain,"uncertain");
Check(CountJobs("subject='Subject'")==4 && (long)db.Value("SELECT count(*) FROM parts")==3);
Console.WriteLine("Outgoing retention, attachment cleanup and state-guarded dismissal passed");

var incomingServer = new Endpoint("in.example.test", 993, "tls");
var outgoingServer = new Endpoint("out.example.test", 587, "starttls", "sender");
var servers = new Servers(incomingServer, outgoingServer, true, Sent: "Sent Items");
var custom = new Account("custom", "custom@example.test", "Fixture", "imap", " in pass ",
    Enabled: false, Servers: servers, SmtpPassword: "out pass");
Check(MailCredentials.Resolve(custom, null) == custom);
Check(incomingServer.Mode() == MailKit.Security.SecureSocketOptions.SslOnConnect);
Check(outgoingServer.Mode() == MailKit.Security.SecureSocketOptions.StartTls);
Check(!(incomingServer with { Security = "auto" }).Valid() && !(incomingServer with { Port = 65536 }).Valid());
Check(!(servers with { Trash = "Sent Items" }).Valid());
var blank = custom with { Secret = "", SmtpPassword = "" };
Check(MailCredentials.Resolve(blank, custom) == custom);
Check(MailCredentials.Resolve(blank with { Servers = servers with { Outgoing = incomingServer } }, custom) == null);
Check(MailCredentials.Resolve(blank with { Servers = servers with { Separate = false } }, custom) == null);
var shared = custom with { Servers = servers with { Separate = false }, SmtpPassword = null };
Check(MailCredentials.Resolve(shared with { Secret = "", Servers = shared.Servers with { Outgoing = incomingServer } }, shared) == null);
var legacy = new Account("legacy", "legacy@example.test", "Google", "gmail", GoogleLogin.Prefix + "fixture");
db.SaveAccount(legacy);
Check((long)db.Value("PRAGMA user_version") == 1);
db.SaveAccount(custom);
var encrypted = (string)db.Value("SELECT secret FROM accounts WHERE id='custom'");
Check(!encrypted.Contains(custom.Secret) && !encrypted.Contains(custom.SmtpPassword) && !encrypted.Contains(incomingServer.Host));
using var reopened = new Store(root, protector);
reopened.Initialize();
Check(reopened.Accounts().Contains(custom) && reopened.Accounts().Contains(legacy));
Check((long)reopened.Value("PRAGMA user_version") == 2);
Console.WriteLine("Custom login validation, protected storage and legacy account compatibility passed");

using var fixture = new MicrosoftFixture();
var grant = await MicrosoftLogin.Authorize(MicrosoftFixture.App, MicrosoftFixture.Email, default, fixture.Client(), fixture);
Check(grant.Personal && !MicrosoftLogin.Matches("other@example.test", MicrosoftFixture.Email));
var session = new MicrosoftLogin(db, "ms", grant);
var ms = new Account("ms", MicrosoftFixture.Email, "Outlook", "microsoft", "msal") { Microsoft = session };
Check(ms.OAuth && ms.SmtpHost == "smtp-mail.outlook.com" && ms.SmtpPort == 587 && ms.ImapHost == "outlook.office365.com");
Check((ms with { Microsoft = new MicrosoftLogin(db, "ms", grant with { Personal = false }) }).SmtpHost == "smtp.office365.com");
db.SaveAccount(ms);
db.SaveAccount(custom);
Check((long)db.Value("PRAGMA user_version") == 3);
using var restart = new Store(root, protector);
restart.Initialize();
var restored = restart.Accounts().Single(a => a.Id == "ms");
Check(await restored.Microsoft.Access(default, fixture.Client()) == "renewed" && fixture.Refreshes == 1);
var protectedCache = (string)restart.Value("SELECT secret FROM accounts WHERE id='ms'");
Check(!protectedCache.Contains("fixture") && protector.Unprotect(protectedCache) != session.Pack());
fixture.Revoke = true;
try { await restored.Microsoft.Access(default, fixture.Client()); throw new Exception("Revocation ignored"); }
catch (Microsoft.Identity.Client.MsalUiRequiredException) { }
restart.SaveAccount(restored with { Microsoft = new MicrosoftLogin(restart, "ms", grant) });
try { restored.Microsoft.Rotate(grant.Cache); throw new Exception("Stale write accepted"); }
catch (OperationCanceledException) { }
Console.WriteLine("Microsoft PKCE, protected restart, token renewal, revocation and reconnect passed");
