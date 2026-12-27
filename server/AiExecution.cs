using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

sealed class AiExecution : IDisposable
{
    internal const string ImageTag = "litemail-runner:local";
    const int MaxOutputBytes = 64 * 1024;

    internal record Config(
        string Mode = "auto",
        int CpuCores = 1,
        int MemoryMb = 512,
        int WorkspaceMb = 512,
        int TimeoutSeconds = 120,
        int IdleMinutes = 5,
        bool AllowAttachments = true,
        bool AllowOutputs = true,
        bool AutoCleanup = true);

    internal record Status(
        string Mode,
        bool ContainerHost,
        bool DockerAvailable,
        bool ImageReady,
        bool Usable,
        string? DockerVersion,
        string Message,
        int ActiveContainers,
        Config Config);

    internal record ExecResult(bool Ok, int ExitCode, string Stdout, string Stderr, bool TimedOut, bool Truncated, string? Error = null);

    sealed class TaskSession(string taskId, string containerId)
    {
        public string TaskId { get; } = taskId;
        public string ContainerId { get; } = containerId;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public long LastUsedTicks = Environment.TickCount64;
    }

    readonly string configPath;
    readonly bool isContainerHost = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
    readonly ConcurrentDictionary<string, TaskSession> sessions = new();
    readonly Lock configLock = new();
    Config currentConfig;
    Timer? idleTimer;
    bool disposed;

    public AiExecution(string dataDir)
    {
        configPath = Path.Combine(dataDir, "config", "ai-execution.json");
        currentConfig = LoadConfig();
    }

    public void Dispose()
    {
        disposed = true;
        idleTimer?.Dispose();
        foreach (var taskId in sessions.Keys.ToArray())
        {
            try { RemoveContainerSync(taskId); } catch { }
        }
    }

    public Config GetConfig()
    {
        lock (configLock) return currentConfig;
    }

    internal record ConfigPatch(
        string? Mode = null,
        int? CpuCores = null,
        int? MemoryMb = null,
        int? WorkspaceMb = null,
        int? TimeoutSeconds = null,
        int? IdleMinutes = null,
        bool? AllowAttachments = null,
        bool? AllowOutputs = null,
        bool? AutoCleanup = null);

    public (bool Ok, string? Error, Config? Saved) SaveConfig(ConfigPatch input)
    {
        var cur = GetConfig();
        var mode = (input.Mode ?? cur.Mode).ToLowerInvariant();
        if (mode is not ("auto" or "docker" or "disabled"))
            return (false, "Mode must be auto, docker, or disabled.", null);
        var normalized = new Config(
            Mode: mode,
            CpuCores: Math.Clamp(input.CpuCores ?? cur.CpuCores, 1, 8),
            MemoryMb: Math.Clamp(input.MemoryMb ?? cur.MemoryMb, 128, 8192),
            WorkspaceMb: Math.Clamp(input.WorkspaceMb ?? cur.WorkspaceMb, 64, 4096),
            TimeoutSeconds: Math.Clamp(input.TimeoutSeconds ?? cur.TimeoutSeconds, 10, 600),
            IdleMinutes: Math.Clamp(input.IdleMinutes ?? cur.IdleMinutes, 1, 60),
            AllowAttachments: input.AllowAttachments ?? cur.AllowAttachments,
            AllowOutputs: input.AllowOutputs ?? cur.AllowOutputs,
            AutoCleanup: input.AutoCleanup ?? cur.AutoCleanup);
        lock (configLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            File.WriteAllText(configPath, JsonSerializer.Serialize(normalized, Mail.Json));
            currentConfig = normalized;
        }
        return (true, null, normalized);
    }

