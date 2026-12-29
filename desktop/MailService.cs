using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

// Only API data crosses this boundary. The privileged shell always runs packaged code.
internal sealed class MailService : IDisposable
{
    readonly HttpClient client;
    readonly string? localKey;

    MailService(Uri address, string? key)
    {
        localKey = key;
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        if (key != null)
        {
            handler.UseProxy = false;
            handler.ConnectCallback = VerifyLoopback;
            handler.ConnectTimeout = TimeSpan.FromSeconds(4);
        }
        client = new HttpClient(handler) { BaseAddress = address };
    }

    public static async Task<MailService?> Open(string[] args)
    {
        if (args is ["--demo"]) return null;
        if (args is ["--remote", var url] && Uri.TryCreate(url, UriKind.Absolute, out var address)
            && address.Scheme == "https" && address.PathAndQuery == "/" && address.Fragment == ""
            && address.UserInfo == "" && address.Port > 0)
            return new MailService(address, null);
        if (args is not ([] or ["--local"]))
            throw new ArgumentException("Use --demo, --local or --remote https://your-server.");

        if (!ushort.TryParse(Environment.GetEnvironmentVariable("LITEMAIL_PORT") ?? "8080", out var port) || port == 0)
            throw new ArgumentException("Invalid LITEMAIL_PORT.");
        var data = Environment.GetEnvironmentVariable("LITEMAIL_DATA_DIR")
            ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "data"));
        if (!Path.IsPathFullyQualified(data)) throw new ArgumentException("LITEMAIL_DATA_DIR must be absolute.");

        // Probe before spawning. The server also holds an exclusive data lock.
        using var child = await IsListening(port) ? null : StartServer(data);
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (child?.HasExited == true)
                throw new InvalidOperationException("Local service stopped. Check the configured data folder, port and running instances.");
            if (child == null || await IsListening(port))
            {
                var key = Environment.GetEnvironmentVariable("LITEMAIL_TOKEN");
                var path = Path.Combine(data, "config", "access.key");
                if (key == null && File.Exists(path)) key = File.ReadAllText(path).Trim();
                if (!string.IsNullOrWhiteSpace(key))
                {
                    var service = new MailService(new Uri($"http://127.0.0.1:{port}/"), key);
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                        using var response = await service.client.GetAsync("/health", timeout.Token);
                        if (response.IsSuccessStatusCode) return service;
                    }
                    catch (HttpRequestException) { }
                    catch (OperationCanceledException) { }
                    service.Dispose();
                }
                throw new InvalidOperationException($"Cannot verify the service on port {port}. Check LITEMAIL_PORT, LITEMAIL_DATA_DIR and the access key.");
            }
            await Task.Delay(150);
        }
        throw new TimeoutException("The local service did not start in time.");
    }

    static Process StartServer(string data)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "server", "LiteMail.Server.exe");
        if (!File.Exists(file)) throw new FileNotFoundException("Install the server folder beside LiteMail.exe.");
        var start = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        start.Environment["LITEMAIL_MODE"] = "service";
        start.Environment["LITEMAIL_DATA_DIR"] = data;
        start.Environment["LITEMAIL_PARENT_PID"] = Environment.ProcessId.ToString();
        return Process.Start(start) ?? throw new InvalidOperationException("Cannot start the local service.");
    }

    static async Task<bool> IsListening(int port)
    {
        using var probe = new TcpClient();
        try { await probe.ConnectAsync(IPAddress.Loopback, port); return true; }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) { return false; }
    }

    // Prove possession before forwarding a bearer token, even after a service restart
    // or a port takeover. Probe and authenticated requests use the very same socket.
    async ValueTask<Stream> VerifyLoopback(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, ct);
            using var probe = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
                ConnectCallback = (_, _) => ValueTask.FromResult<Stream>(new NetworkStream(socket, ownsSocket: false))
            }) { BaseAddress = client.BaseAddress, MaxResponseContentBufferSize = 4096 };
            var challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var bytes = await probe.GetByteArrayAsync("/health?challenge=" + challenge, ct);
            using var json = JsonDocument.Parse(bytes);
            var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(localKey!), Encoding.UTF8.GetBytes(challenge));
            var root = json.RootElement;
            if (root.GetProperty("mode").GetString() != "service"
                || root.GetProperty("proof").GetString() != Convert.ToBase64String(expected))
                throw new HttpRequestException("Service verification failed.");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static async Task Attach(CoreWebView2 core, bool local, Func<Task<MailService?>> connect)
    {
        var authorized = local ? "true" : "false";
        await core.AddScriptToExecuteOnDocumentCreatedAsync(
            $"window.liteMailService = true; window.liteMailAuthorized = {authorized};");
        // Virtual host file mapping bypasses WebResourceRequested, including fetch().
        // Keep the same origin and serve only the files in this build's manifest.
        core.ClearVirtualHostNameToFolderMapping(new Uri(MailWindow.Home).Host);
        var assets = new Dictionary<string, (string File, string Type)>();
        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var type = Path.GetExtension(file) switch
            {
                ".html" => "text/html", ".js" => "text/javascript", ".css" => "text/css",
                ".ico" => "image/x-icon", _ => null
            };
            if (type != null) assets[MailWindow.Home + Path.GetRelativePath(root, file).Replace('\\', '/')] = (file, type);
        }
        core.AddWebResourceRequestedFilter(MailWindow.Home + "*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.Document);
        core.WebResourceRequested += (sender, e) => Forward((CoreWebView2)sender!, e, assets, connect);
    }

    static async void Forward(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs e,
        Dictionary<string, (string File, string Type)> assets, Func<Task<MailService?>> connect)
    {
        using var deferral = e.GetDeferral();
        const string headers = "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n";
        Stream? body = null;
        try
        {
            var request = e.Request;
            if (request.Method == "GET" && assets.TryGetValue(request.Uri, out var asset))
            {
                e.Response = core.Environment.CreateWebResourceResponse(File.OpenRead(asset.File),
                    200, "OK", headers + "Content-Type: " + asset.Type + "; charset=utf-8");
                return;
            }
            var uri = new Uri(request.Uri);
            if (core.Source != MailWindow.Home + "index.html"
                || e.ResourceContext is not (CoreWebView2WebResourceContext.Fetch or CoreWebView2WebResourceContext.XmlHttpRequest)
                || !request.Uri.StartsWith(MailWindow.Home, StringComparison.Ordinal)
                || !(uri.AbsolutePath.StartsWith("/api/v1/", StringComparison.Ordinal) || uri.PathAndQuery == "/health"))
            {
                e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Forbidden", headers);
                return;
            }
            // Packaged assets are available immediately. Only validated API requests wait for the service.
            var service = await connect() ?? throw new InvalidOperationException("Service unavailable.");
            using var outgoing = new HttpRequestMessage(new HttpMethod(request.Method), uri.PathAndQuery);
            if (service.localKey != null) outgoing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", service.localKey);
            else if (request.Headers.Contains("Authorization"))
                outgoing.Headers.Authorization = AuthenticationHeaderValue.Parse(request.Headers.GetHeader("Authorization"));
            if (request.Content is { } content)
            {
                outgoing.Content = new StreamContent(content);
                if (request.Headers.Contains("Content-Type"))
                    outgoing.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(request.Headers.GetHeader("Content-Type"));
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            using var response = await service.client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            // WebView2 requires complete, seekable content when the deferral ends.
            // Spool large/unknown binary transfers to a delete-on-close stream.
            var json = response.Content.Headers.ContentType?.MediaType == "application/json";
            body = json || response.Content.Headers.ContentLength <= 1024 * 1024
                ? new MemoryStream()
                : new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await response.Content.CopyToAsync(body, timeout.Token);
            body.Position = 0;
            var type = json ? "application/json" : "application/octet-stream";
            const string unreadHeader = "X-LiteMail-Activity-Unread";
            var activityHeader = response.Headers.TryGetValues(unreadHeader, out var values) &&
                int.TryParse(values.FirstOrDefault(), out var count) && count >= 0
                ? $"{unreadHeader}: {count}\r\n" : "";
            e.Response = core.Environment.CreateWebResourceResponse(body, (int)response.StatusCode,
                response.IsSuccessStatusCode ? "OK" : "Error", headers + activityHeader + "Content-Type: " + type);
        }
        catch (Exception)
        {
            body?.Dispose();
            try { e.Response = core.Environment.CreateWebResourceResponse(null, 502, "Service unavailable", headers); }
            catch (InvalidOperationException) { /* Closed during request. */ }
        }
    }

    public record Arrival(long Count, string Sender, string Subject);
    public async Task<Arrival> Arrivals(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/arrivals");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return System.Text.Json.JsonSerializer.Deserialize<Arrival>(
            await response.Content.ReadAsStringAsync(token), System.Text.Json.JsonSerializerOptions.Web)!;
    }

    public void Dispose() => client.Dispose();
}
