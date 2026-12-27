using System.Diagnostics;
using System.Text.Json;

sealed class AutomationWorker : BackgroundService
{
    readonly Store store;
    readonly AutomationStore autoStore;
    readonly Mailbox mailbox;
    readonly AutomationCompiler compiler;
    readonly AutomationEngine engine;
    readonly IAutomationClock clock;
    readonly SemaphoreSlim wake = new(0, 1);
    readonly Lock wakeGate = new();
    readonly Lock runGate = new();
    CancellationTokenSource? activeRunCts;
    bool initialized;

    public AutomationWorker(
        Store store,
        AutomationStore autoStore,
        Mailbox mailbox,
        AutomationCompiler compiler,
        AutomationEngine engine,
        IAutomationClock? clock = null)
    {
        this.store = store;
        this.autoStore = autoStore;
        this.mailbox = mailbox;
        this.compiler = compiler;
        this.engine = engine;
        this.clock = clock ?? SystemAutomationClock.Instance;
        mailbox.SetAutomationHooks(OnInboxReconciled, AccountDisconnected);
        mailbox.ActivityUnreadProvider = autoStore.UnreadActivityCount;
    }

    void AccountDisconnected(string id)
    {
        var pause = false;
        store.Atomic(() =>
        {
            var state = autoStore.GetState();
            if (!state.Enabled || autoStore.GetRevision(state.ActiveRevision)?.ScopeAccountIds.Contains(id) != true)
                return;
            pause = true;
            autoStore.UpdateState(enabled: false, generation: state.Generation + 1, setNextWake: true);
            autoStore.CancelQueuedJobs();
            autoStore.ClearSchedules();
            autoStore.PublishActivity($"disconnect:{state.Generation}", "warning", "Rules paused",
                "An approved mailbox was disconnected or changed. Review the accounts in Rules before resuming.");
        });
        if (pause) CancelActiveRun();
    }

    public void Signal()
    {
        lock (wakeGate)
            if (wake.CurrentCount == 0) wake.Release();
    }

