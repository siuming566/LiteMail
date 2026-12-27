using MailKit;
using System.Text.Json;

record Account(string Id, string Email, string Name, string Provider, string Secret,
    int Days = 365, int BodyDays = 90, bool Enabled = true, Servers? Servers = null, string? SmtpPassword = null)
{
    internal MicrosoftLogin? Microsoft { get; init; }
    public string Pack() => Microsoft?.Pack() ?? (Provider == "imap"
        ? JsonSerializer.Serialize(new MailCredentials(Secret, Servers!, SmtpPassword)) : Secret);

    public Account Restore(string value)
    {
        if (Provider != "imap") return this with { Secret = value };
        var login = JsonSerializer.Deserialize<MailCredentials>(value)!;
        return this with { Secret = login.Password, Servers = login.Servers, SmtpPassword = login.SmtpPassword };
    }

    public bool Test => Provider == "test";
    public string ImapHost => Provider switch
    {
        "microsoft" => "outlook.office365.com",
        "gmail" => "imap.gmail.com",
        "imap" => Servers!.Incoming.Host,
        "test" => TestHost,
        _ => "imap.mail.yahoo.com"
    };
    public string SmtpHost => Provider switch
    {
        "microsoft" => Microsoft!.Personal ? "smtp-mail.outlook.com" : "smtp.office365.com",
        "gmail" => "smtp.gmail.com",
        "imap" => Servers!.Outgoing.Host,
        "test" => TestHost,
        _ => "smtp.mail.yahoo.com"
    };
    static string TestHost => Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
        ? "greenmail" : "127.0.0.1";
    public int ImapPort => Servers?.Incoming.Port ?? (Test ? 3143 : 993);
    public int SmtpPort => Microsoft != null ? 587 : Servers?.Outgoing.Port ?? (Test ? 3025 : 465);
    public bool OAuth => Microsoft != null || Provider == "gmail" && Secret.StartsWith(GoogleLogin.Prefix, StringComparison.Ordinal);
    public async Task AuthenticateAsync(MailService client, CancellationToken ct)
    {
        if (OAuth)
        {
            var token = await (Microsoft?.Access(ct) ?? GoogleLogin.Access(this, ct));
            await client.AuthenticateAsync(new MailKit.Security.SaslMechanismOAuth2(Email, token), ct);
        }
        else
        {
            var smtp = client is MailKit.Net.Smtp.SmtpClient;
            var user = smtp ? Servers?.Outgoing.Username : Servers?.Incoming.Username;
            await client.AuthenticateAsync(string.IsNullOrEmpty(user) ? Email : user,
                smtp ? SmtpPassword ?? Secret : Secret, ct);
        }
    }
}

record Change(bool? Unread, bool? Flagged, string? Folder);
record FolderEdit(string Account, string Folder, string? NewName, bool Delete = false);
record Part(string Name, string Type, long Size);

record Mail
{
    public string Id { get; init; } = "";
    public string Account { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Name { get; init; } = "";
    public string From { get; init; } = "";
    public string To { get; init; } = "";
    public string Cc { get; init; } = "";
    public string Bcc { get; init; } = "";
    public string ReplyTo { get; init; } = "";
    public string? Identity { get; init; }
    public string Subject { get; init; } = "";
    public string MessageId { get; init; } = "";
    public string References { get; init; } = "";
    public string? GmailId { get; init; }
    public uint Validity { get; init; }
    public uint Uid { get; init; }
    public long Date { get; init; }
    public bool Unread { get; init; }
    public bool Flagged { get; init; }
    public Part[] Files { get; init; } = [];
    public string? Html { get; init; }
    public string? Body { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Preview { get; init; }
    public int Revision { get; init; }
    public Mail? Quote { get; init; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static Mail Parse(string value) => JsonSerializer.Deserialize<Mail>(value, Json) ?? throw new InvalidDataException();
    public string Encode() => JsonSerializer.Serialize(this, Json);
}
