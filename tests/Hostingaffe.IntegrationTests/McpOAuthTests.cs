using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hostingaffe.Api.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class McpOAuthTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Discovery_registration_and_consent_use_the_instance_and_the_signed_in_user()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var metadata = await instance.Client.GetFromJsonAsync<JsonElement>("/.well-known/oauth-authorization-server", Ct);
        Assert.Equal(McpTestInstance.Origin, metadata.GetProperty("issuer").GetString());
        Assert.Equal(McpTestInstance.Origin + "/api/oauth/token", metadata.GetProperty("token_endpoint").GetString());
        Assert.Contains("S256", metadata.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(e => e.GetString()));

        var (refused, _) = await instance.ConsentAsync(McpOAuth.Scope, "deny");
        var refusal = QueryHelpers.ParseQuery(refused.Query);
        Assert.Equal("access_denied", refusal["error"].ToString());
        Assert.False(refusal.ContainsKey("code"));

        var (callback, verifier) = await instance.ConsentAsync(McpOAuth.Scope, "allow");
        var code = QueryHelpers.ParseQuery(callback.Query)["code"].ToString();
        var exchange = instance.CodeExchange(code, verifier);
        // Only one of two simultaneous exchanges may redeem this code.
        var results = await Task.WhenAll(instance.PostTokenAsync(exchange), instance.PostTokenAsync(exchange));
        try
        {
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.BadRequest], results.Select(r => r.StatusCode).Order());
        }
        finally
        {
            foreach (var result in results) result.Dispose();
        }
    }

    [Theory]
    [InlineData("code_verifier", "an-incorrect-but-syntactically-valid-pkce-code-verifier")]
    [InlineData("redirect_uri", "http://127.0.0.1:49112/callback")]
    [InlineData("resource", "https://other.example.test/api/mcp")]
    [InlineData("client_id", "unregistered")]
    public async Task The_code_binds_the_client_callback_resource_and_pkce_verifier(string field, string wrong)
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var (callback, verifier) = await instance.ConsentAsync(McpOAuth.Scope, "allow");
        var values = instance.CodeExchange(QueryHelpers.ParseQuery(callback.Query)["code"].ToString(), verifier);
        values[field] = wrong;
        using var rejected = await instance.PostTokenAsync(values);
        Assert.True(rejected.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest);
        Assert.True((await rejected.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Refresh_rotates_and_replay_revokes_the_grant()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var refresh = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["client_id"] = instance.ClientId,
            ["refresh_token"] = instance.Tokens.GetProperty("refresh_token").GetString()!,
            ["resource"] = McpTestInstance.Audience
        };
        using var renewed = await instance.PostTokenAsync(refresh);
        renewed.EnsureSuccessStatusCode();
        var second = await renewed.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.NotEqual(refresh["refresh_token"], second.GetProperty("refresh_token").GetString());

        using var replay = await instance.PostTokenAsync(refresh);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        refresh["refresh_token"] = second.GetProperty("refresh_token").GetString()!;
        using var revoked = await instance.PostTokenAsync(refresh);
        Assert.Equal(HttpStatusCode.BadRequest, revoked.StatusCode);
    }

    [Fact]
    public async Task Only_a_local_MCP_grant_for_an_active_user_is_admitted()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        await Refused(null);
        await Refused(instance.LocalToken);
        await Refused(Guid.NewGuid().ToString());

        await using var context = Migrated.ContextFor(instance.ConnectionString);
        var user = await context.Users.SingleAsync(Ct);
        user.Deactivate();
        await context.SaveChangesAsync(Ct);
        await Refused(instance.Tokens.GetProperty("access_token").GetString());

        async Task Refused(string? bearer)
        {
            instance.Client.DefaultRequestHeaders.Authorization = bearer is null ? null : new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await instance.Client.PostAsJsonAsync(McpOAuth.Path, new { }, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var challenge = Assert.Single(response.Headers.WwwAuthenticate);
            Assert.Equal("Bearer", challenge.Scheme);
            Assert.Contains($"resource_metadata=\"{McpTestInstance.Origin}{McpOAuth.DiscoveryPath}\"", challenge.Parameter);
        }
    }
}
