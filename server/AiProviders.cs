using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

sealed partial class AiProviders
{
    readonly Store store;
    readonly IDataProtector protector;
    readonly string config;

    public AiProviders(Store store, IDataProtector protector, string config)
    {
        this.store = store;
        this.protector = protector;
        this.config = config;
        MigrateLegacyProfilesIfNeeded();
    }

    internal record Profile(Guid Id, string Name, string Kind, string Endpoint, string Model, string? Key);
    internal record Command(Guid Id, string Name, string Executable, string[] Arguments);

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

    // Legacy compatibility view over the unified catalog.
    public AiAssist.Model[] Models()
    {
        var list = new List<AiAssist.Model>();
        var codex = FindConnection(BuiltInCodexId);
        if (codex is { Enabled: true })
            list.AddRange(AiAssist.Models());

        foreach (var conn in AllConnections(probeBuiltInExecutables: false))
        {
            if (conn.ReadOnly && conn.Kind == "custom-cli")
            {
                list.Add(new AiAssist.Model(
                    Prefix + conn.Id[4..], conn.Name + " · Local CLI", ["default"],
                    AgentCompatible: false,
                    AgentNote: "Local CLI profiles may expose host tools outside LiteMail's guardrails and are disabled for mailbox AI Assist."));
                continue;
            }
            if (!conn.Enabled || conn.Kind == "codex") continue;
            var cat = GetCachedOrPlaceholder(conn);
            foreach (var entry in cat.Entries)
            {
                var efforts = entry.Efforts.Length > 0 ? entry.Efforts : ["default"];
                list.Add(new AiAssist.Model(
                    $"{conn.Id}:{entry.FamilyId}",
                    $"{entry.DisplayName} · {conn.Name}",
                    efforts,
                    AgentCompatible: entry.ChatEligible,
                    AgentNote: entry.Note));
            }
        }

        // Preserve legacy alias visibility for older callers still referencing profile:<guid>.
        foreach (var alias in Aliases())
        {
            var conn = FindConnection(alias.ConnectionId);
            if (conn == null || !conn.Enabled) continue;
            var efforts = conn.Kind == "codex"
                ? AiAssist.Models().FirstOrDefault(m => m.Id == alias.FamilyId)?.Efforts ?? ["low"]
                : new[] { "default" };
            list.Add(new AiAssist.Model(
                Prefix + alias.ProfileId,
                $"{alias.LegacyName} · {conn.Name}",
                efforts,
                AgentCompatible: conn.Kind != "custom-cli"));
        }
        return list.ToArray();
    }

    internal record AgentToolCall(string Id, string Name, JsonElement Arguments);
    internal record AgentTurnResult(string? RawText, AgentToolCall[] ToolCalls, AiAssist.Usage? Usage, string? Error);
    internal record AgentMessage(string Role, string? Content, AgentToolCall[]? ToolCalls = null, string? ToolCallId = null, string? Name = null);

    internal bool IsAgentCompatible(string? model, out string? error)
    {
        var (_, err) = ResolveSelection(null, null, null, model, "chat");
        error = err;
        return err == null;
    }

    internal async Task<AgentTurnResult> CompleteAgentAsync(
        ResolvedRequest resolved, string systemPrompt, List<AgentMessage> messages,
        object[] toolSchemas, CancellationToken ct)
    {
        if (!VerifyRevisionUnchanged(resolved, out var revError))
            return new(null, [], null, revError);

