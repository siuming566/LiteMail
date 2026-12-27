using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;

sealed partial class AiProviders
{
    const int DiscoveryByteLimit = 2_000_000;
    const int DiscoveryMaxPages = 5;
    const int DiscoveryMaxEntries = 1000;
    static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(15);

    static readonly string[] EffortOrder = ["minimal", "low", "medium", "high", "xhigh"];
    static readonly string[] NonChatPrefixes = [
        "text-embedding-", "embedding-", "whisper-", "tts-", "dall-e-",
        "omni-moderation-", "text-moderation-", "babbage-", "davinci-", "gpt-image-"
    ];

    static readonly Regex TrailingEffortLabel = new(
        @"\s*\((?:extra\s+high|xhigh|high|medium|low)\)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal record ConnectionRecord(
        string Id,
        string Kind,
        string Name,
        string Endpoint,
        string? Secret,
        bool Enabled,
        bool Dismissed,
        long Revision,
        string[] ManualModels,
        bool BuiltIn = false,
        bool ReadOnly = false,
        bool NeedsRepair = false);

    internal record CatalogEntry(
        string ConnectionId,
        string FamilyId,
        string DisplayName,
        string[] SearchAliases,
        string[] Efforts,
        Dictionary<string, string> EffortWireIds,
        string DefaultWireId,
        bool ChatEligible,
        bool ComposerEligible,
        string Availability,
        string Source,
        bool IsAlias = false,
        string? Note = null,
        bool AutomationEligible = false,
        string? AutomationNote = null);

    internal record ConnectionCatalog(
        string ConnectionId,
        long Revision,
        string Status,
        string? StatusMessage,
        CatalogEntry[] Entries,
        long? RefreshedAt,
        bool Stale,
        bool DiscoverySupported);

    internal record ResolvedRequest(
        string ConnectionId,
        long ConnectionRevision,
        string Kind,
        string Endpoint,
        string? ProtectedKey,
        string ConnectionName,
        string DisplayLabel,
        string WireModelId,
        string? ActualEffort,
        bool UsesActionProtocol,
        Command? CustomCommand);

    internal record LegacyAlias(
        string ProfileId,
        string ConnectionId,
        string FamilyId,
        string? Effort,
        string RawModel,
        string LegacyName);

    internal record ConnectionUpsert(
        string? Id,
        string Kind,
        string? Name,
        string? Endpoint,
        string? Key,
        string? KeyAction,
        bool? Enabled);

    internal record ConnectionPatch(bool? Enabled, string? Name, bool? Dismissed);
    internal record ManualModelRequest(string ModelId);

    readonly ConcurrentDictionary<string, ConnectionCatalog> catalogCache = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, Lazy<Task<ConnectionCatalog>>> inflightRefreshes = new(StringComparer.Ordinal);