    public void CancelActiveRun()
    {
        lock (runGate)
        {
            try { activeRunCts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        Signal();
    }

    // Durable arrival capture called inside Mailbox.Poll() AFTER headers are saved & reconciled.
    // Completely independent of desktop notifications (InboxCursor).
    public void OnInboxReconciled(Account account, string folder, uint epoch, uint[] presentUids)
    {
        if (folder != "Inbox") return;
        var state = autoStore.GetState();
        if (!state.Enabled || string.IsNullOrEmpty(state.ActiveRevision)) return;
        var rev = autoStore.GetRevision(state.ActiveRevision);
        if (rev?.Plan == null) return;
        if (!rev.ScopeAccountIds.Contains(account.Id, StringComparer.Ordinal))
            return;

        var nowMs = clock.UtcNow.ToUnixTimeMilliseconds();
        const string sourceKind = "imap";
        var cached = store.Cached(account.Id, "Inbox", epoch);

        var enqueued = false;
        store.Atomic(() =>
        {
            var cursor = autoStore.GetCursor(account.Id, "Inbox");
            string[] currentIds = [];
            var maxUid = presentUids.Length > 0 ? presentUids.Max() : 0u;

            // First enable / post-pause resume: establish baseline without replaying existing Inbox mail.
            if (cursor == null)
            {
                autoStore.SaveCursor(new AutomationCursorRecord(
                    account.Id, sourceKind, "Inbox", epoch, maxUid, currentIds, nowMs, nowMs));
                return;
            }

            // UIDVALIDITY reset or provider identity change: rebaseline and report the gap.
            if (cursor.Epoch != epoch || cursor.Source != sourceKind)
            {
                autoStore.SaveCursor(new AutomationCursorRecord(
                    account.Id, sourceKind, "Inbox", epoch, maxUid, currentIds, nowMs, nowMs));
                autoStore.PublishActivity(
                    $"gap:{account.Id}:{epoch}:{nowMs / 60000}",
                    "notice",
                    "Mailbox baseline reset",
                    $"The Inbox identity changed for {account.Email} (epoch {cursor.Epoch} → {epoch}). " +
                    "LiteMail established a new baseline and did not replay older messages.",
                    accounts: [account.Id],
                    created: nowMs);
                return;
            }

            var candidates = cached.Values.Where(m => m.Uid > cursor.HighWater).ToArray();

            var newIds = new List<string>();
            foreach (var mail in candidates)
            {
                if (autoStore.IsSuppressed(account.Id, "Inbox", mail.MessageId)) continue;
                newIds.Add(mail.Id);
            }

            if (newIds.Count > 0)
            {
                var hasArrivalRules = rev.Plan.Rules.Any(r => r.Trigger == "mail.received");
                if (hasArrivalRules)
                {
                    foreach (var chunk in newIds.Chunk(AutomationConstants.MaxBatchMessages))
                    {
                        var sorted = string.Join(",", chunk.OrderBy(x => x, StringComparer.Ordinal));
                        var eventKey = $"arrival:{account.Id}:{epoch}:{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sorted)))[..16]}";
                        var added = autoStore.TryEnqueueJob(new AutomationJobRecord(
                            Id: Guid.NewGuid().ToString("N"),
                            EventKey: eventKey,
                            RevisionId: rev.Id,
                            Generation: state.Generation,
                            Kind: "arrival",
                            Origin: "sync",
                            Depth: 0,
                            Account: account.Id,
                            RuleId: null,
                            PayloadJson: JsonSerializer.Serialize(new { messageIds = chunk }, AutomationConstants.WebJson),
                            DueAt: nowMs,
                            LeaseUntil: null,
                            Attempts: 0,
                            State: "queued",
                            ContinuationJson: null,
                            ResultJson: null,
                            Error: null,
                            Created: nowMs,
                            Updated: nowMs));
                        enqueued |= added;
                    }
                }
            }

            autoStore.SaveCursor(new AutomationCursorRecord(
                account.Id, sourceKind, "Inbox", epoch,
                Math.Max(cursor.HighWater, maxUid),
                currentIds, cursor.ActivatedAt, nowMs));
        });

        if (enqueued) Signal();
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!initialized)
                {
                    initialized = true;
                    try
                    {
                        autoStore.CleanupOldRecords(clock.UtcNow.ToUnixTimeMilliseconds());
                        await ReconcileUnresolvedEffectsAsync(ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Console.Error.WriteLine("Automation startup recovery failed ({0})", ex.GetType().Name);
                    }
                }

                // Always process explicit user-initiated compile/preview jobs, even when automation is disabled.
                var state = autoStore.GetState();
                if (state.Enabled)
                    EnqueueDueSchedules(state);

                var nowMs = clock.UtcNow.ToUnixTimeMilliseconds();
                var job = autoStore.ClaimNextJob(nowMs);
                if (job != null)
                {
                    await ExecuteJobSafelyAsync(job, ct);
                    continue;
                }

                // Disabled mode: zero polling, zero timers, zero inference!
                if (!state.Enabled)
                {
                    var pendingWake = autoStore.NextJobWake();
                    if (pendingWake.HasValue)
                    {
                        var delay = Math.Max(50, pendingWake.Value - clock.UtcNow.ToUnixTimeMilliseconds());
                        await wake.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(delay, 30_000)), ct);
                    }
                    else
                    {
                        await wake.WaitAsync(ct);
                    }
                    continue;
                }

                var nextDue = new[] { autoStore.NextScheduleWake(), autoStore.NextJobWake() }
                    .Where(x => x.HasValue)
                    .Select(x => x!.Value)
                    .DefaultIfEmpty()
                    .Min();
                if (nextDue > 0)
                {
                    var delayMs = Math.Clamp(nextDue - clock.UtcNow.ToUnixTimeMilliseconds(), 50, 60_000);
                    await wake.WaitAsync(TimeSpan.FromMilliseconds(delayMs), ct);
                }
                else
                {
                    await wake.WaitAsync(TimeSpan.FromMinutes(5), ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public int EnqueueDueSchedules(AutomationStateRecord state)
    {
        if (!state.Enabled || string.IsNullOrEmpty(state.ActiveRevision)) return 0;
        var nowUtc = clock.UtcNow;
        var nowMs = nowUtc.ToUnixTimeMilliseconds();
        var count = 0;
        store.Atomic(() =>
        {
            var due = autoStore.DueSchedules(nowMs);
            foreach (var s in due)
            {
                if (s.RevisionId != state.ActiveRevision) continue;
                var tz = AutomationSchedule.ResolveTimeZone(s.Timezone);
                var dueAt = DateTimeOffset.FromUnixTimeMilliseconds(s.NextUtc);
                var occKey = TimeZoneInfo.ConvertTime(dueAt, tz)
                    .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

                // Compute next future occurrence (coalescing missed runs to one current run).
                var (nextUtc, _) = AutomationSchedule.ComputeNextOccurrence(s.Frequency, s.LocalTime, tz, nowUtc);
                autoStore.AdvanceSchedule(s.RevisionId, s.RuleId, nextUtc.ToUnixTimeMilliseconds(), occKey);

                var eventKey = $"schedule:{s.RevisionId}:{s.RuleId}:{occKey}";
                var added = autoStore.TryEnqueueJob(new AutomationJobRecord(
                    Id: Guid.NewGuid().ToString("N"),
                    EventKey: eventKey,
                    RevisionId: s.RevisionId,
                    Generation: state.Generation,
                    Kind: "schedule",
                    Origin: "scheduler",
                    Depth: 0,
                    Account: null,
                    RuleId: s.RuleId,
                    PayloadJson: JsonSerializer.Serialize(new { occurrenceKey = occKey }, AutomationConstants.WebJson),
                    DueAt: nowMs,
                    LeaseUntil: null,
                    Attempts: 0,
                    State: "queued",
                    ContinuationJson: null,
                    ResultJson: null,
                    Error: null,
                    Created: nowMs,
                    Updated: nowMs));
                if (added) count++;
            }
            autoStore.UpdateState(nextWake: autoStore.NextScheduleWake(), setNextWake: true, updated: nowMs);
        });
        return count;
    }

    async Task ExecuteJobSafelyAsync(AutomationJobRecord job, CancellationToken hostCt)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
        lock (runGate) activeRunCts = runCts;
        var sw = Stopwatch.StartNew();
        try
        {
            if (job.Kind == "compile")
            {
                await RunCompileJobAsync(job, runCts.Token);
                return;
            }
            if (job.Kind == "preview")
            {
                await RunPreviewJobAsync(job, runCts.Token);
                return;
            }

            // Guard against stale generation or paused state.
            var state = autoStore.GetState();
            if (!state.Enabled || state.Generation != job.Generation || state.ActiveRevision != job.RevisionId)
            {
                autoStore.CompleteJob(job.Id, "cancelled", error: "Superseded by newer revision or pause.");
                return;
            }
            var rev = autoStore.GetRevision(job.RevisionId);
            if (rev?.Plan == null)
            {
                autoStore.CompleteJob(job.Id, "failed", error: "Active plan unavailable.");
                return;
            }

            if (job.Kind == "arrival")
                await RunArrivalJobAsync(job, rev, state.Generation, sw, runCts.Token);
            else if (job.Kind == "schedule")
                await RunScheduleJobAsync(job, rev, state.Generation, sw, runCts.Token);
            else
                autoStore.CompleteJob(job.Id, "failed", error: $"Unknown job kind: {job.Kind}");
        }
        catch (OperationCanceledException) when (hostCt.IsCancellationRequested)
        {
            autoStore.RequeueJob(job.Id, clock.UtcNow.ToUnixTimeMilliseconds());
        }
        catch (OperationCanceledException)
        {
            autoStore.CompleteJob(job.Id, "cancelled", error: "Cancelled.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Automation job {0} failed ({1})", job.Kind, ex.GetType().Name);
            if (job.Kind is not ("compile" or "preview") && job.Attempts < 3)
            {
                var next = clock.UtcNow.ToUnixTimeMilliseconds() + AutomationSchedule.NextBackoffMs(job.Attempts);
                autoStore.RequeueJob(job.Id, next, error: ex.Message);
            }
            else
            {
                autoStore.CompleteJob(job.Id, "failed", error: ex.Message);
            }
        }
        finally
        {
            lock (runGate)
                if (ReferenceEquals(activeRunCts, runCts)) activeRunCts = null;
        }
    }

    async Task RunCompileJobAsync(AutomationJobRecord job, CancellationToken ct)
    {
        var draft = autoStore.GetRevision(job.RevisionId);
        if (draft == null)
        {
            autoStore.CompleteJob(job.Id, "failed", error: "Draft revision not found.");
            return;
        }
        var accounts = store.Accounts().Where(a => a.Enabled).ToArray();
        var result = await compiler.CompileAsync(draft, accounts, ct);
        var resultJson = JsonSerializer.Serialize(new
        {
            revisionId = result.Id,
            status = result.Status,
            errors = result.Errors,
            summaries = result.Summaries,
            grants = result.Grants
        }, AutomationConstants.WebJson);
        autoStore.CompleteJob(job.Id, "done", resultJson: resultJson);
    }

    async Task RunPreviewJobAsync(AutomationJobRecord job, CancellationToken ct)
    {
        var rev = autoStore.GetRevision(job.RevisionId);
        if (rev == null)
        {
            autoStore.CompleteJob(job.Id, "failed", error: "Revision not found.");
            return;
        }
        string[]? selected = null;
        try
        {
            using var doc = JsonDocument.Parse(job.PayloadJson);
            if (doc.RootElement.TryGetProperty("selectedMessageIds", out var el) && el.ValueKind == JsonValueKind.Array)
                selected = el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray();
        }
        catch { }

        var preview = await engine.PreviewAsync(rev, selected, ct);
        autoStore.CompleteJob(job.Id, "done",
            resultJson: JsonSerializer.Serialize(preview, AutomationConstants.WebJson));
    }

    async Task RunArrivalJobAsync(AutomationJobRecord job, AutomationRevisionRecord rev, long generation, Stopwatch sw, CancellationToken ct)
    {
        string[] messageIds = [];
        try
        {
            using var doc = JsonDocument.Parse(job.PayloadJson);
            if (doc.RootElement.TryGetProperty("messageIds", out var el) && el.ValueKind == JsonValueKind.Array)
                messageIds = el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray();
        }
        catch { }

        var tz = AutomationSchedule.ResolveTimeZone(rev.Timezone);
        var nowUtc = clock.UtcNow;
        var messages = messageIds.Select(id => store.Find(id)).OfType<Mail>()
            .Where(m => m.Account == job.Account && m.Folder == "Inbox" && rev.ScopeAccountIds.Contains(m.Account))
            .ToArray();
        if (messages.Length == 0)
        {
            autoStore.CompleteJob(job.Id, "done");
            return;
        }

        // Only call classifier if there is a semantic rule and provider is available.
        var classifications = new Dictionary<string, ClassifierItem>(StringComparer.Ordinal);
        string? clsError = null;
        var hasSemanticRule = rev.Plan!.Rules.Any(r => r.Trigger == "mail.received" && r.Match.Label != null);
        if (hasSemanticRule)
        {
            var (res, err, transient, retryAfter) = await engine.ClassifyBatchAsync(rev, messages, ct);
            if (err != null)
            {
                if (transient && job.Attempts < 3)
                {
                    var next = clock.UtcNow.ToUnixTimeMilliseconds() + AutomationSchedule.NextBackoffMs(job.Attempts, retryAfter);
                    autoStore.RequeueJob(job.Id, next, error: err);
                    return;
                }
                clsError = err;
                autoStore.PublishActivity(
                    $"provider-err:{rev.Id}:{DateTime.UtcNow:yyyy-MM-dd}",
                    "warning",
                    "AI classifier unavailable",
                    $"Automation could not classify incoming mail: {err}. Deterministic rules continue running.",
                    accounts: [job.Account ?? ""],
                    created: nowUtc.ToUnixTimeMilliseconds());
            }
            else classifications = res;
        }

        // Re-check generation after inference (never held DB lock or account gate during inference).
        var latestState = autoStore.GetState();
        if (!latestState.Enabled || latestState.Generation != generation)
        {
            autoStore.CompleteJob(job.Id, "cancelled", error: "Paused or superseded during classification.");
            return;
        }

        var acted = 0;
        var skipped = 0;
        var reviewItems = new List<(Mail Mail, string Reason)>();
        var flaggedLinks = new List<ActivityLink>();
        var dayStartMs = AutomationSchedule.StartOfLocalDayUtc(nowUtc, tz).ToUnixTimeMilliseconds();
        var movesThisRun = 0;

        foreach (var mail in messages)
        {
            ct.ThrowIfCancellationRequested();
            if (!autoStore.GetState().Enabled || autoStore.GetState().Generation != generation)
            {
                autoStore.CompleteJob(job.Id, "cancelled");
                return;
            }
            classifications.TryGetValue(mail.Id, out var cls);
            var planned = AutomationEngine.PlanArrivalActions(rev, mail, cls, nowUtc, tz);

            // Apply flags before moves!
            foreach (var p in planned.Where(x => x.ActionKind == "flag"))
            {
                var ok = await ExecuteFlagEffectAsync(job, rev, p, ct);
                if (ok)
                {
                    acted++;
                    if (p.FlagValue == true)
                        flaggedLinks.Add(new ActivityLink(mail.Subject, mail.Account, mail.Id, mail.Folder, mail.Subject));
                }
                else skipped++;
            }

            // Collect review-only items
            foreach (var p in planned.Where(x => x.ActionKind == "review"))
                reviewItems.Add((mail, p.Reason));

            // At most one move per message per pass.
            var move = planned.FirstOrDefault(x => x.ActionKind == "move");
            if (move != null && move.TargetFolder != null)
            {
                var movesToday = autoStore.CountMovesSince(mail.Account, dayStartMs);
                if (movesThisRun >= AutomationConstants.MaxMovesPerRun || movesToday >= AutomationConstants.MaxMovesPerDay)
                {
                    skipped++;
                    reviewItems.Add((mail, $"Daily/run move cap reached ({movesToday}/{AutomationConstants.MaxMovesPerDay})."));
                    continue;
                }
                var moved = await ExecuteMoveEffectAsync(job, rev, move, ct);
                if (moved) { acted++; movesThisRun++; }
                else skipped++;
            }
        }

        if (flaggedLinks.Count > 0 || reviewItems.Count > 0)
        {
            var lines = new List<string>();
            if (flaggedLinks.Count > 0)
                lines.Add($"Flagged {flaggedLinks.Count} important message(s) for attention.");
            foreach (var (m, reason) in reviewItems)
                lines.Add($"Review: \"{m.Subject}\" from {m.From} — {reason}");
            var allLinks = flaggedLinks
                .Concat(reviewItems.Select(r => new ActivityLink(r.Mail.Subject, r.Mail.Account, r.Mail.Id, r.Mail.Folder, r.Mail.Subject)))
                .ToArray();
            autoStore.PublishActivity(
                $"arrival-report:{job.EventKey}",
                reviewItems.Count > 0 ? "review" : "summary",
                flaggedLinks.Count > 0 && reviewItems.Count == 0
                    ? $"Flagged {flaggedLinks.Count} message(s)"
                    : "Incoming mail updates",
                string.Join("\n", lines),
                allLinks,
                job.Account != null ? [job.Account] : null,
                clock.UtcNow.ToUnixTimeMilliseconds());
        }

        autoStore.RecordRun(job.Id, rev.Id, null, job.Account, "arrival",
            messages.Length, acted, skipped, (int)sw.ElapsedMilliseconds, errorCode: clsError != null ? "classifier_unavailable" : null);
        autoStore.CompleteJob(job.Id, "done");
    }

    async Task RunScheduleJobAsync(AutomationJobRecord job, AutomationRevisionRecord rev, long generation, Stopwatch sw, CancellationToken ct)
    {
        var rule = rev.Plan!.Rules.FirstOrDefault(r => r.Id == job.RuleId);
        if (rule == null)
        {
            autoStore.CompleteJob(job.Id, "failed", error: "Scheduled rule no longer exists in plan.");
            return;
        }
        var occKey = clock.UtcNow.ToString("yyyy-MM-dd");
        try
        {
            using var doc = JsonDocument.Parse(job.PayloadJson);
            if (doc.RootElement.TryGetProperty("occurrenceKey", out var el) && el.ValueKind == JsonValueKind.String)
                occKey = el.GetString()!;
        }
        catch { }

        if (rule.Actions.Any(a => a.Kind == "briefing"))
        {
            var (ok, _, err, transient) = await engine.RunBriefingAsync(rev, rule, occKey, generation, ct);
            if (!ok && transient && job.Attempts < 3)
            {
                autoStore.RequeueJob(job.Id, clock.UtcNow.ToUnixTimeMilliseconds() + AutomationSchedule.NextBackoffMs(job.Attempts), error: err);
                return;
            }
            autoStore.RecordRun(job.Id, rev.Id, rule.Id, null, "briefing", 0, ok ? 1 : 0, 0, (int)sw.ElapsedMilliseconds, errorCode: err != null ? "briefing_failed" : null);
            autoStore.CompleteJob(job.Id, ok ? "done" : "failed", error: err);
            return;
        }

        if (rule.Actions.Any(a => a.TargetKind == "deliveryYearFolder"))
        {
            await RunArchiveJobAsync(job, rev, rule, occKey, generation, sw, ct);
            return;
        }

        autoStore.CompleteJob(job.Id, "done");
    }

    sealed record ArchivePage(uint Epoch, uint? BeforeUid, bool Complete);

    async Task RunArchiveJobAsync(AutomationJobRecord job, AutomationRevisionRecord rev, AutomationRule rule,
        string occKey, long generation, Stopwatch sw, CancellationToken ct)
    {
        var tz = AutomationSchedule.ResolveTimeZone(rev.Timezone);
        var nowUtc = clock.UtcNow;
        var yrs = rule.Match.OlderThanCalendarYears ?? 1;
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, tz).DateTime;
        var cutoffLocal = localNow.AddYears(-yrs);
        var cutoffUtc = new DateTimeOffset(cutoffLocal, tz.GetUtcOffset(cutoffLocal)).ToUniversalTime();
        var dayStartMs = AutomationSchedule.StartOfLocalDayUtc(nowUtc, tz).ToUnixTimeMilliseconds();

        var scopeIds = rule.Scope == "selectedAccounts" && rule.AccountIds is { Length: > 0 }
            ? rule.AccountIds
            : rev.ScopeAccountIds;
        var accounts = mailbox.AgentAccounts()
            .Where(a => rev.ScopeAccountIds.Contains(a.Id) && scopeIds.Contains(a.Id))
            .ToArray();

        var progress = JsonSerializer.Deserialize<Dictionary<string, ArchivePage>>(job.ContinuationJson ?? "{}") ?? [];
        var acted = accounts.Sum(a => autoStore.JobMoves(job.Id, a.Id));
        var skipped = 0;
        var totalMatched = 0;
        var targetsUsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();

        foreach (var account in accounts)
        {
            ct.ThrowIfCancellationRequested();
            if (!autoStore.GetState().Enabled || autoStore.GetState().Generation != generation)
            {
                autoStore.CompleteJob(job.Id, "cancelled");
                return;
            }

            var checkpoint = progress.GetValueOrDefault(account.Id);
            if (checkpoint?.Complete == true) continue;
            var movesThisAccount = autoStore.JobMoves(job.Id, account.Id);
            uint? beforeUid = checkpoint?.BeforeUid;
            var scannedIds = new HashSet<string>(StringComparer.Ordinal);
            var hasMorePages = true;

            while (hasMorePages && movesThisAccount < AutomationConstants.MaxMovesPerRun)
            {
                var movesToday = autoStore.CountMovesSince(account.Id, dayStartMs);
                if (movesToday >= AutomationConstants.MaxMovesPerDay)
                {
                    notes.Add($"{account.Email}: Reached daily move cap ({AutomationConstants.MaxMovesPerDay}); remaining old mail will continue tomorrow.");
                    break;
                }

                var (page, nextBeforeUid, epoch, seenBatch) = await mailbox.AutomationEnumerateOlderAsync(
                    account, "Inbox", cutoffUtc, beforeUid, scannedIds, 25, ct);
                if (checkpoint != null && epoch != checkpoint.Epoch)
                {
                    notes.Add($"{account.Email}: Inbox identity changed. The next scheduled archive will start a new scan.");
                    break;
                }
                foreach (var sid in seenBatch) scannedIds.Add(sid);

                // Filter strictly by exact calendar-year cutoff in configured timezone.
                var eligible = page
                    .Where(m => m.Date > 0)
                    .Where(m => AutomationEngine.DeterministicMatch(rule.Match, m, nowUtc, tz))
                    .Where(m =>
                    {
                        var ld = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(m.Date), tz).DateTime;
                        return ld < cutoffLocal;
                    })
                    .ToArray();
                totalMatched += eligible.Length;

                foreach (var mail in eligible)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!autoStore.GetState().Enabled || autoStore.GetState().Generation != generation)
                    {
                        autoStore.CompleteJob(job.Id, "cancelled");
                        return;
                    }
                    if (movesThisAccount >= AutomationConstants.MaxMovesPerRun ||
                        autoStore.CountMovesSince(account.Id, dayStartMs) >= AutomationConstants.MaxMovesPerDay)
                    {
                        notes.Add($"{account.Email}: Partial coverage — run/daily move cap reached; will resume on next run.");
                        break;
                    }

                    var targetYearFolder = AutomationSchedule.LocalDeliveryYearFolder(mail.Date, tz);
                    if (mail.Folder.Equals(targetYearFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        skipped++;
                        continue;
                    }

                    var planned = new AutomationEngine.PlannedAction(rule.Id, mail, "move", TargetFolder: targetYearFolder,
                        Reason: $"Delivered before {cutoffLocal:yyyy-MM-dd}");
                    var ok = await ExecuteMoveEffectAsync(job, rev, planned, ct);
                    if (ok)
                    {
                        acted++;
                        movesThisAccount++;
                        targetsUsed.Add(targetYearFolder);
                    }
                    else skipped++;
                }

                beforeUid = nextBeforeUid;
                hasMorePages = nextBeforeUid.HasValue;
                checkpoint = new ArchivePage(epoch, beforeUid, !hasMorePages || movesThisAccount >= AutomationConstants.MaxMovesPerRun);
                progress[account.Id] = checkpoint;
                autoStore.RenewLease(job.Id, clock.UtcNow.ToUnixTimeMilliseconds(),
                    continuationJson: JsonSerializer.Serialize(progress));
            }
        }

