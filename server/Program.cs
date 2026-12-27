using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using System.Text;

if (args is ["--healthcheck"])
{
    using var client = new HttpClient();
    await client.GetStringAsync("http://127.0.0.1:8080/health");
    return;
}

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var home = AppContext.BaseDirectory;
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = home,
    WebRootPath = Path.Combine(home, "wwwroot")
});
var container = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
var port = builder.Configuration.GetValue("LITEMAIL_PORT", 8080);
if (port is < 1 or > 65535) throw new InvalidOperationException("Invalid LITEMAIL_PORT.");
builder.WebHost.ConfigureKestrel(options =>
{
    if (container) options.ListenAnyIP(port);
    else options.Listen(System.Net.IPAddress.Loopback, port);
});

var configured = builder.Configuration["LITEMAIL_DATA_DIR"];
if (string.IsNullOrWhiteSpace(configured))
{
    // The release layout is <root>/bin/server beside <root>/data.
    var directory = new DirectoryInfo(home);
    if (container) configured = "/data";
    else if (directory.Name == "server" && directory.Parent?.Name == "bin")
        configured = Path.Combine(home, "..", "..", "data");
    else throw new InvalidOperationException("Set LITEMAIL_DATA_DIR to an absolute data directory.");
}
if (!Path.IsPathFullyQualified(configured))
    throw new InvalidOperationException("LITEMAIL_DATA_DIR must be absolute.");
var data = Path.GetFullPath(configured);
var relative = Path.GetRelativePath(home, data);
if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar))
    throw new InvalidOperationException("Keep data outside the server and web asset directories.");

string[] folders = ["config", "database", "mail", "attachments", "drafts", "outbox", "cache", "logs"];
foreach (var name in folders) Directory.CreateDirectory(Path.Combine(data, name));
// Keep ownership for the process lifetime. A leftover file is harmless after shutdown.
using var owner = File.Open(Path.Combine(data, "config", "server.lock"),
    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);


