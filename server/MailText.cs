using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

static class MailText
{
    public static string Preview(string text)
    {
        var line = Regex.Replace(text, @"[\s\u200B\uFEFF]+", " ").Trim();
        if (line.Length <= 180) return line;
        return line[..(char.IsHighSurrogate(line[179]) ? 179 : 180)] + "…";
    }

    static readonly Regex Charset = new(
        """<meta\b[^>]*?\bcharset\s*=\s*["']?\s*([a-z0-9_-]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    static Encoding? LegacyEncoding(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        try
        {
            var encoding = Encoding.GetEncoding(name.Trim());
            return encoding.CodePage is 949 or 950 or 936 or 932 or 54936
                ? Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                : null;
        }
        catch (ArgumentException) { return null; }
    }

    public static string Decode(TextPart part)
    {
        if (LegacyEncoding(part.ContentType.Charset) is { } encoding)
        {
            try { return part.GetText(encoding); }
            catch (DecoderFallbackException) { /* Let MimeKit handle malformed data. */ }
        }
        return part.Text;
    }

    // Older cached bodies sometimes contain each original byte as a Latin-1 character.
    // Require a declared charset and a reversible conversion before repairing a preview.
    public static Mail Repair(Mail mail)
    {
        if (mail.Uid == 0 || mail.Html is not { } html) return mail;
        var name = Charset.Match(html, 0, Math.Min(html.Length, 8192)).Groups[1].Value;
        if (LegacyEncoding(name) is not { } encoding) return mail;

        string? ConvertText(string? text)
        {
            if (text == null || text.Any(c => c > 255) || !text.Any(c => c >= 128)) return text;
            try
            {
                var bytes = Encoding.Latin1.GetBytes(text);
                var decoded = encoding.GetString(bytes);
                if (decoded.Any(c => c is >= '\u3400' and <= '\u9fff' or >= '\uac00' and <= '\ud7af')
                    && bytes.AsSpan().SequenceEqual(encoding.GetBytes(decoded))) return decoded;
            }
            catch (DecoderFallbackException) { }
            catch (EncoderFallbackException) { }
            return text;
        }

        var result = ConvertText(html);
        return result == html ? mail : mail with { Html = result, Body = ConvertText(mail.Body) };
    }
}
