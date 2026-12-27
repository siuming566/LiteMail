using System.Text.Json;

sealed partial class AiProviders
{
    static bool IsCli(string kind) => kind is "codex" or "agy" or "claude";
    static bool ValidCliModel(string? model) => model is { Length: > 0 and <= 200 } &&
        char.IsAsciiLetterOrDigit(model[0]) && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal bool UsesActionProtocol(string? model)
    {
        if (string.IsNullOrEmpty(model)) return true;
        if (!model.StartsWith(Prefix, StringComparison.Ordinal)) return true;
        if (!Guid.TryParse(model[Prefix.Length..], out var id)) return true;
        var alias = Aliases().FirstOrDefault(a => a.ProfileId.Equals(id.ToString(), StringComparison.OrdinalIgnoreCase));
        if (alias != null)
        {
            var conn = FindConnection(alias.ConnectionId);
            return conn == null || IsCli(conn.Kind) || conn.Kind == "custom-cli";
        }
        var profile = Profiles().Find(p => p.Id == id);
        return profile == null || IsCli(profile.Kind);
    }

    // Never accept executable paths, switches or shell fragments from the browser.
    static string? Executable(string kind)
    {
        var name = kind == "codex" ? AiAssist.Launcher().FileName : kind;
        if (Path.IsPathFullyQualified(name)) return File.Exists(name) ? name : null;
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"));
        foreach (var entry in dirs)
        {
            var dir = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            var path = Path.Combine(dir, OperatingSystem.IsWindows() ? name + ".exe" : name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    static bool CliFailure(Exception ex) => ex is IOException or InvalidOperationException or JsonException
        or UnauthorizedAccessException or System.ComponentModel.Win32Exception;
    static string CliHelp(string kind) => $"Check that {kind} is installed, signed in and supports this model on the mail server.";

    async Task<IResult> CliInfo(string kind, CancellationToken ct)
    {
        if (!IsCli(kind)) return Results.NotFound();
        var exe = Executable(kind);
        if (exe == null) return Results.Ok(new { installed = false });
        var builtInId = kind switch
        {
            "codex" => BuiltInCodexId,
            "agy" => BuiltInAgyId,
            _ => BuiltInClaudeId
        };
        var conn = FindConnection(builtInId) ?? new ConnectionRecord(builtInId, kind, DefaultConnectionName(kind, ""), "", null, true, false, 1, [], BuiltIn: true);
        var cat = await DiscoverAsync(conn with { Enabled = true }, ct);
        if (cat.Status is "error" or "offline" && cat.Entries.Length == 0)
            return Results.Ok(new { installed = true, warning = cat.StatusMessage ?? CliHelp(kind) });

        var models = new List<object>();
        foreach (var entry in cat.Entries)
        {
            if (entry.EffortWireIds.Count > 1)
            {
                foreach (var kv in entry.EffortWireIds)
                    models.Add(new { id = kv.Value, name = $"{entry.DisplayName} ({kv.Key})" });
            }
            else
            {
                models.Add(new { id = entry.DefaultWireId, name = entry.DisplayName });
            }
        }
        return Results.Ok(new { installed = true, models, warning = cat.StatusMessage });
    }

    static string Unfence(string text)
    {
        text = text.Trim();
        var end = text.IndexOf('\n');
        if (end > 0 && text.StartsWith("```") && text.EndsWith("```") && end + 4 <= text.Length)
            return text[(end + 1)..^3].Trim();
        return text;
    }

    static async Task<string> RunProvider(string kind, string modelId, string displayName, string input, CancellationToken ct)
    {
        if (kind is not ("claude" or "agy") || !ValidCliModel(modelId)) throw new InvalidOperationException();
        var exe = Executable(kind) ?? throw new IOException();
        const string settings = """{"permissions":{"deny":["command(*)","read_file(*)","write_file(*)","read_url(*)","execute_url(*)","mcp(*)"]}}""";
        string[] args = kind == "agy"
            ? ["--model", modelId, "--settings", settings, "--disable-slash-commands",
               "--input-format", "stream-json", "--output-format", "stream-json", "--print", ""]
            : ["--model", modelId, "--no-session-persistence", "--tools", "", "--strict-mcp-config",
               "--setting-sources", "", "--disable-slash-commands", "--print"];
        if (kind == "agy")
            input = JsonSerializer.Serialize(new { @event = "user", message = new { role = "user", content = input } }) + "\n";
        var dir = Directory.CreateTempSubdirectory("litemail-cli-");
        try
        {
            var output = await Run(new(Guid.Empty, displayName, exe, args), input, ct, dir.FullName);
            if (kind == "agy")
            {
                using var doc = JsonDocument.Parse(output.Trim().Split('\n').Last());
                if (!doc.RootElement.TryGetProperty("result", out var result)) throw new JsonException();
                if (!result.TryGetProperty("status", out var status) || status.GetString() != "SUCCESS" ||
                    !result.TryGetProperty("response", out var reply)) throw new IOException();
                output = reply.GetString() ?? "";
            }
            return Unfence(output);
        }
        finally
        {
            try { dir.Delete(true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
