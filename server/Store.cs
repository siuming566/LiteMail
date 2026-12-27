using Microsoft.Data.Sqlite;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

sealed partial class Store(string root, IDataProtector protector) : IDisposable
{
    readonly SqliteConnection db = new(new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(root, "database", "mail.db"),
        Pooling = false
    }.ToString());

    // Keep the connection and transactions on one synchronous path. No network or file transfers under this lock.
    readonly Lock gate = new();
    public void Dispose() => db.Dispose();
    public void Initialize()
    {
        db.Open();
        Exec("PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL;");
        var version = Convert.ToInt32(Value("PRAGMA user_version"));
        if (version > 3) throw new InvalidOperationException("Newer LiteMail database. Upgrade this server.");
        if (version == 0) Atomic(() => Exec("""
            CREATE TABLE accounts(id TEXT PRIMARY KEY, email TEXT UNIQUE COLLATE NOCASE, name TEXT, provider TEXT,
                secret TEXT, days INTEGER, bodyDays INTEGER, enabled INTEGER, folders TEXT DEFAULT '[]');
            CREATE TABLE messages(id TEXT PRIMARY KEY, account TEXT REFERENCES accounts(id), folder TEXT,
                validity INTEGER, uid INTEGER, stamp INTEGER, unread INTEGER, flagged INTEGER, gmail TEXT,
                sender TEXT, summary TEXT, detail TEXT);
            CREATE INDEX listing ON messages(folder,stamp DESC,id);
            CREATE INDEX membership ON messages(account,folder,validity,uid);
            CREATE VIRTUAL TABLE search USING fts5(headers,body);
            CREATE TRIGGER purge AFTER DELETE ON messages BEGIN DELETE FROM search WHERE rowid=old.rowid; END;
            CREATE TABLE drafts(id TEXT PRIMARY KEY, revision INTEGER, state TEXT, account TEXT, subject TEXT,
                payload TEXT, updated INTEGER);
            CREATE TABLE parts(draft TEXT REFERENCES drafts(id), position INTEGER, bytes BLOB, PRIMARY KEY(draft,position));
            PRAGMA user_version=1;
            """));
        Exec("""
            CREATE TABLE IF NOT EXISTS identities(account TEXT PRIMARY KEY REFERENCES accounts(id), payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS ai_profiles(id TEXT PRIMARY KEY, name TEXT NOT NULL, kind TEXT NOT NULL,
                endpoint TEXT NOT NULL, model TEXT NOT NULL, secret TEXT);
            CREATE TABLE IF NOT EXISTS ai_connections(id TEXT PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL,
                endpoint TEXT NOT NULL, secret TEXT, enabled INTEGER NOT NULL DEFAULT 1, dismissed INTEGER NOT NULL DEFAULT 0,
                revision INTEGER NOT NULL DEFAULT 1, manual_models TEXT NOT NULL DEFAULT '[]',
                created INTEGER NOT NULL, updated INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS ai_profile_aliases(profile_id TEXT PRIMARY KEY, connection_id TEXT NOT NULL,
                family_id TEXT NOT NULL, effort TEXT, raw_model TEXT NOT NULL, legacy_name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS ai_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS ai_usage(day TEXT, model TEXT, requests INTEGER,
                input INTEGER, cached INTEGER, output INTEGER, reasoning INTEGER, PRIMARY KEY(day,model));
            CREATE TABLE IF NOT EXISTS ai_conversations(id TEXT PRIMARY KEY, title TEXT NOT NULL,
                account TEXT, updated INTEGER NOT NULL, created INTEGER NOT NULL, payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS automation_state(id INTEGER PRIMARY KEY CHECK(id=1),
                enabled INTEGER NOT NULL DEFAULT 0, generation INTEGER NOT NULL DEFAULT 1,
                draft_revision TEXT, active_revision TEXT, timezone TEXT NOT NULL DEFAULT 'UTC',
                next_wake INTEGER, updated INTEGER NOT NULL DEFAULT 0);
            INSERT OR IGNORE INTO automation_state(id,enabled,generation,timezone,updated) VALUES(1,0,1,'UTC',0);
            CREATE TABLE IF NOT EXISTS automation_revision(id TEXT PRIMARY KEY, version INTEGER NOT NULL,
                text TEXT NOT NULL, input_hash TEXT NOT NULL, connection_id TEXT, family_id TEXT,
                effort TEXT, timezone TEXT NOT NULL, scope_json TEXT NOT NULL, grants_json TEXT NOT NULL,
                schema_version INTEGER NOT NULL, compiler_version INTEGER NOT NULL, plan_json TEXT,
                status TEXT NOT NULL, errors_json TEXT, summary_json TEXT,
                created INTEGER NOT NULL, updated INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS automation_cursor(account TEXT NOT NULL, source TEXT NOT NULL,
                folder TEXT NOT NULL, epoch INTEGER NOT NULL, high_water INTEGER NOT NULL DEFAULT 0,
                known_ids TEXT NOT NULL DEFAULT '[]', activated_at INTEGER NOT NULL, completed_at INTEGER NOT NULL,
                PRIMARY KEY(account, folder));
            CREATE TABLE IF NOT EXISTS automation_schedule(revision_id TEXT NOT NULL, rule_id TEXT NOT NULL,
                frequency TEXT NOT NULL, local_time TEXT NOT NULL, timezone TEXT NOT NULL,
                next_utc INTEGER NOT NULL, last_occurrence TEXT,
                PRIMARY KEY(revision_id, rule_id));
            CREATE TABLE IF NOT EXISTS automation_job(id TEXT PRIMARY KEY, event_key TEXT UNIQUE NOT NULL,
                revision_id TEXT NOT NULL, generation INTEGER NOT NULL, kind TEXT NOT NULL,
                origin TEXT NOT NULL, depth INTEGER NOT NULL DEFAULT 0, account TEXT, rule_id TEXT,
                payload_json TEXT NOT NULL, due_at INTEGER NOT NULL, lease_until INTEGER,
                attempts INTEGER NOT NULL DEFAULT 0, state TEXT NOT NULL, continuation_json TEXT,
                result_json TEXT, error TEXT, created INTEGER NOT NULL, updated INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS automation_job_due ON automation_job(state, due_at);
            CREATE TABLE IF NOT EXISTS automation_effect(id TEXT PRIMARY KEY, op_key TEXT UNIQUE NOT NULL,
                job_id TEXT NOT NULL, revision_id TEXT NOT NULL, rule_id TEXT NOT NULL,
                account TEXT NOT NULL, source_folder TEXT NOT NULL, source_id TEXT NOT NULL,
                action_kind TEXT NOT NULL, target_folder TEXT, dest_id TEXT,
                status TEXT NOT NULL, error TEXT, created INTEGER NOT NULL, updated INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS automation_suppression(account TEXT NOT NULL, folder TEXT NOT NULL,
                message_id TEXT NOT NULL, created INTEGER NOT NULL,
                PRIMARY KEY(account, folder, message_id));
            CREATE TABLE IF NOT EXISTS automation_run(id TEXT PRIMARY KEY, correlation_id TEXT NOT NULL,
                revision_id TEXT NOT NULL, rule_id TEXT, account TEXT, kind TEXT NOT NULL,
                matched INTEGER NOT NULL DEFAULT 0, acted INTEGER NOT NULL DEFAULT 0,
                skipped INTEGER NOT NULL DEFAULT 0, duration_ms INTEGER NOT NULL DEFAULT 0,
                usage_json TEXT, error_code TEXT, created INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS ai_activity(id TEXT PRIMARY KEY, report_key TEXT UNIQUE NOT NULL,
                kind TEXT NOT NULL, subject TEXT NOT NULL, preview TEXT NOT NULL, body TEXT NOT NULL,
                links_json TEXT NOT NULL DEFAULT '[]', accounts_json TEXT NOT NULL DEFAULT '[]',
                created INTEGER NOT NULL, unread INTEGER NOT NULL DEFAULT 1,
                flagged INTEGER NOT NULL DEFAULT 0, deleted INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS ai_activity_list ON ai_activity(deleted, created DESC, id);
            CREATE INDEX IF NOT EXISTS ai_activity_unread ON ai_activity(deleted, unread);
            UPDATE drafts SET state='uncertain' WHERE state='submitting';
            """);
    }

    public void Atomic(Action action)
    {
        lock (gate)
        {
            Exec("BEGIN IMMEDIATE");
            try { action(); Exec("COMMIT"); }
            catch { Exec("ROLLBACK"); throw; }
        }
    }
    SqliteCommand Command(string sql, object?[] args)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < args.Length; i++)
            command.Parameters.AddWithValue("@" + i, args[i] ?? DBNull.Value);
        return command;
    }
    public int Exec(string sql, params object?[] args)
    {
        lock (gate) { using var cmd = Command(sql, args); return cmd.ExecuteNonQuery(); }
    }
    public object? Value(string sql, params object?[] args)
    {
        lock (gate) { using var cmd = Command(sql, args); return cmd.ExecuteScalar(); }
    }
    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params object?[] args)
    {
        lock (gate)
        {
            using var cmd = Command(sql, args);
            using var rows = cmd.ExecuteReader();
            List<T> result = [];
            while (rows.Read()) result.Add(read(rows));
            return result;
        }
    }
    readonly Dictionary<string, MicrosoftLogin> sessions = new();
    public List<Account> Accounts() => Query("SELECT * FROM accounts ORDER BY rowid", r =>
    {
        var a = new Account(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
            "", r.GetInt32(5), r.GetInt32(6), r.GetBoolean(7));
        if (a.Provider != "microsoft") return a.Restore(protector.Unprotect(r.GetString(4)));
        if (!sessions.TryGetValue(a.Id, out var session))
        {
            var grant = JsonSerializer.Deserialize<MicrosoftLogin.Grant>(protector.Unprotect(r.GetString(4)))!;
            sessions[a.Id] = session = new MicrosoftLogin(this, a.Id, grant);
        }
        return a with { Secret = "msal", Microsoft = session };
    });

    internal void RotateMicrosoft(string id, MicrosoftLogin session, string value, Action publish)
    {
        lock (gate)
        {
            // A late refresh from a superseded sign-in must never replace the new cache.
            if (sessions.GetValueOrDefault(id) != session) throw new OperationCanceledException();
            Exec("UPDATE accounts SET secret=@1 WHERE id=@0", id, protector.Protect(value));
            publish();
        }
    }

    public string[] Folders(string id) => JsonSerializer.Deserialize<string[]>(
        (string?)Value("SELECT folders FROM accounts WHERE id=@0", id) ?? "[]")!;
    public void SaveAccount(Account a)
    {
        lock (gate)
        {
            if ((a.Provider == "microsoft") != (a.Microsoft != null)) throw new InvalidDataException();
            // Keep older binaries from interpreting protected provider payloads as passwords.
            if (a.Microsoft != null) Exec("PRAGMA user_version=3");
            else if (a.Provider == "imap" && Convert.ToInt32(Value("PRAGMA user_version")) < 2)
                Exec("PRAGMA user_version=2");
            Exec("""
                INSERT INTO accounts(id,email,name,provider,secret,days,bodyDays,enabled) VALUES(@0,@1,@2,@3,@4,@5,@6,@7)
                ON CONFLICT(id) DO UPDATE SET provider=@3,name=@2,secret=@4,days=@5,bodyDays=@6,enabled=@7
                """, a.Id, a.Email, a.Name, a.Provider, protector.Protect(a.Pack()), a.Days, a.BodyDays, a.Enabled);
            if (a.Microsoft != null) sessions[a.Id] = a.Microsoft;
        }
    }

    public Mail? Find(string id) => Query("SELECT summary,detail FROM messages WHERE id=@0", r =>
    {
        var header = Mail.Parse(r.GetString(0));
        if (r.IsDBNull(1)) return header;
        var detail = Mail.Parse(r.GetString(1));
        return header with { Body = detail.Body, Html = detail.Html, Quote = detail.Quote };
    }, id).SingleOrDefault();

    public void Save(Mail m)
    {
        var summary = (m with { Body = null, Html = null, Quote = null }).Encode();
        var detail = m.Body == null && m.Html == null ? null : m.Encode();
        var row = Value("""
            INSERT INTO messages VALUES(@0,@1,@2,@3,@4,@5,@6,@7,@8,@9,@10,@11)
            ON CONFLICT(id) DO UPDATE SET unread=@6,flagged=@7,summary=@10,detail=coalesce(@11,detail),
                account=@1,stamp=@5,sender=@9
            RETURNING rowid
            """, m.Id, m.Account, m.Folder, m.Validity, m.Uid, m.Date, m.Unread, m.Flagged, m.GmailId, m.Name, summary, detail);
        var headers = string.Join(" ", m.Name, m.From, m.To, m.Cc, m.Bcc, m.Subject, string.Join(" ", m.Files.Select(f => f.Name)));
        Exec("""
            INSERT OR REPLACE INTO search(rowid,headers,body)
            VALUES(@0,@1,coalesce(@2,(SELECT body FROM search WHERE rowid=@0)))
            """, row, headers, m.Body ?? m.Html);
    }

    public Dictionary<uint, Mail> Cached(string account, string folder, uint validity) =>
        Query("SELECT summary,detail IS NOT NULL FROM messages WHERE account=@0 AND folder=@1 AND validity=@2",
            r => Mail.Parse(r.GetString(0)) with { Body = r.GetBoolean(1) ? "" : null },
            account, folder, validity).ToDictionary(m => m.Uid);

    public void Reconcile(string account, string folder, uint validity, uint[] uids)
    {
        Atomic(() => Exec("""
            DELETE FROM messages WHERE account=@0 AND folder=@1 AND (validity<>@2 OR uid NOT IN
                (SELECT value FROM json_each(@3)))
            """, account, folder, validity, JsonSerializer.Serialize(uids)));
    }

    public Dictionary<string, string> Contacts(string? account = null)
    {
        // Limit the query to header fields, independent of the current folder and page.
        var rows = Query("""
            SELECT json_extract(summary,'$.from'),sender,json_extract(summary,'$.to'),
                   json_extract(summary,'$.cc'),json_extract(summary,'$.replyTo')
            FROM messages JOIN accounts ON accounts.id=messages.account
            WHERE accounts.enabled AND (@0='' OR messages.account=@0) AND folder NOT IN ('Trash','Bulk','Spam','Junk')
            ORDER BY stamp DESC
            """, r => Enumerable.Range(0,5).Select(i => r.IsDBNull(i) ? "" : r.GetString(i)).ToArray(), account ?? "");
        var contacts = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var address = row[0];
            if (address.Contains('@') && (!contacts.TryGetValue(address, out var name) || name == ""))
                contacts[address] = row[1] == address ? "" : row[1];
            foreach (var field in row.Skip(2))
                foreach (var email in field.Split([',',';'], StringSplitOptions.TrimEntries))
                    if (email.Contains('@')) contacts.TryAdd(email, "");
        }
        return contacts;
    }

    public object Page(string? account, string? folder, string? q, bool? unread, string? sort, int? offset, string[]? hits = null)
    {
        var terms = (q ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string order = sort switch { "By sender" => "sender COLLATE NOCASE", "Oldest first" => "stamp", _ => "stamp DESC" };
        var scope = terms.Length > 0 ? "(rowid IN (SELECT rowid FROM search WHERE search MATCH @3) OR id IN (SELECT value FROM json_each(@5)))"
            : folder == "Flagged" ? "flagged AND folder<>'Trash'" : "folder=@0";
        var match = string.Join(" ", terms.Select(t => "\"" + t.Replace("\"", "\"\"") + "\"*"));
        var dedup = terms.Length > 0 || folder == "Flagged" ? "GROUP BY account,coalesce(gmail,id) HAVING max(stamp) IS NOT NULL" : "";
        var rows = Query($"""
            SELECT summary, (SELECT substr(body,1,512) FROM search WHERE search.rowid=messages.rowid)
            FROM messages WHERE {scope} AND (@1='' OR account=@1) AND (@2=0 OR unread)
            {dedup} ORDER BY {order},id LIMIT 51 OFFSET @4
            """, r => Mail.Parse(r.GetString(0)) with
            {
                Preview = r.IsDBNull(1) ? null : MailText.Preview(r.GetString(1))
            }, folder ?? "Inbox", account ?? "", unread ?? false, match, Math.Max(0, offset ?? 0), JsonSerializer.Serialize(hits ?? []));
        return new { messages = rows.Take(50), more = rows.Count > 50 };
    }
}