var mode = builder.Configuration["LITEMAIL_MODE"] ?? "service";
if (mode is not ("demo" or "service")) throw new InvalidOperationException("Invalid LITEMAIL_MODE");
var test = builder.Configuration["LITEMAIL_TEST"] == "1";
builder.Logging.ClearProviders();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull);
var token = "";
if (mode == "service")
{
    var path = Path.Combine(data, "config", "access.key");
    token = builder.Configuration["LITEMAIL_TOKEN"] ?? "";
    if (token == "")
    {
        if (!File.Exists(path))
        {
            var bytes = Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            if (OperatingSystem.IsWindows())
            {
                var acl = new System.Security.AccessControl.FileSecurity();
                acl.SetAccessRuleProtection(true, false);
                acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                    System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
                using var key = new FileInfo(path).Create(FileMode.CreateNew,
                    System.Security.AccessControl.FileSystemRights.Write, FileShare.None,4096,FileOptions.None,acl);
                key.Write(bytes);
            }
            else
            {
                using var key = new FileStream(path,new FileStreamOptions {
                    Mode=FileMode.CreateNew, Access=FileAccess.Write,
                    UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite
                });
                key.Write(bytes);
            }
        }
        token = File.ReadAllText(path).Trim();
    }
    if (token.Length < 32) throw new InvalidOperationException("Use a random token of at least 32 characters.");
    var keyDirectory = Directory.CreateDirectory(Path.Combine(data, "config", "keys"));
    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(keyDirectory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var keys = builder.Services.AddDataProtection().SetApplicationName("LiteMail")
        .PersistKeysToFileSystem(keyDirectory);
    if (OperatingSystem.IsWindows()) keys.ProtectKeysWithDpapi();
    builder.Services.AddSingleton(sp => new Store(data, sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("Accounts.v1")));
    builder.Services.AddSingleton<Outgoing>();
    builder.Services.AddSingleton(sp => new Mailbox(sp.GetRequiredService<Store>(), sp.GetRequiredService<Outgoing>(), data, test));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<Mailbox>());
    builder.Services.AddSingleton(sp => new AutomationStore(sp.GetRequiredService<Store>()));
    builder.Services.AddSingleton(sp => new AiProviders(
        sp.GetRequiredService<Store>(),
        sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("AiProfiles.v1"),
        Path.Combine(data, "config")));
    builder.Services.AddSingleton<IAutomationClock>(SystemAutomationClock.Instance);
    builder.Services.AddSingleton<AutomationCompiler>();
    builder.Services.AddSingleton<AutomationEngine>();
    builder.Services.AddSingleton<AutomationWorker>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AutomationWorker>());
    builder.Services.AddSingleton<AutomationEndpoints>();
}
var app = builder.Build();
app.Use(async (ctx, next) =>
{
    var headers = ctx.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    // The sandboxed reader document is embedded by the same-origin mailbox and composer.
    var ancestors = ctx.Request.Path == "/message.html" ? "'self'" : "'none'";
    headers.ContentSecurityPolicy = $"frame-ancestors {ancestors}; object-src 'none'; base-uri 'none'";
    if (ctx.Request.Path.StartsWithSegments("/api"))
    {
        headers.CacheControl = "no-store";
        if (mode != "service" || !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(ctx.Request.Headers.Authorization.ToString()), Encoding.UTF8.GetBytes("Bearer " + token)))
        {
            ctx.Response.StatusCode = 401;
            return;
        }
    }
    try { await next(); }
    catch (Exception ex) when (!ctx.Response.HasStarted)
    {
        Console.Error.WriteLine("Request failed ({0})", ex.GetType().Name);
        ctx.Response.StatusCode = ex is BadHttpRequestException or System.Text.Json.JsonException ? 400 : 502;
        await ctx.Response.WriteAsJsonAsync(new { error = "Request failed. Check account status and refresh." });
    }
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/health", (string? challenge) => new
{
    status = "ok",
    mode,
    test,
    proof = mode == "service" && challenge?.Length == 32
        ? Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(challenge))) : null
});
if (mode == "service")
{
    var store = app.Services.GetRequiredService<Store>();
    store.Initialize();
    if (store.Accounts().Any(a => a.Test != test)) throw new InvalidOperationException("Use separate test and provider stores.");
    if (!test && store.Accounts().Any(a => a.Provider is not ("gmail" or "yahoo" or "imap" or "microsoft")))
        throw new InvalidOperationException("Unsupported mail provider. Use a separate data directory.");
    // Optional first-run identities are private data. No connections until credentials are entered.
    var setup = Path.Combine(data, "config", "accounts.json");
    Preset[]? presets = null;
    if (!test && File.Exists(setup))
    {
        presets = System.Text.Json.JsonSerializer.Deserialize<Preset[]>(File.ReadAllText(setup), Mail.Json);
    }
    if (presets != null && store.Accounts().Count == 0)
    {
        store.Atomic(() =>
        {
            foreach (var preset in presets)
            {
                if (preset.Provider is not ("gmail" or "yahoo") ||
                    !MimeKit.MailboxAddress.TryParse(preset.Email, out var address) || address.Address != preset.Email)
                    throw new InvalidDataException("Invalid account preset.");
                store.SaveAccount(new Account(Guid.NewGuid().ToString(), preset.Email, preset.Email, preset.Provider, "", Enabled: false));
            }
        });
    }
    var apiGroup = app.MapGroup("/api/v1");
    app.Services.GetRequiredService<Mailbox>().Map(apiGroup, presets);
    app.Services.GetRequiredService<AutomationEndpoints>().Map(apiGroup);
    var aiProviders = app.Services.GetRequiredService<AiProviders>();
    aiProviders.Map(app);
    var aiConversations = new AiConversations(store, data);
    aiConversations.CleanupTemporaryOutputs();
    app.Lifetime.ApplicationStopped.Register(aiConversations.CleanupTemporaryOutputs);
    var aiExecution = new AiExecution(data);
    app.Lifetime.ApplicationStopping.Register(() => aiExecution.Dispose());
    aiExecution.Map(app);
    var aiTools = new AiTools(app.Services.GetRequiredService<Mailbox>(), store, aiConversations, aiExecution, token);
    new AiAgent(app.Services.GetRequiredService<Mailbox>(), aiProviders, aiConversations, aiExecution, aiTools).Map(app);
    app.MapGet("/api/v1/ai/usage", () => Results.Ok(AiAssist.Totals(store)));

    if (builder.Configuration["LITEMAIL_PARENT_PID"] is { } pid)
    {
        using var parent = System.Diagnostics.Process.GetProcessById(int.Parse(pid));
        parent.EnableRaisingEvents = true;
        parent.Exited += (_, _) => app.Lifetime.StopApplication();
        if (!parent.HasExited) app.Run();
        return;
    }
}
app.Run();

record Preset(string Email, string Provider);
