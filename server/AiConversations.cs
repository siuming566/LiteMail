using System.Collections.Concurrent;
using System.Text.Json;

sealed class AiConversations(Store store, string dataDir)
{
    internal const int MaxConversations = 100;
    internal const long MaxFileBytes = 10 * 1024 * 1024;
    internal const long MaxConversationBytes = 50 * 1024 * 1024;

    internal record FileMeta(string Id, string Name, string ContentType, long Size, long Created);
    internal record ToolStep(string Id, string Tool, string Summary, bool Ok, bool Mutating, string? Detail = null, long DurationMs = 0,
        MailAutomation.Proposal? Proposal = null);
    internal record ChatMessage(
        string Id,
        string Role,
        string Text,
        long Timestamp,
        string? Model = null,
        string? Effort = null,
        ToolStep[]? Activity = null,
        ChatRef[]? Refs = null,
        FileMeta[]? Files = null,
        AiAssist.Usage? Usage = null,
        bool Stopped = false,
        string? StatusNote = null);
    internal record ChatRef(string Kind, string Id, string Label, string? Account = null, string? Folder = null);
    internal record ConversationRecord(
        string Id,
        string Title,
        string? Account,
        long Created,
        long Updated,
        bool Persistent,
        ChatMessage[] Messages,
        FileMeta[] Files);
    internal record ConversationSummary(string Id, string Title, string? Account, long Created, long Updated, int MessageCount);

    readonly ConcurrentDictionary<string, ConversationRecord> transient = new();
    string OutputsRoot => Path.Combine(dataDir, "cache", "ai-outputs");

    internal static bool IsSafeId(string id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 64 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static string SanitizeFileName(string raw)
    {
        var baseName = Path.GetFileName((raw ?? "file").Replace('\\', '/'));
        var cleaned = new string(baseName.Select(c =>
            char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..") return "output.bin";
        return cleaned.Length > 120 ? cleaned[^120..] : cleaned;
    }

    internal static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240 || path.Any(char.IsControl)) return false;
        if (path.StartsWith('/') || path.StartsWith('\\') || path.Contains(':')) return false;
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts.All(p => p is not ("." or ".."));
    }

    public static string GuessContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".csv" => "text/csv; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".txt" or ".md" or ".log" => "text/plain; charset=utf-8",
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".xml" => "application/xml; charset=utf-8",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".svg" => "image/svg+xml",
        ".zip" => "application/zip",
        _ => "application/octet-stream"
    };

    string ConversationOutputDir(string convId)
    {
        if (!IsSafeId(convId)) throw new InvalidOperationException("Invalid conversation ID.");
        return Path.Combine(OutputsRoot, convId);
    }

    public List<ConversationSummary> List() => store.Query(
        "SELECT id,title,account,created,updated,payload FROM ai_conversations ORDER BY updated DESC LIMIT @0",
        r =>
        {
            var count = 0;
            try
            {
                var doc = JsonSerializer.Deserialize<ConversationRecord>(r.GetString(5), Mail.Json);
                count = doc?.Messages.Length ?? 0;
            }
            catch (JsonException) { }
            return new ConversationSummary(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.GetInt64(3), r.GetInt64(4), count);
        }, MaxConversations);

    public ConversationRecord? Get(string id)
    {
        if (!IsSafeId(id)) return null;
        if (transient.TryGetValue(id, out var mem)) return mem;
        return store.Query("SELECT payload FROM ai_conversations WHERE id=@0",
            r => JsonSerializer.Deserialize<ConversationRecord>(r.GetString(0), Mail.Json), id).SingleOrDefault();
    }

