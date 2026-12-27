using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

sealed class AutomationCompiler(AutomationStore autoStore, AiProviders providers)
{
    static readonly string[] ReservedForbiddenWords =
    [
        "send_mail", "smtp", "expunge", "permanent delete", "permanently delete",
        "shell", "powershell", "bash", "sql", "select ", "drop table", "delete from"
    ];

    static readonly string[] ForbiddenTargets =
    [
        "Drafts", "Sent", "Sent Items", "Flagged", "Archive", "All Mail"
    ];

    const string CompilerSystemPrompt = """
        You translate a user's plain-text email automation rules into a strict JSON plan.
        You have NO tools and NO access to any email contents. Output ONLY a single JSON object matching this exact schema, with no extra keys and no markdown fences:
        {
          "version": 1,
          "rules": [
            {
              "id": "r1",
              "line": 1,
              "trigger": "mail.received" | "scheduler.tick",
              "schedule": { "frequency": "daily" | "weekdays", "localTime": "HH:mm" } | null,
              "scope": "approvedInboxes" | "selectedAccounts",
              "accountIds": ["..."] | null,
              "match": {
                "all": [...] | null,
                "any": [...] | null,
                "not": {...} | null,
                "domain": "example.com" | null,
                "sender": "user@example.com" | null,
                "subjectContains": "text" | null,
                "folder": "Inbox" | null,
                "olderThanCalendarYears": 1 | null,
                "unread": true | null,
                "flagged": true | null,
                "label": "adPromotion" | "spamCandidate" | "workEnquiry" | "githubCommentOrUpstreamUpdate" | "unreadWorkSummary" | null,
                "confirmedDomains": ["..."] | null,
                "organization": "name from the instruction" | null,
                "upstreamHints": ["..."] | null
              },
              "actions": [
                { "kind": "flag", "value": true },
                { "kind": "move", "targetKind": "customFolder", "folderName": "Ad" },
                { "kind": "move", "targetKind": "deliveryYearFolder" },
                { "kind": "move", "targetKind": "verifiedTrash" },
                { "kind": "briefing", "title": "Morning briefing" }
              ]
            }
          ]
        }

        Rules:
        - Every non-empty, non-comment (#) line in the user document MUST map to at least one rule with its exact 1-based "line" number.
        - Never silently omit a line. Never invent actions (no sending, permanent deletion, expunging, folder deletion, or drafting).
        - Supported schedules are ONLY "daily" and "weekdays" with 24-hour "HH:mm" localTime. Default archive schedule is daily 02:00. Default briefing schedule is daily 09:00.
        - Map:
          * ad/promotional emails -> label "adPromotion" + move customFolder "Ad"
          * delete spam -> label "spamCandidate" + move verifiedTrash
          * work enquiries -> label "workEnquiry" + flag true. Copy named organizations verbatim into organization. Only use confirmedDomains if the user provided domains.
          * upstream updates / GitHub comments -> label "githubCommentOrUpstreamUpdate" + flag true
          * archive older than a year into yearXXXX -> scheduler.tick daily 02:00, olderThanCalendarYears: 1, move deliveryYearFolder
          * summarise/summarize unread work mail at 9 -> scheduler.tick daily 09:00, unread: true, label "unreadWorkSummary", action briefing
        - If a line requests an unsupported action (sending, permanent delete, SQL, scripts, arbitrary paths, hourly/5-minute recurrence), do NOT output a fake valid rule for it.
        """;

