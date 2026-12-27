using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

sealed class AiProviders(Store store, IDataProtector protector, string config)
{
    internal record Profile(Guid Id, string Name, string Kind, string Endpoint, string Model, string? Key);
    record Command(Guid Id, string Name, string Executable, string[] Arguments);
    static readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    const string Prefix = "profile:";
    const int OutputLimit = 512_000;

    IEnumerable<Command> Commands()
    {
        var path = Path.Combine(config, "ai-cli.json");
        if (!File.Exists(path)) return [];
        try
        {
            return (JsonSerializer.Deserialize<Command[]>(File.ReadAllText(path), Mail.Json) ?? [])
                .Where(c => c != null && c.Id != Guid.Empty && !string.IsNullOrWhiteSpace(c.Name) &&
                    !string.IsNullOrWhiteSpace(c.Executable) && Path.IsPathFullyQualified(c.Executable) &&
                    c.Arguments != null && c.Arguments.All(a => a != null) &&
                    (!OperatingSystem.IsWindows() || Path.GetExtension(c.Executable).Equals(".exe", StringComparison.OrdinalIgnoreCase)))
                .DistinctBy(c => c.Id);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    List<Profile> Profiles() => store.Query("SELECT id,name,kind,endpoint,model,secret FROM ai_profiles ORDER BY name", r =>
        new Profile(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
            r.IsDBNull(5) ? null : r.GetString(5)));

    internal static bool ValidEndpoint(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && !string.IsNullOrEmpty(url.Host) &&
        (url.Scheme == "https" || url.Scheme == "http" && url.IsLoopback) &&
        url.UserInfo == "" && url.Query == "" && url.Fragment == "";

    public AiAssist.Model[] Models() => [
        .. AiAssist.Models(),
        .. Profiles().Select(p => new AiAssist.Model(Prefix + p.Id,
            p.Name + " · " + p.Model + " · " + p.Endpoint, ["default"])),
        .. Commands().Select(c => new AiAssist.Model(Prefix + c.Id, c.Name + " · Local CLI", ["default"]))
    ];

    public void Map(WebApplication app)
    {
        app.MapGet("/api/v1/ai/models", () => Results.Ok(Models()));
        app.MapGet("/api/v1/ai/profiles", () => Profiles().Select(p => new
        {
            p.Id, p.Name, p.Kind, p.Endpoint, p.Model, hasKey = p.Key != null
        }));
        app.MapPost("/api/v1/ai/profiles", (Profile p) =>
        {
            if (p.Kind is not ("compatible" or "ollama") || !ValidEndpoint(p.Endpoint) ||
                string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 100 ||
                string.IsNullOrWhiteSpace(p.Model) || p.Model.Length > 200 ||
                p.Key is { Length: > 4096 } || p.Key?.Any(char.IsControl) == true)
                return Results.BadRequest(new { error = "Check profile details. Use HTTPS or loopback HTTP." });
            p = p with { Endpoint = p.Endpoint.TrimEnd('/') };
            var id = p.Id == Guid.Empty ? Guid.NewGuid() : p.Id;
            var old = Profiles().Find(x => x.Id == id);
            if (p.Id != Guid.Empty && old == null) return Results.NotFound();
            var key = p.Key == "" ? null : p.Key != null ? protector.Protect(p.Key) :
                old?.Endpoint == p.Endpoint && old.Kind == p.Kind ? old.Key : null;
            store.Exec("""
                INSERT INTO ai_profiles VALUES(@0,@1,@2,@3,@4,@5)
                ON CONFLICT(id) DO UPDATE SET name=@1,kind=@2,endpoint=@3,model=@4,secret=@5
                """, id.ToString(), p.Name, p.Kind, p.Endpoint.TrimEnd('/'), p.Model, key);
            return Results.Ok(new { id });
        });
        app.MapDelete("/api/v1/ai/profiles/{id:guid}", (Guid id) =>
        {
            store.Exec("DELETE FROM ai_profiles WHERE id=@0", id.ToString());
            return Results.NoContent();
        });
        app.MapPost("/api/v1/ai/edit", Edit);
        app.MapPost("/api/v1/ai/web", (AiAssist.WebQuery query, CancellationToken ct) =>
            AiAssist.Search(query, ct, store));
        app.MapPost("/api/v1/ai/profiles/{id:guid}/test", (Guid id, CancellationToken ct) =>
            Edit(JsonSerializer.SerializeToElement(new { instruction = "Return only the JSON object {\u0022subject\u0022:\u0022Connection test\u0022}." }),
                ct, Prefix + id, null));
    }

    async Task<IResult> Edit(JsonElement input, CancellationToken aborted, string? model, string? effort)
    {
        if (model?.StartsWith(Prefix, StringComparison.Ordinal) != true)
            return await AiAssist.Edit(input, aborted, model, effort, store);

        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("instruction", out var instruction) ||
            instruction.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(instruction.GetString()) ||
            input.GetRawText().Length > 200_000)
            return Results.BadRequest(new { error = "Enter an instruction and keep the draft under the size limit." });
        if (!Guid.TryParse(model[Prefix.Length..], out var id)) return Results.BadRequest();
        var profile = Profiles().Find(p => p.Id == id);
        var command = profile == null ? Commands().FirstOrDefault(c => c.Id == id) : null;
        if (command == null && profile == null)
            return Results.BadRequest(new { error = "AI profile unavailable. Select another model." });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var output = profile != null ? await Chat(profile, input, timeout.Token)
                : await Run(command!, input, timeout.Token);
            var edit = JsonSerializer.Deserialize<JsonElement>(output);
            if (edit.ValueKind != JsonValueKind.Object) throw new JsonException();
            return Results.Ok(new { edit });
        }
        catch (OperationCanceledException) { return Failure("AI request cancelled or timed out."); }
        catch (JsonException) { return Failure("The provider did not return a JSON edit."); }
        catch (HttpRequestException ex) when ((int?)ex.StatusCode is 401 or 403)
        { return Failure("The provider rejected authentication. Check the API key and permissions."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or
            System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
        { return Failure("The provider request failed. Check its endpoint, model, or CLI configuration."); }
    }

    static IResult Failure(string error) => Results.Json(new { error }, statusCode: 502);

    async Task<string> Chat(Profile profile, JsonElement input, CancellationToken ct)
    {
        var ollama = profile.Kind == "ollama";
        using var request = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint +
            (ollama ? "/api/chat" : "/chat/completions"));
        if (profile.Key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", protector.Unprotect(profile.Key));
        var body = new Dictionary<string, object>
        {
            ["model"] = profile.Model, ["stream"] = false,
            ["messages"] = new[]
            {
                new { role = "system", content = AiAssist.Prompt },
                new { role = "user", content = input.GetRawText() }
            }
        };
        if (ollama) body["format"] = "json";
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        using var json = JsonDocument.Parse(await Read(reader, ct));
        var root = json.RootElement;
        var item = !ollama && root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 ? choices[0] : root;
        if (!item.TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.String) throw new JsonException();
        var result = content.GetString()!.Trim();
        if (result.StartsWith("```json\n") && result.EndsWith("```")) result = result[8..^3].Trim();
        return result;
    }

    static async Task<string> Run(Command command, JsonElement input, CancellationToken ct)
    {
        var start = new ProcessStartInfo(command.Executable)
        {
            WorkingDirectory = Path.GetTempPath(), UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
        start.Environment.Remove("LITEMAIL_TOKEN");
        start.Environment.Remove("LITEMAIL_DATA_DIR");
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        void Kill()
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        using var cancel = ct.Register(Kill);
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            var output = Read(process.StandardOutput, ct);
            await process.StandardInput.WriteAsync((AiAssist.Prompt + "\n" + input.GetRawText()).AsMemory(), ct);
            process.StandardInput.Close();
            var result = await output;
            await process.WaitForExitAsync(ct);
            await errors;
            if (process.ExitCode != 0) throw new IOException();
            return result;
        }
        finally { Kill(); }
    }

    static async Task<string> Read(TextReader reader, CancellationToken ct)
    {
        var buffer = new char[4096];
        var text = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if (text.Length + count > OutputLimit) throw new IOException();
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }
}
