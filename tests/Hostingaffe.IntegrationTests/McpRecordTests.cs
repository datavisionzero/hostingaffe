using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hostingaffe.Api.Http;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class McpRecordTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Discovery_points_to_the_public_resource_and_issuer()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var ct = TestContext.Current.CancellationToken;
        instance.Client.DefaultRequestHeaders.Authorization = null;
        var metadata = await instance.Client.GetFromJsonAsync<JsonElement>(McpOAuth.DiscoveryPath, ct);
        Assert.Equal(McpTestInstance.Audience, metadata.GetProperty("resource").GetString());
        Assert.Equal(McpTestInstance.Issuer, Assert.Single(metadata.GetProperty("authorization_servers").EnumerateArray()).GetString());
        using var request = new HttpRequestMessage(HttpMethod.Post, McpOAuth.Path);
        request.Headers.Add("Origin", "https://foreign.example.test");
        using var response = await instance.Client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_delegated_client_reads_writes_and_retries_as_the_local_user()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var ct = TestContext.Current.CancellationToken;
        var transport = new HttpClientTransport(new()
        {
            Endpoint = new Uri(McpTestInstance.Audience),
            TransportMode = HttpTransportMode.StreamableHttp
        }, instance.Client);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        Assert.Equal("hostingaffe", client.ServerInfo?.Name);
        Assert.Equal("2026-07-28", client.NegotiatedProtocolVersion);

        var tools = await client.ListToolsAsync(cancellationToken: ct);
        Assert.Contains(tools, tool => tool.Name == "read_machine_context");
        Assert.Contains(tools, tool => tool.Name == "create_token");

        var create = new Dictionary<string, object?>
        {
            ["body"] = new { slug = "operations", title = "Operations", body = "Original" },
            ["idempotency_key"] = Guid.NewGuid().ToString()
        };
        var created = Json(await Call("create_page", create));
        Assert.Equal("operator", created.GetProperty("author").GetProperty("name").GetString());
        var replay = Json(await Call("create_page", create));
        Assert.True(JsonElement.DeepEquals(created, replay));

        var change = new Dictionary<string, object?>
        {
            ["slug"] = "operations",
            ["body"] = new { body = "Edited" },
            ["if_match"] = created.GetProperty("updated_at").GetString()
        };
        Assert.Equal("Edited", Json(await Call("change_page", change)).GetProperty("body").GetString());
        var stale = Json(await Call("change_page", change, expectError: true));
        Assert.Equal("/problems/stale", stale.GetProperty("type").GetString());
        var invalid = await Call("change_page", new()
        {
            ["slug"] = "operations",
            ["body"] = new { body = 42 }
        }, expectError: true);
        Assert.Equal("/problems/validation", Json(invalid).GetProperty("type").GetString());
        Assert.Equal("Edited", Json(await Call("read_page", new() { ["slug"] = "operations" })).GetProperty("body").GetString());
        Assert.Equal("/problems/forbidden", Json(await Call("list_users", new(), expectError: true)).GetProperty("type").GetString());

        // Both adapters see the same page. Its access token has only the MCP audience.
        using var denied = await instance.Client.GetAsync("/api/pages/operations", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var rest = new HttpRequestMessage(HttpMethod.Get, "/api/pages/operations");
        rest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", instance.LocalToken);
        using var response = await instance.Client.SendAsync(rest, ct);
        response.EnsureSuccessStatusCode();
        Assert.Equal("Edited", (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("body").GetString());

        async Task<string> Call(string name, Dictionary<string, object?> arguments, bool expectError = false)
        {
            var result = await client.CallToolAsync(name, arguments, cancellationToken: ct);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            Assert.True((result.IsError == true) == expectError, text);
            return text;
        }

        static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    }
}
