using System.Text.Json;

sealed partial class AiProviders
{
    static bool IsCli(string kind) => kind is "codex" or "agy" or "claude";
    static bool ValidCliModel(string? model) => model is { Length: > 0 and <= 200 } &&
        char.IsAsciiLetterOrDigit(model[0]) && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    Profile? FindProfile(string? model) => model?.StartsWith(Prefix, StringComparison.Ordinal) == true &&
        Guid.TryParse(model[Prefix.Length..], out var id) ? Profiles().Find(p => p.Id == id) : null;

    internal bool UsesActionProtocol(string? model) =>
        model?.StartsWith(Prefix, StringComparison.Ordinal) != true ||
        FindProfile(model) is { Kind: "codex" or "agy" or "claude" };

    static AiAssist.Model ProfileModel(Profile p)
    {
        var provider = p.Kind switch
        {
            "codex" => "Codex CLI", "agy" => "AGY CLI", "claude" => "Claude Code", _ => p.Endpoint
        };
        var efforts = p.Kind == "codex"
            ? AiAssist.Models().FirstOrDefault(m => m.Id == p.Model)?.Efforts ?? ["low"]
            : new[] { "default" };
        return new(Prefix + p.Id, $"{p.Name} · {p.Model} · {provider}", efforts);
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

    static async Task<IResult> CliInfo(string kind, CancellationToken ct)
    {
        if (!IsCli(kind)) return Results.NotFound();
        var exe = Executable(kind);
        if (exe == null) return Results.Ok(new { installed = false });
        var models = new List<object>();
        if (kind == "codex")
            models.AddRange(AiAssist.Models().Select(m => new { id = m.Id, name = m.Name }));
        else if (kind == "claude")
            models.AddRange([new { id = "sonnet", name = "Sonnet" }, new { id = "opus", name = "Opus" }, new { id = "haiku", name = "Haiku" }]);
        else
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var output = await Run(new(Guid.Empty, kind, exe, ["models"]), "", limit.Token);
                foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
                {
                    var parts = line.Split('\t', 2);
                    if (parts.Length == 2 && ValidCliModel(parts[0]))
                        models.Add(new { id = parts[0], name = parts[1] });
                }
            }
            catch (Exception ex) when (CliFailure(ex) || ex is OperationCanceledException)
            { return Results.Ok(new { installed = true, warning = CliHelp(kind) }); }
        }
        return Results.Ok(new { installed = true, models });
    }

    static string Unfence(string text)
    {
        text = text.Trim();
        var end = text.IndexOf('\n');
        if (end > 0 && text.StartsWith("```") && text.EndsWith("```") && end + 4 <= text.Length)
            return text[(end + 1)..^3].Trim();
        return text;
    }

    static async Task<string> RunProvider(Profile profile, string input, CancellationToken ct)
    {
        var kind = profile.Kind;
        if (kind is not ("claude" or "agy") || !ValidCliModel(profile.Model)) throw new InvalidOperationException();
        var exe = Executable(kind) ?? throw new IOException();
        const string settings = """{"permissions":{"deny":["command(*)","read_file(*)","write_file(*)","read_url(*)","execute_url(*)","mcp(*)"]}}""";
        string[] args = kind == "agy"
            ? ["--model", profile.Model, "--settings", settings, "--disable-slash-commands",
               "--input-format", "stream-json", "--output-format", "stream-json", "--print", ""]
            : ["--model", profile.Model, "--no-session-persistence", "--tools", "", "--strict-mcp-config",
               "--setting-sources", "", "--disable-slash-commands", "--print"];
        if (kind == "agy")
            input = JsonSerializer.Serialize(new { @event = "user", message = new { role = "user", content = input } }) + "\n";
        var dir = Directory.CreateTempSubdirectory("litemail-cli-");
        try
        {
            var output = await Run(new(profile.Id, profile.Name, exe, args), input, ct, dir.FullName);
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