    Config LoadConfig()
    {
        try
        {
            if (File.Exists(configPath))
                return JsonSerializer.Deserialize<Config>(File.ReadAllText(configPath), Mail.Json) ?? new Config();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new Config();
    }

    // Zero idle overhead: Docker CLI is invoked ONLY when status/setup/test or execution is requested.
    public async Task<Status> GetStatusAsync(CancellationToken ct)
    {
        var cfg = GetConfig();
        if (cfg.Mode == "disabled")
            return new(cfg.Mode, isContainerHost, false, false, false, null,
                "Execution environment disabled in settings.", sessions.Count, cfg);
        if (isContainerHost)
            return new(cfg.Mode, true, false, false, false, null,
                "Isolated execution is unavailable inside a containerised LiteMail server without a separate runner.",
                sessions.Count, cfg);

        var (ok, version) = await RunDockerTextAsync(["info", "--format", "{{.ServerVersion}}"], TimeSpan.FromSeconds(5), ct);
        if (!ok || string.IsNullOrWhiteSpace(version))
            return new(cfg.Mode, false, false, false, false, null,
                "Docker is not running or unavailable. Mailbox AI Assist continues working without Python or shell.",
                sessions.Count, cfg);

        var (imgOk, imgId) = await RunDockerTextAsync(["image", "inspect", ImageTag, "--format", "{{.Id}}"], TimeSpan.FromSeconds(5), ct);
        var imageReady = imgOk && !string.IsNullOrWhiteSpace(imgId);
        var msg = imageReady
            ? $"Docker ready · {ImageTag} prepared."
            : "Docker is running. Build the LiteMail runner image once to enable Python and shell.";
        return new(cfg.Mode, false, true, imageReady, imageReady, version.Trim(), msg, sessions.Count, cfg);
    }

    public async Task<bool> IsUsableQuickAsync(CancellationToken ct)
    {
        var cfg = GetConfig();
        if (cfg.Mode == "disabled" || isContainerHost) return false;
        var status = await GetStatusAsync(ct);
        return status.Usable;
    }

    public static string? FindDockerfileDir()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "docker", "runner"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "docker", "runner"),
            Path.Combine(Directory.GetCurrentDirectory(), "docker", "runner"),
            Path.Combine(Directory.GetCurrentDirectory(), "..", "docker", "runner")
        };
        return candidates.Select(Path.GetFullPath).FirstOrDefault(dir => File.Exists(Path.Combine(dir, "Dockerfile")));
    }

    public async Task<(bool Ok, string Message)> SetupImageAsync(CancellationToken ct)
    {
        if (isContainerHost)
            return (false, "Cannot build runner image from inside a containerised server.");
        var dir = FindDockerfileDir();
        if (dir == null)
            return (false, "Runner Dockerfile not found in installation.");
        var (ok, version) = await RunDockerTextAsync(["info", "--format", "{{.ServerVersion}}"], TimeSpan.FromSeconds(5), ct);
        if (!ok || string.IsNullOrWhiteSpace(version))
            return (false, "Start Docker first, then retry building the runner image.");

        var res = await RunProcessAsync("docker", ["build", "-t", ImageTag, dir], null, TimeSpan.FromMinutes(10), ct);
        return res.Ok
            ? (true, $"Runner image {ImageTag} is ready.")
            : (false, "Failed to build runner image: " + TrimLines(res.Stderr + "\n" + res.Stdout, 1500));
    }

    public async Task<object> TestEnvironmentAsync(CancellationToken ct)
    {
        var status = await GetStatusAsync(ct);
        if (!status.Usable) return new { ok = false, message = status.Message, status };
        var taskId = "selftest-" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var py = await ExecutePythonAsync(taskId, "import sys, json; print(json.dumps({'python': sys.version.split()[0], 'ok': True}))", ct);
            if (!py.Ok) return new { ok = false, message = "Python test failed: " + (py.Error ?? py.Stderr), status };
            var sh = await ExecuteShellAsync(taskId, "echo shell-ok && id -u", ct);
            if (!sh.Ok) return new { ok = false, message = "Shell test failed: " + (sh.Error ?? sh.Stderr), status };
            return new { ok = true, message = "Isolated runner test passed.", python = py.Stdout.Trim(), shell = sh.Stdout.Trim(), status };
        }
        finally
        {
            await DestroyTaskAsync(taskId);
        }
    }

    public async Task CleanupStaleAsync(CancellationToken ct = default)
    {
        if (isContainerHost) return;
        var (ok, output) = await RunDockerTextAsync(
            ["ps", "-a", "--filter", "label=litemail.managed=true", "--format", "{{.ID}} {{.Label \"litemail.task\"}}"],
            TimeSpan.FromSeconds(5), ct);
        if (!ok || string.IsNullOrWhiteSpace(output)) return;
        var activeIds = sessions.Values.Select(s => s.ContainerId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            var cid = parts[0];
            var task = parts.Length > 1 ? parts[1] : "";
            if (activeIds.Any(a => a.StartsWith(cid, StringComparison.OrdinalIgnoreCase) || cid.StartsWith(a, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!string.IsNullOrEmpty(task) && sessions.ContainsKey(task))
                continue;
            await RunDockerTextAsync(["rm", "-f", cid], TimeSpan.FromSeconds(10), CancellationToken.None);
        }
    }

    async Task<TaskSession> EnsureSessionAsync(string taskId, CancellationToken ct)
    {
        if (sessions.TryGetValue(taskId, out var existing))
        {
            existing.LastUsedTicks = Environment.TickCount64;
            return existing;
        }
        var cfg = GetConfig();
        if (cfg.Mode == "disabled" || isContainerHost)
            throw new InvalidOperationException("Isolated execution environment is unavailable.");

        var status = await GetStatusAsync(ct);
        if (!status.Usable)
            throw new InvalidOperationException(status.Message);

        await CleanupStaleAsync(ct);

        var safeTask = new string(taskId.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (safeTask.Length == 0) safeTask = Guid.NewGuid().ToString("N")[..12];

        var createArgs = new[]
        {
            "create",
            "--network", "none",
            "--read-only",
            "--tmpfs", "/tmp:rw,noexec,nosuid,size=64m",
            "--tmpfs", $"/workspace:rw,nosuid,nodev,size={cfg.WorkspaceMb}m,uid=1000,gid=1000",
            "--user", "1000:1000",
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges:true",
            "--pids-limit", "128",
            "--cpus", cfg.CpuCores.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--memory", $"{cfg.MemoryMb}m",
            "--memory-swap", $"{cfg.MemoryMb}m",
            "--label", "litemail.managed=true",
            "--label", $"litemail.task={safeTask}",
            "--workdir", "/workspace",
            ImageTag,
            "sleep", "infinity"
        };
        var created = await RunProcessAsync("docker", createArgs, null, TimeSpan.FromSeconds(30), ct);
        if (!created.Ok || string.IsNullOrWhiteSpace(created.Stdout))
            throw new InvalidOperationException("Failed to create isolated container: " + TrimLines(created.Stderr, 500));
        var cid = created.Stdout.Trim();
        try
        {
            var started = await RunProcessAsync("docker", ["start", cid], null, TimeSpan.FromSeconds(15), ct);
            if (!started.Ok)
                throw new InvalidOperationException("Failed to start isolated container: " + TrimLines(started.Stderr, 500));
            await RunProcessAsync("docker", ["exec", cid, "mkdir", "-p", "/workspace/input", "/workspace/work", "/workspace/output"],
                null, TimeSpan.FromSeconds(10), ct);
        }
        catch
        {
            await RunDockerTextAsync(["rm", "-f", cid], TimeSpan.FromSeconds(10), CancellationToken.None);
            throw;
        }

        var session = new TaskSession(taskId, cid);
        if (!sessions.TryAdd(taskId, session))
        {
            await RunDockerTextAsync(["rm", "-f", cid], TimeSpan.FromSeconds(10), CancellationToken.None);
            return sessions[taskId];
        }
        EnsureIdleTimer();
        return session;
    }

    void EnsureIdleTimer()
    {
        if (disposed) return;
        lock (configLock)
        {
            idleTimer ??= new Timer(_ => SweepIdle(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }
    }

    void SweepIdle()
    {
        var maxIdleMs = Math.Max(1, GetConfig().IdleMinutes) * 60_000L;
        var now = Environment.TickCount64;
        foreach (var pair in sessions)
        {
            if (now - Volatile.Read(ref pair.Value.LastUsedTicks) > maxIdleMs)
                _ = DestroyTaskAsync(pair.Key);
        }
        if (sessions.IsEmpty)
        {
            lock (configLock)
            {
                idleTimer?.Dispose();
                idleTimer = null;
            }
        }
    }

    public async Task DestroyTaskAsync(string taskId)
    {
        if (!sessions.TryRemove(taskId, out var session)) return;
        try
        {
            await RunDockerTextAsync(["rm", "-f", session.ContainerId], TimeSpan.FromSeconds(15), CancellationToken.None);
        }
        catch { }
        finally
        {
            session.Gate.Dispose();
        }
        if (sessions.IsEmpty)
        {
            lock (configLock)
            {
                idleTimer?.Dispose();
                idleTimer = null;
            }
        }
    }

    void RemoveContainerSync(string taskId)
    {
        if (!sessions.TryRemove(taskId, out var session)) return;
        try
        {
            using var p = Process.Start(new ProcessStartInfo("docker")
            {
                ArgumentList = { "rm", "-f", session.ContainerId },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p?.WaitForExit(5000);
        }
        catch { }
    }

    public async Task<ExecResult> ExecutePythonAsync(string taskId, string code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return new(false, -1, "", "", false, false, "Code is empty.");
        if (code.Length > 100_000) return new(false, -1, "", "", false, false, "Code exceeds 100 KB limit.");
        TaskSession session;
        try { session = await EnsureSessionAsync(taskId, ct); }
        catch (Exception ex) { return new(false, -1, "", "", false, false, ex.Message); }

        await session.Gate.WaitAsync(ct);
        try
        {
            session.LastUsedTicks = Environment.TickCount64;
            var secs = GetConfig().TimeoutSeconds;
            var args = new[] { "exec", "-i", "-w", "/workspace/work", session.ContainerId, "timeout", "--kill-after=3", secs.ToString(), "python3", "-E", "-s", "-" };
            return await RunProcessAsync("docker", args, Encoding.UTF8.GetBytes(code), TimeSpan.FromSeconds(secs + 10), ct);
        }
        finally { session.Gate.Release(); }
    }

    public async Task<ExecResult> ExecuteShellAsync(string taskId, string command, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command)) return new(false, -1, "", "", false, false, "Command is empty.");
        if (command.Length > 20_000) return new(false, -1, "", "", false, false, "Command exceeds 20 KB limit.");
        TaskSession session;
        try { session = await EnsureSessionAsync(taskId, ct); }
        catch (Exception ex) { return new(false, -1, "", "", false, false, ex.Message); }

        await session.Gate.WaitAsync(ct);
        try
        {
            session.LastUsedTicks = Environment.TickCount64;
            var secs = GetConfig().TimeoutSeconds;
            var args = new[] { "exec", "-w", "/workspace/work", session.ContainerId, "timeout", "--kill-after=3", secs.ToString(), "bash", "-c", command };
            return await RunProcessAsync("docker", args, null, TimeSpan.FromSeconds(secs + 10), ct);
        }
        finally { session.Gate.Release(); }
    }

    public async Task<(bool Ok, string? Error)> WriteWorkspaceFileAsync(string taskId, string relPath, byte[] bytes, CancellationToken ct)
    {
        if (!AiConversations.IsSafeRelativePath(relPath))
            return (false, "Invalid relative workspace path.");
        if (bytes.LongLength > AiConversations.MaxFileBytes)
            return (false, $"File exceeds {AiConversations.MaxFileBytes / (1024 * 1024)} MB limit.");
        TaskSession session;
        try { session = await EnsureSessionAsync(taskId, ct); }
        catch (Exception ex) { return (false, ex.Message); }

        const string writerPy = """
            import os, sys
            rel = sys.argv[1]
            root = os.path.realpath('/workspace')
            target = os.path.realpath(os.path.join(root, rel))
            if not target.startswith(root + os.sep):
                sys.stderr.write('Path escapes workspace\n')
                sys.exit(2)
            parent = os.path.dirname(target)
            os.makedirs(parent, exist_ok=True)
            if os.path.islink(target):
                sys.stderr.write('Symlink rejected\n')
                sys.exit(3)
            data = sys.stdin.buffer.read()
            fd = os.open(target, os.O_WRONLY | os.O_CREAT | os.O_TRUNC | getattr(os, 'O_NOFOLLOW', 0), 0o600)
            with os.fdopen(fd, 'wb') as f:
                f.write(data)
            """;
        await session.Gate.WaitAsync(ct);
        try
        {
            session.LastUsedTicks = Environment.TickCount64;
            var res = await RunProcessAsync("docker",
                ["exec", "-i", session.ContainerId, "python3", "-E", "-s", "-c", writerPy, relPath.Replace('\\', '/')],
                bytes, TimeSpan.FromSeconds(30), ct);
            return res.Ok ? (true, null) : (false, TrimLines(res.Stderr, 300));
        }
        finally { session.Gate.Release(); }
    }

    public async Task<(bool Ok, byte[]? Bytes, string? Error)> ReadWorkspaceFileAsync(string taskId, string relPath, long maxBytes, CancellationToken ct)
    {
        if (!AiConversations.IsSafeRelativePath(relPath))
            return (false, null, "Invalid relative workspace path.");
        if (!sessions.TryGetValue(taskId, out var session))
            return (false, null, "No active execution workspace for this task.");

        const string readerPy = """
            import os, sys, base64
            rel = sys.argv[1]
            limit = int(sys.argv[2])
            root = os.path.realpath('/workspace')
            full = os.path.join(root, rel)
            if os.path.islink(full):
                sys.stderr.write('Symlink rejected\n')
                sys.exit(3)
            target = os.path.realpath(full)
            if not target.startswith(root + os.sep) or not os.path.isfile(target):
                sys.stderr.write('File not found or escapes workspace\n')
                sys.exit(2)
            size = os.path.getsize(target)
            if size > limit:
                sys.stderr.write('File exceeds size limit\n')
                sys.exit(4)
            fd = os.open(target, os.O_RDONLY | getattr(os, 'O_NOFOLLOW', 0))
            with os.fdopen(fd, 'rb') as f:
                sys.stdout.buffer.write(base64.b64encode(f.read()))
            """;
        await session.Gate.WaitAsync(ct);
        try
        {
            session.LastUsedTicks = Environment.TickCount64;
            var args = new[] { "exec", session.ContainerId, "python3", "-E", "-s", "-c", readerPy, relPath.Replace('\\', '/'), maxBytes.ToString() };
            var start = new ProcessStartInfo("docker")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var proc = Process.Start(start) ?? throw new InvalidOperationException();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var stop = timeout.Token.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });
            var outTask = ReadStreamLimitedAsync(proc.StandardOutput.BaseStream, (int)(maxBytes * 4 / 3 + 1024), timeout.Token);
            var errTask = ReadStreamLimitedAsync(proc.StandardError.BaseStream, 4096, timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            var (outBytes, outTrunc) = await outTask;
            var (errBytes, _) = await errTask;
            if (proc.ExitCode != 0) return (false, null, TrimLines(Encoding.UTF8.GetString(errBytes), 300));
            if (outTrunc) return (false, null, "File exceeds size limit.");
            return (true, Convert.FromBase64String(Encoding.ASCII.GetString(outBytes)), null);
        }
        finally { session.Gate.Release(); }
    }

    public async Task<(bool Ok, string[] Files, string? Error)> ListWorkspaceFilesAsync(string taskId, CancellationToken ct)
    {
        if (!sessions.TryGetValue(taskId, out var session))
            return (true, [], null);

        const string listPy = """
            import os, json
            root = os.path.realpath('/workspace')
            out = []
            for dirpath, dirnames, filenames in os.walk(root):
                dirnames[:] = [d for d in dirnames if not os.path.islink(os.path.join(dirpath, d))]
                for fn in sorted(filenames):
                    fp = os.path.join(dirpath, fn)
                    if os.path.islink(fp): continue
                    rel = os.path.relpath(fp, root).replace(os.sep, '/')
                    out.append(rel)
                    if len(out) >= 200: break
            print(json.dumps(out))
            """;
        await session.Gate.WaitAsync(ct);
        try
        {
            session.LastUsedTicks = Environment.TickCount64;
            var res = await RunProcessAsync("docker",
                ["exec", session.ContainerId, "python3", "-E", "-s", "-c", listPy],
                null, TimeSpan.FromSeconds(15), ct);
            if (!res.Ok) return (false, [], TrimLines(res.Stderr, 300));
            var list = JsonSerializer.Deserialize<string[]>(res.Stdout.Trim()) ?? [];
            return (true, list, null);
        }
        finally { session.Gate.Release(); }
    }

    public bool HasActiveSession(string taskId) => sessions.ContainsKey(taskId);

    async Task<(bool Ok, string Output)> RunDockerTextAsync(string[] args, TimeSpan timeoutSpan, CancellationToken ct)
    {
        var res = await RunProcessAsync("docker", args, null, timeoutSpan, ct);
        return (res.Ok, res.Stdout);
    }

    static async Task<ExecResult> RunProcessAsync(string fileName, string[] args, byte[]? stdinBytes,
        TimeSpan timeoutSpan, CancellationToken ct)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdinBytes != null,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) start.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = start };
        try { proc.Start(); }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new(false, -1, "", "", false, false, ex.Message);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutSpan);
        using var stop = timeout.Token.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(true); }
            catch { }
        });

        try
        {
            var outTask = ReadStreamLimitedAsync(proc.StandardOutput.BaseStream, MaxOutputBytes, timeout.Token);
            var errTask = ReadStreamLimitedAsync(proc.StandardError.BaseStream, MaxOutputBytes, timeout.Token);
            if (stdinBytes != null)
            {
                await proc.StandardInput.BaseStream.WriteAsync(stdinBytes, timeout.Token);
                proc.StandardInput.Close();
            }
            await proc.WaitForExitAsync(timeout.Token);
            var (outBytes, outTrunc) = await outTask;
            var (errBytes, errTrunc) = await errTask;
            var timedOut = proc.ExitCode == 124 || proc.ExitCode == 137;
            return new(
                Ok: proc.ExitCode == 0,
                ExitCode: proc.ExitCode,
                Stdout: Encoding.UTF8.GetString(outBytes),
                Stderr: Encoding.UTF8.GetString(errBytes),
                TimedOut: timedOut,
                Truncated: outTrunc || errTrunc);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
            return new(false, -1, "", "", !ct.IsCancellationRequested, false,
                ct.IsCancellationRequested ? "Execution cancelled." : "Execution timed out.");
        }
        catch (Exception ex)
        {
            return new(false, -1, "", "", false, false, ex.Message);
        }
    }

    static async Task<(byte[] Bytes, bool Truncated)> ReadStreamLimitedAsync(Stream stream, int limit, CancellationToken ct)
    {
        var buf = new byte[4096];
        using var ms = new MemoryStream();
        var truncated = false;
        int read;
        while ((read = await stream.ReadAsync(buf, ct)) > 0)
        {
            var keep = Math.Min(read, limit - (int)ms.Length);
            if (keep > 0) ms.Write(buf, 0, keep);
            if (ms.Length >= limit && read > keep)
            {
                truncated = true;
                // Drain remaining bytes so child doesn't block on pipe write.
                while (await stream.ReadAsync(buf, ct) > 0) { }
                break;
            }
        }
        return (ms.ToArray(), truncated);
    }

    static string TrimLines(string text, int max) =>
        text.Length <= max ? text.Trim() : text[..max].Trim() + "…";

    public void Map(WebApplication app)
    {
        app.MapGet("/api/v1/ai/execution/status", async (CancellationToken ct) =>
            Results.Ok(await GetStatusAsync(ct)));
        app.MapGet("/api/v1/ai/execution/config", () => Results.Ok(GetConfig()));
        app.MapPut("/api/v1/ai/execution/config", (ConfigPatch input) =>
        {
            var (ok, error, saved) = SaveConfig(input);
            return ok ? Results.Ok(saved) : Results.BadRequest(new { error });
        });
        app.MapPost("/api/v1/ai/execution/setup", async (CancellationToken ct) =>
        {
            var (ok, message) = await SetupImageAsync(ct);
            var status = await GetStatusAsync(ct);
            return ok ? Results.Ok(new { ok, message, status }) : Results.Json(new { ok, error = message, status }, statusCode: 502);
        });
        app.MapPost("/api/v1/ai/execution/test", async (CancellationToken ct) =>
            Results.Ok(await TestEnvironmentAsync(ct)));
    }
}