    List<ConnectionRecord> StoredConnections() => store.Query(
        "SELECT id,kind,name,endpoint,secret,enabled,dismissed,revision,manual_models FROM ai_connections ORDER BY created, name",
        r =>
        {
            var id = r.GetString(0);
            var kind = r.GetString(1);
            var secret = r.IsDBNull(4) ? null : r.GetString(4);
            var needsRepair = false;
            if (secret != null)
            {
                try { _ = protector.Unprotect(secret); }
                catch (CryptographicException) { needsRepair = true; }
            }
            string[] manual;
            try { manual = JsonSerializer.Deserialize<string[]>(r.GetString(8)) ?? []; }
            catch (JsonException) { manual = []; }
            var builtIn = id is BuiltInCodexId or BuiltInAgyId or BuiltInClaudeId;
            return new ConnectionRecord(
                id, kind, r.GetString(2), r.GetString(3), secret,
                r.GetBoolean(5), r.GetBoolean(6), r.GetInt64(7),
                manual.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.Ordinal).ToArray(),
                BuiltIn: builtIn, ReadOnly: false, NeedsRepair: needsRepair);
        });

    List<LegacyAlias> Aliases() => store.Query(
        "SELECT profile_id,connection_id,family_id,effort,raw_model,legacy_name FROM ai_profile_aliases",
        r => new LegacyAlias(
            r.GetString(0), r.GetString(1), r.GetString(2),
            r.IsDBNull(3) ? null : r.GetString(3),
            r.GetString(4), r.GetString(5)));

    internal List<ConnectionRecord> AllConnections(bool probeBuiltInExecutables = false)
    {
        var stored = StoredConnections();
        var byId = stored.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var list = new List<ConnectionRecord>(stored);

        void AddBuiltInIfMissing(string id, string kind, string name, bool defaultEnabled)
        {
            if (byId.ContainsKey(id)) return;
            if (probeBuiltInExecutables && Executable(kind) == null) return;
            list.Add(new ConnectionRecord(id, kind, name, "", null, defaultEnabled, false, 1, [], BuiltIn: true));
        }

        // Codex CLI stays enabled by default unless the user explicitly disables or dismisses it.
        AddBuiltInIfMissing(BuiltInCodexId, "codex", "Codex CLI", defaultEnabled: true);
        if (probeBuiltInExecutables)
        {
            AddBuiltInIfMissing(BuiltInAgyId, "agy", "Antigravity CLI", defaultEnabled: false);
            AddBuiltInIfMissing(BuiltInClaudeId, "claude", "Claude Code CLI", defaultEnabled: false);
        }

        foreach (var cmd in Commands())
        {
            list.Add(new ConnectionRecord(
                "cli:" + cmd.Id, "custom-cli", cmd.Name, "", null,
                Enabled: true, Dismissed: false, Revision: 1, ManualModels: [cmd.Name],
                BuiltIn: false, ReadOnly: true));
        }
        return list;
    }

    ConnectionRecord? FindConnection(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (id.StartsWith("cli:", StringComparison.Ordinal) && Guid.TryParse(id[4..], out var cmdGuid))
        {
            var cmd = Commands().FirstOrDefault(c => c.Id == cmdGuid);
            return cmd == null ? null : new ConnectionRecord(
                "cli:" + cmd.Id, "custom-cli", cmd.Name, "", null,
                Enabled: true, Dismissed: false, Revision: 1, ManualModels: [cmd.Name],
                BuiltIn: false, ReadOnly: true);
        }
        var stored = StoredConnections().FirstOrDefault(c => c.Id == id);
        if (stored != null) return stored;
        return id switch
        {
            BuiltInCodexId => new ConnectionRecord(BuiltInCodexId, "codex", "Codex CLI", "", null, true, false, 1, [], BuiltIn: true),
            BuiltInAgyId => new ConnectionRecord(BuiltInAgyId, "agy", "Antigravity CLI", "", null, false, false, 1, [], BuiltIn: true),
            BuiltInClaudeId => new ConnectionRecord(BuiltInClaudeId, "claude", "Claude Code CLI", "", null, false, false, 1, [], BuiltIn: true),
            _ => null
        };
    }

    static bool IsBuiltInId(string id) => id is BuiltInCodexId or BuiltInAgyId or BuiltInClaudeId;

    static string BuiltInKind(string id) => id switch
    {
        BuiltInCodexId => "codex",
        BuiltInAgyId => "agy",
        BuiltInClaudeId => "claude",
        _ => ""
    };

    void EnsureBuiltInStored(string id, bool enabled, bool dismissed = false)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var kind = BuiltInKind(id);
        var name = DefaultConnectionName(kind, "");
        store.Exec("""
            INSERT INTO ai_connections(id,kind,name,endpoint,secret,enabled,dismissed,revision,manual_models,created,updated)
            VALUES(@0,@1,@2,'',NULL,@3,@4,1,'[]',@5,@5)
            ON CONFLICT(id) DO UPDATE SET enabled=@3,dismissed=@4,revision=revision+1,updated=@5
            """, id, kind, name, enabled ? 1 : 0, dismissed ? 1 : 0, now);
        InvalidateCatalog(id);
    }

    void InvalidateCatalog(string connectionId) => catalogCache.TryRemove(connectionId, out _);

    static CatalogEntry[] MergeManualModels(ConnectionRecord conn, CatalogEntry[] discovered, string status, bool discoverySupported)
    {
        if (conn.ManualModels.Length == 0) return discovered;
        var existing = new HashSet<string>(discovered.Select(e => e.FamilyId), StringComparer.OrdinalIgnoreCase);
        foreach (var entry in discovered)
            foreach (var alias in entry.SearchAliases)
                existing.Add(alias);

        var merged = new List<CatalogEntry>(discovered);
        var availability = discoverySupported && status == "ready" ? "unlisted" : "unknown";
        foreach (var raw in conn.ManualModels)
        {
            if (existing.Contains(raw)) continue;
            merged.Add(new CatalogEntry(
                ConnectionId: conn.Id,
                FamilyId: raw,
                DisplayName: raw,
                SearchAliases: [raw],
                Efforts: [],
                EffortWireIds: new Dictionary<string, string>(StringComparer.Ordinal) { [""] = raw },
                DefaultWireId: raw,
                ChatEligible: conn.Kind != "custom-cli",
                ComposerEligible: true,
                Availability: availability,
                Source: "manual",
                Note: availability == "unlisted"
                    ? "Manually added model ID (not listed by provider refresh)."
                    : "Manually added model ID (availability unverified).",
                AutomationEligible: conn.Kind is "compatible" or "anthropic" or "ollama",
                AutomationNote: conn.Kind is "compatible" or "anthropic" or "ollama"
                    ? null : "CLI providers are unavailable for unattended automation."));
        }
        return merged.ToArray();
    }

    static bool IsLikelyNonChatModel(string id)
    {
        var lower = id.ToLowerInvariant();
        return NonChatPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal));
    }

    internal static CatalogEntry[] GroupAgyModels(string connectionId, IEnumerable<(string Id, string Name)> items)
    {
        var order = new List<string>();
        var groups = new Dictionary<string, (string DisplayName, Dictionary<string, string> WireIds, List<string> Aliases, bool HasSuffix)>(StringComparer.Ordinal);
        var ungrouped = new List<(string Id, string Name)>();

        foreach (var (id, rawName) in items)
        {
            if (!ValidCliModel(id)) continue;
            var (family, effort) = ParseAgyVariant(id);
            if (effort == null)
            {
                ungrouped.Add((id, rawName));
                continue;
            }
            var cleanName = TrailingEffortLabel.Replace(rawName, "").Trim();
            if (string.IsNullOrWhiteSpace(cleanName)) cleanName = rawName.Trim();
            if (!groups.TryGetValue(family, out var group))
            {
                order.Add(family);
                group = (cleanName, new Dictionary<string, string>(StringComparer.Ordinal), new List<string>(), true);
                groups[family] = group;
            }
            group.WireIds[effort] = id;
            if (!group.Aliases.Contains(id, StringComparer.OrdinalIgnoreCase))
                group.Aliases.Add(id);
        }

        // Preserve any bare ID whose name matches a grouped family as its own row if uncertain,
        // unless no suffix conflict exists.
        var entries = new List<CatalogEntry>();
        foreach (var family in order)
        {
            var g = groups[family];
            var efforts = EffortOrder.Where(e => g.WireIds.ContainsKey(e)).ToArray();
            var defaultWire = g.WireIds.TryGetValue("medium", out var med) ? med
                : g.WireIds.TryGetValue("low", out var low) ? low
                : g.WireIds[efforts[0]];
            var aliases = new List<string>(g.Aliases) { family, g.DisplayName };
            entries.Add(new CatalogEntry(
                ConnectionId: connectionId,
                FamilyId: family,
                DisplayName: g.DisplayName,
                SearchAliases: aliases.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Efforts: efforts,
                EffortWireIds: g.WireIds,
                DefaultWireId: defaultWire,
                ChatEligible: true,
                ComposerEligible: true,
                Availability: "available",
                Source: "discovered",
                AutomationEligible: false,
                AutomationNote: "CLI providers are unavailable for unattended automation."));
        }

        foreach (var (id, rawName) in ungrouped)
        {
            entries.Add(new CatalogEntry(
                ConnectionId: connectionId,
                FamilyId: id,
                DisplayName: string.IsNullOrWhiteSpace(rawName) ? id : rawName.Trim(),
                SearchAliases: [id, rawName.Trim()],
                Efforts: [],
                EffortWireIds: new Dictionary<string, string>(StringComparer.Ordinal) { [""] = id },
                DefaultWireId: id,
                ChatEligible: true,
                ComposerEligible: true,
                Availability: "available",
                Source: "discovered",
                AutomationEligible: false,
                AutomationNote: "CLI providers are unavailable for unattended automation."));
        }
        return entries.ToArray();
    }

    ConnectionCatalog GetCachedOrPlaceholder(ConnectionRecord conn)
    {
        if (conn.ReadOnly && conn.Kind == "custom-cli")
        {
            var entry = new CatalogEntry(
                conn.Id, "default", conn.Name, [conn.Name, "local cli"], [],
                new Dictionary<string, string>(StringComparer.Ordinal) { [""] = "default" },
                "default", ChatEligible: false, ComposerEligible: true,
                Availability: "available", Source: "config",
                Note: "Local CLI adapters may expose host tools outside LiteMail's guardrails and are composer-only.",
                AutomationEligible: false,
                AutomationNote: "CLI providers are unavailable for unattended automation.");
            return new ConnectionCatalog(conn.Id, conn.Revision, "ready", "Composer only", [entry], null, false, false);
        }

        if (conn.NeedsRepair)
        {
            return new ConnectionCatalog(conn.Id, conn.Revision, "error",
                "Saved API key could not be decrypted. Edit connection to re-enter or clear it.",
                MergeManualModels(conn, [], "error", false), null, true, false);
        }

        if (!conn.Enabled)
        {
            var cachedDisabled = catalogCache.TryGetValue(conn.Id, out var prevD) && prevD.Revision == conn.Revision
                ? prevD.Entries : MergeManualModels(conn, [], "disabled", false);
            return new ConnectionCatalog(conn.Id, conn.Revision, "disabled",
                conn.BuiltIn ? "Detected on server (disabled)" : "Disabled",
                cachedDisabled, prevD?.RefreshedAt, prevD != null, true);
        }

        if (catalogCache.TryGetValue(conn.Id, out var cached) && cached.Revision == conn.Revision)
            return cached;

        // Read Codex models_cache.json passively when catalog is requested (local file, zero process spawn).
        if (conn.Kind == "codex")
        {
            var codex = BuildCodexCatalog(conn);
            catalogCache[conn.Id] = codex;
            return codex;
        }

        var manual = MergeManualModels(conn, [], "unknown", conn.Kind != "claude");
        return new ConnectionCatalog(conn.Id, conn.Revision,
            conn.Kind == "claude" ? "detected" : manual.Length > 0 ? "unknown" : "not_refreshed",
            manual.Length > 0 ? "Using saved model IDs (not refreshed yet)." : "Refresh models to discover available models.",
            manual, null, manual.Length > 0, conn.Kind != "claude");
    }

    static ConnectionCatalog BuildCodexCatalog(ConnectionRecord conn)
    {
        var exe = Executable("codex");
        var cachedModels = AiAssist.Models();
        var entries = cachedModels.Select(m => new CatalogEntry(
            ConnectionId: conn.Id,
            FamilyId: m.Id,
            DisplayName: m.Name,
            SearchAliases: [m.Id, m.Name],
            Efforts: m.Efforts,
            EffortWireIds: m.Efforts.ToDictionary(e => e, _ => m.Id, StringComparer.Ordinal),
            DefaultWireId: m.Id,
            ChatEligible: true,
            ComposerEligible: true,
            Availability: "available",
            Source: "discovered",
            AutomationEligible: exe != null)).ToArray();

        if (exe == null && entries.Length == 0)
            return new ConnectionCatalog(conn.Id, conn.Revision, "offline",
                "Codex CLI not found. Install and sign in with codex login on the mail server.",
                [], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), false, true);
        if (entries.Length == 0)
            return new ConnectionCatalog(conn.Id, conn.Revision, "detected",
                "Codex CLI detected. Sign in with codex login to populate the model cache.",
                [], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), false, true);
        return new ConnectionCatalog(conn.Id, conn.Revision, "ready",
            exe == null ? "Using cached Codex model list (CLI executable not found)." : null,
            entries, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), exe == null, true);
    }

    Task<ConnectionCatalog> RefreshConnectionAsync(ConnectionRecord conn, CancellationToken ct)
    {
        if (!conn.Enabled || conn.ReadOnly || conn.NeedsRepair)
            return Task.FromResult(GetCachedOrPlaceholder(conn));

        var inflightKey = $"{conn.Id}@{conn.Revision}";
        return inflightRefreshes.GetOrAdd(inflightKey, _ => new Lazy<Task<ConnectionCatalog>>(async () =>
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(DiscoveryTimeout);
                var fresh = await DiscoverAsync(conn, limit.Token);
                // Discard stale result if connection was edited/disabled/deleted during discovery.
                var current = FindConnection(conn.Id);
                if (current == null || current.Revision != conn.Revision || !current.Enabled)
                    return GetCachedOrPlaceholder(current ?? conn);
                catalogCache[conn.Id] = fresh;
                return fresh;
            }
            finally
            {
                inflightRefreshes.TryRemove(inflightKey, out Lazy<Task<ConnectionCatalog>>? _);
            }
        })).Value;
    }

    async Task<ConnectionCatalog> DiscoverAsync(ConnectionRecord conn, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var prev = catalogCache.TryGetValue(conn.Id, out var c) && c.Revision == conn.Revision ? c : null;

        ConnectionCatalog PreserveOnError(string status, string message, bool discoverySupported = true)
        {
            var prior = prev?.Entries.Where(e => e.Source == "discovered").ToArray() ?? [];
            var entries = MergeManualModels(conn, prior, status, discoverySupported);
            return new ConnectionCatalog(conn.Id, conn.Revision, status, message, entries,
                prev?.RefreshedAt, prev != null || prior.Length > 0, discoverySupported);
        }

        if (conn.Kind == "codex") return BuildCodexCatalog(conn);

        if (conn.Kind == "claude")
        {
            var exe = Executable("claude");
            if (exe == null)
                return PreserveOnError("offline", "Claude Code CLI not found on the mail server.");
            var aliases = new (string Id, string Name)[] { ("sonnet", "Sonnet"), ("opus", "Opus"), ("haiku", "Haiku") };
            var entries = aliases.Select(a => new CatalogEntry(
                ConnectionId: conn.Id,
                FamilyId: a.Id,
                DisplayName: a.Name,
                SearchAliases: [a.Id, a.Name, "claude", "claude code"],
                Efforts: [],
                EffortWireIds: new Dictionary<string, string>(StringComparer.Ordinal) { [""] = a.Id },
                DefaultWireId: a.Id,
                ChatEligible: true,
                ComposerEligible: true,
                Availability: "unknown",
                Source: "alias",
                IsAlias: true,
                Note: "Claude Code alias; entitlement depends on the server's CLI login.")).ToArray();
            return new ConnectionCatalog(conn.Id, conn.Revision, "detected",
                "Claude Code CLI detected. Sign-in and alias availability are not verified until used.",
                MergeManualModels(conn, entries, "detected", false), now, false, false);
        }

        if (conn.Kind == "agy")
        {
            var exe = Executable("agy");
            if (exe == null)
                return PreserveOnError("offline", "Antigravity CLI (agy) not found on the mail server.");
            try
            {
                var output = await Run(new(Guid.Empty, "agy", exe, ["models"]), "", ct);
                var items = new List<(string Id, string Name)>();
                foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (items.Count >= DiscoveryMaxEntries) break;
                    var parts = line.Split('\t', 2);
                    if (parts.Length == 2 && ValidCliModel(parts[0]))
                        items.Add((parts[0], parts[1].Trim()));
                }
                var entries = GroupAgyModels(conn.Id, items);
                if (entries.Length == 0)
                    return new ConnectionCatalog(conn.Id, conn.Revision, "no_models",
                        "No models returned by AGY. Run agy login on the mail server, then refresh.",
                        MergeManualModels(conn, [], "no_models", true), now, false, true);
                return new ConnectionCatalog(conn.Id, conn.Revision, "ready", null,
                    MergeManualModels(conn, entries, "ready", true), now, false, true);
            }
            catch (OperationCanceledException)
            {
                return PreserveOnError("offline", "AGY model discovery timed out.");
            }
            catch (Exception ex) when (CliFailure(ex))
            {
                return PreserveOnError("error", "Could not read AGY models. Check that agy is installed and signed in on the mail server.");
            }
        }

        // HTTP discovery (Ollama, OpenAI-compatible, Anthropic).
        try
        {
            return conn.Kind switch
            {
                "ollama" => await DiscoverOllamaAsync(conn, now, ct),
                "anthropic" => await DiscoverAnthropicAsync(conn, now, ct),
                "compatible" => await DiscoverOpenAiAsync(conn, now, ct),
                _ => PreserveOnError("error", "Unsupported provider kind.", false)
            };
        }
        catch (HttpRequestException ex) when ((int?)ex.StatusCode is 401 or 403)
        {
            return PreserveOnError("auth_required", "Authentication rejected. Check the API key and permissions.");
        }
        catch (HttpRequestException ex) when ((int?)ex.StatusCode is 404 or 405 or 501)
        {
            return PreserveOnError("unsupported",
                "This endpoint does not expose a model list. Add model IDs from the picker.",
                discoverySupported: false);
        }
        catch (HttpRequestException ex) when ((int?)ex.StatusCode is >= 300 and < 400)
        {
            return PreserveOnError("error", "Endpoint redirected the discovery request. Use the final API base URL.");
        }
        catch (OperationCanceledException)
        {
            return PreserveOnError("offline", "Connection timed out while loading models.");
        }
        catch (CryptographicException)
        {
            return PreserveOnError("error", "Saved API key could not be decrypted. Edit connection to re-enter it.");
        }
        catch (JsonException)
        {
            return PreserveOnError("error", "Provider returned an unexpected model list format.");
        }
        catch (IOException)
        {
            return PreserveOnError("error", "Model list response was unreadable or too large.");
        }
        catch (HttpRequestException)
        {
            return PreserveOnError("offline", "Could not reach the provider endpoint.");
        }
    }

    async Task<JsonDocument> GetDiscoveryJsonAsync(string url, ConnectionRecord conn, bool anthropic, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (anthropic)
        {
            request.Headers.Add("anthropic-version", "2023-06-01");
            if (conn.Secret != null) request.Headers.Add("x-api-key", protector.Unprotect(conn.Secret));
        }
        else if (conn.Secret != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", protector.Unprotect(conn.Secret));
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}", null, response.StatusCode);

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
        var text = await ReadBoundedAsync(reader, DiscoveryByteLimit, ct);
        return JsonDocument.Parse(text);
    }

    async Task<ConnectionCatalog> DiscoverOllamaAsync(ConnectionRecord conn, long now, CancellationToken ct)
    {
        using var doc = await GetDiscoveryJsonAsync(conn.Endpoint + "/api/tags", conn, anthropic: false, ct);
        var root = doc.RootElement;
        if (!root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            throw new JsonException("Missing models array");

        var entries = new List<CatalogEntry>();
        foreach (var item in models.EnumerateArray())
        {
            if (entries.Count >= DiscoveryMaxEntries) break;
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()?.Trim()
                : item.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(id) || id.Length > 200) continue;
            entries.Add(new CatalogEntry(
                ConnectionId: conn.Id,
                FamilyId: id,
                DisplayName: id,
                SearchAliases: [id, conn.Name],
                Efforts: [],
                EffortWireIds: new Dictionary<string, string>(StringComparer.Ordinal) { [""] = id },
                DefaultWireId: id,
                ChatEligible: true,
                ComposerEligible: true,
                Availability: "available",
                Source: "discovered",
                AutomationEligible: true));
        }

        var distinct = entries.DistinctBy(e => e.FamilyId, StringComparer.Ordinal).ToArray();
        var merged = MergeManualModels(conn, distinct, distinct.Length == 0 ? "no_models" : "ready", true);
        return new ConnectionCatalog(conn.Id, conn.Revision,
            distinct.Length == 0 ? "no_models" : "ready",
            distinct.Length == 0 ? "No models installed on this Ollama server." : null,
            merged, now, false, true);
    }

    async Task<ConnectionCatalog> DiscoverAnthropicAsync(ConnectionRecord conn, long now, CancellationToken ct)
    {
        var entries = new List<CatalogEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? afterId = null;
        var truncated = false;

        for (int page = 0; page < DiscoveryMaxPages; page++)
        {
            var url = conn.Endpoint + "/models?limit=100" +
                (string.IsNullOrEmpty(afterId) ? "" : "&after_id=" + Uri.EscapeDataString(afterId));
            using var doc = await GetDiscoveryJsonAsync(url, conn, anthropic: true, ct);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new JsonException("Missing data array");

            foreach (var item in data.EnumerateArray())
            {
                if (entries.Count >= DiscoveryMaxEntries) { truncated = true; break; }
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(id) || id.Length > 200 || !seen.Add(id)) continue;
                var display = item.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dn.GetString())
                    ? dn.GetString()!.Trim() : id;
                entries.Add(new CatalogEntry(
                    ConnectionId: conn.Id,
                    FamilyId: id,
                    DisplayName: display,
                    SearchAliases: [id, display, conn.Name],
                    Efforts: [],
                    EffortWireIds: new Dictionary<string, string>(StringComparer.Ordinal) { [""] = id },
                    DefaultWireId: id,
                    ChatEligible: true,
                    ComposerEligible: true,
                    Availability: "available",
                    Source: "discovered",
                    AutomationEligible: true));
            }

            var hasMore = root.TryGetProperty("has_more", out var hm) && hm.ValueKind == JsonValueKind.True;
            var lastId = root.TryGetProperty("last_id", out var li) && li.ValueKind == JsonValueKind.String ? li.GetString() : null;
            if (!hasMore || string.IsNullOrEmpty(lastId) || lastId == afterId || entries.Count >= DiscoveryMaxEntries)
            {
                if (hasMore && page + 1 == DiscoveryMaxPages) truncated = true;
                break;
            }
            afterId = lastId;
        }

        var merged = MergeManualModels(conn, entries.ToArray(), entries.Count == 0 ? "no_models" : "ready", true);
        return new ConnectionCatalog(conn.Id, conn.Revision,
            entries.Count == 0 ? "no_models" : "ready",
            entries.Count == 0 ? "No models returned by Anthropic." : truncated ? "Showing first " + entries.Count + " models." : null,
            merged, now, false, true);
    }

    async Task<ConnectionCatalog> DiscoverOpenAiAsync(ConnectionRecord conn, long now, CancellationToken ct)
    {
        var entries = new List<CatalogEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var truncated = false;

        for (int page = 0; page < DiscoveryMaxPages; page++)
        {
            var url = conn.Endpoint + "/models" +
                (string.IsNullOrEmpty(cursor) ? "" : "?after=" + Uri.EscapeDataString(cursor));
            using var doc = await GetDiscoveryJsonAsync(url, conn, anthropic: false, ct);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new JsonException("Missing data array");

            string? pageLastId = null;
            foreach (var item in data.EnumerateArray())
            {
                if (entries.Count >= DiscoveryMaxEntries) { truncated = true; break; }
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(id) || id.Length > 200) continue;
                pageLastId = id;
                if (IsLikelyNonChatModel(id) || !seen.Add(id)) continue;
                var display = item.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dn.GetString())
                    ? dn.GetString()!.Trim() : id;
                entries.Add(new CatalogEntry(
                    ConnectionId: conn.Id,
                    FamilyId: id,
                    DisplayName: display,
                    SearchAliases: [id, display, conn.Name],
                    Efforts: [],
                    EffortWireIds: new Dictionary<string, string>(StringComparer.Ordinal) { [""] = id },
                    DefaultWireId: id,
                    ChatEligible: true,
                    ComposerEligible: true,
                    Availability: "available",
                    Source: "discovered",
                    AutomationEligible: true));
            }

            var hasMore = root.TryGetProperty("has_more", out var hm) && hm.ValueKind == JsonValueKind.True;
            var nextCursor = root.TryGetProperty("last_id", out var li) && li.ValueKind == JsonValueKind.String ? li.GetString()
                : root.TryGetProperty("next_page", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString()
                : pageLastId;
            if (!hasMore || string.IsNullOrEmpty(nextCursor) || nextCursor == cursor || entries.Count >= DiscoveryMaxEntries)
            {
                if (hasMore && page + 1 == DiscoveryMaxPages) truncated = true;
                break;
            }
            cursor = nextCursor;
        }

        var merged = MergeManualModels(conn, entries.ToArray(), entries.Count == 0 ? "no_models" : "ready", true);
        return new ConnectionCatalog(conn.Id, conn.Revision,
            entries.Count == 0 ? "no_models" : "ready",
            entries.Count == 0 ? "No chat models returned by this endpoint." : truncated ? "Showing first " + entries.Count + " models." : null,
            merged, now, false, true);
    }

    internal async Task<object> BuildCatalogResponseAsync(bool refresh, CancellationToken ct)
    {
        var connections = AllConnections(probeBuiltInExecutables: true);
        await Task.WhenAll(connections
            .Where(c => c.Enabled && !c.ReadOnly && !c.NeedsRepair)
            .Where(c => refresh || (c.Kind is "agy" or "claude" &&
                (!catalogCache.TryGetValue(c.Id, out var cached) || cached.Revision != c.Revision)))
            .Select(c => RefreshConnectionAsync(c, refresh ? ct : CancellationToken.None)));

        var connectionDtos = new List<object>();
        var allEntries = new List<CatalogEntry>();
        foreach (var conn in connections)
        {
            var cat = GetCachedOrPlaceholder(conn);
            connectionDtos.Add(ToConnectionDto(conn, cat));
            if (conn.Enabled)
                allEntries.AddRange(cat.Entries);
        }

        var aliases = Aliases().Select(a => new
        {
            profileId = a.ProfileId,
            connectionId = a.ConnectionId,
            familyId = a.FamilyId,
            effort = a.Effort,
            legacyName = a.LegacyName
        }).ToArray();

        return new
        {
            connections = connectionDtos,
            entries = allEntries,
            aliases
        };
    }

    static object ToConnectionDto(ConnectionRecord conn, ConnectionCatalog cat) => new
    {
        id = conn.Id,
        kind = conn.Kind,
        name = conn.Name,
        endpoint = conn.Endpoint,
        hasKey = conn.Secret != null,
        enabled = conn.Enabled,
        dismissed = conn.Dismissed,
        builtIn = conn.BuiltIn,
        readOnly = conn.ReadOnly,
        needsRepair = conn.NeedsRepair,
        revision = conn.Revision,
        manualModels = conn.ManualModels,
        status = cat.Status,
        statusMessage = cat.StatusMessage,
        modelCount = cat.Entries.Length,
        stale = cat.Stale,
        refreshedAt = cat.RefreshedAt,
        discoverySupported = cat.DiscoverySupported
    };

    internal (ResolvedRequest? Resolved, string? Error) ResolveSelection(
        string? connectionId,
        string? familyId,
        string? effort,
        string? legacyModel,
        string surface,
        long? expectedRevision = null)
    {
        // Legacy profile:<guid> resolution via migration aliases or custom CLI config.
        if (string.IsNullOrEmpty(connectionId) && legacyModel?.StartsWith(Prefix, StringComparison.Ordinal) == true)
        {
            if (!Guid.TryParse(legacyModel[Prefix.Length..], out var legacyGuid))
                return (null, "Invalid AI profile ID.");

            var cmd = Commands().FirstOrDefault(c => c.Id == legacyGuid);
            if (cmd != null)
            {
                if (surface == "chat")
                    return (null, "Local CLI profiles are disabled in mailbox AI Assist because they may expose host tools outside LiteMail's permission boundary.");
                return (new ResolvedRequest(
                    "cli:" + cmd.Id, 1, "custom-cli", "", null, cmd.Name,
                    cmd.Name + " · Local CLI", "default", "default", UsesActionProtocol: true, CustomCommand: cmd), null);
            }

            var alias = Aliases().FirstOrDefault(a => a.ProfileId.Equals(legacyGuid.ToString(), StringComparison.OrdinalIgnoreCase));
            if (alias != null)
            {
                connectionId = alias.ConnectionId;
                familyId = alias.FamilyId;
                if ((string.IsNullOrEmpty(effort) || effort == "default") && !string.IsNullOrEmpty(alias.Effort))
                    effort = alias.Effort;
            }
            else
            {
                var old = Profiles().Find(p => p.Id == legacyGuid);
                if (old == null) return (null, "AI profile unavailable. Select another model.");
                return ResolveLegacyProfile(old, effort, surface);
            }
        }

        // Raw Codex slug or empty default when no connectionId is specified.
        if (string.IsNullOrEmpty(connectionId))
        {
            if (surface == "automation")
                return (null, "Select a model for unattended automation.");
            var codex = FindConnection(BuiltInCodexId);
            if (codex is not { Enabled: true })
                return (null, "Codex CLI is disabled. Select another provider and model.");
            if (expectedRevision.HasValue && codex.Revision != expectedRevision.Value)
                return (null, "The AI connection changed. Start a new request.");

            var slug = string.IsNullOrEmpty(legacyModel) ? null : legacyModel;
            var actualEffort = string.IsNullOrWhiteSpace(effort) ? "low" : effort;
            if (slug == null)
            {
                if (actualEffort != "low")
                    return (null, "Model or effort unavailable. Select a model to change effort.");
                return (new ResolvedRequest(
                    BuiltInCodexId, codex.Revision, "codex", "", null, codex.Name,
                    "Codex default", "", "low", UsesActionProtocol: true, CustomCommand: null), null);
            }
            var codexModel = AiAssist.Models().FirstOrDefault(m => m.Id == slug);
            if (codexModel == null || !codexModel.Efforts.Contains(actualEffort))
                return (null, "Model or effort unavailable. Refresh models and reselect.");
            return (new ResolvedRequest(
                BuiltInCodexId, codex.Revision, "codex", "", null, codex.Name,
                codexModel.Name, codexModel.Id, actualEffort, UsesActionProtocol: true, CustomCommand: null), null);
        }

        var conn = FindConnection(connectionId);
        if (conn == null) return (null, "Selected AI provider is no longer configured. Choose another model.");
        if (!conn.Enabled) return (null, $"{conn.Name} is disabled. Re-enable it in AI Assist settings or choose another model.");
        if (conn.NeedsRepair) return (null, $"{conn.Name} needs repair. Re-enter or clear its API key in AI Assist settings.");
        if (expectedRevision.HasValue && conn.Revision != expectedRevision.Value)
            return (null, $"{conn.Name} configuration changed. Start a new request.");

        if (conn.Kind == "custom-cli")
        {
            if (surface is "chat" or "automation")
                return (null, surface == "automation"
                    ? "Local CLI profiles are unavailable for unattended automation."
                    : "Local CLI profiles are disabled in mailbox AI Assist because they may expose host tools outside LiteMail's permission boundary.");
            var guid = Guid.Parse(conn.Id[4..]);
            var cmd = Commands().FirstOrDefault(c => c.Id == guid);
            if (cmd == null) return (null, "Local CLI configuration unavailable.");
            return (new ResolvedRequest(
                conn.Id, conn.Revision, "custom-cli", "", null, conn.Name,
                conn.Name + " · Local CLI", "default", "default", UsesActionProtocol: true, CustomCommand: cmd), null);
        }

        if (surface == "automation" && conn.Kind is not ("compatible" or "anthropic" or "ollama" or "codex"))
            return (null, "This provider is unavailable for unattended automation. Choose Codex CLI or an API provider.");

        var requestedFamily = string.IsNullOrWhiteSpace(familyId) ? legacyModel : familyId;
        if (conn.Kind == "codex")
        {
            if (surface == "automation" && (Executable("codex") == null || string.IsNullOrWhiteSpace(requestedFamily)))
                return (null, "Select a model from a signed-in Codex CLI installation.");
            var actualEffort = string.IsNullOrWhiteSpace(effort) ? "low" : effort;
            if (string.IsNullOrEmpty(requestedFamily))
            {
                if (actualEffort != "low")
                    return (null, "Model or effort unavailable. Select a model to change effort.");
                return (new ResolvedRequest(
                    conn.Id, conn.Revision, "codex", "", null, conn.Name,
                    "Codex default", "", "low", UsesActionProtocol: true, CustomCommand: null), null);
            }
            var codexModel = AiAssist.Models().FirstOrDefault(m => m.Id == requestedFamily);
            if (codexModel == null || !codexModel.Efforts.Contains(actualEffort))
                return (null, "Selected Codex model or effort is unavailable.");
            return (new ResolvedRequest(
                conn.Id, conn.Revision, "codex", "", null, conn.Name,
                codexModel.Name, codexModel.Id, actualEffort, UsesActionProtocol: true, CustomCommand: null), null);
        }

        if (string.IsNullOrWhiteSpace(requestedFamily) || requestedFamily.Length > 200 || requestedFamily.Any(char.IsControl))
            return (null, "Select a valid model before submitting.");

        if (conn.Kind == "agy")
        {
            var cat = GetCachedOrPlaceholder(conn);
            var entry = cat.Entries.FirstOrDefault(e => e.FamilyId.Equals(requestedFamily, StringComparison.OrdinalIgnoreCase));
            if (entry != null)
            {
                string wireId;
                string? actualEffort = null;
                if (entry.Efforts.Length > 0)
                {
                    if (!string.IsNullOrWhiteSpace(effort))
                    {
                        if (!entry.EffortWireIds.TryGetValue(effort, out var mapped))
                            return (null, $"Effort '{effort}' is not advertised for {entry.DisplayName}. Choose another effort or refresh models.");
                        wireId = mapped;
                        actualEffort = effort;
                    }
                    else
                    {
                        wireId = entry.DefaultWireId;
                        actualEffort = entry.EffortWireIds.FirstOrDefault(kv => kv.Value == wireId).Key;
                    }
                }
                else
                {
                    wireId = entry.DefaultWireId;
                }
                if (!ValidCliModel(wireId)) return (null, "Invalid AGY model ID.");
                return (new ResolvedRequest(
                    conn.Id, conn.Revision, "agy", "", null, conn.Name,
                    entry.DisplayName, wireId, actualEffort, UsesActionProtocol: true, CustomCommand: null), null);
            }

            // Fallback only if raw ID is valid CLI model (e.g. cold cache before refresh).
            if (!ValidCliModel(requestedFamily)) return (null, "Invalid AGY model ID.");
            if (!string.IsNullOrWhiteSpace(effort) && effort != "default")
                return (null, "Refresh Antigravity CLI models to verify supported effort variants.");
            return (new ResolvedRequest(
                conn.Id, conn.Revision, "agy", "", null, conn.Name,
                requestedFamily, requestedFamily, null, UsesActionProtocol: true, CustomCommand: null), null);
        }

        if (conn.Kind == "claude")
        {
            if (!ValidCliModel(requestedFamily)) return (null, "Invalid Claude Code model ID.");
            var display = requestedFamily switch { "sonnet" => "Sonnet", "opus" => "Opus", "haiku" => "Haiku", _ => requestedFamily };
            return (new ResolvedRequest(
                conn.Id, conn.Revision, "claude", "", null, conn.Name,
                display, requestedFamily, null, UsesActionProtocol: true, CustomCommand: null), null);
        }

        // HTTP providers: ollama, compatible, anthropic.
        var httpCat = GetCachedOrPlaceholder(conn);
        var httpEntry = httpCat.Entries.FirstOrDefault(e => e.FamilyId.Equals(requestedFamily, StringComparison.Ordinal));
        var label = httpEntry?.DisplayName ?? requestedFamily;
        return (new ResolvedRequest(
            conn.Id, conn.Revision, conn.Kind, conn.Endpoint, conn.Secret, conn.Name,
            label, requestedFamily, null, UsesActionProtocol: false, CustomCommand: null), null);
    }

    (ResolvedRequest? Resolved, string? Error) ResolveLegacyProfile(Profile old, string? effort, string surface)
    {
        if (surface == "automation" && old.Kind is not ("compatible" or "anthropic" or "ollama"))
            return (null, "CLI providers are unavailable for unattended automation.");
        if (old.Kind == "codex")
        {
            var actualEffort = string.IsNullOrWhiteSpace(effort) ? "low" : effort;
            var m = AiAssist.Models().FirstOrDefault(x => x.Id == old.Model);
            if (m == null || !m.Efforts.Contains(actualEffort))
                return (null, "Model or effort unavailable.");
            return (new ResolvedRequest(BuiltInCodexId, 1, "codex", "", null, "Codex CLI", m.Name, m.Id, actualEffort, true, null), null);
        }
        return (new ResolvedRequest(
            "conn-" + old.Id.ToString("N"), 1, old.Kind, old.Endpoint, old.Key, old.Name,
            $"{old.Name} · {old.Model}", old.Model, IsCli(old.Kind) ? null : "default",
            IsCli(old.Kind), null), null);
    }

    internal bool VerifyRevisionUnchanged(ResolvedRequest resolved, out string? error)
    {
        error = null;
        if (resolved.Kind == "custom-cli")
        {
            var guid = Guid.Parse(resolved.ConnectionId[4..]);
            if (Commands().Any(c => c.Id == guid)) return true;
            error = "The local CLI configuration changed. Start a new request.";
            return false;
        }
        var current = FindConnection(resolved.ConnectionId);
        if (current == null)
        {
            error = $"{resolved.ConnectionName} was removed. Start a new request.";
            return false;
        }
        if (!current.Enabled)
        {
            error = $"{current.Name} was disabled. Re-enable it or choose another model.";
            return false;
        }
        if (current.Revision != resolved.ConnectionRevision)
        {
            error = $"{current.Name} configuration changed during this task. Start a new request.";
            return false;
        }
        return true;
    }

    static async Task<string> ReadBoundedAsync(TextReader reader, int limit, CancellationToken ct)
    {
        var buffer = new char[4096];
        var text = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if (text.Length + count > limit) throw new IOException("Response too large.");
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }
}