    public ConversationRecord CreateOrGet(string? id, string? account, bool persistent, string firstUserText)
    {
        if (!string.IsNullOrWhiteSpace(id) && IsSafeId(id) && Get(id) is { } existing)
            return existing;
        var convId = !string.IsNullOrWhiteSpace(id) && IsSafeId(id) ? id : Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var title = string.Join(' ', firstUserText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (title.Length > 60) title = title[..60].TrimEnd() + "…";
        if (title.Length == 0) title = "New conversation";
        var record = new ConversationRecord(convId, title, account, now, now, persistent, [], []);
        Save(record);
        return record;
    }

    public void Save(ConversationRecord record)
    {
        if (!record.Persistent)
        {
            transient[record.Id] = record;
            return;
        }
        transient.TryRemove(record.Id, out _);
        var json = JsonSerializer.Serialize(record, Mail.Json);
        store.Exec("""
            INSERT INTO ai_conversations(id,title,account,updated,created,payload)
            VALUES(@0,@1,@2,@3,@4,@5)
            ON CONFLICT(id) DO UPDATE SET title=@1,account=@2,updated=@3,payload=@5
            """, record.Id, record.Title, record.Account, record.Updated, record.Created, json);
        Trim();
    }

    public bool Delete(string id)
    {
        if (!IsSafeId(id)) return false;
        var hadMem = transient.TryRemove(id, out _);
        var rows = store.Exec("DELETE FROM ai_conversations WHERE id=@0", id);
        DeleteOutputDir(id);
        return hadMem || rows > 0;
    }

    // Run only under the server's exclusive data lock, before serving or after stopping.
    // A forced exit can leave temporary files behind until the next startup.
    public void CleanupTemporaryOutputs()
    {
        if (!Directory.Exists(OutputsRoot)) return;
        var saved = store.Query("SELECT id FROM ai_conversations", r => r.GetString(0))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (LinkedCache()) return;
            foreach (var dir in Directory.EnumerateDirectories(OutputsRoot))
            {
                var id = Path.GetFileName(dir);
                if (IsSafeId(id) && !saved.Contains(id)) DeleteOutputDir(id);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void Trim()
    {
        var doomed = store.Query(
            "SELECT id FROM ai_conversations ORDER BY updated DESC, rowid DESC LIMIT -1 OFFSET @0",
            r => r.GetString(0), MaxConversations);
        foreach (var id in doomed)
        {
            store.Exec("DELETE FROM ai_conversations WHERE id=@0", id);
            DeleteOutputDir(id);
        }
    }

    void DeleteOutputDir(string id)
    {
        try
        {
            var dir = new DirectoryInfo(ConversationOutputDir(id));
            if (!dir.Exists || IsLink(dir) || LinkedCache()) return;
            foreach (var file in dir.EnumerateFiles())
                if (Guid.TryParseExact(file.Name, "N", out _) && !IsLink(file)) file.Delete();
            if (!dir.EnumerateFileSystemInfos().Any()) dir.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static bool IsLink(FileSystemInfo entry) => entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
    bool LinkedCache() => IsLink(new DirectoryInfo(Path.Combine(dataDir, "cache"))) ||
                          IsLink(new DirectoryInfo(OutputsRoot));

    public FileMeta SaveOutputFile(string convId, string name, byte[] bytes, string? contentType = null)
    {
        if (bytes.LongLength > MaxFileBytes)
            throw new InvalidOperationException($"File exceeds maximum size ({MaxFileBytes / (1024 * 1024)} MB).");
        var safeName = SanitizeFileName(name);
        var dir = Directory.CreateDirectory(ConversationOutputDir(convId)).FullName;
        var existingBytes = new DirectoryInfo(dir).EnumerateFiles().Sum(f => f.Length);
        if (existingBytes + bytes.LongLength > MaxConversationBytes)
            throw new InvalidOperationException($"Conversation output quota exceeded ({MaxConversationBytes / (1024 * 1024)} MB).");

        var fileId = Guid.NewGuid().ToString("N");
        var target = Path.GetFullPath(Path.Combine(dir, fileId));
        if (!target.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid output path.");
        File.WriteAllBytes(target, bytes);
        var meta = new FileMeta(fileId, safeName,
            string.IsNullOrWhiteSpace(contentType) ? GuessContentType(safeName) : contentType,
            bytes.LongLength, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (Get(convId) is { } current)
        {
            Save(current with { Files = [.. current.Files, meta] });
        }
        return meta;
    }

    public (FileMeta Meta, byte[] Bytes)? ReadOutputFile(string convId, string fileId)
    {
        if (!IsSafeId(convId) || !IsSafeId(fileId)) return null;
        var conv = Get(convId);
        var meta = conv?.Files.FirstOrDefault(f => f.Id == fileId);
        if (meta == null) return null;
        var dir = Path.GetFullPath(ConversationOutputDir(convId));
        var target = Path.GetFullPath(Path.Combine(dir, fileId));
        if (!target.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        if (!File.Exists(target)) return null;
        var info = new FileInfo(target);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        return (meta, File.ReadAllBytes(target));
    }

    public FileMeta[] ListOutputFiles(string convId) => Get(convId)?.Files ?? [];
}
