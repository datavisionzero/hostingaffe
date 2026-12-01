using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hostingaffe.Api.Http;
using Hostingaffe.Infrastructure.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class McpTokenEndpointTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData("client_secret_post")]
    [InlineData("client_secret_basic")]
    public async Task Confidential_clients_authenticate_at_exchange_and_revoke_the_entire_grant(string method)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var instance = await McpTestInstance.StartAsync(postgres);
        using var created = await instance.Browser.PostAsJsonAsync(OAuthRegistration.RegistrationPath, new
        {
            client_name = "Confidential client",
            redirect_uris = new[] { McpTestInstance.Redirect },
            token_endpoint_auth_method = method
        }, ct);
        created.EnsureSuccessStatusCode();
        var registration = await created.Content.ReadFromJsonAsync<JsonElement>(ct);
        var client = registration.GetProperty("client_id").GetString()!;
        var secret = registration.GetProperty("client_secret").GetString()!;

        await using var db = Migrated.ContextFor(instance.ConnectionString);
        var user = await db.Users.AsNoTracking().SingleAsync(ct);
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var code = await new McpGrants(db, TimeProvider.System).AuthorizeAsync(user.Id, client, McpTestInstance.Redirect,
            McpTestInstance.Audience, McpOAuth.Scope, challenge, ct);
        var exchange = instance.CodeExchange(code, verifier);
        exchange.Remove("client_id");
        exchange.Remove("redirect_uri"); // OAuth 2.1 sends this only at authorization.
        using var wrong = await Post(OAuthRegistration.TokenPath, exchange, "incorrect");
        Assert.Equal("invalid_client", (await wrong.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString());
        using var allowed = await Post(OAuthRegistration.TokenPath, exchange, secret);
        allowed.EnsureSuccessStatusCode();
        var tokens = await allowed.Content.ReadFromJsonAsync<JsonElement>(ct);
        var refresh = tokens.GetProperty("refresh_token").GetString()!;
        using var revoked = await Post(OAuthRegistration.RevocationPath, new() { ["token"] = refresh }, secret);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);

        using var stale = await Post(OAuthRegistration.TokenPath, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh }, secret);
        Assert.Equal("invalid_grant", (await stale.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString());
        using var resource = new HttpRequestMessage(HttpMethod.Post, McpOAuth.Path);
        resource.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.GetProperty("access_token").GetString());
        using var rejected = await instance.Client.SendAsync(resource, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);

        async Task<HttpResponseMessage> Post(string url, Dictionary<string, string> values, string presentedSecret)
        {
            var fields = new Dictionary<string, string>(values);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (method == "client_secret_post")
            {
                fields["client_secret"] = presentedSecret;
                fields["client_id"] = client;
            }
            else
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{client}:{presentedSecret}")));
            }
            request.Content = new FormUrlEncodedContent(fields);
            return await instance.Browser.SendAsync(request, ct);
        }
    }
}
