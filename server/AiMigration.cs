using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;

sealed partial class AiProviders
{
    internal const string MigrationKey = "providers_migration_v1";
    internal const string BuiltInCodexId = "builtin-codex";
    internal const string BuiltInAgyId = "builtin-agy";
    internal const string BuiltInClaudeId = "builtin-claude";

    static readonly Regex AgyEffortSuffix = new(
        @"^(?<family>.+)-(?<effort>xhigh|high|medium|low)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static (string FamilyId, string? Effort) ParseAgyVariant(string rawModel)
    {
        var match = AgyEffortSuffix.Match(rawModel);
        if (!match.Success) return (rawModel, null);
        var family = match.Groups["family"].Value;
        // Guard against stripping the whole name or ending on a separator.
        if (family.Length < 2 || !char.IsAsciiLetterOrDigit(family[^1])) return (rawModel, null);
        return (family, match.Groups["effort"].Value);
    }

    internal static string NormalizeEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return "";
        var trimmed = endpoint.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return trimmed;
        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        var portPart = uri.IsDefaultPort ? "" : ":" + uri.Port;
        var path = uri.AbsolutePath.TrimEnd('/');
        return $"{scheme}://{host}{portPart}{path}";
    }

    internal void MigrateLegacyProfilesIfNeeded(Action? beforeCommitHook = null)
    {
        var marker = store.Value("SELECT value FROM ai_meta WHERE key=@0", MigrationKey) as string;
        if (marker == "1") return;

        store.Atomic(() =>
        {
            // Re-check inside the transaction so concurrent calls stay idempotent.
            if (store.Value("SELECT value FROM ai_meta WHERE key=@0", MigrationKey) as string == "1")
                return;

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var legacyProfiles = store.Query(
                "SELECT id,name,kind,endpoint,model,secret FROM ai_profiles ORDER BY rowid",
                r => new Profile(
                    Guid.Parse(r.GetString(0)),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5)));

            // Group HTTP connections by (kind, normalizedEndpoint, decryptedSecret).
            // Never log keys or store key fingerprints. Undecryptable rows stay isolated for repair.
            var httpGroups = new List<(string Id, string Kind, string Endpoint, string? PlainKey, bool HasKey, string? ProtectedKey, string Name, HashSet<string> Models)>();
            var usedBuiltIns = new Dictionary<string, string>(StringComparer.Ordinal);

            void EnsureBuiltIn(string id, string kind, string name)
            {
                if (usedBuiltIns.ContainsKey(id)) return;
                usedBuiltIns[id] = kind;
                store.Exec("""
                    INSERT OR IGNORE INTO ai_connections(id,kind,name,endpoint,secret,enabled,dismissed,revision,manual_models,created,updated)
                    VALUES(@0,@1,@2,'',NULL,1,0,1,'[]',@3,@3)
                    """, id, kind, name, now);
            }

            foreach (var profile in legacyProfiles)
            {
                var profileIdStr = profile.Id.ToString();
                if (profile.Kind == "codex")
                {
                    EnsureBuiltIn(BuiltInCodexId, "codex", "Codex CLI");
                    store.Exec("""
                        INSERT OR IGNORE INTO ai_profile_aliases(profile_id,connection_id,family_id,effort,raw_model,legacy_name)
                        VALUES(@0,@1,@2,NULL,@3,@4)
                        """, profileIdStr, BuiltInCodexId, profile.Model, profile.Model, profile.Name);
                    continue;
                }
                if (profile.Kind == "agy")
                {
                    EnsureBuiltIn(BuiltInAgyId, "agy", "Antigravity CLI");
                    var (family, effort) = ParseAgyVariant(profile.Model);
                    store.Exec("""
                        INSERT OR IGNORE INTO ai_profile_aliases(profile_id,connection_id,family_id,effort,raw_model,legacy_name)
                        VALUES(@0,@1,@2,@3,@4,@5)
                        """, profileIdStr, BuiltInAgyId, family, effort, profile.Model, profile.Name);
                    continue;
                }
                if (profile.Kind == "claude")
                {
                    EnsureBuiltIn(BuiltInClaudeId, "claude", "Claude Code CLI");
                    store.Exec("""
                        INSERT OR IGNORE INTO ai_profile_aliases(profile_id,connection_id,family_id,effort,raw_model,legacy_name)
                        VALUES(@0,@1,@2,NULL,@3,@4)
                        """, profileIdStr, BuiltInClaudeId, profile.Model, profile.Model, profile.Name);
                    continue;
                }

                if (profile.Kind is not ("ollama" or "compatible" or "anthropic"))
                    continue;

                var normalized = NormalizeEndpoint(profile.Endpoint);
                string? plainKey = null;
                var undecryptable = false;
                if (profile.Key != null)
                {
                    try { plainKey = protector.Unprotect(profile.Key); }
                    catch (CryptographicException) { undecryptable = true; }
                }

                if (undecryptable)
                {
                    var repairId = "conn-" + profile.Id.ToString("N");
                    var modelsJson = JsonSerializer.Serialize(new[] { profile.Model });
                    store.Exec("""
                        INSERT OR IGNORE INTO ai_connections(id,kind,name,endpoint,secret,enabled,dismissed,revision,manual_models,created,updated)
                        VALUES(@0,@1,@2,@3,@4,0,0,1,@5,@6,@6)
                        """, repairId, profile.Kind, profile.Name + " (Needs repair)", normalized, profile.Key, modelsJson, now);
                    store.Exec("""
                        INSERT OR IGNORE INTO ai_profile_aliases(profile_id,connection_id,family_id,effort,raw_model,legacy_name)
                        VALUES(@0,@1,@2,NULL,@3,@4)
                        """, profileIdStr, repairId, profile.Model, profile.Model, profile.Name);
                    continue;
                }

                var hasKey = plainKey != null;
                var match = httpGroups.Find(g =>
                    g.Kind == profile.Kind &&
                    g.Endpoint == normalized &&
                    g.HasKey == hasKey &&
                    string.Equals(g.PlainKey, plainKey, StringComparison.Ordinal));

                if (match.Id == null)
                {
                    var connId = "conn-" + profile.Id.ToString("N");
                    var models = new HashSet<string>(StringComparer.Ordinal);
                    if (!string.IsNullOrWhiteSpace(profile.Model)) models.Add(profile.Model);
                    var displayName = DefaultConnectionName(profile.Kind, normalized, profile.Name);
                    match = (connId, profile.Kind, normalized, plainKey, hasKey, profile.Key, displayName, models);
                    httpGroups.Add(match);
                }
                else if (!string.IsNullOrWhiteSpace(profile.Model))
                {
                    match.Models.Add(profile.Model);
                }

                store.Exec("""
                    INSERT OR IGNORE INTO ai_profile_aliases(profile_id,connection_id,family_id,effort,raw_model,legacy_name)
                    VALUES(@0,@1,@2,NULL,@3,@4)
                    """, profileIdStr, match.Id, profile.Model, profile.Model, profile.Name);
            }

            foreach (var group in httpGroups)
            {
                var modelsJson = JsonSerializer.Serialize(group.Models.OrderBy(m => m, StringComparer.Ordinal).ToArray());
                store.Exec("""
                    INSERT OR IGNORE INTO ai_connections(id,kind,name,endpoint,secret,enabled,dismissed,revision,manual_models,created,updated)
                    VALUES(@0,@1,@2,@3,@4,1,0,1,@5,@6,@6)
                    """, group.Id, group.Kind, group.Name, group.Endpoint, group.ProtectedKey, modelsJson, now);
            }

            beforeCommitHook?.Invoke();
            store.Exec("INSERT INTO ai_meta(key,value) VALUES(@0,'1')", MigrationKey);
        });
    }

    internal static string DefaultConnectionName(string kind, string endpoint, string? preferredName = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredName)) return preferredName.Trim();
        return kind switch
        {
            "codex" => "Codex CLI",
            "agy" => "Antigravity CLI",
            "claude" => "Claude Code CLI",
            "anthropic" => "Claude API",
            "ollama" => Uri.TryCreate(endpoint, UriKind.Absolute, out var u) && u.Host != "localhost" && u.Host != "127.0.0.1"
                ? $"Ollama ({u.Host})"
                : Uri.TryCreate(endpoint, UriKind.Absolute, out var u2) && u2.Port != 11434 && !u2.IsDefaultPort
                    ? $"Ollama (:{u2.Port})"
                    : "Ollama",
            "compatible" => Uri.TryCreate(endpoint, UriKind.Absolute, out var u)
                ? u.Host.Replace("api.", "", StringComparison.OrdinalIgnoreCase)
                : "OpenAI-compatible",
            _ => "AI provider"
        };
    }
}