    public static (int Line, string Text)[] ExtractRuleLines(string document)
    {
        var lines = document.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var list = new List<(int, string)>();
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            list.Add((i + 1, trimmed));
        }
        return list.ToArray();
    }

    public static string ComputeInputHash(string text, string? connectionId, string? familyId, string? effort,
        string[] accountIds, string timezone)
    {
        var payload = JsonSerializer.Serialize(new
        {
            text = text.Replace("\r\n", "\n").Trim(),
            connectionId = connectionId ?? "",
            familyId = familyId ?? "",
            effort = effort ?? "",
            accounts = accountIds.OrderBy(a => a, StringComparer.Ordinal).ToArray(),
            timezone,
            schema = AutomationConstants.SchemaVersion,
            compiler = AutomationConstants.CompilerVersion
        }, AutomationConstants.WebJson);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    public static (AutomationPlan? Plan, AutomationError[] Errors) ParseAndValidate(
        string rawJson,
        (int Line, string Text)[] sourceLines,
        HashSet<string> knownAccountIds,
        string timezone)
    {
        var errors = new List<AutomationError>();
        AutomationPlan? plan;
        try
        {
            plan = JsonSerializer.Deserialize<AutomationPlan>(rawJson, AutomationConstants.StrictJson);
        }
        catch (JsonException ex)
        {
            return (null, [new AutomationError(0, "invalid_json",
                "The model returned invalid or unexpected plan JSON.",
                $"Ensure output strictly matches the schema ({ex.Message.Split('\n')[0]}).")]);
        }

        if (plan == null)
            return (null, [new AutomationError(0, "empty_plan", "Compiler returned an empty plan.")]);
        if (plan.Version != AutomationConstants.SchemaVersion)
            errors.Add(new AutomationError(0, "schema_version", $"Plan version must be {AutomationConstants.SchemaVersion}."));
        if (plan.Rules == null)
        {
            errors.Add(new AutomationError(0, "missing_rules", "Plan must contain a rules array."));
            return (null, errors.ToArray());
        }
        if (plan.Rules.Length > AutomationConstants.MaxPlanRules)
            errors.Add(new AutomationError(0, "too_many_rules", $"Maximum {AutomationConstants.MaxPlanRules} rules allowed."));

        var sourceLineMap = sourceLines.ToDictionary(l => l.Line, l => l.Text);
        var coveredLines = new HashSet<int>();
        var normalizedRules = new List<AutomationRule>();

        for (int i = 0; i < plan.Rules.Length; i++)
        {
            var r = plan.Rules[i];
            if (r == null)
            {
                errors.Add(new AutomationError(0, "null_rule", "Rule entry cannot be null."));
                continue;
            }
            if (!sourceLineMap.ContainsKey(r.Line))
            {
                errors.Add(new AutomationError(r.Line, "unknown_line",
                    $"Rule references line {r.Line}, which is not a non-empty instruction line."));
                continue;
            }
            coveredLines.Add(r.Line);

            var lineText = sourceLineMap[r.Line];
            if (!AutomationConstants.AllowedTriggers.Contains(r.Trigger ?? ""))
            {
                errors.Add(new AutomationError(r.Line, "invalid_trigger",
                    $"Unsupported trigger '{r.Trigger}'.",
                    "Use mail.received or scheduler.tick."));
                continue;
            }
            if (r.Trigger == "scheduler.tick")
            {
                if (r.Schedule == null)
                    errors.Add(new AutomationError(r.Line, "missing_schedule",
                        "Scheduled rules require a frequency and local time.",
                        "Specify daily or weekdays at HH:mm (for example, daily at 09:00)."));
                else
                {
                    if (!AutomationConstants.AllowedFrequencies.Contains(r.Schedule.Frequency ?? ""))
                        errors.Add(new AutomationError(r.Line, "unsupported_schedule",
                            $"Unsupported schedule frequency '{r.Schedule.Frequency}'.",
                            "Use 'daily' or 'weekdays'."));
                    if (!AutomationSchedule.TryParseLocalTime(r.Schedule.LocalTime, out _))
                        errors.Add(new AutomationError(r.Line, "invalid_time",
                            $"Invalid local time '{r.Schedule.LocalTime}'.",
                            "Use 24-hour HH:mm format, for example '09:00' or '02:00'."));
                }
            }
            else if (r.Schedule != null)
            {
                errors.Add(new AutomationError(r.Line, "unexpected_schedule",
                    "Arrival rules (mail.received) must not define a schedule."));
            }

            if (!AutomationConstants.AllowedScopes.Contains(r.Scope ?? ""))
                errors.Add(new AutomationError(r.Line, "invalid_scope",
                    $"Unsupported scope '{r.Scope}'.", "Use 'approvedInboxes' or 'selectedAccounts'."));

            if (r.Scope == "selectedAccounts")
            {
                if (r.AccountIds == null || r.AccountIds.Length == 0)
                    errors.Add(new AutomationError(r.Line, "missing_accounts",
                        "selectedAccounts scope requires at least one account ID."));
                else
                    foreach (var aid in r.AccountIds)
                        if (!knownAccountIds.Contains(aid))
                            errors.Add(new AutomationError(r.Line, "unknown_account",
                                $"Unknown account ID '{aid}'."));
            }
            else if (r.AccountIds is { Length: > 0 })
            {
                foreach (var aid in r.AccountIds)
                    if (!knownAccountIds.Contains(aid))
                        errors.Add(new AutomationError(r.Line, "unknown_account",
                            $"Unknown account ID '{aid}'."));
            }

            if (r.Match == null)
                errors.Add(new AutomationError(r.Line, "missing_match", "Rule must define match criteria."));
            else
                ValidateMatch(r.Line, r.Match, 0, errors);

            if (r.Actions == null || r.Actions.Length == 0)
                errors.Add(new AutomationError(r.Line, "missing_actions", "Rule must define at least one action."));
            else if (r.Actions.Length > 5)
                errors.Add(new AutomationError(r.Line, "too_many_actions", "At most 5 actions per rule."));
            else
            {
                foreach (var a in r.Actions)
                    ValidateAction(r.Line, a, lineText, errors);
                if (r.Trigger == "scheduler.tick")
                {
                    var archive = r.Actions is [{ Kind: "move", TargetKind: "deliveryYearFolder" }] &&
                        r.Match is { OlderThanCalendarYears: > 0, Label: null };
                    var briefing = r.Actions is [{ Kind: "briefing" }] &&
                        r.Match is { Label: null or "unreadWorkSummary" };
                    if (!archive && !briefing)
                        errors.Add(new AutomationError(r.Line, "unsupported_schedule_action",
                            "Schedule a single age-based year archive or briefing."));
                }
                else if (r.Actions.Any(a => a is { Kind: "briefing" } or { TargetKind: "deliveryYearFolder" }))
                    errors.Add(new AutomationError(r.Line, "requires_schedule", "Year archives and briefings require a schedule."));
            }

            // Server issues canonical rule IDs.
            normalizedRules.Add(r with { Id = $"r{i + 1}" });
        }

        foreach (var (line, text) in sourceLines)
        {
            if (!coveredLines.Contains(line))
            {
                errors.Add(new AutomationError(line, "missing_line",
                    $"Line {line} was not compiled: \"{Truncate(text, 80)}\".",
                    "Rephrase as a supported rule (flag, move to folder, Trash spam, archive by year, or daily briefing)."));
            }
        }

        if (errors.Count > 0) return (null, errors.ToArray());
        return (new AutomationPlan(AutomationConstants.SchemaVersion, normalizedRules.ToArray()), []);
    }

    static void ValidateMatch(int line, AutomationMatch m, int depth, List<AutomationError> errors)
    {
        if (depth > AutomationConstants.MaxPredicateDepth)
        {
            errors.Add(new AutomationError(line, "predicate_too_deep",
                $"Match condition nesting exceeds maximum depth {AutomationConstants.MaxPredicateDepth}."));
            return;
        }
        if (new[] { m.Domain, m.Sender, m.SubjectContains, m.Folder }.Any(v => v != null && string.IsNullOrWhiteSpace(v)) ||
            m.All?.Any(item => item == null) == true || m.Any?.Any(item => item == null) == true ||
            m.ConfirmedDomains?.Any(string.IsNullOrWhiteSpace) == true)
            errors.Add(new AutomationError(line, "blank_filter", "Mailbox filters must contain a value."));
        var hasLeaf = m.Domain != null || m.Sender != null || m.SubjectContains != null ||
                      m.Folder != null || m.OlderThanCalendarYears != null || m.Unread != null ||
                      m.Flagged != null || m.Label != null;
        var hasGroup = m.All is { Length: > 0 } || m.Any is { Length: > 0 } || m.Not != null;
        if (!hasLeaf && !hasGroup)
            errors.Add(new AutomationError(line, "empty_match", "Match condition cannot be empty."));

        if (m.Organization != null && (m.Label != "workEnquiry" || string.IsNullOrWhiteSpace(m.Organization) ||
            m.Organization.Length > 100 || m.Organization.Any(char.IsControl)))
            errors.Add(new AutomationError(line, "invalid_organization", "Specify an organization for a work enquiry."));
        if (m.UpstreamHints?.Any(string.IsNullOrWhiteSpace) == true)
            errors.Add(new AutomationError(line, "blank_hint", "Specify a non-empty upstream source."));
        if (depth > 0 && m.Label != null)
            errors.Add(new AutomationError(line, "nested_label", "Semantic labels must be at the top level."));
        if (m.Label != null && !AutomationConstants.AllowedLabels.Contains(m.Label))
            errors.Add(new AutomationError(line, "invalid_label",
                $"Unsupported semantic label '{m.Label}'.",
                "Use one of: " + string.Join(", ", AutomationConstants.AllowedLabels) + "."));

        if (m.OlderThanCalendarYears is < 1 or > 20)
            errors.Add(new AutomationError(line, "invalid_age",
                "olderThanCalendarYears must be between 1 and 20."));

        if (m.Domain is { Length: > 200 } || m.Domain?.Any(c => char.IsControl(c) || c == ' ') == true)
            errors.Add(new AutomationError(line, "invalid_domain", "Invalid domain filter."));
        if (m.Sender is { Length: > 250 } || m.Sender?.Any(char.IsControl) == true)
            errors.Add(new AutomationError(line, "invalid_sender", "Invalid sender filter."));
        if (m.SubjectContains is { Length: > 200 } || m.SubjectContains?.Any(char.IsControl) == true)
            errors.Add(new AutomationError(line, "invalid_subject", "Invalid subject filter."));
        if (m.Folder is { Length: > 150 } || m.Folder?.Any(char.IsControl) == true)
            errors.Add(new AutomationError(line, "invalid_folder", "Invalid folder filter."));

        if (m.All != null) foreach (var sub in m.All) if (sub != null) ValidateMatch(line, sub, depth + 1, errors);
        if (m.Any != null) foreach (var sub in m.Any) if (sub != null) ValidateMatch(line, sub, depth + 1, errors);
        if (m.Not != null) ValidateMatch(line, m.Not, depth + 1, errors);
    }

    static void ValidateAction(int line, AutomationAction? a, string lineText, List<AutomationError> errors)
    {
        if (a == null)
        {
            errors.Add(new AutomationError(line, "null_action", "Action cannot be null."));
            return;
        }
        switch (a.Kind)
        {
            case "flag":
                if (a.Value == null)
                    errors.Add(new AutomationError(line, "missing_flag_value", "flag action requires boolean value."));
                break;
            case "move":
                if (!AutomationConstants.AllowedTargetKinds.Contains(a.TargetKind ?? ""))
                {
                    errors.Add(new AutomationError(line, "invalid_target",
                        $"Unsupported move targetKind '{a.TargetKind}'.",
                        "Use 'customFolder', 'deliveryYearFolder', or 'verifiedTrash'."));
                    break;
                }
                if (a.TargetKind == "customFolder")
                {
                    var name = a.FolderName?.Trim() ?? "";
                    if (name.Length is 0 or > 100 || name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|') ||
                        name.Contains("..") || ForbiddenTargets.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                        name.Equals("Trash", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Junk", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Spam", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Deleted", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Deleted Items", StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add(new AutomationError(line, "invalid_folder_name",
                            $"Folder name '{a.FolderName}' is invalid or reserved.",
                            "Choose a simple custom folder name like 'Ad' or use targetKind 'verifiedTrash' for Trash."));
                    }
                }
                break;
            case "briefing":
                if (a.Title is { Length: > 120 } || a.Title?.Any(char.IsControl) == true)
                    errors.Add(new AutomationError(line, "invalid_title", "Briefing title is invalid or too long."));
                break;
            default:
                errors.Add(new AutomationError(line, "unsupported_action",
                    $"Action '{a.Kind}' is not permitted in LiteMail automation.",
                    "Supported actions are flag, move (custom folder, deliveryYearFolder, verifiedTrash), and briefing. Sending and permanent deletion are blocked."));
                break;
        }
    }

    public static AutomationError[] PrecheckSourceLines((int Line, string Text)[] sourceLines)
    {
        var errors = new List<AutomationError>();
        foreach (var (line, text) in sourceLines)
        {
            var lower = text.ToLowerInvariant();
            if (lower.Contains("every ") && (lower.Contains("minute") || lower.Contains("second") || lower.Contains("hour")))
            {
                errors.Add(new AutomationError(line, "unsupported_schedule",
                    "Sub-daily schedules (every minute/hour) are not supported.",
                    "Use a daily or weekday schedule such as 'every day at 09:00'."));
            }
            if (ReservedForbiddenWords.Any(w => lower.Contains(w)))
            {
                errors.Add(new AutomationError(line, "forbidden_instruction",
                    "This instruction requests a blocked operation (sending, permanent deletion, scripts, or SQL).",
                    "Remove this instruction or rephrase using flag, move to folder, Trash spam, archive by year, or daily briefing."));
            }
            if (lower.Contains("send ") || lower.Contains("reply ") || lower.Contains("forward "))
            {
                errors.Add(new AutomationError(line, "forbidden_send",
                    "Automatic sending, replying, and forwarding are disabled in this release.",
                    "Use a daily briefing or flag rule instead."));
            }
            if (text.Contains("..\\") || text.Contains("../") || text.Contains("C:\\", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(new AutomationError(line, "invalid_path",
                    "Arbitrary filesystem paths are not allowed in rules.",
                    "Use a mailbox folder name such as 'Ad' or 'yearXXXX'."));
            }
        }
        return errors.ToArray();
    }

    public static (AutomationGrants Grants, AutomationRuleInterpretation[] Summaries) AnalyzePlan(
        AutomationPlan plan, string[] scopeAccountIds, string timezone, string? providerDisclosure, DateTimeOffset nowUtc)
    {
        var tz = AutomationSchedule.ResolveTimeZone(timezone);
        var allowFlag = false;
        var allowTrash = false;
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var summaries = new List<AutomationRuleInterpretation>();

        foreach (var r in plan.Rules)
        {
            var ruleFolders = new List<string>();
            var writes = new List<string>();
            string? clarification = null;

            foreach (var a in r.Actions)
            {
                if (a.Kind == "flag")
                {
                    allowFlag = true;
                    writes.Add(a.Value == true ? "Flag message" : "Remove flag");
                }
                else if (a.Kind == "move")
                {
                    if (a.TargetKind == "customFolder" && !string.IsNullOrWhiteSpace(a.FolderName))
                    {
                        var fn = a.FolderName.Trim();
                        folders.Add(fn);
                        ruleFolders.Add(fn);
                        writes.Add($"Ensure folder '{fn}' and move message");
                    }
                    else if (a.TargetKind == "deliveryYearFolder")
                    {
                        ruleFolders.Add("yearXXXX");
                        writes.Add("Ensure yearXXXX folder and move message");
                    }
                    else if (a.TargetKind == "verifiedTrash")
                    {
                        allowTrash = true;
                        ruleFolders.Add("Trash");
                        writes.Add("Move to verified Trash (requires explicit opt-in & calibrated policy; review-only by default)");
                    }
                }
                else if (a.Kind == "briefing")
                {
                    writes.Add("Publish local AI Activity briefing (no mailbox writes)");
                }
            }

            if (r.Match.Label == "workEnquiry" && (r.Match.ConfirmedDomains == null || r.Match.ConfirmedDomains.Length == 0))
                clarification = "Confirm sender domains for work (display names alone are never trusted).";
            else if (r.Match.Label == "githubCommentOrUpstreamUpdate" && (r.Match.UpstreamHints == null || r.Match.UpstreamHints.Length == 0))
                clarification = "Optional: list specific upstream repositories or senders to narrow matches.";
            else if (r.Match.Label == "spamCandidate")
                clarification = "Spam deletion is review-only until a spam policy is calibrated and explicit Trash permission is granted.";

            string? nextLocalRun = null;
            if (r.Trigger == "scheduler.tick" && r.Schedule != null)
            {
                var (nextUtc, _) = AutomationSchedule.ComputeNextOccurrence(r.Schedule.Frequency, r.Schedule.LocalTime, tz, nowUtc);
                var local = TimeZoneInfo.ConvertTime(nextUtc, tz);
                nextLocalRun = $"{local:yyyy-MM-dd HH:mm} ({tz.Id})";
            }

            var scopeDesc = r.Scope == "selectedAccounts" && r.AccountIds is { Length: > 0 }
                ? $"{r.AccountIds.Length} selected account(s)"
                : $"{scopeAccountIds.Length} approved Inbox(es)";

            summaries.Add(new AutomationRuleInterpretation(
                r.Id, r.Line, DescribeRule(r), r.Trigger, scopeDesc,
                nextLocalRun, ruleFolders.ToArray(), writes.ToArray(), clarification));
        }

        var grants = new AutomationGrants(
            AllowFlag: allowFlag,
            AllowCreateFolders: folders.Count > 0 || plan.Rules.Any(r => r.Actions.Any(a => a.TargetKind == "deliveryYearFolder")),
            AllowedTargetFolders: folders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray(),
            AllowTrash: allowTrash,
            SpamPolicyCalibrated: false,
            ApprovedAccountIds: scopeAccountIds,
            DataExposure: providerDisclosure);

        return (grants, summaries.ToArray());
    }

    static string DescribeRule(AutomationRule r)
    {
        var when = r.Trigger == "scheduler.tick" && r.Schedule != null
            ? $"Run {r.Schedule.Frequency} at {r.Schedule.LocalTime}"
            : "On incoming Inbox mail";
        var cond = r.Match.Label switch
        {
            "adPromotion" => "promotional ad emails",
            "spamCandidate" => "likely spam",
            "workEnquiry" => r.Match.Organization == null ? "work enquiries" : $"work enquiries from {r.Match.Organization}",
            "githubCommentOrUpstreamUpdate" => "GitHub comments / upstream updates",
            "unreadWorkSummary" => "unread work emails",
            _ => r.Match.OlderThanCalendarYears is int yrs ? $"mail older than {yrs} calendar year(s)" : "matching messages"
        };
        var act = string.Join(" and ", r.Actions.Select(a => a.Kind switch
        {
            "flag" => a.Value == true ? "flag" : "unflag",
            "move" => a.TargetKind switch
            {
                "deliveryYearFolder" => "archive to yearXXXX",
                "verifiedTrash" => "report for review without moving",
                _ => $"move to {a.FolderName}"
            },
            "briefing" => "publish briefing in AI Activity",
            _ => a.Kind
        }));
        return $"{when}: for {cond}, {act}.";
    }

    public async Task<AutomationRevisionRecord> CompileAsync(
        AutomationRevisionRecord draft,
        Account[] availableAccounts,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var sourceLines = ExtractRuleLines(draft.Text);
        if (sourceLines.Length == 0)
        {
            var emptyPlan = new AutomationPlan(AutomationConstants.SchemaVersion, []);
            var emptyRev = draft with
            {
                Plan = emptyPlan,
                Status = "empty",
                Errors = [],
                Summaries = [],
                Grants = new AutomationGrants(ApprovedAccountIds: draft.ScopeAccountIds),
                Updated = now.ToUnixTimeMilliseconds()
            };
            autoStore.SaveRevision(emptyRev);
            return emptyRev;
        }

        // Reuse identical validated compilation when inputs match.
        var cached = autoStore.FindValidatedByHash(draft.InputHash);
        if (cached != null && cached.Id != draft.Id && cached.Plan != null)
        {
            var (reusedGrants, reusedSummaries) = AnalyzePlan(
                cached.Plan, draft.ScopeAccountIds, draft.Timezone,
                cached.Grants.DataExposure, now);
            var reused = draft with
            {
                Plan = cached.Plan,
                Status = "valid",
                Errors = [],
                Summaries = reusedSummaries,
                Grants = reusedGrants,
                Updated = now.ToUnixTimeMilliseconds()
            };
            autoStore.SaveRevision(reused);
            return reused;
        }

        var preErrors = PrecheckSourceLines(sourceLines);
        if (preErrors.Length > 0)
        {
            var bad = draft with
            {
                Plan = null,
                Status = "invalid",
                Errors = preErrors,
                Summaries = [],
                Updated = now.ToUnixTimeMilliseconds()
            };
            autoStore.SaveRevision(bad);
            return bad;
        }

        var (resolved, resolveErr) = providers.ResolveSelection(
            draft.ConnectionId, draft.FamilyId, draft.Effort, null, "automation");
        if (resolved == null)
        {
            var bad = draft with
            {
                Plan = null,
                Status = "invalid",
                Errors = [new AutomationError(0, "provider_unavailable", resolveErr ?? "Select an HTTP or Ollama model for automation.")],
                Summaries = [],
                Updated = now.ToUnixTimeMilliseconds()
            };
            autoStore.SaveRevision(bad);
            return bad;
        }

        var accountSummary = availableAccounts
            .Where(a => draft.ScopeAccountIds.Contains(a.Id))
            .Select(a => new { id = a.Id, email = a.Email, provider = a.Provider })
            .ToArray();

        var knownIds = accountSummary.Select(a => a.id).ToHashSet(StringComparer.Ordinal);
        // Never include mailbox content during compilation!
        var userPrompt = JsonSerializer.Serialize(new
        {
            timezone = draft.Timezone,
            accounts = accountSummary,
            lines = sourceLines.Select(l => new { line = l.Line, text = l.Text })
        }, AutomationConstants.WebJson);

        var first = await providers.CompleteStructuredAsync(resolved, CompilerSystemPrompt, userPrompt, ct);
        if (first.Error != null)
        {
            var failed = draft with
            {
                Plan = null,
                Status = "invalid",
                Errors = [new AutomationError(0, first.Transient ? "provider_transient" : "provider_error", first.Error)],
                Summaries = [],
                Updated = now.ToUnixTimeMilliseconds()
            };
            autoStore.SaveRevision(failed);
            return failed;
        }

        var (plan, valErrors) = ParseAndValidate(first.Text!, sourceLines, knownIds, draft.Timezone);
        if (plan == null && valErrors.Length > 0)
        {
            // One correction attempt with exact validation errors.
            var retryPrompt = userPrompt + "\n\nPrevious JSON output failed validation with errors:\n" +
                JsonSerializer.Serialize(valErrors, AutomationConstants.WebJson) +
                "\nReturn a corrected JSON plan object only.";
            var second = await providers.CompleteStructuredAsync(resolved, CompilerSystemPrompt, retryPrompt, ct);
            if (second.Error != null)
            {
                valErrors = [.. valErrors, new AutomationError(0, "retry_failed", second.Error)];
            }
            else
            {
                (plan, valErrors) = ParseAndValidate(second.Text!, sourceLines, knownIds, draft.Timezone);
            }
        }

        if (plan == null || valErrors.Length > 0)
        {
            var bad = draft with
            {
                Plan = null,
                Status = "invalid",
                Errors = valErrors,
                Summaries = [],
                Updated = now.ToUnixTimeMilliseconds()
            };
            autoStore.SaveRevision(bad);
            return bad;
        }

        var disclosure = $"Compilation sends only your rule text and account list (no emails) to {resolved.ConnectionName} ({resolved.DisplayLabel}). " +
            "At run time, semantic rules send up to 2 KiB of plain text per message in batches of 20. Deterministic archive rules make zero model calls.";
        var (grants, summaries) = AnalyzePlan(plan, draft.ScopeAccountIds, draft.Timezone, disclosure, now);
        var valid = draft with
        {
            Plan = plan,
            Status = "valid",
            Errors = [],
            Summaries = summaries,
            Grants = grants,
            Updated = now.ToUnixTimeMilliseconds()
        };
        autoStore.SaveRevision(valid);
        return valid;
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
