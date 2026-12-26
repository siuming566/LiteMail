using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;
using System.Text.Json;

sealed class MicrosoftLogin
{
    const string ConsumerTenant = "9188040d-6c67-4c5b-b112-36a304b66dad";
    internal static readonly string[] Scopes =
        ["https://outlook.office.com/IMAP.AccessAsUser.All", "https://outlook.office.com/SMTP.Send"];
    static readonly SemaphoreSlim interactive = new(1);
    readonly SemaphoreSlim refresh = new(1);
    readonly Store store;
    readonly string id;
    internal record Grant(string ClientId, string HomeId, bool Personal, byte[] Cache);
    Grant grant;
    public bool Personal => grant.Personal;
    public string HomeId => grant.HomeId;
    public string Pack() => JsonSerializer.Serialize(grant);

    internal MicrosoftLogin(Store store, string id, Grant grant)
    {
        this.store = store;
        this.id = id;
        this.grant = grant;
    }

    internal static PublicClientApplicationBuilder Builder(string clientId) => PublicClientApplicationBuilder
        .Create(clientId)
        .WithAuthority(AzureCloudInstance.AzurePublic, AadAuthorityAudience.AzureAdAndPersonalMicrosoftAccount)
        .WithRedirectUri("http://localhost");

    internal static bool Matches(string email, string? username) =>
        email.Equals(username, StringComparison.OrdinalIgnoreCase);

    public static async Task<Grant> Authorize(string clientId, string email, CancellationToken ct,
        IPublicClientApplication? application = null, ICustomWebUi? browser = null)
    {
        if (!await interactive.WaitAsync(0, ct)) throw new InvalidOperationException("Sign-in already in progress.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var client = application ?? Builder(clientId).Build();
            byte[]? cache = null;
            client.UserTokenCache.SetAfterAccess(args =>
            {
                if (args.HasStateChanged) cache = args.TokenCache.SerializeMsalV3();
            });
            var request = client.AcquireTokenInteractive(Scopes).WithLoginHint(email);
            var result = await (browser == null ? request.WithUseEmbeddedWebView(false) : request.WithCustomWebUi(browser))
                .ExecuteAsync(timeout.Token);
            if (!Matches(email, result.Account.Username)) throw new InvalidDataException();
            return new(clientId, result.Account.HomeAccountId.Identifier,
                result.TenantId == ConsumerTenant, cache ?? throw new InvalidDataException());
        }
        finally { interactive.Release(); }
    }

    // Serialize silent acquisitions across IDLE, sync and delivery for this account.
    public async Task<string> Access(CancellationToken ct, IPublicClientApplication? application = null)
    {
        await refresh.WaitAsync(ct);
        try
        {
            var client = application ?? Builder(grant.ClientId).Build();
            client.UserTokenCache.SetBeforeAccess(args => args.TokenCache.DeserializeMsalV3(grant.Cache));
            client.UserTokenCache.SetAfterAccess(args =>
            {
                if (args.HasStateChanged) Rotate(args.TokenCache.SerializeMsalV3());
            });
            var account = await client.GetAccountAsync(grant.HomeId);
            if (account == null) throw new MsalUiRequiredException("missing_account", "Reconnect Microsoft.");
            var result = await client.AcquireTokenSilent(Scopes, account).ExecuteAsync(ct);
            if (result.Account.HomeAccountId.Identifier != grant.HomeId) throw new InvalidDataException();
            return result.AccessToken;
        }
        finally { refresh.Release(); }
    }

    internal void Rotate(byte[] cache)
    {
        var next = grant with { Cache = cache };
        store.RotateMicrosoft(id, this, JsonSerializer.Serialize(next), () => grant = next);
    }
}

sealed class MicrosoftSmtpException : Exception;
