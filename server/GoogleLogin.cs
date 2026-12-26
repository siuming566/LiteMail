using System.Collections.Concurrent;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;

static class GoogleLogin
{
    public const string Prefix = "oauth:";
    static readonly ConcurrentDictionary<string, UserCredential> cache = new();
    static readonly HttpClient profile = new(new HttpClientHandler { AllowAutoRedirect = false });
    static readonly SemaphoreSlim login = new(1, 1);

    public static async Task<string> Authorize(string file, string email, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(file))
            throw new InvalidOperationException();
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(file, ct));
        var installed = json.RootElement.GetProperty("installed");
        var secrets = new ClientSecrets
        {
            ClientId = installed.GetProperty("client_id").GetString() ?? throw new InvalidDataException(),
            ClientSecret = installed.GetProperty("client_secret").GetString() ?? throw new InvalidDataException()
        };
        if (!await login.WaitAsync(0, ct)) throw new InvalidOperationException();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            // No FileDataStore. Only the protected account record may retain a refresh token.
            using var flow = new PkceGoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
            {
                ClientSecrets = secrets,
                LoginHint = email,
                Prompt = "consent",
                Scopes = ["https://mail.google.com/", "https://www.googleapis.com/auth/userinfo.email"]
            });
            var app = new AuthorizationCodeInstalledApp(flow, new LocalServerCodeReceiver());
            var user = await app.AuthorizeAsync(email, timeout.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/oauth2/v2/userinfo");
            request.Headers.Authorization = new("Bearer", user.Token.AccessToken);
            using var response = await profile.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            if (!result.RootElement.GetProperty("verified_email").GetBoolean() ||
                !email.Equals(result.RootElement.GetProperty("email").GetString() ?? throw new InvalidDataException(), StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(user.Token.RefreshToken))
                throw new InvalidOperationException();
            return Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                new Grant(secrets.ClientId, secrets.ClientSecret, user.Token.RefreshToken)));
        }
        finally { login.Release(); }
    }

    record Grant(string ClientId, string ClientSecret, string RefreshToken);
    public static Task<string> Access(Account a, CancellationToken ct)
    {
        var credential = cache.AddOrUpdate(a.Id, _ => Create(a), (_, previous) =>
            previous.UserId == Key(a) ? previous : Create(a));
        return credential.GetAccessTokenForRequestAsync(cancellationToken: ct);
    }

    static string Key(Account a) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(a.Secret)));

    static UserCredential Create(Account a)
    {
        var grant = JsonSerializer.Deserialize<Grant>(Convert.FromBase64String(a.Secret[Prefix.Length..]))!;
        var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets { ClientId = grant.ClientId, ClientSecret = grant.ClientSecret }
        });
        return new UserCredential(flow, Key(a), new TokenResponse { RefreshToken = grant.RefreshToken });
    }
}
