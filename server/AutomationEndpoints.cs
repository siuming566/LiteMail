using System.Text.Json;

sealed class AutomationEndpoints(
    Store store,
    Mailbox mailbox,
    AutomationStore autoStore,
    AutomationWorker worker,
    AiProviders providers,
    IAutomationClock? clock = null)
{
    readonly IAutomationClock time = clock ?? SystemAutomationClock.Instance;

    public void Map(RouteGroupBuilder root)
    {
        var api = root.MapGroup("/automation");

        api.MapGet("/rules", () =>
        {
            var state = autoStore.GetState();
            var draft = autoStore.GetRevision(state.DraftRevision);
            var active = autoStore.GetRevision(state.ActiveRevision);
            var schedules = autoStore.ListSchedules();
            var tz = AutomationSchedule.ResolveTimeZone(state.Timezone);
            var nextRuns = schedules.Select(s =>
            {
                var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(s.NextUtc), tz);
                return new
                {
                    ruleId = s.RuleId,
                    frequency = s.Frequency,
                    localTime = s.LocalTime,
                    timezone = s.Timezone,
                    nextUtc = s.NextUtc,
                    nextLocal = $"{local:yyyy-MM-dd HH:mm} ({tz.Id})"
                };
            }).ToArray();

            return Results.Ok(new
            {
                enabled = state.Enabled,
                generation = state.Generation,
                timezone = state.Timezone,
                inFlight = autoStore.InFlightJobCount(),
                nextWake = state.NextWake,
                nextRuns,
                baselinePending = state.Enabled && store.Accounts()
                    .Where(a => a.Enabled && (active?.ScopeAccountIds.Length == 0 || active?.ScopeAccountIds.Contains(a.Id) == true))
                    .Any(a => autoStore.GetCursor(a.Id, "Inbox") == null),
                draft = draft == null ? null : FormatRevision(draft),
                active = active == null ? null : FormatRevision(active)
            });
        });

        api.MapPut("/rules", (SaveRulesRequest req) =>
        {
            var text = req.Text ?? "";
            if (text.Length > AutomationConstants.MaxDocumentLength)
                return Results.BadRequest(new { error = $"Rules document exceeds {AutomationConstants.MaxDocumentLength} characters." });

            string tzId;
            try
            {
                var tz = AutomationSchedule.ResolveTimeZone(req.Timezone);
                tzId = string.IsNullOrWhiteSpace(req.Timezone) ? tz.Id : req.Timezone.Trim();
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var state = autoStore.GetState();
            var currentDraft = autoStore.GetRevision(state.DraftRevision);
            if (req.ExpectedVersion.HasValue && currentDraft != null && currentDraft.Version != req.ExpectedVersion.Value)
            {
                return Results.Conflict(new
                {
                    error = "Rules draft was modified elsewhere. Reload and try again.",
                    currentVersion = currentDraft.Version
                });
            }

            var availableAccounts = mailbox.AgentAccounts().Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            var scopeIds = (req.AccountIds ?? [])
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (scopeIds.Any(id => !availableAccounts.Contains(id)))
                return Results.BadRequest(new { error = "One or more selected accounts are unknown or disabled." });
            if (req.AccountIds == null)
                scopeIds = availableAccounts.ToArray();

            var nowMs = time.UtcNow.ToUnixTimeMilliseconds();
            var nextVersion = autoStore.MaxRevisionVersion() + 1;
            var revisionId = Guid.NewGuid().ToString("N");
            var hash = AutomationCompiler.ComputeInputHash(text, req.ConnectionId, req.FamilyId, req.Effort, scopeIds, tzId);
            var isEmpty = AutomationCompiler.ExtractRuleLines(text).Length == 0;
            if (!isEmpty && scopeIds.Length == 0)
                return Results.BadRequest(new { error = "Select an enabled mailbox before saving rules." });

            var draft = new AutomationRevisionRecord(
                Id: revisionId,
                Version: nextVersion,
                Text: text,
                InputHash: hash,
                ConnectionId: req.ConnectionId,
                FamilyId: req.FamilyId,
                Effort: req.Effort,
                Timezone: tzId,
                ScopeAccountIds: scopeIds,
                Grants: new AutomationGrants(ApprovedAccountIds: scopeIds),
                SchemaVersion: AutomationConstants.SchemaVersion,
                CompilerVersion: AutomationConstants.CompilerVersion,
                Plan: isEmpty ? new AutomationPlan(AutomationConstants.SchemaVersion, []) : null,
                Status: isEmpty ? "empty" : "compiling",
                Errors: [],
                Summaries: [],
                Created: nowMs,
                Updated: nowMs);

            var jobId = Guid.NewGuid().ToString("N");
            store.Atomic(() =>
            {
                autoStore.SaveRevision(draft);
                autoStore.UpdateState(draftRevision: revisionId, setDraft: true, timezone: tzId, updated: nowMs);
                if (!isEmpty)
                {
                    autoStore.TryEnqueueJob(new AutomationJobRecord(
                        Id: jobId,
                        EventKey: $"compile:{revisionId}",
                        RevisionId: revisionId,
                        Generation: state.Generation,
                        Kind: "compile",
                        Origin: "user",
                        Depth: 0,
                        Account: null,
                        RuleId: null,
                        PayloadJson: "{}",
                        DueAt: nowMs,
                        LeaseUntil: null,
                        Attempts: 0,
                        State: "queued",
                        ContinuationJson: null,
                        ResultJson: null,
                        Error: null,
                        Created: nowMs,
                        Updated: nowMs));
                }
            });

            if (!isEmpty) worker.Signal();
            return Results.Accepted($"/api/v1/automation/jobs/{jobId}", new
            {
                jobId = isEmpty ? null : jobId,
                revisionId,
                version = nextVersion,
                status = draft.Status,
                empty = isEmpty
            });
        });

        api.MapPost("/preview", (PreviewRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.RevisionId))
                return Results.BadRequest(new { error = "revisionId is required." });
            var rev = autoStore.GetRevision(req.RevisionId);
            if (rev == null) return Results.NotFound(new { error = "Revision not found." });
            if (rev.Status is not ("valid" or "active" or "empty"))
                return Results.BadRequest(new { error = "Validate rules before running preview." });
            if (!req.AcceptDataExposure && rev.Plan?.Rules.Any(r => r.Match.Label != null) == true)
                return Results.BadRequest(new { error = "Review provider data sharing before preview." });

            var state = autoStore.GetState();
            var nowMs = time.UtcNow.ToUnixTimeMilliseconds();
            var selected = (req.SelectedMessageIds ?? [])
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Take(AutomationConstants.MaxPreviewMessages)
                .ToArray();

            var jobId = Guid.NewGuid().ToString("N");
            autoStore.TryEnqueueJob(new AutomationJobRecord(
                Id: jobId,
                EventKey: $"preview:{jobId}",
                RevisionId: rev.Id,
                Generation: state.Generation,
                Kind: "preview",
                Origin: "user",
                Depth: 0,
                Account: null,
                RuleId: null,
                PayloadJson: JsonSerializer.Serialize(new { selectedMessageIds = selected }, AutomationConstants.WebJson),
                DueAt: nowMs,
                LeaseUntil: null,
                Attempts: 0,
                State: "queued",
                ContinuationJson: null,
                ResultJson: null,
                Error: null,
                Created: nowMs,
                Updated: nowMs));
            worker.Signal();
            return Results.Accepted($"/api/v1/automation/jobs/{jobId}", new { jobId });
        });

        api.MapGet("/jobs/{id}", (string id) =>
        {
            var job = autoStore.GetJob(id);
            if (job == null) return Results.NotFound();
            JsonElement? result = null;
            if (!string.IsNullOrEmpty(job.ResultJson))
            {
                try { result = JsonSerializer.Deserialize<JsonElement>(job.ResultJson); }
                catch { }
            }
            return Results.Ok(new
            {
                id = job.Id,
                kind = job.Kind,
                revisionId = job.RevisionId,
                state = job.State,
                error = job.Error,
                result,
                created = job.Created,
                updated = job.Updated
            });
        });

        api.MapPost("/activate", (ActivateRulesRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.RevisionId))
                return Results.BadRequest(new { error = "revisionId is required." });
            var rev = autoStore.GetRevision(req.RevisionId);
            if (rev == null) return Results.NotFound(new { error = "Revision not found." });
            if (rev.Status is not ("valid" or "active"))
                return Results.BadRequest(new { error = "Only validated rules can be activated." });
            if (rev.Plan == null)
                return Results.BadRequest(new { error = "Revision has no compiled plan." });

            // Validate provider is still automation-eligible if semantic rules exist.
            var needsModel = rev.Plan.Rules.Any(r => r.Match.Label != null || r.Actions.Any(a => a.Kind == "briefing"));
            if (needsModel)
            {
                var (resolved, err) = providers.ResolveSelection(rev.ConnectionId, rev.FamilyId, rev.Effort, null, "automation");
                if (resolved == null)
                    return Results.BadRequest(new { error = err ?? "Selected AI provider is not eligible for automation." });
                if (!req.AcceptDataExposure)
                    return Results.BadRequest(new { error = "Accept the provider data exposure notice before enabling rules." });
            }

            var state = autoStore.GetState();
            var currentActive = autoStore.GetRevision(state.ActiveRevision);
            if (req.ExpectedActiveVersion.HasValue && (currentActive?.Version ?? 0) != req.ExpectedActiveVersion.Value)
            {
                return Results.Conflict(new
                {
                    error = "Active rules changed in another window. Reload before activating.",
                    currentActiveVersion = currentActive?.Version ?? 0
                });
            }

            // Server-enforced grant checks (never silently escalate permissions).
            var requiresFlag = rev.Plan.Rules.Any(r => r.Actions.Any(a => a.Kind == "flag"));
            var requiredFolders = rev.Plan.Rules
                .SelectMany(r => r.Actions)
                .Where(a => a.Kind == "move" && a.TargetKind == "customFolder" && !string.IsNullOrWhiteSpace(a.FolderName))
                .Select(a => a.FolderName!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var requiresArchiveFolders = rev.Plan.Rules.Any(r => r.Actions.Any(a => a.TargetKind == "deliveryYearFolder"));

            if (requiresFlag && !req.AllowFlag)
                return Results.BadRequest(new { error = "Grant flagging permission to activate these rules." });
            if ((requiredFolders.Length > 0 || requiresArchiveFolders) && !req.AllowCreateFolders)
                return Results.BadRequest(new { error = "Grant folder creation/move permission to activate these rules." });

            var acceptedFolders = (req.AllowedTargetFolders ?? requiredFolders)
                .Where(f => requiredFolders.Contains(f, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var approvedAccounts = (req.ApprovedAccountIds ?? rev.ScopeAccountIds)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var available = mailbox.AgentAccounts().Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            if (approvedAccounts.Length == 0 ||
                approvedAccounts.Any(id => !available.Contains(id) || !rev.ScopeAccountIds.Contains(id)))
                return Results.BadRequest(new { error = "Choose at least one available account from the reviewed scope." });

            var finalGrants = new AutomationGrants(
                AllowFlag: req.AllowFlag,
                AllowCreateFolders: req.AllowCreateFolders,
                AllowedTargetFolders: acceptedFolders,
                AllowTrash: req.AllowTrash,
                SpamPolicyCalibrated: false, // Remains uncalibrated/review-only until calibrated acceptance set passes.
                ApprovedAccountIds: approvedAccounts,
                DataExposure: rev.Grants.DataExposure);

            var nowUtc = time.UtcNow;
            var nowMs = nowUtc.ToUnixTimeMilliseconds();
            var tz = AutomationSchedule.ResolveTimeZone(rev.Timezone);
            var schedules = rev.Plan.Rules
                .Where(r => r.Trigger == "scheduler.tick" && r.Schedule != null)
                .Select(r =>
                {
                    var (nextUtc, _) = AutomationSchedule.ComputeNextOccurrence(
                        r.Schedule!.Frequency, r.Schedule.LocalTime, tz, nowUtc);
                    return new AutomationScheduleRecord(
                        rev.Id, r.Id, r.Schedule.Frequency, r.Schedule.LocalTime,
                        rev.Timezone, nextUtc.ToUnixTimeMilliseconds(), null);
                })
                .ToArray();

            var nextGen = state.Generation + 1;
            store.Atomic(() =>
            {
                autoStore.CancelQueuedJobs();
                if (!state.Enabled)
                    autoStore.ClearCursors(); // Fresh baseline on resume (no replay of mail received while paused).
                autoStore.SaveRevision(rev with { Status = "active", Grants = finalGrants, ScopeAccountIds = approvedAccounts, Updated = nowMs });
                autoStore.ReplaceSchedulesForRevision(rev.Id, schedules);
                autoStore.UpdateState(
                    enabled: true,
                    generation: nextGen,
                    activeRevision: rev.Id,
                    setActive: true,
                    timezone: rev.Timezone,
                    nextWake: schedules.Length > 0 ? schedules.Min(s => s.NextUtc) : null,
                    setNextWake: true,
                    updated: nowMs);
            });

            worker.CancelActiveRun();
            return Results.Ok(new
            {
                enabled = true,
                generation = nextGen,
                activeRevisionId = rev.Id,
                activeVersion = rev.Version,
                spamPolicyCalibrated = false
            });
        });

        api.MapPost("/pause", () =>
        {
            var nowMs = time.UtcNow.ToUnixTimeMilliseconds();
            var state = autoStore.GetState();
            var nextGen = state.Generation + 1;
            int inFlight = 0;
            store.Atomic(() =>
            {
                inFlight = autoStore.InFlightJobCount();
                autoStore.UpdateState(enabled: false, generation: nextGen, nextWake: null, setNextWake: true, updated: nowMs);
                autoStore.CancelQueuedJobs();
                autoStore.ClearSchedules();
            });
            worker.CancelActiveRun();
            return Results.Ok(new { enabled = false, generation = nextGen, inFlight });
        });

        // --- Local AI Activity virtual mailbox routes ---
        api.MapGet("/activities", (string? q, bool? unread, string? sort, int? offset) =>
            Results.Ok(autoStore.ListActivities(q, unread, sort, offset)));

        api.MapGet("/activities/{id}", (string id) =>
        {
            var detail = autoStore.GetActivity(id);
            return detail == null ? Results.NotFound() : Results.Ok(detail);
        });

        api.MapPatch("/activities/{id}", (string id, PatchActivityRequest req) =>
        {
            var ok = autoStore.PatchActivity(id, req.Unread, req.Flagged);
            return ok ? Results.NoContent() : Results.NotFound();
        });

        api.MapDelete("/activities/{id}", (string id) =>
        {
            var ok = autoStore.DeleteActivity(id);
            return ok ? Results.NoContent() : Results.NotFound();
        });
    }

    static object FormatRevision(AutomationRevisionRecord rev) => new
    {
        id = rev.Id,
        version = rev.Version,
        text = rev.Text,
        connectionId = rev.ConnectionId,
        familyId = rev.FamilyId,
        effort = rev.Effort,
        timezone = rev.Timezone,
        scopeAccountIds = rev.ScopeAccountIds,
        grants = rev.Grants,
        status = rev.Status,
        errors = rev.Errors,
        summaries = rev.Summaries,
        created = rev.Created,
        updated = rev.Updated
    };
}
