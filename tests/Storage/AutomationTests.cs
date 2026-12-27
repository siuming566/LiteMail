using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

static class AutomationTests
{
    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception("Automation test failed: " + message);
    }

    public static void Run()
    {
        TestDoubleUpgradePreservesMail();
        TestStrictCompilerValidation();
        TestScheduleDstAndLeapYear();
        TestJobsLeasesAndConcurrency();
        TestArrivalBaselineAndRecovery();
        TestConflictResolutionAndTrashGate();
        TestEffectsCapsSuppressionAndCleanup();
        TestActivityCrudAndAccountRedaction();
        TestClassifierStrictValidation();
        Console.WriteLine("Automation storage, compiler, schedule, arrival, conflict, effect and activity tests passed");
    }

    static Store CreateTempStore(out string root)
    {
        root = Directory.CreateTempSubdirectory("mail-auto-").FullName;
        Directory.CreateDirectory(Path.Combine(root, "database"));
        var protector = new EphemeralDataProtectionProvider().CreateProtector("auto-test");
        return new Store(root, protector);
    }

    static void TestDoubleUpgradePreservesMail()
    {
        using var store = CreateTempStore(out var root);
        try
        {
            store.Initialize();
            store.SaveAccount(new Account("acc-1", "alice@example.test", "Alice", "test", "secret"));
            store.Save(new Mail
            {
                Id = "m-old", Account = "acc-1", Folder = "Inbox", Validity = 1, Uid = 1,
                Date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Unread = true,
                From = "bob@example.test", Subject = "Pre-upgrade mail", Body = "Keep me"
            });
            // Upgrade twice — must be idempotent and preserve existing mail and settings.
            store.Initialize();
            store.Initialize();
            Check(store.Accounts().Count == 1 && store.Accounts()[0].Email == "alice@example.test", "account preserved");
            Check(store.Find("m-old")?.Subject == "Pre-upgrade mail", "mail preserved");
            var autoStore = new AutomationStore(store);
            var state = autoStore.GetState();
            Check(!state.Enabled && state.Generation >= 1, "fresh install disabled by default");
            Check(autoStore.UnreadActivityCount() == 0, "fresh activity count zero");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static void TestStrictCompilerValidation()
    {
        var accounts = new HashSet<string>(["acc-1"]);
        var lines = AutomationCompiler.ExtractRuleLines("""
            # Comment ignored
            Put ad mails in Ad
            Highlight GitHub comments
            """);
        Check(lines.Length == 2, "extract ignores comments");

        // Valid plan with server-assigned rule IDs.
        const string validJson = """
            {
              "version": 1,
              "rules": [
                {
                  "id": "model-id-1",
                  "line": 2,
                  "trigger": "mail.received",
                  "scope": "approvedInboxes",
                  "match": { "label": "adPromotion" },
                  "actions": [{ "kind": "move", "targetKind": "customFolder", "folderName": "Ad" }]
                },
                {
                  "id": "model-id-2",
                  "line": 3,
                  "trigger": "mail.received",
                  "scope": "selectedAccounts",
                  "accountIds": ["acc-1"],
                  "match": { "label": "githubCommentOrUpstreamUpdate" },
                  "actions": [{ "kind": "flag", "value": true }]
                }
              ]
            }
            """;
        var (plan, errs) = AutomationCompiler.ParseAndValidate(validJson, lines, accounts, "UTC");
        Check(plan != null && errs.Length == 0, "valid plan accepted");
        Check(plan!.Rules[0].Id == "r1" && plan.Rules[1].Id == "r2", "server issues canonical IDs");
        var nested = validJson.Replace("\"label\": \"githubCommentOrUpstreamUpdate\"", "\"not\": {\"label\":\"adPromotion\"}");
        Check(AutomationCompiler.ParseAndValidate(nested, lines, accounts, "UTC").Errors.Any(e => e.Code == "nested_label"),
            "nested classification cannot be silently ignored");

        // Reject unknown property.
        const string unknownProp = """{"version":1,"extra":true,"rules":[]}""";
        Check(AutomationCompiler.ParseAndValidate(unknownProp, lines, accounts, "UTC").Plan == null, "unknown prop rejected");

        // Reject missing line.
        const string missingLine = """
            {"version":1,"rules":[{"id":"x","line":2,"trigger":"mail.received","scope":"approvedInboxes","match":{"label":"adPromotion"},"actions":[{"kind":"flag","value":true}]}]}
            """;
        var (_, missingErrs) = AutomationCompiler.ParseAndValidate(missingLine, lines, accounts, "UTC");
        Check(missingErrs.Any(e => e.Code == "missing_line" && e.Line == 3), "missing line reported");

        // Reject forbidden action (send / expunge / delete).
        const string forbidden = """
            {"version":1,"rules":[{"id":"x","line":2,"trigger":"mail.received","scope":"approvedInboxes","match":{"label":"adPromotion"},"actions":[{"kind":"send"}]},{"id":"y","line":3,"trigger":"mail.received","scope":"approvedInboxes","match":{"label":"githubCommentOrUpstreamUpdate"},"actions":[{"kind":"flag","value":true}]}]}
            """;
        Check(AutomationCompiler.ParseAndValidate(forbidden, lines, accounts, "UTC").Plan == null, "send action rejected");

        // Reject unknown account.
        const string badAccount = """
            {"version":1,"rules":[{"id":"x","line":2,"trigger":"mail.received","scope":"selectedAccounts","accountIds":["evil"],"match":{"label":"adPromotion"},"actions":[{"kind":"flag","value":true}]},{"id":"y","line":3,"trigger":"mail.received","scope":"approvedInboxes","match":{"label":"githubCommentOrUpstreamUpdate"},"actions":[{"kind":"flag","value":true}]}]}
            """;
        Check(AutomationCompiler.ParseAndValidate(badAccount, lines, accounts, "UTC").Plan == null, "unknown account rejected");

        // Precheck blocks sub-daily schedule, SQL, send, paths.
        Check(AutomationCompiler.PrecheckSourceLines([(1, "Run every 5 minutes")]).Any(e => e.Code == "unsupported_schedule"), "sub-daily blocked");
        Check(AutomationCompiler.PrecheckSourceLines([(1, "DELETE FROM messages")]).Any(e => e.Code == "forbidden_instruction"), "SQL blocked");
        Check(AutomationCompiler.PrecheckSourceLines([(1, "Forward all invoices to x@y.com")]).Any(e => e.Code == "forbidden_send"), "send blocked");
        Check(AutomationCompiler.PrecheckSourceLines([(1, "Move to C:\\Windows\\Temp")]).Any(e => e.Code == "invalid_path"), "path blocked");

        // Input hash determinism.
        var h1 = AutomationCompiler.ComputeInputHash("A\r\nB", "c", "f", "low", ["b", "a"], "UTC");
        var h2 = AutomationCompiler.ComputeInputHash("A\nB", "c", "f", "low", ["a", "b"], "UTC");
        Check(h1 == h2, "input hash normalizes line endings and account order");
    }

    static void TestScheduleDstAndLeapYear()
    {
        var ny = AutomationSchedule.ResolveTimeZone("America/New_York");

        // Spring-forward: 2026-03-08 02:30 does not exist in New York -> advances past gap (03:00 EDT = 07:00 UTC).
        var springUtc = AutomationSchedule.ResolveLocalToUtc(new DateOnly(2026, 3, 8), new TimeOnly(2, 30), ny);
        var springLocal = TimeZoneInfo.ConvertTime(springUtc, ny);
        Check(springLocal.Hour == 3 && springLocal.Minute == 0, $"spring-forward expected 03:00, got {springLocal:HH:mm}");

        // Fall-back: 2026-11-01 01:30 is ambiguous -> resolves once to first offset (EDT -04:00 = 05:30 UTC).
        var fallUtc = AutomationSchedule.ResolveLocalToUtc(new DateOnly(2026, 11, 1), new TimeOnly(1, 30), ny);
        Check(fallUtc.Hour == 5 && fallUtc.Minute == 30, $"fall-back expected 05:30Z, got {fallUtc:HH:mm}Z");

        // Weekdays skips Saturday/Sunday.
        var friAfter = new DateTimeOffset(2026, 12, 25, 15, 0, 0, TimeSpan.Zero); // Friday 10:00 EST
        var (nextWd, occWd) = AutomationSchedule.ComputeNextOccurrence("weekdays", "09:00", ny, friAfter);
        var nextWdLocal = TimeZoneInfo.ConvertTime(nextWd, ny);
        Check(nextWdLocal.DayOfWeek == DayOfWeek.Monday && occWd == "2026-12-28", "weekdays skips weekend");

        // Exact 1-year cutoff and leap year (Feb 29, 2024 vs Feb 28, 2025).
        var utc = TimeZoneInfo.Utc;
        var nowNonLeap = new DateTimeOffset(2025, 2, 28, 2, 0, 0, TimeSpan.Zero);
        var feb28Exact = new DateTimeOffset(2024, 2, 28, 2, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var feb28Earlier = feb28Exact - 1;
        var feb29 = new DateTimeOffset(2024, 2, 29, 2, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Check(!AutomationSchedule.IsOlderThanOneCalendarYear(feb28Exact, nowNonLeap, utc), "exact cutoff not archived");
        Check(AutomationSchedule.IsOlderThanOneCalendarYear(feb28Earlier, nowNonLeap, utc), "1ms before cutoff archived");
        Check(!AutomationSchedule.IsOlderThanOneCalendarYear(feb29, nowNonLeap, utc), "leap day Feb 29 not strictly before Feb 28");
        Check(AutomationSchedule.LocalDeliveryYearFolder(feb29, utc) == "year2024", "year folder name");
    }

    static void TestJobsLeasesAndConcurrency()
    {
        using var store = CreateTempStore(out var root);
        try
        {
            store.Initialize();
            var auto = new AutomationStore(store);
            var now = 1_700_000_000_000L;
            var j1 = new AutomationJobRecord("j1", "evt-1", "rev-1", 1, "arrival", "sync", 0, "acc-1", null, "{}", now, null, 0, "queued", null, null, null, now, now);
            Check(auto.TryEnqueueJob(j1), "first enqueue succeeds");
            Check(!auto.TryEnqueueJob(j1 with { Id = "j2" }), "duplicate event_key rejected");
            Check(!auto.TryEnqueueJob(j1 with { Id = "j3", EventKey = "evt-auto", Origin = "automation" }), "automation origin suppressed");
            Check(!auto.TryEnqueueJob(j1 with { Id = "j4", EventKey = "evt-deep", Depth = 2 }), "depth > 1 rejected");

            // Claim and lease exclusivity.
            var claimed = auto.ClaimNextJob(now, 120);
            Check(claimed?.Id == "j1" && claimed.Attempts == 1, "job claimed");
            Check(auto.ClaimNextJob(now + 10_000, 120) == null, "leased job not double-claimed");

            // Expired lease recovered.
            auto.RenewLease("j1", now, continuationJson: """{"acc-1":{"Epoch":42,"BeforeUid":101,"Complete":false}}""");
            Check(auto.NextJobWake() == now + 120_000, "wake at lease expiry without another event");
            var recovered = auto.ClaimNextJob(now + 125_000, 120);
            Check(recovered?.Id == "j1" && recovered.Attempts == 2, "expired lease recovered");
            Check(recovered?.ContinuationJson?.Contains("101") == true, "archive checkpoint survives lease recovery");

            // Generation cancel.
            auto.TryEnqueueJob(j1 with { Id = "j-old", EventKey = "evt-old", Generation = 1 });
            auto.TryEnqueueJob(j1 with { Id = "j-new", EventKey = "evt-new", Generation = 2 });
            auto.CancelQueuedJobs(beforeGeneration: 2);
            Check(auto.GetJob("j-old")?.State == "cancelled", "stale generation cancelled");
            Check(auto.GetJob("j-new")?.State == "queued", "current generation preserved");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static void TestArrivalBaselineAndRecovery()
    {
        using var store = CreateTempStore(out var root);
        try
        {
            store.Initialize();
            var acc = new Account("acc-1", "a@example.test", "A", "test", "sec");
            store.SaveAccount(acc);
            var auto = new AutomationStore(store);
            var clock = new ManualAutomationClock(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
            var outgoing = new Outgoing(store);
            var mailbox = new Mailbox(store, outgoing, root, test: true);
            var providers = new AiProviders(store, new EphemeralDataProtectionProvider().CreateProtector("ai"), Path.Combine(root, "config"));
            var compiler = new AutomationCompiler(auto, providers);
            var engine = new AutomationEngine(store, auto, mailbox, providers, clock);
            var worker = new AutomationWorker(store, auto, mailbox, compiler, engine, clock);

            var plan = new AutomationPlan(1, [new AutomationRule("r1", 1, "mail.received", null, "approvedInboxes", null,
                new AutomationMatch(Label: "githubCommentOrUpstreamUpdate"), [new AutomationAction("flag", Value: true)])]);
            auto.SaveRevision(new AutomationRevisionRecord("rev-1", 1, "Highlight GitHub", "h", null, null, null, "UTC",
                ["acc-1"], new AutomationGrants(AllowFlag: true, ApprovedAccountIds: ["acc-1"]), 1, 1, plan, "active", [], [], 0, 0));
            auto.UpdateState(enabled: true, generation: 2, activeRevision: "rev-1", setActive: true);

            // Baseline scan with existing mail — must NOT enqueue.
            store.Save(new Mail { Id = "m1", Account = "acc-1", Folder = "Inbox", Validity = 1, Uid = 10, MessageId = "<1@x>", Unread = false, Subject = "Old" });
            worker.OnInboxReconciled(acc, "Inbox", 1, [10]);
            Check(auto.ClaimNextJob(clock.UtcNow.ToUnixTimeMilliseconds()) == null, "baseline does not replay existing mail");

            // Already-read new message arriving after baseline MUST be captured.
            store.Save(new Mail { Id = "m2", Account = "acc-1", Folder = "Inbox", Validity = 1, Uid = 11, MessageId = "<2@x>", Unread = false, Subject = "Read elsewhere" });
            worker.OnInboxReconciled(acc, "Inbox", 1, [10, 11]);
            var job = auto.ClaimNextJob(clock.UtcNow.ToUnixTimeMilliseconds());
            Check(job != null && job.PayloadJson.Contains("m2"), "read-before-sync captured");

            // Duplicate scan does NOT re-enqueue.
            worker.OnInboxReconciled(acc, "Inbox", 1, [10, 11]);
            Check(auto.ClaimNextJob(clock.UtcNow.ToUnixTimeMilliseconds()) == null, "duplicate scan ignored");

            // UIDVALIDITY reset rebaselines and emits gap notice.
            store.Reconcile("acc-1", "Inbox", 2, [1]);
            store.Save(new Mail { Id = "m3", Account = "acc-1", Folder = "Inbox", Validity = 2, Uid = 1, MessageId = "<3@x>", Subject = "After reset" });
            worker.OnInboxReconciled(acc, "Inbox", 2, [1]);
            Check(auto.ClaimNextJob(clock.UtcNow.ToUnixTimeMilliseconds()) == null, "epoch reset rebaselines without replay");
            Check(auto.UnreadActivityCount() == 1, "gap report published");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static void TestConflictResolutionAndTrashGate()
    {
        var rules = new[]
        {
            new AutomationRule("r1", 1, "mail.received", null, "approvedInboxes", null, new AutomationMatch(Label: "adPromotion"), [new AutomationAction("move", TargetKind: "customFolder", FolderName: "Ad")]),
            new AutomationRule("r2", 2, "mail.received", null, "approvedInboxes", null, new AutomationMatch(Label: "spamCandidate"), [new AutomationAction("move", TargetKind: "verifiedTrash")]),
            new AutomationRule("r3", 3, "mail.received", null, "approvedInboxes", null, new AutomationMatch(Label: "workEnquiry"), [new AutomationAction("flag", Value: true)])
        };
        var rev = new AutomationRevisionRecord("rev", 1, "", "", null, null, null, "UTC", ["a"],
            new AutomationGrants(AllowFlag: true, AllowCreateFolders: true, AllowedTargetFolders: ["Ad"], AllowTrash: true, SpamPolicyCalibrated: false, ApprovedAccountIds: ["a"]),
            1, 1, new AutomationPlan(1, rules), "active", [], [], 0, 0);
        var mail = new Mail { Id = "m1", Account = "a", Folder = "Inbox", From = "sender@example.test", Subject = "Policy" };
        var tz = TimeZoneInfo.Utc;
        var now = DateTimeOffset.UtcNow;

        // Protected work suppresses ad & spam moves.
        var company = new AutomationMatch(Label: "workEnquiry", Organization: "Example");
        Check(AutomationEngine.DeterministicMatch(company, mail, now, tz), "organization scoped work match");
        Check(!AutomationEngine.DeterministicMatch(company, mail with { From = "other@elsewhere.test", Name = "Example" }, now, tz),
            "display name alone cannot match an organization");
        var p1 = AutomationEngine.PlanArrivalActions(rev, mail, new ClassifierItem("m1", ["workEnquiry", "adPromotion", "spamCandidate"], "high"), now, tz);
        Check(p1.Any(x => x.ActionKind == "flag") && !p1.Any(x => x.ActionKind == "move"), "protected work suppresses moves");

        // Ad + Spam conflict goes to review without moving.
        var p2 = AutomationEngine.PlanArrivalActions(rev, mail, new ClassifierItem("m1", ["adPromotion", "spamCandidate"], "high"), now, tz);
        Check(p2.Any(x => x.ActionKind == "review") && !p2.Any(x => x.ActionKind == "move"), "ad+spam conflict goes to review");

        // Spam alone with uncalibrated policy stays review-only even when AllowTrash=true.
        var p3 = AutomationEngine.PlanArrivalActions(rev, mail, new ClassifierItem("m1", ["spamCandidate"], "high"), now, tz);
        Check(p3.Any(x => x.ActionKind == "review") && !p3.Any(x => x.ActionKind == "move"), "uncalibrated spam stays review-only");

        // Pure ad moves to Ad.
        var p4 = AutomationEngine.PlanArrivalActions(rev, mail, new ClassifierItem("m1", ["adPromotion"], "high"), now, tz);
        Check(p4.Single().ActionKind == "move" && p4.Single().TargetFolder == "Ad", "pure ad moves to Ad");
    }

    static void TestEffectsCapsSuppressionAndCleanup()
    {
        using var store = CreateTempStore(out var root);
        try
        {
            store.Initialize();
            var auto = new AutomationStore(store);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var e = new AutomationEffectRecord("e1", "op-1", "j1", "r1", "rule1", "acc-1", "Inbox", "m1", "move", "Ad", null, "pending", null, now, now);
            Check(auto.TryRecordEffectIntent(e), "effect intent recorded");
            Check(!auto.TryRecordEffectIntent(e with { Id = "e2" }), "duplicate op_key prevented");
            Check(auto.CountMovesSince("acc-1", now - 1000) == 1, "daily cap counts pending move");

            auto.RecordSuppression("acc-1", "Ad", "<msg-1@x>", now);
            Check(auto.IsSuppressed("acc-1", "Ad", "<msg-1@x>"), "suppression recorded");

            // Unresolved effects survive 30-day cleanup.
            auto.UpdateEffectStatus("e1", "uncertain", error: "crash", nowUtcMs: now - 40L * 86_400_000L);
            store.Exec("UPDATE automation_effect SET created=@0 WHERE id='e1'", now - 40L * 86_400_000L);
            auto.RecordRun("c1", "r1", "rule1", "acc-1", "arrival", 1, 0, 1, 5, created: now - 40L * 86_400_000L);
            auto.CleanupOldRecords(now);
            Check(auto.ListUnresolvedEffects().Count == 1, "uncertain effect retained past cleanup");
            Check(!auto.TryRecordEffectIntent(e with { Id = "e3", OpKey = "next-day" }),
                "a new schedule cannot retry an uncertain move");
            Check(Convert.ToInt32(store.Value("SELECT count(*) FROM automation_run")) == 0, "old run cleaned up");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static void TestActivityCrudAndAccountRedaction()
    {
        using var store = CreateTempStore(out var root);
        try
        {
            store.Initialize();
            var auto = new AutomationStore(store);
            var id1 = auto.PublishActivity("rep-1", "briefing", "Morning briefing", "Two Example policies need review",
                [new ActivityLink("Open policy", "acc-1", "m1", "Inbox", "policy")]);
            var id2 = auto.PublishActivity("rep-2", "summary", "Mixed summary", "Updates across accounts",
                [new ActivityLink("One", "acc-1", "m1"), new ActivityLink("Two", "acc-2", "m2")]);
            Check(id1 != null && id2 != null, "reports published");
            Check(auto.PublishActivity("rep-1", "briefing", "Dup", "Dup") == null, "duplicate report_key suppressed");
            Check(auto.UnreadActivityCount() == 2, "unread count 2");

            Check(auto.PatchActivity(id1!, unread: false, flagged: true), "patch succeeded");
            Check(auto.UnreadActivityCount() == 1, "unread count 1");
            Check(auto.GetActivity(id1!)?.Flagged == true, "flagged persisted");

            // Redact acc-1: single-account report wiped, multi-account report strips acc-1 link.
            auto.RedactAccount("acc-1");
            Check(auto.GetActivity(id1!) == null, "single-account report redacted");
            var rem = auto.GetActivity(id2!);
            Check(rem != null && rem.Links.Length == 1 && rem.Links[0].Account == "acc-2", "multi-account link stripped");

            // Delete retains dedup receipt.
            Check(auto.DeleteActivity(id2!), "delete succeeded");
            Check(auto.GetActivity(id2!) == null, "deleted hidden");
            Check(auto.PublishActivity("rep-2", "summary", "Recreate", "Should dedup") == null, "deleted report receipt prevents re-publish");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static void TestClassifierStrictValidation()
    {
        var allowed = new HashSet<string>(["m1", "m2"]);
        const string hostile = """
            {
              "results": [
                { "id": "m1", "labels": ["adPromotion", "fakeLabel"], "confidence": "high", "reason": "Promo" },
                { "id": "m1", "labels": ["spamCandidate"], "confidence": "high" },
                { "id": "m2", "labels": ["adPromotion", "fakeLabel"], "confidence": "high" },
                { "id": "invented-999", "labels": ["spamCandidate"], "confidence": "high" }
              ]
            }
            """;
        var res = AutomationEngine.ValidateClassifierOutput(hostile, allowed);
        Check(res.Length == 1, "duplicates and invented IDs dropped");
        Check(res[0].Id == "m2" && res[0].Labels.SequenceEqual(["adPromotion"]), "ambiguous m1 discarded and invalid labels stripped");
        Check(AutomationEngine.ValidateClassifierOutput("not json", allowed).Length == 0, "malformed JSON abstains safely");
    }
}
