using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hostingaffe.Api.Http;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class McpCredentialTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Both_protocols_challenge_for_credential_issuance_and_mismatched_headers_cannot_issue()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var ct = TestContext.Current.CancellationToken;
        foreach (var name in new[] { "create_token", "create_agent", "issue_machine_token",
            "create_user", "change_user_administrator", "reactivate_user", "resend_invitation", "request_email_change" })
        {
            foreach (var modern in new[] { true, false })
            {
                using var request = Request(name, modern);
                using var response = await instance.Client.SendAsync(request, ct);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                var challenge = Assert.Single(response.Headers.WwwAuthenticate);
                Assert.Contains("insufficient_scope", challenge.Parameter);
                Assert.Contains(McpOAuth.CredentialScope, challenge.Parameter);
            }
        }

        using var disguised = Request("create_token", modern: true, headerName: "read_version");
        using var refusal = await instance.Client.SendAsync(disguised, ct);
        Assert.Equal(HttpStatusCode.BadRequest, refusal.StatusCode);
        await using var database = Migrated.ContextFor(instance.ConnectionString);
        Assert.Equal(1, await database.Tokens.CountAsync(ct)); // Only the fixture's REST token.
    }

    [Fact]
    public async Task The_elevated_grant_issues_a_credential_without_storing_the_secret_in_the_replay_cache()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var ct = TestContext.Current.CancellationToken;
        instance.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await instance.IssueAsync($"{McpOAuth.Scope} {McpOAuth.CredentialScope}")).GetProperty("access_token").GetString());
        // An HTTP header on the envelope cannot make a secret replayable either.
        instance.Client.DefaultRequestHeaders.Add(IdempotencyMiddleware.Header, "envelope");
        var transport = new HttpClientTransport(new()
        {
            Endpoint = new Uri(McpTestInstance.Audience),
            TransportMode = HttpTransportMode.StreamableHttp
        }, instance.Client);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        var result = await client.CallToolAsync("create_token", cancellationToken: ct);
        Assert.False(result.IsError);
        var payload = JsonSerializer.Deserialize<JsonElement>(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.False(string.IsNullOrEmpty(payload.GetProperty("secret").GetString()));

        var invalid = await client.CallToolAsync("create_token",
            new Dictionary<string, object?> { ["idempotency_key"] = "mint" }, cancellationToken: ct);
        Assert.True(invalid.IsError);
        await using var database = Migrated.ContextFor(instance.ConnectionString);
        Assert.Equal(2, await database.Tokens.CountAsync(ct));
        Assert.False(await database.Idempotency.AnyAsync(ct));
    }

    private static HttpRequestMessage Request(string tool, bool modern, string? headerName = null)
    {
        var parameters = new Dictionary<string, object?> { ["name"] = tool, ["arguments"] = new { } };
        if (modern)
        {
            parameters["_meta"] = new Dictionary<string, object?>
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new { }
            };
        }
        var request = new HttpRequestMessage(HttpMethod.Post, McpOAuth.Path)
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = parameters })
        };
        request.Headers.Accept.ParseAdd("application/json,text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", modern ? "2026-07-28" : "2025-11-25");
        if (modern)
        {
            request.Headers.Add("Mcp-Method", "tools/call");
            request.Headers.Add("Mcp-Name", headerName ?? tool);
        }
        return request;
    }
}
