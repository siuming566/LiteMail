using MailKit.Security;

record Endpoint(string Host, int Port, string Security, string? Username = null)
{
    public bool Valid() => Uri.CheckHostName(Host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6
        && Port is >= 1 and <= 65535 && Security is "tls" or "starttls"
        && (Username == null || !Username.Any(char.IsControl));

    public SecureSocketOptions Mode() => Security switch
    {
        "tls" => SecureSocketOptions.SslOnConnect,
        "starttls" => SecureSocketOptions.StartTls,
        _ => throw new InvalidDataException("Unsupported connection security.")
    };
}

record Servers(Endpoint Incoming, Endpoint Outgoing, bool Separate = false, bool SaveSent = true,
    string? Sent = null, string? Archive = null, string? Trash = null)
{
    public bool Valid()
    {
        var folders = new[] { Sent, Archive, Trash }.Where(f => !string.IsNullOrEmpty(f)).ToArray();
        return Incoming?.Valid() == true && Outgoing?.Valid() == true
            && folders.All(f => !f!.Any(char.IsControl) && !f!.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
            && folders.Distinct(StringComparer.OrdinalIgnoreCase).Count() == folders.Length;
    }
}

record MailCredentials(string Password, Servers Servers, string? SmtpPassword)
{
    public static Account? Resolve(Account input, Account? old)
    {
        var servers = input.Servers;
        if (servers == null || !servers.Valid()) return null;
        var password = input.Secret;
        var smtp = servers.Separate ? input.SmtpPassword : null;
        // Never redirect a stored password to a changed login or server.
        if (string.IsNullOrEmpty(password))
        {
            if (servers.Incoming != old?.Servers?.Incoming ||
                (!servers.Separate && (old.Servers.Separate || servers.Outgoing != old.Servers.Outgoing)))
                return null;
            password = old.Secret;
        }
        if (servers.Separate && string.IsNullOrEmpty(smtp))
        {
            if (servers.Outgoing != old?.Servers?.Outgoing || !old.Servers.Separate) return null;
            smtp = old.SmtpPassword;
        }
        if (string.IsNullOrWhiteSpace(password) || servers.Separate && string.IsNullOrWhiteSpace(smtp)) return null;
        return input with { Secret = password, SmtpPassword = smtp };
    }
}
