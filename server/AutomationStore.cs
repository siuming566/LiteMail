using System.Text.Json;

sealed class AutomationStore(Store store)
{
    static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public AutomationStateRecord GetState()
    {
        var row = store.Query(
            "SELECT enabled,generation,draft_revision,active_revision,timezone,next_wake,updated FROM automation_state WHERE id=1",
            r => new AutomationStateRecord(
                r.GetBoolean(0),
                r.GetInt64(1),
                r.IsDBNull(2) ? null : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3),
                r.GetString(4),
                r.IsDBNull(5) ? null : r.GetInt64(5),
                r.GetInt64(6)))
            .SingleOrDefault();
        return row ?? new AutomationStateRecord(false, 1, null, null, "UTC", null, 0);
    }

    public void UpdateState(Action<AutomationStateRecord>? _ = null, bool? enabled = null,
        long? generation = null, string? draftRevision = null, bool setDraft = false,
        string? activeRevision = null, bool setActive = false,
        string? timezone = null, long? nextWake = null, bool setNextWake = false,
        long? updated = null)
    {
        var cur = GetState();
        store.Exec("""
            INSERT INTO automation_state(id,enabled,generation,draft_revision,active_revision,timezone,next_wake,updated)
            VALUES(1,@0,@1,@2,@3,@4,@5,@6)
            ON CONFLICT(id) DO UPDATE SET
                enabled=@0, generation=@1, draft_revision=@2, active_revision=@3,
                timezone=@4, next_wake=@5, updated=@6
            """,
            (enabled ?? cur.Enabled) ? 1 : 0,
            generation ?? cur.Generation,
            setDraft ? draftRevision : cur.DraftRevision,
            setActive ? activeRevision : cur.ActiveRevision,
            timezone ?? cur.Timezone,
            setNextWake ? nextWake : cur.NextWake,
            updated ?? NowMs());
    }

    public int MaxRevisionVersion()
    {
        var v = store.Value("SELECT coalesce(max(version),0) FROM automation_revision");
        return v == null || v == DBNull.Value ? 0 : Convert.ToInt32(v);
    }

    public void SaveRevision(AutomationRevisionRecord rev)
    {
        store.Exec("""
            INSERT INTO automation_revision(
                id,version,text,input_hash,connection_id,family_id,effort,timezone,
                scope_json,grants_json,schema_version,compiler_version,plan_json,
                status,errors_json,summary_json,created,updated)
            VALUES(@0,@1,@2,@3,@4,@5,@6,@7,@8,@9,@10,@11,@12,@13,@14,@15,@16,@17)
            ON CONFLICT(id) DO UPDATE SET
                text=@2,input_hash=@3,connection_id=@4,family_id=@5,effort=@6,timezone=@7,
                scope_json=@8,grants_json=@9,schema_version=@10,compiler_version=@11,
                plan_json=@12,status=@13,errors_json=@14,summary_json=@15,updated=@17
            """,
            rev.Id, rev.Version, rev.Text, rev.InputHash,
            rev.ConnectionId, rev.FamilyId, rev.Effort, rev.Timezone,
            JsonSerializer.Serialize(rev.ScopeAccountIds, AutomationConstants.WebJson),
            JsonSerializer.Serialize(rev.Grants, AutomationConstants.WebJson),
            rev.SchemaVersion, rev.CompilerVersion,
            rev.Plan == null ? null : JsonSerializer.Serialize(rev.Plan, AutomationConstants.WebJson),
            rev.Status,
            JsonSerializer.Serialize(rev.Errors, AutomationConstants.WebJson),
            JsonSerializer.Serialize(rev.Summaries, AutomationConstants.WebJson),
            rev.Created, rev.Updated);
    }

    static AutomationRevisionRecord ReadRevision(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(
            r.GetString(0),
            r.GetInt32(1),
            r.GetString(2),
            r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4),
            r.IsDBNull(5) ? null : r.GetString(5),
            r.IsDBNull(6) ? null : r.GetString(6),
            r.GetString(7),
            JsonSerializer.Deserialize<string[]>(r.GetString(8), AutomationConstants.WebJson) ?? [],
            JsonSerializer.Deserialize<AutomationGrants>(r.GetString(9), AutomationConstants.WebJson) ?? new(),
            r.GetInt32(10),
            r.GetInt32(11),
            r.IsDBNull(12) ? null : JsonSerializer.Deserialize<AutomationPlan>(r.GetString(12), AutomationConstants.WebJson),
            r.GetString(13),
            r.IsDBNull(14) ? [] : JsonSerializer.Deserialize<AutomationError[]>(r.GetString(14), AutomationConstants.WebJson) ?? [],
            r.IsDBNull(15) ? [] : JsonSerializer.Deserialize<AutomationRuleInterpretation[]>(r.GetString(15), AutomationConstants.WebJson) ?? [],
            r.GetInt64(16),
            r.GetInt64(17)
        );

    const string RevisionCols = """
        id,version,text,input_hash,connection_id,family_id,effort,timezone,
        scope_json,grants_json,schema_version,compiler_version,plan_json,
        status,errors_json,summary_json,created,updated
        """;

    public AutomationRevisionRecord? GetRevision(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null :
        store.Query($"SELECT {RevisionCols} FROM automation_revision WHERE id=@0", ReadRevision, id).SingleOrDefault();

    public AutomationRevisionRecord? FindValidatedByHash(string inputHash) =>
        store.Query(
            $"SELECT {RevisionCols} FROM automation_revision WHERE input_hash=@0 AND status IN ('valid','active') ORDER BY updated DESC LIMIT 1",
            ReadRevision, inputHash).SingleOrDefault();

    // --- Cursors ---
    public AutomationCursorRecord? GetCursor(string account, string folder) =>
        store.Query("""
            SELECT account,source,folder,epoch,high_water,known_ids,activated_at,completed_at
            FROM automation_cursor WHERE account=@0 AND folder=@1
            """, r => new AutomationCursorRecord(
                r.GetString(0), r.GetString(1), r.GetString(2),
                (uint)r.GetInt64(3), (uint)r.GetInt64(4),
                JsonSerializer.Deserialize<string[]>(r.GetString(5), AutomationConstants.WebJson) ?? [],
                r.GetInt64(6), r.GetInt64(7)),
            account, folder).SingleOrDefault();

    public void SaveCursor(AutomationCursorRecord c)
    {
        // Keep known_ids bounded so a huge folder doesn't bloat the row.
        var known = c.KnownIds.Length > 5000 ? c.KnownIds[^5000..] : c.KnownIds;
        store.Exec("""
            INSERT INTO automation_cursor(account,source,folder,epoch,high_water,known_ids,activated_at,completed_at)
            VALUES(@0,@1,@2,@3,@4,@5,@6,@7)
            ON CONFLICT(account,folder) DO UPDATE SET
                source=@1, epoch=@3, high_water=@4, known_ids=@5, activated_at=@6, completed_at=@7
            """, c.Account, c.Source, c.Folder, (long)c.Epoch, (long)c.HighWater,
            JsonSerializer.Serialize(known, AutomationConstants.WebJson), c.ActivatedAt, c.CompletedAt);
    }

    public void ClearCursors(string? account = null)
    {
        if (account == null) store.Exec("DELETE FROM automation_cursor");
        else store.Exec("DELETE FROM automation_cursor WHERE account=@0", account);
    }

    // --- Schedules ---
    public void ReplaceSchedulesForRevision(string revisionId, IEnumerable<AutomationScheduleRecord> schedules)
    {
        store.Exec("DELETE FROM automation_schedule");
        foreach (var s in schedules)
        {
            store.Exec("""
                INSERT INTO automation_schedule(revision_id,rule_id,frequency,local_time,timezone,next_utc,last_occurrence)
                VALUES(@0,@1,@2,@3,@4,@5,@6)
                """, revisionId, s.RuleId, s.Frequency, s.LocalTime, s.Timezone, s.NextUtc, s.LastOccurrence);
        }
    }

    public void ClearSchedules() => store.Exec("DELETE FROM automation_schedule");

    public List<AutomationScheduleRecord> ListSchedules() =>
        store.Query("""
            SELECT revision_id,rule_id,frequency,local_time,timezone,next_utc,last_occurrence
            FROM automation_schedule ORDER BY next_utc ASC
            """, r => new AutomationScheduleRecord(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetInt64(5), r.IsDBNull(6) ? null : r.GetString(6)));

    public List<AutomationScheduleRecord> DueSchedules(long nowUtcMs) =>
        store.Query("""
            SELECT revision_id,rule_id,frequency,local_time,timezone,next_utc,last_occurrence
            FROM automation_schedule WHERE next_utc <= @0 ORDER BY next_utc ASC
            """, r => new AutomationScheduleRecord(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetInt64(5), r.IsDBNull(6) ? null : r.GetString(6)),
            nowUtcMs);

    public void AdvanceSchedule(string revisionId, string ruleId, long nextUtcMs, string occurrenceKey)
    {
        store.Exec("""
            UPDATE automation_schedule SET next_utc=@2, last_occurrence=@3
            WHERE revision_id=@0 AND rule_id=@1
            """, revisionId, ruleId, nextUtcMs, occurrenceKey);
    }

    public long? NextScheduleWake()
    {
        var v = store.Value("SELECT min(next_utc) FROM automation_schedule");
        return v == null || v == DBNull.Value ? null : Convert.ToInt64(v);
    }

    // --- Jobs ---
    const string JobCols = """
        id,event_key,revision_id,generation,kind,origin,depth,account,rule_id,
        payload_json,due_at,lease_until,attempts,state,continuation_json,result_json,error,created,updated
        """;

    static AutomationJobRecord ReadJob(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(
            r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3),
            r.GetString(4), r.GetString(5), r.GetInt32(6),
            r.IsDBNull(7) ? null : r.GetString(7),
            r.IsDBNull(8) ? null : r.GetString(8),
            r.GetString(9), r.GetInt64(10),
            r.IsDBNull(11) ? null : r.GetInt64(11),
            r.GetInt32(12), r.GetString(13),
            r.IsDBNull(14) ? null : r.GetString(14),
            r.IsDBNull(15) ? null : r.GetString(15),
            r.IsDBNull(16) ? null : r.GetString(16),
            r.GetInt64(17), r.GetInt64(18)
        );

    public bool TryEnqueueJob(AutomationJobRecord job)
    {
        if (job.Depth > 1) return false;
        if (string.Equals(job.Origin, "automation", StringComparison.OrdinalIgnoreCase)) return false;
        var rows = store.Exec("""
            INSERT OR IGNORE INTO automation_job(
                id,event_key,revision_id,generation,kind,origin,depth,account,rule_id,
                payload_json,due_at,lease_until,attempts,state,continuation_json,result_json,error,created,updated)
            VALUES(@0,@1,@2,@3,@4,@5,@6,@7,@8,@9,@10,@11,@12,@13,@14,@15,@16,@17,@18)
            """,
            job.Id, job.EventKey, job.RevisionId, job.Generation, job.Kind, job.Origin,
            job.Depth, job.Account, job.RuleId, job.PayloadJson, job.DueAt, job.LeaseUntil,
            job.Attempts, job.State, job.ContinuationJson, job.ResultJson, job.Error,
            job.Created, job.Updated);
        return rows > 0;
    }

    public AutomationJobRecord? GetJob(string id) =>
        store.Query($"SELECT {JobCols} FROM automation_job WHERE id=@0", ReadJob, id).SingleOrDefault();

    public AutomationJobRecord? ClaimNextJob(long nowUtcMs, int leaseSeconds = AutomationConstants.LeaseSeconds)
    {
        AutomationJobRecord? claimed = null;
        store.Atomic(() =>
        {
            var candidate = store.Query($"""
                SELECT {JobCols} FROM automation_job
                WHERE (state='queued' AND due_at <= @0)
                   OR (state='running' AND lease_until IS NOT NULL AND lease_until < @0)
                ORDER BY due_at ASC, created ASC LIMIT 1
                """, ReadJob, nowUtcMs).SingleOrDefault();
            if (candidate == null) return;
            var leaseUntil = nowUtcMs + leaseSeconds * 1000L;
            var updated = store.Exec("""
                UPDATE automation_job SET state='running', lease_until=@1, attempts=attempts+1, updated=@2
                WHERE id=@0 AND (
                    (state='queued' AND due_at <= @2) OR
                    (state='running' AND lease_until IS NOT NULL AND lease_until < @2)
                )
                """, candidate.Id, leaseUntil, nowUtcMs);
            if (updated == 1)
                claimed = candidate with { State = "running", LeaseUntil = leaseUntil, Attempts = candidate.Attempts + 1, Updated = nowUtcMs };
        });
        return claimed;
    }

    public void RenewLease(string jobId, long nowUtcMs, int leaseSeconds = AutomationConstants.LeaseSeconds, string? continuationJson = null)
    {
        var leaseUntil = nowUtcMs + leaseSeconds * 1000L;
        if (continuationJson != null)
            store.Exec("UPDATE automation_job SET lease_until=@1, continuation_json=@2, updated=@3 WHERE id=@0 AND state='running'",
                jobId, leaseUntil, continuationJson, nowUtcMs);
        else
            store.Exec("UPDATE automation_job SET lease_until=@1, updated=@2 WHERE id=@0 AND state='running'",
                jobId, leaseUntil, nowUtcMs);
    }

    public void CompleteJob(string jobId, string state, string? resultJson = null, string? error = null, long? nowUtcMs = null)
    {
        store.Exec("""
            UPDATE automation_job SET state=@1, lease_until=NULL, result_json=coalesce(@2,result_json), error=@3, updated=@4
            WHERE id=@0
            """, jobId, state, resultJson, error, nowUtcMs ?? NowMs());
    }

    public void RequeueJob(string jobId, long dueAtUtcMs, string? continuationJson = null, string? error = null, long? nowUtcMs = null)
    {
        store.Exec("""
            UPDATE automation_job SET state='queued', lease_until=NULL, due_at=@1,
                continuation_json=coalesce(@2,continuation_json), error=@3, updated=@4
            WHERE id=@0
            """, jobId, dueAtUtcMs, continuationJson, error, nowUtcMs ?? NowMs());
    }

    public int CancelQueuedJobs(long? beforeGeneration = null)
    {
        if (beforeGeneration.HasValue)
            return store.Exec(
                "UPDATE automation_job SET state='cancelled', lease_until=NULL, updated=@1 WHERE state='queued' AND kind NOT IN ('compile','preview') AND generation < @0",
                beforeGeneration.Value, NowMs());
        return store.Exec(
            "UPDATE automation_job SET state='cancelled', lease_until=NULL, updated=@0 WHERE state='queued' AND kind NOT IN ('compile','preview')",
            NowMs());
    }

    public int CancelAccountJobs(string accountId) =>
        store.Exec("UPDATE automation_job SET state='cancelled', lease_until=NULL, updated=@1 WHERE account=@0 AND state IN ('queued','running')",
            accountId, NowMs());

    public int InFlightJobCount() =>
        Convert.ToInt32(store.Value("SELECT count(*) FROM automation_job WHERE state='running' AND kind NOT IN ('compile','preview')") ?? 0);

    public long? NextJobWake()
    {
        var v = store.Value("""
            SELECT min(CASE state WHEN 'queued' THEN due_at ELSE lease_until END)
            FROM automation_job WHERE state IN ('queued','running')
            """);
        return v == null || v == DBNull.Value ? null : Convert.ToInt64(v);
    }

    // --- Effects ---
    public int JobMoves(string job, string account) =>
        Convert.ToInt32(store.Value("""
            SELECT count(*) FROM automation_effect WHERE job_id=@0 AND account=@1
                AND action_kind='move' AND status IN ('pending','committed','uncertain')
            """, job, account));

    public bool TryRecordEffectIntent(AutomationEffectRecord e)
    {
        var rows = store.Exec("""
            INSERT OR IGNORE INTO automation_effect(
                id,op_key,job_id,revision_id,rule_id,account,source_folder,source_id,
                action_kind,target_folder,dest_id,status,error,created,updated)
            SELECT @0,@1,@2,@3,@4,@5,@6,@7,@8,@9,@10,@11,@12,@13,@14
            WHERE @8 <> 'move' OR NOT EXISTS (
                SELECT 1 FROM automation_effect WHERE account=@5 AND source_id=@7
                AND action_kind='move' AND status IN ('pending','uncertain'))
            """,
            e.Id, e.OpKey, e.JobId, e.RevisionId, e.RuleId, e.Account,
            e.SourceFolder, e.SourceId, e.ActionKind, e.TargetFolder, e.DestId,
            e.Status, e.Error, e.Created, e.Updated);
        return rows > 0;
    }

    public AutomationEffectRecord? GetEffectByOpKey(string opKey) =>
        store.Query("""
            SELECT id,op_key,job_id,revision_id,rule_id,account,source_folder,source_id,
                   action_kind,target_folder,dest_id,status,error,created,updated
            FROM automation_effect WHERE op_key=@0
            """, ReadEffect, opKey).SingleOrDefault();

    public List<AutomationEffectRecord> ListUnresolvedEffects() =>
        store.Query("""
            SELECT id,op_key,job_id,revision_id,rule_id,account,source_folder,source_id,
                   action_kind,target_folder,dest_id,status,error,created,updated
            FROM automation_effect WHERE status IN ('pending','uncertain') ORDER BY created ASC
            """, ReadEffect);

    static AutomationEffectRecord ReadEffect(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(
            r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
            r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8),
            r.IsDBNull(9) ? null : r.GetString(9),
            r.IsDBNull(10) ? null : r.GetString(10),
            r.GetString(11),
            r.IsDBNull(12) ? null : r.GetString(12),
            r.GetInt64(13), r.GetInt64(14)
        );

    public void UpdateEffectStatus(string id, string status, string? destId = null, string? error = null, long? nowUtcMs = null)
    {
        store.Exec("""
            UPDATE automation_effect SET status=@1, dest_id=coalesce(@2,dest_id), error=@3, updated=@4
            WHERE id=@0
            """, id, status, destId, error, nowUtcMs ?? NowMs());
    }

    public int CountMovesSince(string account, long sinceUtcMs) =>
        Convert.ToInt32(store.Value("""
            SELECT count(*) FROM automation_effect
            WHERE account=@0 AND action_kind='move' AND status IN ('pending','committed','uncertain') AND created >= @1
            """, account, sinceUtcMs) ?? 0);

    // --- Suppressions ---
    public void RecordSuppression(string account, string folder, string messageId, long? nowUtcMs = null)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return;
        store.Exec("INSERT OR REPLACE INTO automation_suppression(account,folder,message_id,created) VALUES(@0,@1,@2,@3)",
            account, folder, messageId, nowUtcMs ?? NowMs());
    }

    public bool IsSuppressed(string account, string folder, string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return false;
        var count = Convert.ToInt32(store.Value(
            "SELECT count(*) FROM automation_suppression WHERE account=@0 AND folder=@1 AND message_id=@2",
            account, folder, messageId) ?? 0);
        return count > 0;
    }

    // --- Runs & Cleanup ---
    public void RecordRun(string correlationId, string revisionId, string? ruleId, string? account,
        string kind, int matched, int acted, int skipped, int durationMs,
        string? usageJson = null, string? errorCode = null, long? created = null)
    {
        store.Exec("""
            INSERT INTO automation_run(id,correlation_id,revision_id,rule_id,account,kind,matched,acted,skipped,duration_ms,usage_json,error_code,created)
            VALUES(@0,@1,@2,@3,@4,@5,@6,@7,@8,@9,@10,@11,@12)
            """, Guid.NewGuid().ToString("N"), correlationId, revisionId, ruleId, account,
            kind, matched, acted, skipped, durationMs, usageJson, errorCode, created ?? NowMs());
    }

    public void CleanupOldRecords(long nowUtcMs)
    {
        var cutoff = nowUtcMs - AutomationConstants.RunRetentionDays * 86_400_000L;
        store.Exec("DELETE FROM automation_run WHERE created < @0", cutoff);
        store.Exec("DELETE FROM automation_effect WHERE status IN ('committed','skipped','failed') AND created < @0", cutoff);
        store.Exec("DELETE FROM automation_job WHERE state IN ('done','cancelled','failed') AND created < @0", cutoff);
        store.Exec("DELETE FROM automation_suppression WHERE created < @0", cutoff);
    }

    // --- AI Activity (Local Virtual Mailbox) ---
    public string? PublishActivity(string reportKey, string kind, string subject, string body,
        ActivityLink[]? links = null, string[]? accounts = null, long? created = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var preview = MakePreview(body);
        var linkList = links ?? [];
        var acctList = (accounts ?? linkList.Select(l => l.Account))
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var rows = store.Exec("""
            INSERT OR IGNORE INTO ai_activity(
                id,report_key,kind,subject,preview,body,links_json,accounts_json,created,unread,flagged,deleted)
            VALUES(@0,@1,@2,@3,@4,@5,@6,@7,@8,1,0,0)
            """,
            id, reportKey, kind, subject.Length > 200 ? subject[..200] : subject,
            preview, body,
            JsonSerializer.Serialize(linkList, AutomationConstants.WebJson),
            JsonSerializer.Serialize(acctList, AutomationConstants.WebJson),
            created ?? NowMs());
        return rows > 0 ? id : null;
    }

    static string MakePreview(string body)
    {
        var flat = string.Join(" ", body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length > 180 ? flat[..177] + "…" : flat;
    }

    public int UnreadActivityCount() =>
        Convert.ToInt32(store.Value("SELECT count(*) FROM ai_activity WHERE deleted=0 AND unread=1") ?? 0);

    public object ListActivities(string? q, bool? unread, string? sort, int? offset, int limit = 50)
    {
        limit = Math.Clamp(limit, 1, 100);
        var skip = Math.Max(0, offset ?? 0);
        var order = sort switch
        {
            "Oldest first" => "created ASC, id ASC",
            "By sender" => "subject COLLATE NOCASE ASC, created DESC, id ASC",
            _ => "created DESC, id ASC"
        };
        var term = (q ?? "").Trim();
        var like = term.Length > 0 ? $"%{term.Replace("%", "\\%").Replace("_", "\\_")}%" : "";
        var rows = store.Query($"""
            SELECT id,kind,subject,preview,created,unread,flagged,
                   coalesce(json_array_length(links_json),0)
            FROM ai_activity
            WHERE deleted=0
              AND (@0=0 OR unread=1)
              AND (@1='' OR subject LIKE @1 ESCAPE '\' OR preview LIKE @1 ESCAPE '\' OR body LIKE @1 ESCAPE '\')
            ORDER BY {order}
            LIMIT @2 OFFSET @3
            """, r => new ActivityItem(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetInt64(4), r.GetBoolean(5), r.GetBoolean(6), r.GetInt32(7)),
            unread == true ? 1 : 0, like, limit + 1, skip);
        return new
        {
            activities = rows.Take(limit).ToArray(),
            more = rows.Count > limit,
            unreadCount = UnreadActivityCount()
        };
    }

    public ActivityDetail? GetActivity(string id) =>
        store.Query("""
            SELECT id,kind,subject,preview,body,links_json,created,unread,flagged
            FROM ai_activity WHERE id=@0 AND deleted=0
            """, r => new ActivityDetail(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                JsonSerializer.Deserialize<ActivityLink[]>(r.GetString(5), AutomationConstants.WebJson) ?? [],
                r.GetInt64(6), r.GetBoolean(7), r.GetBoolean(8)),
            id).SingleOrDefault();

    public bool PatchActivity(string id, bool? unread, bool? flagged)
    {
        if (unread == null && flagged == null) return GetActivity(id) != null;
        var rows = store.Exec("""
            UPDATE ai_activity SET
                unread = coalesce(@1, unread),
                flagged = coalesce(@2, flagged)
            WHERE id=@0 AND deleted=0
            """, id, unread.HasValue ? (unread.Value ? 1 : 0) : null,
            flagged.HasValue ? (flagged.Value ? 1 : 0) : null);
        return rows > 0;
    }

    public bool DeleteActivity(string id)
    {
        // Retain minimal deduplication receipt while removing content and references.
        var rows = store.Exec("""
            UPDATE ai_activity SET
                deleted=1, unread=0, flagged=0, subject='', preview='', body='',
                links_json='[]', accounts_json='[]'
            WHERE id=@0 AND deleted=0
            """, id);
        return rows > 0;
    }

    public void RedactAccount(string accountId)
    {
        store.Atomic(() =>
        {
            CancelAccountJobs(accountId);
            ClearCursors(accountId);
            store.Exec("DELETE FROM automation_suppression WHERE account=@0", accountId);
            // Strip account references from reports and remove content for single-account reports.
            var rows = store.Query("""
                SELECT id, links_json, accounts_json, body FROM ai_activity WHERE deleted=0
                """, r => (id: r.GetString(0), links: r.GetString(1), accounts: r.GetString(2), body: r.GetString(3)));
            foreach (var row in rows)
            {
                var accts = JsonSerializer.Deserialize<string[]>(row.accounts, AutomationConstants.WebJson) ?? [];
                var links = JsonSerializer.Deserialize<ActivityLink[]>(row.links, AutomationConstants.WebJson) ?? [];
                var matchesAccount = accts.Contains(accountId, StringComparer.Ordinal) ||
                                     links.Any(l => l.Account == accountId);
                if (!matchesAccount) continue;
                var remainingAccts = accts.Where(a => a != accountId).ToArray();
                var remainingLinks = links.Where(l => l.Account != accountId).ToArray();
                if (remainingAccts.Length == 0 && remainingLinks.Length == 0)
                {
                    store.Exec("""
                        UPDATE ai_activity SET deleted=1, unread=0, flagged=0,
                            subject='', preview='', body='', links_json='[]', accounts_json='[]'
                        WHERE id=@0
                        """, row.id);
                }
                else
                {
                    store.Exec("""
                        UPDATE ai_activity SET links_json=@1, accounts_json=@2
                        WHERE id=@0
                        """, row.id,
                        JsonSerializer.Serialize(remainingLinks, AutomationConstants.WebJson),
                        JsonSerializer.Serialize(remainingAccts, AutomationConstants.WebJson));
                }
            }
        });
    }
}
