using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

static class AiWebTools
{
    const int MaxBytes = 512 * 1024;
    const int MaxRedirects = 5;
    static readonly HttpClient webHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    { Timeout = TimeSpan.FromSeconds(15) };

    public static bool ContainsPrivateData(string query, IEnumerable<string> accountEmails, string? serviceToken)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        if (!string.IsNullOrEmpty(serviceToken) && query.Contains(serviceToken, StringComparison.Ordinal))
            return true;
        foreach (var email in accountEmails)
            if (!string.IsNullOrWhiteSpace(email) && query.Contains(email, StringComparison.OrdinalIgnoreCase))
                return true;
        if (Regex.IsMatch(query, @"(?i)(?:bearer\s+[a-z0-9\-._~+/]+=*|[a-z]:\\users\\|/home/|/etc/passwd|/data/config|access\.key|mail\.db)"))
            return true;
        return false;
    }

    public static bool IsBlockedAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.None) || ip.Equals(IPAddress.IPv6None))
            return true;

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
        {
            if (bytes[0] == 0 || bytes[0] == 10 || bytes[0] == 127) return true;
            if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) return true; // CGNAT 100.64.0.0/10
            if (bytes[0] == 169 && bytes[1] == 254) return true; // link-local / cloud metadata
            if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            if (bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2) return true;
            if (bytes[0] == 198 && (bytes[1] is 18 or 19 || (bytes[1] == 51 && bytes[2] == 100))) return true;
            if (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113) return true;
            if (bytes[0] >= 224) return true; // multicast & reserved
            return false;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal)
                return true;
            // fc00::/7 unique local
            if ((bytes[0] & 0xFE) == 0xFC) return true;
            return false;
        }
        return true;
    }

    public static async Task<(bool Ok, string? Error, Uri? Uri)> ValidatePublicUrlAsync(string rawUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(rawUrl?.Trim(), UriKind.Absolute, out var uri))
            return (false, "Invalid URL.", null);
        if (uri.Scheme is not ("http" or "https"))
            return (false, "Only HTTP and HTTPS URLs are allowed.", null);
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return (false, "URLs containing credentials are blocked.", null);
        var host = uri.DnsSafeHost.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || host == "localhost" ||
            host.EndsWith(".localhost") || host.EndsWith(".local") || host.EndsWith(".internal") ||
            host.EndsWith(".home.arpa"))
            return (false, "Local or internal destinations are blocked.", null);

        if (IPAddress.TryParse(host, out var literal))
        {
            if (IsBlockedAddress(literal))
                return (false, "Private or local IP addresses are blocked.", null);
            return (true, null, uri);
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct);
            if (addresses.Length == 0 || addresses.Any(IsBlockedAddress))
                return (false, "Destination resolves to a blocked private or local address.", null);
            return (true, null, uri);
        }
        catch (SocketException)
        {
            return (false, "Could not resolve hostname.", null);
        }
    }

    public static async Task<object> SearchAsync(string query, IEnumerable<string> accountEmails, string? serviceToken,
        Store store, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 300 || query.Any(char.IsControl))
            return new { error = "Invalid web search query." };
        if (ContainsPrivateData(query, accountEmails, serviceToken))
            return new { error = "Blocked: web search queries must not contain private account addresses, tokens or local paths." };

        // Optional deterministic endpoint for synthetic integration testing.
        var testUrl = Environment.GetEnvironmentVariable("LITEMAIL_AI_WEB_URL");
        if (!string.IsNullOrWhiteSpace(testUrl) && Uri.TryCreate(testUrl, UriKind.Absolute, out var endpoint))
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = JsonContent.Create(new { query })
            };
            using var res = await webHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) return new { error = "Web search service returned an error." };
            using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.Clone();
        }

        var result = await AiAssist.Search(new AiAssist.WebQuery(query), ct, store);
        if (result is Microsoft.AspNetCore.Http.IValueHttpResult valueResult)
            return valueResult.Value ?? new { error = "Empty web search result." };
        return new { error = "Web search unavailable. Configure Codex CLI for live web search." };
    }

    public static async Task<object> FetchPageAsync(string url, CancellationToken ct)
    {
        var current = url;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            var (ok, error, uri) = await ValidatePublicUrlAsync(current, ct);
            if (!ok || uri == null) return new { error = error ?? "Blocked URL." };

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("LiteMail-AI-Assist/1.0");
            req.Headers.Accept.ParseAdd("text/html,text/plain,application/json;q=0.9,*/*;q=0.5");

            HttpResponseMessage res;
            try
            {
                res = await webHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return new { error = "Failed to fetch URL: " + (ex is TaskCanceledException ? "timed out." : "network error.") };
            }

            using (res)
            {
                if ((int)res.StatusCode is >= 300 and < 400)
                {
                    if (hop == MaxRedirects) return new { error = "Too many redirects." };
                    var location = res.Headers.Location;
                    if (location == null) return new { error = "Redirect missing Location header." };
                    current = location.IsAbsoluteUri ? location.ToString() : new Uri(uri, location).ToString();
                    continue;
                }
                if (!res.IsSuccessStatusCode)
                    return new { error = $"HTTP {(int)res.StatusCode}" };
                var contentType = res.Content.Headers.ContentType?.MediaType ?? "";
                if (!string.IsNullOrEmpty(contentType) &&
                    !contentType.StartsWith("text/") &&
                    contentType != "application/json" &&
                    contentType != "application/xml" &&
                    contentType != "application/xhtml+xml")
                    return new { error = $"Unsupported content type: {contentType}" };

                await using var stream = await res.Content.ReadAsStreamAsync(ct);
                var buf = new byte[8192];
                using var ms = new MemoryStream();
                var truncated = false;
                int read;
                while ((read = await stream.ReadAsync(buf, ct)) > 0)
                {
                    if (ms.Length + read > MaxBytes)
                    {
                        ms.Write(buf, 0, (int)(MaxBytes - ms.Length));
                        truncated = true;
                        break;
                    }
                    ms.Write(buf, 0, read);
                }
                var text = Encoding.UTF8.GetString(ms.ToArray());
                if (contentType.Contains("html", StringComparison.OrdinalIgnoreCase))
                    text = StripHtml(text);
                return new { url = uri.ToString(), status = (int)res.StatusCode, truncated, text };
            }
        }
        return new { error = "Too many redirects." };
    }

    static string StripHtml(string html)
    {
        var cleaned = Regex.Replace(html, @"<(script|style|noscript|svg)[^>]*>.*?</\1>", " ",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking);
        cleaned = Regex.Replace(cleaned, @"<[^>]+>", " ", RegexOptions.NonBacktracking);
        cleaned = WebUtility.HtmlDecode(cleaned);
        cleaned = Regex.Replace(cleaned, @"\s+", " ", RegexOptions.NonBacktracking).Trim();
        return cleaned.Length > 24000 ? cleaned[..24000] + "…" : cleaned;
    }
}
