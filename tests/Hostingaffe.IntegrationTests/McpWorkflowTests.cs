using System.IO.Compression;
using System.Net;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class McpWorkflowTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Delegated_reads_compare_revisions_check_links_and_offer_a_private_export()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var ct = TestContext.Current.CancellationToken;
        var transport = new HttpClientTransport(new()
        {
            Endpoint = new Uri(McpTestInstance.Audience),
            TransportMode = HttpTransportMode.StreamableHttp
        }, instance.Client);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        async Task<string> Call(string name, Dictionary<string, object?> args, bool failed = false)
        {
            var result = await client.CallToolAsync(name, args, cancellationToken: ct);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            Assert.True((result.IsError == true) == failed, text);
            return text;
        }

        await Call("create_machine", new() { ["body"] = new { key = "edge", kind = "local" } });
        await Call("create_software", new() { ["body"] = new { key = "wiki" } });
        await Call("create_installation", new() { ["body"] = new { key = "docs", machine = "edge", software = "wiki", environment = "production", role = "application" } });
        await Call("create_installation_file", new() { ["key"] = "docs", ["body"] = new { path = "etc/app.conf", content = "one" } });
        Dictionary<string, object?> file = new() { ["key"] = "docs", ["path"] = "etc/app.conf" };
        Assert.Contains("one revision", await Call("diff_installation_file", file, true));
        await Call("write_installation_file", new(file) { ["body"] = new { content = "two" } });
        Assert.Equal("--- etc/app.conf@1\n+++ etc/app.conf@2\n@@ -1,1 +1,1 @@\n-one\n+two\n", await Call("diff_installation_file", file));
        Assert.Contains("-two\n+one\n", await Call("diff_installation_file", new(file) { ["from"] = 2, ["to"] = 1 }));
        await Call("create_machine_file", new() { ["key"] = "edge", ["body"] = new { path = "unit.conf", directory = "/etc", content = "A" } });
        await Call("write_machine_file", new() { ["key"] = "edge", ["path"] = "unit.conf", ["body"] = new { content = "B" } });
        Assert.Contains("-A\n+B\n", await Call("diff_machine_file", new() { ["key"] = "edge", ["path"] = "unit.conf" }));

        const string markdown = "[live](installation:docs)\n~~~\n[x](page:example)\n~~~\n[missing]: page:absent#heading";
        await Call("create_page", new() { ["body"] = new { slug = "operations", title = "Operations", body = markdown } });
        var missing = JsonSerializer.Deserialize<JsonElement>(await Call("check_page_links", new()));
        var link = Assert.Single(missing.EnumerateArray());
        Assert.Equal("operations", link.GetProperty("page").GetString());
        Assert.Equal("page:absent#heading", link.GetProperty("target").GetString());
        Assert.Equal("missing", link.GetProperty("text").GetString());
        Assert.Contains("/problems/not-found", await Call("check_page_links", new() { ["slug"] = "absent" }, true));

        var download = JsonSerializer.Deserialize<JsonElement>(await Call("export_record", new())).GetProperty("url").GetString();
        Assert.Equal(McpTestInstance.Origin + "/api/export/archive", download);
        using var denied = await instance.Client.GetAsync(download, ct); // MCP audience only
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var response = await instance.Browser.GetAsync(download, ct);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var archive = new ZipArchive(await response.Content.ReadAsStreamAsync(ct));
        string Read(string path)
        {
            using var reader = new StreamReader(Assert.IsType<ZipArchiveEntry>(archive.GetEntry(path)).Open());
            return reader.ReadToEnd();
        }
        Assert.Equal("two", Read("machines/edge/installations/docs/files/etc/app.conf"));
        Assert.Equal("B", Read("machines/edge/files/unit.conf"));
        Assert.Contains(markdown, Read("pages/operations.md"));
        var exported = JsonSerializer.Deserialize<JsonElement>(Read("export.json"));
        var installation = exported.GetProperty("machines")[0].GetProperty("installations")[0];
        Assert.Equal("docs", installation.GetProperty("key").GetString());
        Assert.Equal(2, installation.GetProperty("files")[0].GetProperty("revision").GetInt32());
        Assert.NotEmpty(installation.GetProperty("history").EnumerateArray());

        await using var target = await McpTestInstance.StartAsync(postgres);
        using var import = new HttpRequestMessage(HttpMethod.Post, "/api/import") { Content = System.Net.Http.Json.JsonContent.Create(exported) };
        import.Headers.Authorization = new("Bearer", target.LocalToken);
        using var imported = await target.Client.SendAsync(import, ct);
        Assert.True(imported.IsSuccessStatusCode, await imported.Content.ReadAsStringAsync(ct));
    }
}
