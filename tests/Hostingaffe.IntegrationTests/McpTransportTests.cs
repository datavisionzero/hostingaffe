using System.Net;
using System.Text;
using System.Text.Json;
using Hostingaffe.Api.Http;
using ModelContextProtocol;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class McpTransportTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData("2099-01-01", "server/discover", McpErrorCode.UnsupportedProtocolVersion)]
    [InlineData("2026-07-28", "tools/list", McpErrorCode.HeaderMismatch)]
    public async Task Discovery_rejects_an_unsupported_version_or_mismatched_method(
        string version, string method, McpErrorCode errorCode)
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        using var request = Request("""
            {"jsonrpc":"2.0","id":7,"method":"server/discover","params":{"_meta":{
              "io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}
            """);
        request.Headers.Add("MCP-Protocol-Version", version);
        request.Headers.Add("Mcp-Method", method);

        using var response = await instance.Client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(7, document.RootElement.GetProperty("id").GetInt32());
        Assert.Equal((int)errorCode, document.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task An_older_client_can_initialize_over_the_same_endpoint()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        using var request = Request("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25",
              "clientInfo":{"name":"fixture","version":"1"},"capabilities":{}}}
            """);

        using var response = await instance.Client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The SDK may return a JSON envelope or carry the same envelope as SSE.
        Assert.Contains("\"protocolVersion\":\"2025-11-25\"",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.False(response.Headers.Contains("Mcp-Session-Id"));
    }

    private static HttpRequestMessage Request(string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, McpOAuth.Path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json,text/event-stream");
        return request;
    }
}
