using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.AspNetCore.WebUtilities;
using System.Net.Http.Json;
using System.Text.Json;

// Every MSAL network request terminates in this fixture.
sealed class MicrosoftFixture : HttpMessageHandler, IMsalHttpClientFactory, ICustomWebUi
{
    public const string App = "11111111-1111-1111-1111-111111111111";
    public const string Email = "user@example.test";
    const string Tenant = "9188040d-6c67-4c5b-b112-36a304b66dad";
    const string User = "22222222-2222-2222-2222-222222222222";
    public bool Revoke;
    public int Refreshes;
    public IPublicClientApplication Client() => MicrosoftLogin.Builder(App)
        .WithInstanceDiscovery(false).WithHttpClientFactory(this).Build();
    public HttpClient GetHttpClient() => new(this, false);

    public Task<Uri> AcquireAuthorizationCodeAsync(Uri authorizationUri, Uri redirectUri, CancellationToken ct)
    {
        var query = QueryHelpers.ParseQuery(authorizationUri.Query);
        var scopes = query["scope"].ToString().Split(' ');
        if (!MicrosoftLogin.Scopes.All(scopes.Contains) || !scopes.Contains("offline_access") ||
            query["code_challenge_method"] != "S256" || redirectUri.Host != "localhost" ||
            !authorizationUri.AbsolutePath.StartsWith("/common/")) throw new Exception("Unexpected OAuth request");
        return Task.FromResult(new Uri(QueryHelpers.AddQueryString(redirectUri.ToString() + "?code=fixture", "state", query["state"])));
    }

    static string Encode(object value) => WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(value));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!request.RequestUri.AbsolutePath.EndsWith("/token")) throw new Exception(request.RequestUri.AbsolutePath);
        var form = QueryHelpers.ParseQuery(await request.Content.ReadAsStringAsync(ct));
        var refresh = form["grant_type"] == "refresh_token";
        if (refresh)
        {
            Refreshes++;
            if (Revoke) return new(System.Net.HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "invalid_grant", error_description = "Revoked" }) };
        }
        else if (!form.ContainsKey("code_verifier")) throw new Exception("Missing verifier");
        var claims = new { tid = Tenant, oid = User, sub = User, preferred_username = Email, aud = App };
        return new() { Content = JsonContent.Create(new
        {
            token_type = "Bearer", scope = string.Join(' ', MicrosoftLogin.Scopes),
            expires_in = 1, access_token = refresh ? "renewed" : "initial",
            refresh_token = refresh ? "rotated-fixture" : "first-fixture",
            client_info = Encode(new { uid = User, utid = Tenant }),
            id_token = Encode(new { typ = "JWT" }) + "." + Encode(claims) + ".fixture"
        }) };
    }
}
