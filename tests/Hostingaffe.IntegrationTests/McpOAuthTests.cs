using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Hostingaffe.Api.Http;
using Microsoft.EntityFrameworkCore;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class McpOAuthTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Only_a_scoped_access_token_for_this_resource_and_active_local_user_is_admitted()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        using var untrusted = RSA.Create(2048);
        await Refused(null, HttpStatusCode.Unauthorized, null);
        await Refused(instance.LocalToken, HttpStatusCode.Unauthorized, "invalid_token");
        await Refused(instance.Issue(issuer: "https://other.example.test"), HttpStatusCode.Unauthorized, "invalid_token");
        await Refused(instance.Issue(audience: McpTestInstance.Origin), HttpStatusCode.Unauthorized, "invalid_token");
        await Refused(instance.Issue(type: "JWT"), HttpStatusCode.Unauthorized, "invalid_token");
        await Refused(instance.Issue(expired: true), HttpStatusCode.Unauthorized, "invalid_token");
        await Refused(instance.Issue(signer: untrusted), HttpStatusCode.Unauthorized, "invalid_token");
        await Refused(instance.Issue(subject: "Person"), HttpStatusCode.Unauthorized, "invalid_token");
        await Refused(instance.Issue(clientId: "person"), HttpStatusCode.Unauthorized, "invalid_token");
        await Refused(instance.Issue(scope: McpOAuth.Scope + ".other", type: "application/at+JWT"),
            HttpStatusCode.Forbidden, "insufficient_scope");

        await using var context = Migrated.ContextFor(instance.ConnectionString);
        var user = await context.Users.SingleAsync(TestContext.Current.CancellationToken);
        user.Deactivate();
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        await Refused(instance.Issue(), HttpStatusCode.Unauthorized, "invalid_token");

        async Task Refused(string? bearer, HttpStatusCode status, string? error)
        {
            instance.Client.DefaultRequestHeaders.Authorization = bearer is null ? null : new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await instance.Client.PostAsJsonAsync(McpOAuth.Path, new { }, TestContext.Current.CancellationToken);
            Assert.Equal(status, response.StatusCode);
            var challenge = Assert.Single(response.Headers.WwwAuthenticate);
            Assert.Equal("Bearer", challenge.Scheme);
            Assert.Contains($"resource_metadata=\"{McpTestInstance.Origin}{McpOAuth.DiscoveryPath}\"", challenge.Parameter);
            Assert.Contains($"scope=\"{McpOAuth.Scope}\"", challenge.Parameter);
            if (error is not null) Assert.Contains($"error=\"{error}\"", challenge.Parameter);
        }
    }
}
