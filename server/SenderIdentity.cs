using System.Text.Json;
using MimeKit;

record SenderIdentity(string Id, string Name, string Email, string ReplyTo = "", string Signature = "", bool Default = false)
{
    public static SenderIdentity Primary(Account account) => new("primary", account.Name, account.Email, Default: true);

    public bool Valid() => (Id == "primary" || Guid.TryParse(Id, out _)) && !string.IsNullOrWhiteSpace(Name) &&
        Name.Length <= 200 && !Name.Any(char.IsControl) && Address(Email) &&
        (ReplyTo == "" || Address(ReplyTo)) && Signature is { Length: <= 20000 };

    static bool Address(string value) => MailboxAddress.TryParse(value, out var address) && address.Address == value;
}

sealed partial class Store
{
    public SenderIdentity[] Identities(Account account)
    {
        var saved = (string?)Value("SELECT payload FROM identities WHERE account=@0", account.Id);
        return saved == null ? [SenderIdentity.Primary(account)] : JsonSerializer.Deserialize<SenderIdentity[]>(saved)!;
    }

    public void SaveIdentities(Account account, SenderIdentity[] identities) =>
        Exec("INSERT INTO identities VALUES(@0,@1) ON CONFLICT(account) DO UPDATE SET payload=@1",
            account.Id, JsonSerializer.Serialize(identities));
}
