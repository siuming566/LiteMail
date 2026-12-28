using System.Text.Json;

sealed partial class MailAutomation
{
    internal record Proposal(string Id, int Version, string Name, string Text, string[] Accounts,
        string ConnectionId, string FamilyId, string? Effort);

    internal AiTools.ToolOutcome ChatTool(string tool, JsonElement args)
    {
        object Summary(Rule rule) => new
        {
            rule.Id, rule.Version, rule.Name, rule.Enabled, rule.Timezone,
            accounts = rule.Accounts.Select(id => new { id, email = mailbox.AgentAccount(id)?.Email }),
            nextRuns = store.Query("SELECT hook,due FROM mail_timers WHERE id=@0 ORDER BY due",
                row => new { hook = row.GetInt32(0), due = DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(1)) }, rule.Id)
        };
        if (tool == "list_automation_rules")
        {
            var rules = Rules().Select(Summary).ToArray();
            return new(true, $"Found {rules.Length} automation rule sets", new { rules });
        }

        static AiTools.ToolOutcome Fail(string error) => new(false, error, new { error }, error);
        var id = AiMailTools.Str(args, "id");
        if (string.IsNullOrEmpty(id) || Find(id) is not { } current)
            return Fail("Rule set unavailable. List the current rules.");
        if (tool == "get_automation_rule")
            return new(true, $"Read {current.Name}", new
            {
                rule = Summary(current), current.Text, current.ConnectionId, current.FamilyId, current.Effort, current.Hooks
            });

        if (AiMailTools.Int(args, "version") != current.Version)
            return Fail("This rule changed. Read the current version before proposing edits.");
        if (args.EnumerateObject().Any(p => p.Name is not ("id" or "version" or "text" or "name" or
            "accounts" or "connectionId" or "familyId" or "effort")))
            return Fail("Only the instructions, name, mailboxes, model and effort can be edited.");
        var accounts = current.Accounts;
        if (args.TryGetProperty("accounts", out var list))
        {
            if (list.ValueKind != JsonValueKind.Array || list.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                return Fail("Supply mailbox IDs as an array.");
            accounts = list.EnumerateArray().Select(x => x.GetString()!).Distinct().ToArray();
        }
        var updated = current with
        {
            Name = AiMailTools.Str(args, "name") ?? current.Name,
            Text = AiMailTools.Str(args, "text") ?? current.Text,
            Accounts = accounts,
            ConnectionId = AiMailTools.Str(args, "connectionId") ?? current.ConnectionId,
            FamilyId = AiMailTools.Str(args, "familyId") ?? current.FamilyId,
            Effort = AiMailTools.Str(args, "effort") ?? current.Effort,
            ProviderVersion = 0
        };
        if (!Available(updated) || string.IsNullOrWhiteSpace(updated.Text) || updated.Text.Length > 12000)
            return Fail("Choose connected mailboxes and supply instructions up to 12,000 characters.");
        if (updated.ConnectionId != current.ConnectionId || updated.FamilyId != current.FamilyId || updated.Effort != current.Effort)
            Resolve(updated);
        var proposal = new Proposal(id, current.Version, updated.Name, updated.Text, accounts,
            updated.ConnectionId, updated.FamilyId, updated.Effort);
        return new(true, $"Prepared changes to {current.Name} for review", proposal);
    }
}