        if (resolved.UsesActionProtocol)
        {
            var functions = toolSchemas.Select(s => JsonSerializer.SerializeToElement(s, Mail.Json)
                .GetProperty("function")).ToArray();
            var payload = JsonSerializer.Serialize(new
            {
                functions,
                messages = messages.Select(m => new { role = m.Role, content = m.Content, name = m.Name })
            }, Mail.Json);
            var actions = functions.Select(f => f.GetProperty("name").GetString()!).Append("answer").Append("clarify").ToArray();
            if (resolved.Kind is "agy" or "claude")
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromMinutes(2));
                try
                {
                    var response = await RunProvider(
                        resolved.Kind,
                        resolved.WireModelId,
                        resolved.ConnectionName,
                        systemPrompt + "\nReturn only JSON with string fields action and payload.\n" + payload,
                        limit.Token);
                    return new(response, [], null, null);
                }
                catch (OperationCanceledException) { return new(null, [], null, "CLI cancelled or timed out."); }
                catch (Exception ex) when (CliFailure(ex)) { return new(null, [], null, CliHelp(resolved.Kind)); }
            }
            var (text, usage, error) = await AiAssist.RunAgentAsync(
                systemPrompt, payload, actions, ct,
                string.IsNullOrEmpty(resolved.WireModelId) ? null : resolved.WireModelId,
                resolved.ActualEffort ?? "low",
                store);
            return new(text, [], usage, error);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            if (resolved.Kind == "anthropic")
            {
                var system = systemPrompt + "\nLiteMail runs tools from your JSON replies. Return only JSON.\n" +
                    JsonSerializer.Serialize(toolSchemas, Mail.Json);
                return new(await Anthropic(resolved, system, messages, timeout.Token), [], null, null);
            }
            return resolved.Kind == "ollama"
                ? await AgentOllamaAsync(resolved, systemPrompt, messages, timeout.Token)
                : await AgentOpenAiAsync(resolved, systemPrompt, messages, toolSchemas, useNativeTools: true, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return new(null, [], null, ct.IsCancellationRequested ? "Cancelled." : "AI provider timed out.");
        }
        catch (HttpRequestException ex) when ((int?)ex.StatusCode is 401 or 403)
        {
            return new(null, [], null, "The provider rejected authentication. Check the API key and permissions.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or CryptographicException)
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

    async Task<AgentTurnResult> AgentOpenAiAsync(ResolvedRequest resolved, string systemPrompt,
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
            ["model"] = resolved.WireModelId,
            ["stream"] = false,
            ["messages"] = apiMessages
        };
        if (useNativeTools && toolSchemas.Length > 0)
            body["tools"] = toolSchemas;

        using var request = new HttpRequestMessage(HttpMethod.Post, resolved.Endpoint + "/chat/completions");
        if (resolved.ProtectedKey != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", protector.Unprotect(resolved.ProtectedKey));
        request.Content = JsonContent.Create(body);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode && useNativeTools && (int)response.StatusCode is 400 or 422)
        {
            return await AgentOpenAiAsync(resolved, systemPrompt, messages, toolSchemas, useNativeTools: false, ct);
        }
        response.EnsureSuccessStatusCode();

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        using var json = JsonDocument.Parse(await Read(reader, ct));
        var root = json.RootElement;
        RecordUsage(resolved.ConnectionName + " · " + resolved.DisplayLabel, root);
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

    async Task<AgentTurnResult> AgentOllamaAsync(ResolvedRequest resolved, string systemPrompt,
        List<AgentMessage> messages, CancellationToken ct)
    {
        var apiMessages = new List<object> { new { role = "system", content = systemPrompt } };
        foreach (var m in messages)
            apiMessages.Add(new { role = m.Role == "tool" ? "user" : m.Role, content = m.Content ?? "" });
        var body = new Dictionary<string, object>
        {
            ["model"] = resolved.WireModelId,
            ["stream"] = false,
            ["format"] = "json",
            ["messages"] = apiMessages
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, resolved.Endpoint + "/api/chat");
        if (resolved.ProtectedKey != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", protector.Unprotect(resolved.ProtectedKey));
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
        // Unified connection and catalog endpoints.
        app.MapGet("/api/v1/ai/connections", () =>
        {
            var list = AllConnections(probeBuiltInExecutables: true)
                .Select(c => ToConnectionDto(c, GetCachedOrPlaceholder(c)))
                .ToArray();
            return Results.Ok(list);
        });

        app.MapPost("/api/v1/ai/connections", (ConnectionUpsert body) => UpsertConnection(body));

        app.MapPatch("/api/v1/ai/connections/{id}", (string id, ConnectionPatch patch) =>
        {
            if (id.StartsWith("cli:", StringComparison.Ordinal))
                return Results.BadRequest(new { error = "Custom CLI adapters are read-only (configured in config/ai-cli.json)." });
            var existing = FindConnection(id);
            if (existing == null) return Results.NotFound();

            var nextEnabled = patch.Enabled ?? existing.Enabled;
            var nextDismissed = patch.Dismissed ?? existing.Dismissed;
            var nextName = string.IsNullOrWhiteSpace(patch.Name) ? existing.Name : patch.Name.Trim();
            if (nextName.Length > 100)
                return Results.BadRequest(new { error = "Connection name is too long." });

            if (IsBuiltInId(id))
            {
                EnsureBuiltInStored(id, nextEnabled, nextDismissed);
            }
            else
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                store.Exec("""
                    UPDATE ai_connections SET name=@1,enabled=@2,dismissed=@3,revision=revision+1,updated=@4 WHERE id=@0
                    """, id, nextName, nextEnabled ? 1 : 0, nextDismissed ? 1 : 0, now);
                InvalidateCatalog(id);
            }
            var updated = FindConnection(id)!;
            return Results.Ok(ToConnectionDto(updated, GetCachedOrPlaceholder(updated)));
        });

        app.MapDelete("/api/v1/ai/connections/{id}", (string id) =>
        {
            if (id.StartsWith("cli:", StringComparison.Ordinal))
                return Results.BadRequest(new { error = "Remove custom CLI adapters from config/ai-cli.json on the mail server." });
            if (IsBuiltInId(id))
            {
                EnsureBuiltInStored(id, enabled: false, dismissed: true);
                return Results.NoContent();
            }
            var deleted = store.Exec("DELETE FROM ai_connections WHERE id=@0", id);
            InvalidateCatalog(id);
            return deleted > 0 ? Results.NoContent() : Results.NotFound();
        });

        app.MapPost("/api/v1/ai/connections/{id}/refresh", async (string id, CancellationToken ct) =>
        {
            var conn = FindConnection(id);
            if (conn == null) return Results.NotFound();
            if (!conn.Enabled) return Results.BadRequest(new { error = $"{conn.Name} is disabled. Enable it before refreshing." });
            var cat = await RefreshConnectionAsync(conn, ct);
            return Results.Ok(new
            {
                connection = ToConnectionDto(conn, cat),
                entries = cat.Entries
            });
        });

        app.MapPost("/api/v1/ai/connections/{id}/test", async (string id, CancellationToken ct) =>
        {
            var conn = FindConnection(id);
            if (conn == null) return Results.NotFound();
            if (conn.ReadOnly && conn.Kind == "custom-cli")
                return Results.Ok(new { ok = true, status = "ready", message = "Custom CLI adapter configured (composer only). Model enumeration is unsupported." });
            if (conn.NeedsRepair)
                return Results.Ok(new { ok = false, status = "error", message = "Saved API key could not be decrypted. Edit connection to re-enter or clear it." });
            var probeConn = conn.Enabled ? conn : conn with { Enabled = true };
            var cat = await DiscoverAsync(probeConn, ct);
            if (conn.Enabled) catalogCache[conn.Id] = cat;
            var ok = cat.Status is "ready" or "detected" or "no_models";
            var msg = cat.StatusMessage ?? (cat.DiscoverySupported
                ? $"Connection reachable. Discovered {cat.Entries.Length} model(s). Discovery does not prove every model is callable."
                : "Connection configured. This provider does not support listing models.");
            return Results.Ok(new
            {
                ok,
                status = cat.Status,
                message = msg,
                modelCount = cat.Entries.Length,
                discoverySupported = cat.DiscoverySupported,
                connection = conn.Enabled ? ToConnectionDto(conn, cat) : ToConnectionDto(conn, GetCachedOrPlaceholder(conn))
            });
        });

        app.MapPost("/api/v1/ai/connections/{id}/models", (string id, ManualModelRequest req) =>
        {
            var conn = FindConnection(id);
            if (conn == null) return Results.NotFound();
            if (conn.ReadOnly || IsCli(conn.Kind))
                return Results.BadRequest(new { error = "Manual model IDs are only supported for HTTP API connections." });
            var modelId = req.ModelId?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(modelId) || modelId.Length > 200 || modelId.Any(char.IsControl))
                return Results.BadRequest(new { error = "Enter a valid model ID (1-200 characters, no control characters)." });

            var next = conn.ManualModels.Append(modelId).Distinct(StringComparer.Ordinal).Take(200).ToArray();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            store.Exec("UPDATE ai_connections SET manual_models=@1,updated=@2 WHERE id=@0",
                id, JsonSerializer.Serialize(next), now);

            if (catalogCache.TryGetValue(id, out var existing))
            {
                var updatedConn = conn with { ManualModels = next };
                catalogCache[id] = existing with
                {
                    Entries = MergeManualModels(updatedConn,
                        existing.Entries.Where(e => e.Source != "manual").ToArray(),
                        existing.Status, existing.DiscoverySupported)
                };
            }
            var finalConn = FindConnection(id)!;
            var finalCat = GetCachedOrPlaceholder(finalConn);
            return Results.Ok(new { connection = ToConnectionDto(finalConn, finalCat), entries = finalCat.Entries });
        });

        app.MapDelete("/api/v1/ai/connections/{id}/models/{modelId}", (string id, string modelId) =>
        {
            var conn = FindConnection(id);
            if (conn == null) return Results.NotFound();
            if (conn.ReadOnly || IsCli(conn.Kind)) return Results.BadRequest();
            var decoded = Uri.UnescapeDataString(modelId);
            var next = conn.ManualModels.Where(m => !m.Equals(decoded, StringComparison.Ordinal)).ToArray();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            store.Exec("UPDATE ai_connections SET manual_models=@1,updated=@2 WHERE id=@0",
                id, JsonSerializer.Serialize(next), now);
            if (catalogCache.TryGetValue(id, out var existing))
            {
                catalogCache[id] = existing with
                {
                    Entries = existing.Entries.Where(e => !(e.Source == "manual" && e.FamilyId.Equals(decoded, StringComparison.Ordinal))).ToArray()
                };
            }
            return Results.NoContent();
        });

        app.MapGet("/api/v1/ai/catalog", async (bool? refresh, CancellationToken ct) =>
            Results.Ok(await BuildCatalogResponseAsync(refresh == true, ct)));

        app.MapPost("/api/v1/ai/catalog/refresh", async (CancellationToken ct) =>
            Results.Ok(await BuildCatalogResponseAsync(refresh: true, ct)));

        // Legacy compatibility routes.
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
            SyncLegacyProfileToConnection(id, p, key);
            return Results.Ok(new { id });
        });
        app.MapDelete("/api/v1/ai/profiles/{id:guid}", (Guid id) =>
        {
            var idStr = id.ToString();
            var alias = Aliases().FirstOrDefault(a => a.ProfileId.Equals(idStr, StringComparison.OrdinalIgnoreCase));
            store.Exec("DELETE FROM ai_profiles WHERE id=@0", idStr);
            store.Exec("DELETE FROM ai_profile_aliases WHERE profile_id=@0", idStr);
            if (alias != null && !IsBuiltInId(alias.ConnectionId))
            {
                var remaining = Aliases().Any(a => a.ConnectionId == alias.ConnectionId);
                if (!remaining)
                {
                    store.Exec("DELETE FROM ai_connections WHERE id=@0", alias.ConnectionId);
                    InvalidateCatalog(alias.ConnectionId);
                }
            }
            return Results.NoContent();
        });

