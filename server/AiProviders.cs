using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

sealed partial class AiProviders(Store store, IDataProtector protector, string config)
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
        .. Profiles().Select(ProfileModel),
        .. Commands().Select(c => new AiAssist.Model(Prefix + c.Id, c.Name + " · Local CLI", ["default"],
            AgentCompatible: false,
            AgentNote: "Local CLI profiles may expose host tools outside LiteMail's guardrails and are disabled for mailbox AI Assist."))
    ];

    internal record AgentToolCall(string Id, string Name, JsonElement Arguments);
    internal record AgentTurnResult(string? RawText, AgentToolCall[] ToolCalls, AiAssist.Usage? Usage, string? Error);
    internal record AgentMessage(string Role, string? Content, AgentToolCall[]? ToolCalls = null, string? ToolCallId = null, string? Name = null);

    internal bool IsAgentCompatible(string? model, out string? error)
    {
        error = null;
        if (model?.StartsWith(Prefix, StringComparison.Ordinal) != true) return true;
        if (!Guid.TryParse(model[Prefix.Length..], out var id))
        {
            error = "Invalid AI profile ID.";
            return false;
        }
        if (Profiles().Any(p => p.Id == id)) return true;
        if (Commands().Any(c => c.Id == id))
        {
            error = "Local CLI profiles are disabled in mailbox AI Assist because they may execute host tools outside LiteMail's permission boundary.";
            return false;
        }
        error = "AI profile unavailable. Select another model.";
        return false;
    }

    internal async Task<AgentTurnResult> CompleteAgentAsync(
        string? model, string? effort, string systemPrompt, List<AgentMessage> messages,
        object[] toolSchemas, bool useNativeTools, CancellationToken ct)
    {
        if (!IsAgentCompatible(model, out var compatError))
            return new(null, [], null, compatError);

        var profile = FindProfile(model);
        if (model?.StartsWith(Prefix, StringComparison.Ordinal) == true &&
            (profile == null || IsCli(profile.Kind) == useNativeTools))
            return new(null, [], null, "The AI profile changed. Start a new request.");
        if (!useNativeTools)
        {
            var functions = toolSchemas.Select(s => JsonSerializer.SerializeToElement(s, Mail.Json)
                .GetProperty("function")).ToArray();
            var payload = JsonSerializer.Serialize(new
            {
                functions,
                messages = messages.Select(m => new { role = m.Role, content = m.Content, name = m.Name })
            }, Mail.Json);
            var actions = functions.Select(f => f.GetProperty("name").GetString()!).Append("answer").Append("clarify").ToArray();
            if (profile is { Kind: "agy" or "claude" })
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromMinutes(2));
                try
                {
                    var response = await RunProvider(profile, systemPrompt + "\nReturn only JSON with string fields action and payload.\n" + payload, limit.Token);
                    return new(response, [], null, null);
                }
                catch (OperationCanceledException) { return new(null, [], null, "CLI cancelled or timed out."); }
                catch (Exception ex) when (CliFailure(ex)) { return new(null, [], null, CliHelp(profile.Kind)); }
            }
            var (text, usage, error) = await AiAssist.RunAgentAsync(systemPrompt, payload, actions, ct, profile?.Model ?? model, effort ?? "low", store);
            return new(text, [], usage, error);
        }

        if (profile == null) return new(null, [], null, "AI profile unavailable.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            if (profile.Kind == "anthropic")
            {
                var system = systemPrompt + "\nLiteMail runs tools from your JSON replies. Return only JSON.\n" +
                    JsonSerializer.Serialize(toolSchemas, Mail.Json);
                return new(await Anthropic(profile, system, messages, timeout.Token), [], null, null);
            }
            return profile.Kind == "ollama"
                ? await AgentOllamaAsync(profile, systemPrompt, messages, timeout.Token)
                : await AgentOpenAiAsync(profile, systemPrompt, messages, toolSchemas, useNativeTools, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return new(null, [], null, ct.IsCancellationRequested ? "Cancelled." : "AI provider timed out.");
        }
        catch (HttpRequestException ex) when ((int?)ex.StatusCode is 401 or 403)
        {
            return new(null, [], null, "The provider rejected authentication. Check the API key and permissions.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or
            System.Security.Cryptography.CryptographicException)
        {
            return new(null, [], null, "The AI provider request failed. Check endpoint and model settings.");
        }
    }

    void RecordUsage(string model, JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return;
        long? Count(string key) => usage.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var v) && v >= 0 ? v : null;
        var input = Count("prompt_tokens") ?? Count("input_tokens");
        var output = Count("completion_tokens") ?? Count("output_tokens");
        if (input == null || output == null) return;
        var cached = Count("cached_input_tokens") ?? 0;
        var reasoning = Count("reasoning_output_tokens") ?? 0;
        store.Exec("""
            INSERT INTO ai_usage VALUES(@0,@1,1,@2,@3,@4,@5)
            ON CONFLICT(day,model) DO UPDATE SET requests=requests+1,
                input=input+excluded.input, cached=cached+excluded.cached,
                output=output+excluded.output, reasoning=reasoning+excluded.reasoning
            """, DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            model, input.Value, cached, output.Value, reasoning);
    }

    static AiAssist.Usage? ParseUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return null;
        long? Count(string key) => usage.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var v) && v >= 0 ? v : null;
        var input = Count("prompt_tokens") ?? Count("input_tokens");
        var output = Count("completion_tokens") ?? Count("output_tokens");
        if (input == null || output == null) return null;
        return new(input.Value, Count("cached_input_tokens") ?? 0, output.Value, Count("reasoning_output_tokens") ?? 0);
    }

    async Task<AgentTurnResult> AgentOpenAiAsync(Profile profile, string systemPrompt,
        List<AgentMessage> messages, object[] toolSchemas, bool useNativeTools, CancellationToken ct)
    {
        var apiMessages = new List<object> { new { role = "system", content = systemPrompt } };
        foreach (var m in messages)
        {
            if (m.Role == "tool")
            {
                apiMessages.Add(new { role = "tool", tool_call_id = m.ToolCallId ?? "call_0", content = m.Content ?? "" });
            }
            else if (m.Role == "assistant" && m.ToolCalls is { Length: > 0 })
            {
                apiMessages.Add(new
                {
                    role = "assistant",
                    content = m.Content,
                    tool_calls = m.ToolCalls.Select(tc => new
                    {
                        id = tc.Id,
                        type = "function",
                        function = new { name = tc.Name, arguments = tc.Arguments.GetRawText() }
                    })
                });
            }
            else
            {
                apiMessages.Add(new { role = m.Role, content = m.Content ?? "" });
            }
        }

        var body = new Dictionary<string, object>
        {
            ["model"] = profile.Model,
            ["stream"] = false,
            ["messages"] = apiMessages
        };
        if (useNativeTools && toolSchemas.Length > 0)
            body["tools"] = toolSchemas;

        using var request = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint + "/chat/completions");
        if (profile.Key != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", protector.Unprotect(profile.Key));
        request.Content = JsonContent.Create(body);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode && useNativeTools && (int)response.StatusCode is 400 or 422)
        {
            return await AgentOpenAiAsync(profile, systemPrompt, messages, toolSchemas, useNativeTools: false, ct);
        }
        response.EnsureSuccessStatusCode();

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        using var json = JsonDocument.Parse(await Read(reader, ct));
        var root = json.RootElement;
        RecordUsage(profile.Name + " · " + profile.Model, root);
        var usage = ParseUsage(root);
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new JsonException();
        var msg = choices[0].GetProperty("message");
        var content = msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()?.Trim() : null;
        var calls = new List<AgentToolCall>();
        if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in tcs.EnumerateArray())
            {
                var id = tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString()! : Guid.NewGuid().ToString("N");
                if (!tc.TryGetProperty("function", out var fn)) continue;
                var name = fn.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString()! : "";
                JsonElement args;
                if (fn.TryGetProperty("arguments", out var argsEl))
                {
                    if (argsEl.ValueKind == JsonValueKind.String)
                    {
                        var raw = argsEl.GetString();
                        using var parsed = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
                        args = parsed.RootElement.Clone();
                    }
                    else args = argsEl.Clone();
                }
                else
                {
                    using var emptyDoc = JsonDocument.Parse("{}");
                    args = emptyDoc.RootElement.Clone();
                }
                if (!string.IsNullOrWhiteSpace(name))
                    calls.Add(new AgentToolCall(id, name, args));
            }
        }
        return new(content, calls.ToArray(), usage, null);
    }

    async Task<AgentTurnResult> AgentOllamaAsync(Profile profile, string systemPrompt,
        List<AgentMessage> messages, CancellationToken ct)
    {
        var apiMessages = new List<object> { new { role = "system", content = systemPrompt } };
        foreach (var m in messages)
            apiMessages.Add(new { role = m.Role == "tool" ? "user" : m.Role, content = m.Content ?? "" });
        var body = new Dictionary<string, object>
        {
            ["model"] = profile.Model,
            ["stream"] = false,
            ["format"] = "json",
            ["messages"] = apiMessages
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint + "/api/chat");
        if (profile.Key != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", protector.Unprotect(profile.Key));
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        using var json = JsonDocument.Parse(await Read(reader, ct));
        var root = json.RootElement;
        if (!root.TryGetProperty("message", out var msg) || !msg.TryGetProperty("content", out var c) || c.ValueKind != JsonValueKind.String)
            throw new JsonException();
        return new(c.GetString()?.Trim(), [], null, null);
    }

    public void Map(WebApplication app)
    {
        app.MapGet("/api/v1/ai/models", () => Results.Ok(Models()));
        app.MapGet("/api/v1/ai/cli/{kind}", CliInfo);
        app.MapGet("/api/v1/ai/profiles", () => Profiles().Select(p => new
        {
            p.Id, p.Name, p.Kind, p.Endpoint, p.Model, hasKey = p.Key != null
        }));
        app.MapPost("/api/v1/ai/profiles", (Profile p) =>
        {
            if (IsCli(p.Kind))
            {
                if (!ValidCliModel(p.Model) || p.Key is { Length: > 0 } || !string.IsNullOrEmpty(p.Endpoint))
                    return Results.BadRequest(new { error = "CLI profiles accept only a model ID and name." });
                p = p with { Endpoint = "", Key = null };
            }
            else if (p.Kind is not ("compatible" or "ollama" or "anthropic") || !ValidEndpoint(p.Endpoint))
                return Results.BadRequest(new { error = "Use HTTPS or loopback HTTP." });
            if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 100 ||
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
        if (profile?.Kind == "codex")
            return await AiAssist.Edit(input, aborted, profile.Model, effort ?? ProfileModel(profile).Efforts[0], store);
        var command = profile == null ? Commands().FirstOrDefault(c => c.Id == id) : null;
        if (command == null && profile == null)
            return Results.BadRequest(new { error = "AI profile unavailable. Select another model." });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var prompt = AiAssist.Prompt + "\n" + input.GetRawText();
            var output = profile == null ? await Run(command!, prompt, timeout.Token)
                : IsCli(profile.Kind) ? await RunProvider(profile, prompt, timeout.Token)
                : await Chat(profile, input, timeout.Token);
            var edit = JsonSerializer.Deserialize<JsonElement>(output);
            if (edit.ValueKind != JsonValueKind.Object) throw new JsonException();
            return Results.Ok(new { edit });
        }
        catch (OperationCanceledException) { return Failure("AI request cancelled or timed out."); }
        catch (Exception ex) when (profile != null && IsCli(profile.Kind) && CliFailure(ex))
        { return Failure(CliHelp(profile.Kind)); }
        catch (JsonException) { return Failure("The provider did not return a JSON edit."); }
        catch (HttpRequestException ex) when ((int?)ex.StatusCode is 401 or 403)
        { return Failure("The provider rejected authentication. Check the API key and permissions."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or
            System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
        { return Failure("The provider request failed. Check its endpoint, model, or CLI configuration."); }
    }

    static IResult Failure(string error) => Results.Json(new { error }, statusCode: 502);

    async Task<string> Anthropic(Profile profile, string system, List<AgentMessage> messages, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint + "/messages");
        request.Headers.Add("anthropic-version", "2023-06-01");
        if (profile.Key != null) request.Headers.Add("x-api-key", protector.Unprotect(profile.Key));
        request.Content = JsonContent.Create(new
        {
            model = profile.Model, max_tokens = 8192, system,
            messages = messages.Select(m => new { role = m.Role, content = m.Content ?? "" })
        });
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        using var json = JsonDocument.Parse(await Read(reader, ct));
        if (!json.RootElement.TryGetProperty("content", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
            throw new JsonException();
        var text = string.Concat(blocks.EnumerateArray().Where(b => b.TryGetProperty("text", out _))
            .Select(b => b.GetProperty("text").GetString()));
        if (string.IsNullOrWhiteSpace(text)) throw new JsonException();
        return Unfence(text);
    }

    async Task<string> Chat(Profile profile, JsonElement input, CancellationToken ct)
    {
        if (profile.Kind == "anthropic")
            return await Anthropic(profile, AiAssist.Prompt, [new("user", input.GetRawText())], ct);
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
        return Unfence(content.GetString()!);
    }

    static async Task<string> Run(Command command, string input, CancellationToken ct, string? directory = null)
    {
        var start = new ProcessStartInfo(command.Executable)
        {
            WorkingDirectory = directory ?? Path.GetTempPath(), UseShellExecute = false, CreateNoWindow = true,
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
            await process.StandardInput.WriteAsync(input.AsMemory(), ct);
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
