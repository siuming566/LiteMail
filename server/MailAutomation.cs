using Cronos;
using System.Text.Json;
using System.Collections.Concurrent;

sealed partial class MailAutomation : BackgroundService
{
    readonly Store store;
    readonly AutomationStore history;
    readonly Mailbox mailbox;
    readonly AiProviders providers;
    static string Id() => Guid.NewGuid().ToString("N");
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    static string Encode(object value) => JsonSerializer.Serialize(value, Mail.Json);
    static T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json, Mail.Json) ?? throw new JsonException();

    record Hook(string Event, string Instruction, string[] Tools, string? Frequency, string? Time, string[]? Folders,
        string? Cron = null, string? ScheduleLabel = null, long? NextUtc = null);
    record Plan(string? Name, Hook[]? Hooks, string? Question);
    record Rule(string Id, string Name, string Text, string[] Accounts, string ConnectionId, string FamilyId,
        string? Effort, string Timezone, bool Enabled, int Version, long ProviderVersion, Hook[] Hooks, string? AgyWireId = null, bool SkipReport = false);
    record ChangeRequest(string Id, int Version, bool Enabled);
    record Review(Rule Rule, long Expires);
    readonly ConcurrentDictionary<string, Review> reviews = new();

    public MailAutomation(Store store, AutomationStore history, Mailbox mailbox, AiProviders providers)
    {
        this.store = store;
        this.history = history;
        this.mailbox = mailbox;
        this.providers = providers;
        store.Atomic(() =>
        {
            var first = store.Value("SELECT 1 FROM sqlite_master WHERE name='mail_rules'") == null;
            store.Exec("""
                CREATE TABLE IF NOT EXISTS mail_rules(id TEXT PRIMARY KEY, document TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS mail_timers(id TEXT, hook INTEGER, due INTEGER, PRIMARY KEY(id,hook));
                CREATE TABLE IF NOT EXISTS mail_events(key TEXT PRIMARY KEY, id TEXT, version INTEGER,
                    hook INTEGER, account TEXT, message TEXT, state TEXT, created INTEGER);
                CREATE INDEX IF NOT EXISTS mail_events_pending ON mail_events(state,created);
                """);
            if (first)
            {
                var old = history.GetState();
                foreach (var key in new[] { old.ActiveRevision, old.DraftRevision }.Distinct())
                {
                    if (history.GetRevision(key) is not { } r || string.IsNullOrWhiteSpace(r.Text)) continue;
                    var legacy = new Rule(Id(), key == old.ActiveRevision ? "Previous rules" : "Previous draft",
                        r.Text, r.ScopeAccountIds, r.ConnectionId ?? "", r.FamilyId ?? "", r.Effort, r.Timezone, false, 1, 0, []);
                    store.Exec("INSERT INTO mail_rules VALUES(@0,@1)", legacy.Id, Encode(legacy));
                }
                store.Exec("UPDATE automation_state SET enabled=0");
                history.ClearCursors();
            }
            var interrupted = store.Query("""
                SELECT key,id,version,hook,account,message FROM mail_events WHERE state='running'
                """, r => new Job(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3),
                    r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
            foreach (var job in interrupted)
            {
                var ruleName = Find(job.Id)?.Name ?? "Automation";
                var account = store.Accounts().SingleOrDefault(a => a.Id == job.Account);
                history.PublishActivity(job.Key + ":interrupted", "warning", ruleName + " interrupted",
                    $"{EventContext(job, account?.Email ?? job.Account)}\n\n" +
                    "LiteMail stopped before it could record the outcome. Some changes may already have happened.\n\n" +
                    "What to do\nCheck the Inbox and the rule's destination folders before making any remaining changes. " +
                    "LiteMail did not replay this run.", accounts: [job.Account]);
            }
            if (interrupted.Count > 0)
                store.Exec("UPDATE mail_events SET state='interrupted' WHERE state='running'");
        });
        mailbox.SetAutomationHooks(Capture, Disconnect);
        mailbox.ActivityUnreadProvider = history.UnreadActivityCount;
    }

    List<Rule> Rules() => store.Query("SELECT document FROM mail_rules ORDER BY rowid", r => Decode<Rule>(r.GetString(0)));
    Rule? Find(string id) => store.Value("SELECT document FROM mail_rules WHERE id=@0", id) is string json ? Decode<Rule>(json) : null;

    void Disconnect(string account)
    {
        foreach (var rule in Rules().Where(r => r.Enabled && r.Accounts.Contains(account)))
            Change(new(rule.Id, rule.Version, false), false);
        history.ClearCursors(account);
    }

    bool Available(Rule rule) => rule.Accounts is { Length: > 0 } && rule.Accounts.All(id =>
        mailbox.AgentAccount(id) is { Enabled: true });

    AiProviders.ResolvedRequest Resolve(Rule rule)
    {
        // On startup a scheduled rule can run before the CLI effort catalog has loaded.
        var wire = rule.ProviderVersion == 0 ? null : rule.AgyWireId;
        var (model, error) = providers.ResolveSelection(rule.ConnectionId, wire ?? rule.FamilyId, wire == null ? rule.Effort : null, null,
            "automation", rule.ProviderVersion == 0 ? null : rule.ProviderVersion);
        return model ?? throw new InvalidOperationException(error ?? "Choose an available model.");
    }

    void Write(Rule rule)
    {
        store.Exec("INSERT INTO mail_rules VALUES(@0,@1) ON CONFLICT(id) DO UPDATE SET document=excluded.document", rule.Id, Encode(rule));
        store.Exec("DELETE FROM mail_timers WHERE id=@0", rule.Id);
        store.Exec("DELETE FROM mail_events WHERE id=@0 AND state='queued'", rule.Id);
        if (!rule.Enabled) return;
        for (int i = 0; i < rule.Hooks.Length; i++)
            if (rule.Hooks[i].Event == "schedule")
                store.Exec("INSERT INTO mail_timers VALUES(@0,@1,@2)", rule.Id, i, Next(rule, rule.Hooks[i]));
    }

    // Existing daily and weekday rules keep their saved time zone and next due time.
    static string Expression(Hook hook)
    {
        if (!string.IsNullOrWhiteSpace(hook.Cron)) return hook.Cron;
        if (hook.Frequency is not ("daily" or "weekdays") ||
            !AutomationSchedule.TryParseLocalTime(hook.Time, out var time))
            throw new InvalidOperationException("Specify a recurring schedule with a time of day.");
        return $"{time.Minute} {time.Hour} * * {(hook.Frequency == "daily" ? "*" : "1-5")}";
    }

    static long Next(Rule rule, Hook hook)
    {
        var cron = Expression(hook);
        if (cron.Length > 200 || !CronExpression.TryParse(cron, out var expression))
            throw new InvalidOperationException("The model returned an invalid schedule. Please specify the days and time.");
        var zone = AutomationSchedule.ResolveTimeZone(rule.Timezone);
        return expression.GetNextOccurrence(DateTimeOffset.UtcNow, zone)?.ToUnixTimeMilliseconds()
            ?? throw new InvalidOperationException("This schedule has no future occurrence.");
    }

    static IResult Error(string error) => Results.BadRequest(new { error });
    static IResult Conflict() => Results.Conflict(new { error = "This rule set changed. Reopen Automation." });

    IResult Change(ChangeRequest edit, bool delete)
    {
        IResult result = Conflict();
        store.Atomic(() =>
        {
            if (Find(edit.Id) is not { } rule || rule.Version != edit.Version) return;
            if (delete)
            {
                store.Exec("DELETE FROM mail_rules WHERE id=@0", edit.Id);
                store.Exec("DELETE FROM mail_timers WHERE id=@0", edit.Id);
                store.Exec("DELETE FROM mail_events WHERE id=@0", edit.Id);
            }
            else
            {
                if (edit.Enabled && (rule.Hooks.Length == 0 || !Available(rule)))
                {
                    result = Error("Select connected mailboxes and save to review these instructions first.");
                    return;
                }
                if (edit.Enabled)
                {
                    try { Resolve(rule); }
                    catch (InvalidOperationException ex) { result = Error(ex.Message); return; }
                }
                Write(rule with { Enabled = edit.Enabled, Version = rule.Version + 1 });
            }
            result = Results.Ok(Rules());
        });
        if (result is IStatusCodeHttpResult { StatusCode: 200 }) Wake();
        return result;
    }

    const string ReviewPrompt = """
        Translate the user's instructions into events. Return JSON only:
        {"name":"short title","hooks":[{"event":"arrival","instruction":"...","tools":["move"],"folders":["Ad"]}],"question":null}
        Use the user's language. Keep every condition and exception. Combine all instructions for the same event/time.
        arrival: one new Inbox message. schedule: provide cron (five Cronos fields: minute hour day-of-month month day-of-week)
        and scheduleLabel (plain-language recurrence and time in the user's language). Use local wall time in the supplied timezone.
        Support intervals, weekly, monthly and annual patterns. Monday 8am is "0 8 * * 1", every 30 minutes is "*/30 * * * *",
        last day of the month at 6pm is "0 18 L * *". Never approximate a one-off request as recurring.
        Example for a daily briefing at 5pm:
        {"event":"schedule","cron":"0 17 * * *","scheduleLabel":"Every day at 5 PM","instruction":"Summarize the day's Inbox mail in AI Activities.","tools":["search","read","report"]}
        Use these exact field names and tool identifiers. A briefing without further details means an Inbox summary.
        Always include search, read and report for scheduled Inbox summaries. Keep any reporting conditions explicit.
        beforeSend: check a single draft, only tool warn. Other events support flag, markRead, markUnread, move,
        createFolder and report (local AI Activities). For schedule also allow search and read scoped to the selected Inbox.
        Only request tools needed. For move and createFolder list exact authorized top-level folders in folders.
        Do not add creation permission unless requested. No deletion, sending, forwarding, trash or spam moves.
        If ambiguous or unsupported, return {"question":"specific clarification needed"} instead of inventing instructions.
        """;

    static string? ValidateHook(Hook h)
    {
        if (h == null || string.IsNullOrWhiteSpace(h.Instruction) || h.Tools == null)
            return "The model omitted an instruction or tool list.";
        if (h.Event == "beforeSend")
            return h.Tools.SequenceEqual(["warn"]) ? null : "Before sending only supports warnings.";
        if (h.Event is not ("arrival" or "schedule"))
            return $"The model returned an unknown event ‘{h.Event}’.";
        foreach (var tool in h.Tools)
            if (tool is not ("flag" or "markRead" or "markUnread" or "move" or "createFolder" or "report")
                && !(h.Event == "schedule" && tool is "search" or "read"))
                return $"The model requested an unsupported tool ‘{tool}’ for this event.";
        if (h.Tools.Any(t => t is "move" or "createFolder") && (h.Folders is not { Length: > 0 } ||
            h.Folders.Any(f => string.IsNullOrWhiteSpace(f) || f.Length > 100 || f.Trim() != f ||
                f is "." or ".." || f.Any(char.IsControl) || f.IndexOfAny(['/', '\\']) >= 0)))
            return "Specify a valid top-level folder for this action.";
        return null;
    }

    static Hook Normalize(Hook hook)
    {
        if (hook == null) throw new InvalidOperationException("The model returned an empty event.");
        if (hook.Tools == null) throw new InvalidOperationException("The model omitted the tool list.");
        hook = hook with { NextUtc = null };
        var tools = hook.Tools.Distinct().ToArray();
        if (hook.Event?.Trim().Equals("schedule", StringComparison.OrdinalIgnoreCase) != true)
            return hook with { Tools = tools };
        var time = hook.Time?.Trim();
        if (TimeOnly.TryParseExact(time, ["H:mm", "HH:mm", "h:mm tt", "htt", "h tt", "h:mmtt"],
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var local))
            time = local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var schedule = hook with { Event = "schedule", Time = time, Frequency = hook.Frequency?.Trim().ToLowerInvariant(), Tools = tools };
        return schedule with { Cron = Expression(schedule).Trim() };
    }

    async Task<IResult> ReviewAsync(Rule draft, CancellationToken ct)
    {
        if (!Available(draft) || string.IsNullOrWhiteSpace(draft.Text) || draft.Text.Length > 12000 ||
            string.IsNullOrWhiteSpace(draft.ConnectionId) || string.IsNullOrWhiteSpace(draft.FamilyId))
            return Error("Choose mailboxes, a model and instructions up to 12,000 characters.");
        try
        {
            AutomationSchedule.ResolveTimeZone(draft.Timezone);
            var model = Resolve(draft with { ProviderVersion = 0 });
            var plan = await Ask<Plan>(model, ReviewPrompt, new { draft.Text, draft.Timezone }, ct);
            if (!string.IsNullOrWhiteSpace(plan.Question)) return Error(plan.Question);
            if (plan.Hooks is not { Length: > 0 and <= 20 })
                return Error("The model must return between 1 and 20 events. Try saving again.");
            var hooks = plan.Hooks.Select(Normalize).DistinctBy(h => Encode(h)).ToArray();
            foreach (var hook in hooks)
                if (ValidateHook(hook) is string problem) return Error(problem);
            if (hooks.GroupBy(h => h.Event == "schedule" ? h.Cron : h.Event).Any(g => g.Count() > 1))
                return Error("The model split one event into conflicting instructions. Try saving again.");
            foreach (var folder in hooks.SelectMany(h => h.Folders ?? []))
                if (draft.Accounts.Any(id => Imap.IsProtectedDestination(folder, mailbox.AgentAccount(id)!)))
                    return Error("Choose a folder other than Trash, Spam, Junk or Drafts.");
            var name = string.IsNullOrWhiteSpace(draft.Name) ? plan.Name : draft.Name;
            var rule = draft with { Name = string.IsNullOrWhiteSpace(name) ? "New rule set" : name.Trim(),
                AgyWireId = model.Kind == "agy" ? model.WireModelId : null,
                Hooks = hooks, ProviderVersion = model.ConnectionRevision, Id = draft.Version == 0 ? Id() : draft.Id };
            var preview = rule with { Hooks = hooks.Select(h => h.Event == "schedule"
                ? h with { NextUtc = Next(rule, h) } : h).ToArray() };
            foreach (var pair in reviews.Where(p => p.Value.Expires < Now)) reviews.TryRemove(pair.Key, out _);
            var token = Id();
            reviews[token] = new(rule, Now + 900000);
            return Results.Ok(new { token, rule = preview });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Error(ex.Message); }
    }

    IResult Confirm(string token)
    {
        if (!reviews.TryRemove(token, out var review) || review.Expires < Now) return Error("Review expired. Save again.");
        var rule = review.Rule;
        IResult result = Conflict();
        store.Atomic(() =>
        {
            if ((Find(rule.Id)?.Version ?? 0) != rule.Version || !Available(rule)) return;
            try { Resolve(rule); }
            catch (InvalidOperationException ex) { result = Error(ex.Message); return; }
            Write(rule with { Version = rule.Version + 1 });
            result = Results.Ok(Rules());
        });
        if (result is IStatusCodeHttpResult { StatusCode: 200 }) Wake();
        return result;
    }

    public void Map(RouteGroupBuilder root)
    {
        var api = root.MapGroup("/automation");
        api.MapGet("/sets", () => Results.Ok(Rules()));
        api.MapPost("/review", ReviewAsync);
        api.MapPost("/confirm/{token}", (string token) => Confirm(token));
        api.MapPost("/toggle", (ChangeRequest edit) => Change(edit, false));
        api.MapPost("/delete", (ChangeRequest edit) => Change(edit, true));
        api.MapPost("/before-send", BeforeSend);

        // --- Local AI Activity virtual mailbox routes ---
        api.MapGet("/activities", (string? q, bool? unread, string? sort, int? offset) =>
            Results.Ok(history.ListActivities(q, unread, sort, offset)));

        api.MapGet("/activities/{id}", (string id) =>
        {
            var detail = history.GetActivity(id);
            return detail == null ? Results.NotFound() : Results.Ok(detail);
        });

        api.MapPatch("/activities/{id}", (string id, PatchActivityRequest req) =>
        {
            var ok = history.PatchActivity(id, req.Unread, req.Flagged);
            return ok ? Results.NoContent() : Results.NotFound();
        });

        api.MapDelete("/activities/{id}", (string id) =>
        {
            var ok = history.DeleteActivity(id);
            return ok ? Results.NoContent() : Results.NotFound();
        });
    }
}