        if (acted > 0 || notes.Count > 0)
        {
            var body = $"Archived {acted} message(s) into {string.Join(", ", targetsUsed.DefaultIfEmpty("year folders"))}.";
            if (notes.Count > 0) body += "\n" + string.Join("\n", notes);
            autoStore.PublishActivity(
                $"archive:{rev.Id}:{rule.Id}:{occKey}",
                "summary",
                acted > 0 ? $"Archived {acted} old message(s)" : "Archive run notice",
                body,
                accounts: accounts.Select(a => a.Id).ToArray(),
                created: clock.UtcNow.ToUnixTimeMilliseconds());
        }

        autoStore.RecordRun(job.Id, rev.Id, rule.Id, null, "archive", totalMatched, acted, skipped, (int)sw.ElapsedMilliseconds);
        autoStore.CompleteJob(job.Id, "done");
    }

    async Task<bool> ExecuteFlagEffectAsync(AutomationJobRecord job, AutomationRevisionRecord rev,
        AutomationEngine.PlannedAction p, CancellationToken ct)
    {
        var opKey = $"{job.EventKey}:{p.RuleId}:{p.Mail.Id}:flag:{p.FlagValue}";
        var existing = autoStore.GetEffectByOpKey(opKey);
        if (existing is { Status: "committed" or "skipped" }) return false;

        var effectId = existing?.Id ?? Guid.NewGuid().ToString("N");
        if (existing == null)
        {
            autoStore.TryRecordEffectIntent(new AutomationEffectRecord(
                effectId, opKey, job.Id, rev.Id, p.RuleId, p.Mail.Account, p.Mail.Folder, p.Mail.Id,
                "flag", null, null, "pending", null,
                clock.UtcNow.ToUnixTimeMilliseconds(), clock.UtcNow.ToUnixTimeMilliseconds()));
        }

        var (ok, skipped, err) = await mailbox.AutomationFlagAsync(p.Mail.Account, p.Mail.Id, p.FlagValue ?? true, ct);
        autoStore.UpdateEffectStatus(effectId, ok ? (skipped ? "skipped" : "committed") : "failed", error: err,
            nowUtcMs: clock.UtcNow.ToUnixTimeMilliseconds());
        return ok && !skipped;
    }

    async Task<bool> ExecuteMoveEffectAsync(AutomationJobRecord job, AutomationRevisionRecord rev,
        AutomationEngine.PlannedAction p, CancellationToken ct)
    {
        var target = p.TargetFolder!;
        var opKey = $"{job.EventKey}:{p.RuleId}:{p.Mail.Id}:move:{target}";
        if (autoStore.GetEffectByOpKey(opKey) != null) return false;

        if (!target.Equals("Trash", StringComparison.OrdinalIgnoreCase))
        {
            var (ensured, ensErr) = await mailbox.AutomationEnsureFolderAsync(p.Mail.Account, target, ct);
            if (!ensured)
            {
                autoStore.PublishActivity(
                    $"folder-err:{p.Mail.Account}:{target}",
                    "warning",
                    $"Could not prepare folder '{target}'",
                    ensErr ?? $"Failed to create '{target}'.",
                    accounts: [p.Mail.Account],
                    created: clock.UtcNow.ToUnixTimeMilliseconds());
                return false;
            }
        }

        var effectId = Guid.NewGuid().ToString("N");
        var nowMs = clock.UtcNow.ToUnixTimeMilliseconds();
        if (!autoStore.TryRecordEffectIntent(new AutomationEffectRecord(
                effectId, opKey, job.Id, rev.Id, p.RuleId, p.Mail.Account, p.Mail.Folder, p.Mail.Id,
                "move", target, null, "pending", null, nowMs, nowMs))) return false;

        // Suppress re-capturing our own move if the message later appears in Inbox/folder.
        autoStore.RecordSuppression(p.Mail.Account, target, p.Mail.MessageId, nowMs);

        var allowTrash = target.Equals("Trash", StringComparison.OrdinalIgnoreCase) &&
                         rev.Grants.AllowTrash && rev.Grants.SpamPolicyCalibrated;
        var (ok, skipped, destId, err) = await mailbox.AutomationMoveAsync(
            p.Mail.Account, p.Mail.Id, p.Mail.Folder, target, allowTrash, ct);

        autoStore.UpdateEffectStatus(effectId,
            ok ? (skipped ? "skipped" : "committed") : "uncertain",
            destId: destId, error: err, nowUtcMs: clock.UtcNow.ToUnixTimeMilliseconds());

        if (!ok && !skipped)
        {
            autoStore.PublishActivity(
                $"effect-uncertain:{effectId}",
                "warning",
                "Automation move needs review",
                $"Could not confirm moving message from {p.Mail.Folder} to {target}: {err}. " +
                "LiteMail will not blindly retry this move.",
                [new ActivityLink("Check message", p.Mail.Account, p.Mail.Id, p.Mail.Folder, p.Mail.Subject)],
                [p.Mail.Account],
                clock.UtcNow.ToUnixTimeMilliseconds());
        }
        return ok && !skipped;
    }

    // Reconcile pending effects left behind by a crash between remote success and local commit.
    public async Task ReconcileUnresolvedEffectsAsync(CancellationToken ct)
    {
        var pending = autoStore.ListUnresolvedEffects();
        foreach (var e in pending)
        {
            if (e.Status != "pending") continue;
            var mail = store.Find(e.SourceId);
            if (mail == null)
            {
                autoStore.UpdateEffectStatus(e.Id, "uncertain", error: "Source message absent from local cache on recovery.",
                    nowUtcMs: clock.UtcNow.ToUnixTimeMilliseconds());
                continue;
            }
            if (e.ActionKind == "flag")
            {
                var (found, flagged) = await mailbox.AutomationCheckMessageStateAsync(e.Account, mail, null, ct);
                if (found && flagged)
                    autoStore.UpdateEffectStatus(e.Id, "committed", nowUtcMs: clock.UtcNow.ToUnixTimeMilliseconds());
                else
                    autoStore.UpdateEffectStatus(e.Id, "uncertain", error: "Could not confirm flag state after restart.",
                        nowUtcMs: clock.UtcNow.ToUnixTimeMilliseconds());
            }
            else if (e.ActionKind == "move" && !string.IsNullOrEmpty(e.TargetFolder))
            {
                var (inDest, _) = await mailbox.AutomationCheckMessageStateAsync(e.Account, mail, e.TargetFolder, ct);
                if (inDest)
                {
                    autoStore.UpdateEffectStatus(e.Id, "committed", nowUtcMs: clock.UtcNow.ToUnixTimeMilliseconds());
                }
                else
                {
                    var (inSource, _) = await mailbox.AutomationCheckMessageStateAsync(e.Account, mail, null, ct);
                    autoStore.UpdateEffectStatus(e.Id, "uncertain",
                        error: inSource
                            ? "Move did not complete; message still in source folder."
                            : "Message missing from both source and destination folders after restart.",
                        nowUtcMs: clock.UtcNow.ToUnixTimeMilliseconds());
                    autoStore.PublishActivity(
                        $"reconcile:{e.Id}",
                        "warning",
                        "Uncertain move after restart",
                        $"Automation recovered an incomplete move from {e.SourceFolder} to {e.TargetFolder}. " +
                        "Please verify the message location manually.",
                        [new ActivityLink("Search message", e.Account, e.SourceId, e.SourceFolder, mail.Subject)],
                        [e.Account],
                        clock.UtcNow.ToUnixTimeMilliseconds());
                }
            }
        }
    }
}
