using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hostingaffe.Api.Http;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol.Client;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class McpPublishedClientTests(PostgresFixture postgres)
{
    private const string ChatGpt = "https://chatgpt.com/oauth/client.json";
    private const string Claude = "https://claude.ai/oauth/mcp-oauth-client-metadata";
    private const string Codex = "https://chatgpt.com/oauth/codex/client.json";
    private const string ClaudeCode = "https://claude.ai/oauth/claude-code-client-metadata";
    private const string ChatGptCallback = "https://chatgpt.com/connector_platform_oauth_redirect";
    private const string ClaudeCallback = "https://claude.ai/api/mcp/auth_callback";
    // Callback ID derived from McpTestInstance.Audience.
    private const string CallbackId = "l4mW2taczFYy";
    private const string ScopedChatGpt = "https://chatgpt.com/oauth/" + CallbackId + "/client.json";
    private const string ScopedCodex = "https://chatgpt.com/oauth/codex/" + CallbackId + "/client.json";
    private const string ScopedChatGptCallback = "https://chatgpt.com/connector/oauth/" + CallbackId;

    [Theory]
    [InlineData(ChatGpt, ChatGptCallback)]
    [InlineData(Claude, ClaudeCallback)]
    [InlineData(Codex, McpTestInstance.Redirect)]
    [InlineData(ScopedChatGpt, ScopedChatGptCallback)]
    [InlineData(ScopedCodex, McpTestInstance.Redirect + "/" + CallbackId)]
    [InlineData(ClaudeCode, McpTestInstance.Redirect)]
    public async Task Published_clients_can_consent_exchange_refresh_and_call_a_tool(string id, string redirect)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var instance = await McpTestInstance.StartAsync(postgres, () => new Publisher());
        var (callback, verifier) = await instance.ConsentAsync(McpOAuth.Scope, "allow", id, redirect, resource: null);
        var exchange = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = QueryHelpers.ParseQuery(callback.Query)["code"].ToString(),
            ["code_verifier"] = verifier, ["client_id"] = id, ["redirect_uri"] = redirect
        };
        foreach (var field in new[] { "client_assertion", "client_assertion_type" })
        {
            using var refused = await instance.PostTokenAsync(new(exchange) { [field] = "unsupported" });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        using var tokens = await instance.PostTokenAsync(exchange);
        tokens.EnsureSuccessStatusCode();
        var pair = await tokens.Content.ReadFromJsonAsync<JsonElement>(ct);
        using var renewed = await instance.PostTokenAsync(new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = id,
            ["refresh_token"] = pair.GetProperty("refresh_token").GetString()!
        });
        renewed.EnsureSuccessStatusCode();
        var next = await renewed.Content.ReadFromJsonAsync<JsonElement>(ct);
        instance.Client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", next.GetProperty("access_token").GetString());
        var transport = new HttpClientTransport(new()
        {
            Endpoint = new Uri(McpTestInstance.Audience), TransportMode = HttpTransportMode.StreamableHttp
        }, instance.Client);
        await using var mcp = await McpClient.CreateAsync(transport, cancellationToken: ct);
        Assert.False((await mcp.CallToolAsync("read_me", cancellationToken: ct)).IsError);
    }

    // The fields used for public PKCE, captured from the publishers so CI works offline.
    private sealed class Publisher : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var id = request.RequestUri!.AbsoluteUri;
            string[] redirects = id switch
            {
                ChatGpt => [ChatGptCallback],
                ScopedChatGpt => [ScopedChatGptCallback],
                ScopedCodex => ["http://127.0.0.1/callback/" + CallbackId, "http://localhost/callback/" + CallbackId],
                Claude => [ClaudeCallback],
                ClaudeCode or Codex => ["http://localhost/callback", "http://127.0.0.1/callback"],
                _ => throw new InvalidOperationException($"Unexpected publisher URL {id}")
            };
            var metadata = new Dictionary<string, object>
            {
                ["client_id"] = id, ["client_name"] = "Published client", ["redirect_uris"] = redirects,
                ["token_endpoint_auth_method"] = id is ChatGpt or ScopedChatGpt ? "private_key_jwt" : "none",
                ["grant_types"] = new[] { "authorization_code", "refresh_token" }, ["response_types"] = new[] { "code" }
            };
            if (id is ChatGpt or ScopedChatGpt)
            {
                metadata["token_endpoint_auth_methods_supported"] = new[] { "none", "private_key_jwt" };
                metadata["jwks_uri"] = "https://chatgpt.com/oauth/jwks.json";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(metadata) });
        }
    }
}
