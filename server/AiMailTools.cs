using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

static class AiMailTools
{
    public static string? Str(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()?.Trim() : null;

    public static bool? Bool(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var el)
            ? el.ValueKind == JsonValueKind.True ? true : el.ValueKind == JsonValueKind.False ? false : null
            : null;

    public static int? Int(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var el) &&
        el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : null;

    public static string[] StrArray(JsonElement args, string key)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var el)) return [];
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString()?.Trim();
            return string.IsNullOrEmpty(s) ? [] : [s];
        }
        if (el.ValueKind != JsonValueKind.Array) return [];
        return el.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString()!.Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string CleanBody(Mail m)
    {
        if (!string.IsNullOrWhiteSpace(m.Body)) return m.Body;
        if (string.IsNullOrWhiteSpace(m.Html)) return "";
        return HtmlText(m.Html);
    }

    internal static string HtmlText(string text)
    {
        // Match each closing tag explicitly. NonBacktracking does not support backreferences.
        foreach (var tag in new[] { "script", "style", "noscript", "svg" })
            text = Regex.Replace(text, $@"<{tag}\b[^>]*>.*?</{tag}\s*>", " ",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking);
        text = Regex.Replace(text, @"<br\s*/?>|</p>|</div>|</tr>|</li>", "\n",
            RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
        text = Regex.Replace(text, @"<[^>]+>", " ", RegexOptions.NonBacktracking);
        text = System.Net.WebUtility.HtmlDecode(text);
        return Regex.Replace(text, @"[ \t]+", " ", RegexOptions.NonBacktracking).Trim();
    }

    public static string ResolveAccountId(Mailbox mailbox, string? explicitAccount, string? defaultAccountId)
    {
        if (!string.IsNullOrWhiteSpace(explicitAccount))
        {
            var accounts = mailbox.AgentAccounts();
            var match = accounts.FirstOrDefault(a =>
                a.Id.Equals(explicitAccount, StringComparison.OrdinalIgnoreCase) ||
                a.Email.Equals(explicitAccount, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match.Id;
        }
        if (!string.IsNullOrWhiteSpace(defaultAccountId) && mailbox.AgentAccount(defaultAccountId) != null)
            return defaultAccountId;
        return mailbox.AgentAccounts().FirstOrDefault()?.Id ?? "";
    }

    public static object ExtractTextPreview(string name, string contentType, byte[] bytes)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        var isText = ext is ".txt" or ".csv" or ".tsv" or ".json" or ".xml" or ".md" or ".log" or ".html" or ".htm" or ".eml" ||
                     contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                     contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                     contentType.Contains("xml", StringComparison.OrdinalIgnoreCase);
        if (!isText)
            return new { name, contentType, size = bytes.Length, extracted = false, note = "Binary attachment. Use Python in the isolated Docker runner (if available) to parse it." };
        var text = Encoding.UTF8.GetString(bytes);
        var truncated = text.Length > 16000;
        return new
        {
            name,
            contentType,
            size = bytes.Length,
            extracted = true,
            truncated,
            text = truncated ? text[..16000] + "…" : text
        };
    }

    public static string FormatDraftAddresses(string[] addresses, string fallback = "")
    {
        if (addresses.Length == 0) return fallback;
        return string.Join(", ", addresses);
    }

    public static Mail BuildQuote(Mail original) => new()
    {
        Id = original.Id,
        Account = original.Account,
        Name = original.Name,
        From = original.From,
        To = original.To,
        Cc = original.Cc,
        Subject = original.Subject,
        MessageId = original.MessageId,
        References = original.References,
        Date = original.Date,
        Body = CleanBody(original)
    };

    public static object SummarizeMail(Mail m) => new
    {
        id = m.Id,
        account = m.Account,
        folder = m.Folder,
        name = m.Name,
        from = m.From,
        to = m.To,
        cc = m.Cc,
        subject = m.Subject,
        date = DateTimeOffset.FromUnixTimeMilliseconds(m.Date).ToString("O"),
        unread = m.Unread,
        flagged = m.Flagged,
        preview = m.Preview ?? (m.Body != null ? MailText.Preview(m.Body) : null),
        attachments = m.Files.Select((f, i) => new { index = i, name = f.Name, type = f.Type, size = f.Size }).ToArray()
    };

    public static string BuildReplySubject(string subject, bool forward)
    {
        var prefix = forward ? "Fwd:" : "Re:";
        var s = (subject ?? "").Trim();
        if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return s;
        return string.IsNullOrEmpty(s) ? prefix : $"{prefix} {s}";
    }

    public static string[] SplitEmails(string value) =>
        (value ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(raw =>
            {
                var start = raw.IndexOf('<');
                var end = raw.IndexOf('>');
                return start >= 0 && end > start ? raw[(start + 1)..end].Trim() : raw;
            })
            .Where(s => s.Contains('@'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
