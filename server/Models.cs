using MailKit;
using System.Text.Json;

record Account(string Id, string Email, string Name, string Provider, string Secret,
    int Days = 365, int BodyDays = 90, bool Enabled = true)
{
    public bool Test => Provider == "test";
    public string ImapHost => Test ? TestHost : Provider == "gmail" ? "imap.gmail.com" : "imap.mail.yahoo.com";
    public string SmtpHost => Test ? TestHost : Provider == "gmail" ? "smtp.gmail.com" : "smtp.mail.yahoo.com";
    static string TestHost => Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
        ? "greenmail" : "127.0.0.1";
    public int ImapPort => Test ? 3143 : 993;
    public int SmtpPort => Test ? 3025 : 465;
    public bool OAuth => Provider == "gmail" && Secret.StartsWith(GoogleLogin.Prefix, StringComparison.Ordinal);
    public async Task AuthenticateAsync(MailService client, CancellationToken ct)
    {
        if (OAuth)
            await client.AuthenticateAsync(new MailKit.Security.SaslMechanismOAuth2(Email, await GoogleLogin.Access(this, ct)), ct);
        else await client.AuthenticateAsync(Email, Secret, ct);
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