        app.MapPost("/api/v1/ai/edit", Edit);
        app.MapPost("/api/v1/ai/web", (AiAssist.WebQuery query, CancellationToken ct) =>
            AiAssist.Search(query, ct, store));
        app.MapPost("/api/v1/ai/profiles/{id:guid}/test", (Guid id, CancellationToken ct) =>
            Edit(JsonSerializer.SerializeToElement(new { instruction = "Return only the JSON object {\"subject\":\"Connection test\"}." }),
                ct, Prefix + id, null, null, null, null));
    }

    IResult UpsertConnection(ConnectionUpsert body)
    {
        var kind = body.Kind?.Trim().ToLowerInvariant() ?? "";
        if (kind is not ("codex" or "agy" or "claude" or "ollama" or "compatible" or "anthropic"))
            return Results.BadRequest(new { error = "Unsupported provider type." });

        var id = string.IsNullOrWhiteSpace(body.Id) ? null : body.Id.Trim();
        if (id != null && id.StartsWith("cli:", StringComparison.Ordinal))
            return Results.BadRequest(new { error = "Custom CLI adapters are read-only." });

        if (IsCli(kind))
        {
            if (!string.IsNullOrEmpty(body.Endpoint) || !string.IsNullOrEmpty(body.Key))
                return Results.BadRequest(new { error = "CLI providers do not accept endpoints or API keys." });
            var builtInId = kind switch { "codex" => BuiltInCodexId, "agy" => BuiltInAgyId, _ => BuiltInClaudeId };
            if (id != null && id != builtInId)
                return Results.BadRequest(new { error = "Built-in CLI provider ID mismatch." });
            var enabled = body.Enabled ?? true;
            var name = DefaultConnectionName(kind, "", body.Name);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            store.Exec("""
                INSERT INTO ai_connections(id,kind,name,endpoint,secret,enabled,dismissed,revision,manual_models,created,updated)
                VALUES(@0,@1,@2,'',NULL,@3,0,1,'[]',@4,@4)
                ON CONFLICT(id) DO UPDATE SET name=@2,enabled=@3,dismissed=0,revision=revision+1,updated=@4
                """, builtInId, kind, name, enabled ? 1 : 0, now);
            InvalidateCatalog(builtInId);
            var conn = FindConnection(builtInId)!;
            return Results.Ok(ToConnectionDto(conn, GetCachedOrPlaceholder(conn)));
        }

        // HTTP connection: ollama, compatible, anthropic.
        var endpoint = NormalizeEndpoint(body.Endpoint);
        if (!ValidEndpoint(endpoint))
            return Results.BadRequest(new { error = "Use HTTPS for remote endpoints or HTTP for localhost." });
        if (body.Key is { Length: > 4096 } || body.Key?.Any(char.IsControl) == true)
            return Results.BadRequest(new { error = "Check the API key value." });

        var displayName = DefaultConnectionName(kind, endpoint, body.Name);
        if (displayName.Length > 100)
            return Results.BadRequest(new { error = "Connection name must be 100 characters or fewer." });

        var existing = id != null ? FindConnection(id) : null;
        if (id != null && existing == null) return Results.NotFound();
        if (existing is { BuiltIn: true } or { ReadOnly: true })
            return Results.BadRequest(new { error = "Cannot change this connection's provider type." });

        var sameDestination = existing != null &&
            existing.Kind == kind &&
            NormalizeEndpoint(existing.Endpoint) == endpoint;

        var keyAction = body.KeyAction?.Trim().ToLowerInvariant();
        string? protectedKey;
        if (keyAction == "clear")
        {
            protectedKey = null;
        }
        else if (keyAction == "replace" || (!string.IsNullOrEmpty(body.Key)))
        {
            if (string.IsNullOrEmpty(body.Key))
                return Results.BadRequest(new { error = "Enter a replacement API key or choose Keep/Clear." });
            protectedKey = protector.Protect(body.Key);
        }
        else if (keyAction == "keep")
        {
            if (!sameDestination)
                return Results.BadRequest(new { error = "Changing provider or URL cannot keep the previous API key. Re-enter or clear it." });
            protectedKey = existing!.Secret;
        }
        else
        {
            // Implicit fallback: keep only if exact same kind & endpoint and key wasn't explicitly cleared.
            protectedKey = body.Key == "" ? null : sameDestination ? existing!.Secret : null;
        }

        var connId = existing?.Id ?? "conn-" + Guid.NewGuid().ToString("N");
        var enabledFlag = body.Enabled ?? existing?.Enabled ?? true;
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var manualJson = existing != null ? JsonSerializer.Serialize(existing.ManualModels) : "[]";

        store.Exec("""
            INSERT INTO ai_connections(id,kind,name,endpoint,secret,enabled,dismissed,revision,manual_models,created,updated)
            VALUES(@0,@1,@2,@3,@4,@5,0,1,@6,@7,@7)
            ON CONFLICT(id) DO UPDATE SET kind=@1,name=@2,endpoint=@3,secret=@4,enabled=@5,dismissed=0,revision=revision+1,updated=@7
            """, connId, kind, displayName, endpoint, protectedKey, enabledFlag ? 1 : 0, manualJson, timestamp);
        InvalidateCatalog(connId);
        var saved = FindConnection(connId)!;
        return Results.Ok(ToConnectionDto(saved, GetCachedOrPlaceholder(saved)));
    }

    void SyncLegacyProfileToConnection(Guid id, Profile p, string? protectedKey)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var idStr = id.ToString();
        string connId;
        string familyId = p.Model;
        string? effort = null;

        if (IsCli(p.Kind))
        {
            connId = p.Kind switch { "codex" => BuiltInCodexId, "agy" => BuiltInAgyId, _ => BuiltInClaudeId };
            if (p.Kind == "agy") (familyId, effort) = ParseAgyVariant(p.Model);
            store.Exec("""
                INSERT OR IGNORE INTO ai_connections(id,kind,name,endpoint,secret,enabled,dismissed,revision,manual_models,created,updated)
                VALUES(@0,@1,@2,'',NULL,1,0,1,'[]',@3,@3)
                """, connId, p.Kind, DefaultConnectionName(p.Kind, ""), now);
        }
        else
        {
            connId = "conn-" + id.ToString("N");
            var normalized = NormalizeEndpoint(p.Endpoint);
            var modelsJson = JsonSerializer.Serialize(new[] { p.Model });
            store.Exec("""
                INSERT INTO ai_connections(id,kind,name,endpoint,secret,enabled,dismissed,revision,manual_models,created,updated)
                VALUES(@0,@1,@2,@3,@4,1,0,1,@5,@6,@6)
                ON CONFLICT(id) DO UPDATE SET kind=@1,name=@2,endpoint=@3,secret=@4,manual_models=@5,revision=revision+1,updated=@6
                """, connId, p.Kind, p.Name, normalized, protectedKey, modelsJson, now);
            InvalidateCatalog(connId);
        }

        store.Exec("""
            INSERT INTO ai_profile_aliases(profile_id,connection_id,family_id,effort,raw_model,legacy_name)
            VALUES(@0,@1,@2,@3,@4,@5)
            ON CONFLICT(profile_id) DO UPDATE SET connection_id=@1,family_id=@2,effort=@3,raw_model=@4,legacy_name=@5
            """, idStr, connId, familyId, effort, p.Model, p.Name);
    }

    async Task<IResult> Edit(JsonElement input, CancellationToken aborted,
        string? model, string? effort, string? connectionId, string? familyId, long? connectionRevision)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("instruction", out var instruction) ||
            instruction.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(instruction.GetString()) ||
            input.GetRawText().Length > 200_000)
            return Results.BadRequest(new { error = "Enter an instruction and keep the draft under the size limit." });

        var (resolved, error) = ResolveSelection(connectionId, familyId, effort, model, "composer", connectionRevision);
        if (resolved == null)
            return Results.BadRequest(new { error });

        if (resolved.Kind == "codex")
            return await AiAssist.Edit(input, aborted,
                string.IsNullOrEmpty(resolved.WireModelId) ? null : resolved.WireModelId,
                resolved.ActualEffort ?? "low",
                store);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var prompt = AiAssist.Prompt + "\n" + input.GetRawText();
            var output = resolved.CustomCommand != null
                ? await Run(resolved.CustomCommand, prompt, timeout.Token)
                : IsCli(resolved.Kind)
                    ? await RunProvider(resolved.Kind, resolved.WireModelId, resolved.ConnectionName, prompt, timeout.Token)
                    : await Chat(resolved, input, timeout.Token);
            var edit = JsonSerializer.Deserialize<JsonElement>(output);
            if (edit.ValueKind != JsonValueKind.Object) throw new JsonException();
            return Results.Ok(new { edit });
        }
        catch (OperationCanceledException) { return Failure("AI request cancelled or timed out."); }
        catch (Exception ex) when (IsCli(resolved.Kind) && CliFailure(ex))
        { return Failure(CliHelp(resolved.Kind)); }
        catch (JsonException) { return Failure("The provider did not return a JSON edit."); }
        catch (HttpRequestException ex) when ((int?)ex.StatusCode is 401 or 403)
        { return Failure("The provider rejected authentication. Check the API key and permissions."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or
            System.ComponentModel.Win32Exception or CryptographicException)
        { return Failure("The provider request failed. Check its endpoint, model, or CLI configuration."); }
    }

    static IResult Failure(string error) => Results.Json(new { error }, statusCode: 502);

    async Task<string> Anthropic(ResolvedRequest resolved, string system, List<AgentMessage> messages, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, resolved.Endpoint + "/messages");
        request.Headers.Add("anthropic-version", "2023-06-01");
        if (resolved.ProtectedKey != null)
            request.Headers.Add("x-api-key", protector.Unprotect(resolved.ProtectedKey));
        request.Content = JsonContent.Create(new
        {
            model = resolved.WireModelId, max_tokens = 8192, system,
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

    async Task<string> Chat(ResolvedRequest resolved, JsonElement input, CancellationToken ct)
    {
        if (resolved.Kind == "anthropic")
            return await Anthropic(resolved, AiAssist.Prompt, [new("user", input.GetRawText())], ct);
        var ollama = resolved.Kind == "ollama";
        using var request = new HttpRequestMessage(HttpMethod.Post, resolved.Endpoint +
            (ollama ? "/api/chat" : "/chat/completions"));
        if (resolved.ProtectedKey != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", protector.Unprotect(resolved.ProtectedKey));
        var body = new Dictionary<string, object>
        {
            ["model"] = resolved.WireModelId, ["stream"] = false,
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

    internal record StructuredResult(
        string? Text,
        AiAssist.Usage? Usage,
        string? Error,
        bool Transient = false,
        int? RetryAfterSeconds = null);

    // Narrow single-turn structured JSON completion for automation: no tools, no agent loop.
    internal async Task<StructuredResult> CompleteStructuredAsync(
        ResolvedRequest resolved, string systemPrompt, string userPrompt, CancellationToken ct)
    {
        if (resolved.Kind is not ("compatible" or "ollama" or "anthropic" or "codex" or "agy" or "claude"))
            return new(null, null, "This provider is unavailable for unattended automation.");
        if (!VerifyRevisionUnchanged(resolved, out var revError))
            return new(null, null, revError);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(AutomationConstants.InferenceTimeoutSeconds));
        try
        {
            if (resolved.Kind is "agy" or "claude")
            {
                try
                {
                    var output = await RunProvider(resolved.Kind, resolved.WireModelId, resolved.ConnectionName,
                        systemPrompt + "\nReturn only the requested JSON.\n" + userPrompt, timeout.Token);
                    return new(output, null, null);
                }
                catch (Exception ex) when (CliFailure(ex)) { return new(null, null, CliHelp(resolved.Kind)); }
            }
            if (resolved.Kind == "codex")
            {
                var (reply, cliUsage, error) = await AiAssist.RunAgentAsync(
                    systemPrompt + "\nReturn the requested JSON as a serialized string in payload, with action set to result.",
                    userPrompt, ["result"], timeout.Token, resolved.WireModelId,
                    resolved.ActualEffort ?? "low", store, automation: true);
                ct.ThrowIfCancellationRequested();
                if (reply == null)
                    return new(null, cliUsage, timeout.IsCancellationRequested ? "Codex timed out." : error,
                        Transient: timeout.IsCancellationRequested);
                using var envelope = JsonDocument.Parse(reply);
                if (envelope.RootElement.ValueKind != JsonValueKind.Object ||
                    !envelope.RootElement.TryGetProperty("action", out var action) ||
                    action.ValueKind != JsonValueKind.String || action.GetString() != "result" ||
                    !envelope.RootElement.TryGetProperty("payload", out var payload) ||
                    payload.ValueKind != JsonValueKind.String)
                    return new(null, cliUsage, "Codex returned an invalid result.");
                return new(payload.GetString(), cliUsage, null);
            }

            var isOllama = resolved.Kind == "ollama";
            var isAnthropic = resolved.Kind == "anthropic";
            var url = resolved.Endpoint + (isOllama ? "/api/chat" : isAnthropic ? "/messages" : "/chat/completions");
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (isAnthropic)
            {
                request.Headers.Add("anthropic-version", "2023-06-01");
                if (resolved.ProtectedKey != null)
                    request.Headers.Add("x-api-key", protector.Unprotect(resolved.ProtectedKey));
                request.Content = JsonContent.Create(new
                {
                    model = resolved.WireModelId,
                    max_tokens = 4096,
                    system = systemPrompt,
                    messages = new[] { new { role = "user", content = userPrompt } }
                });
            }
            else
            {
                if (resolved.ProtectedKey != null)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", protector.Unprotect(resolved.ProtectedKey));
                var body = new Dictionary<string, object>
                {
                    ["model"] = resolved.WireModelId,
                    ["stream"] = false,
                    ["messages"] = new[]
                    {
                        new { role = "system", content = systemPrompt },
                        new { role = "user", content = userPrompt }
                    }
                };
                if (isOllama) body["format"] = "json";
                else body["response_format"] = new { type = "json_object" };
                request.Content = JsonContent.Create(body);
            }

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                if (status is 401 or 403)
                    return new(null, null, "The provider rejected authentication. Check the API key and permissions.", Transient: false);
                if (status == 429)
                {
                    int? retryAfter = null;
                    if (response.Headers.RetryAfter?.Delta is { } d) retryAfter = (int)Math.Ceiling(d.TotalSeconds);
                    else if (response.Headers.RetryAfter?.Date is { } dt) retryAfter = Math.Max(1, (int)Math.Ceiling((dt - DateTimeOffset.UtcNow).TotalSeconds));
                    return new(null, null, "Provider rate limit reached.", Transient: true, RetryAfterSeconds: retryAfter);
                }
                if (status >= 500 || status == 408)
                    return new(null, null, $"Provider temporarily unavailable (HTTP {status}).", Transient: true);
                return new(null, null, $"Provider rejected the request (HTTP {status}).", Transient: false);
            }

            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
            using var json = JsonDocument.Parse(await Read(reader, timeout.Token));
            var root = json.RootElement;
            RecordUsage(resolved.ConnectionName + " · " + resolved.DisplayLabel, root);
            var usage = ParseUsage(root);
            string? text;
            if (isAnthropic)
            {
                if (!root.TryGetProperty("content", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
                    return new(null, usage, "Provider returned malformed JSON.", Transient: false);
                text = string.Concat(blocks.EnumerateArray()
                    .Where(b => b.TryGetProperty("text", out _))
                    .Select(b => b.GetProperty("text").GetString()));
            }
            else if (isOllama)
            {
                if (!root.TryGetProperty("message", out var msg) || !msg.TryGetProperty("content", out var c) || c.ValueKind != JsonValueKind.String)
                    return new(null, usage, "Provider returned malformed JSON.", Transient: false);
                text = c.GetString();
            }
            else
            {
                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 ||
                    !choices[0].TryGetProperty("message", out var msg) ||
                    !msg.TryGetProperty("content", out var c) || c.ValueKind != JsonValueKind.String)
                    return new(null, usage, "Provider returned malformed JSON.", Transient: false);
                if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array && tcs.GetArrayLength() > 0)
                    return new(null, usage, "Model attempted to invoke tools during structured automation.", Transient: false);
                text = c.GetString();
            }
            if (string.IsNullOrWhiteSpace(text))
                return new(null, usage, "Provider returned an empty response.", Transient: false);
            return new(Unfence(text.Trim()), usage, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new(null, null, "AI provider timed out.", Transient: true);
        }
        catch (HttpRequestException)
        {
            return new(null, null, "Could not reach the AI provider.", Transient: true);
        }
        catch (IOException)
        {
            return new(null, null, "AI provider response was incomplete or too large.", Transient: true);
        }
        catch (JsonException)
        {
            return new(null, null, "AI provider returned invalid JSON.", Transient: false);
        }
        catch (CryptographicException)
        {
            return new(null, null, "Saved API key could not be decrypted. Edit the provider in Settings.", Transient: false);
        }
    }

    static Task<string> Read(TextReader reader, CancellationToken ct) => ReadBoundedAsync(reader, OutputLimit, ct);
}
