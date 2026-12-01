using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hostingaffe.Api.Http;
using Hostingaffe.Application.Ports;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class McpRegistrationTests(PostgresFixture postgres)
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Discovery_and_registration_supply_the_entire_client_setup()
    {
        await using var instance = await AnInstance.ConfiguredAsync(postgres,
            new Dictionary<string, string?> { ["HOSTINGAFFE_PUBLIC_URL"] = McpTestInstance.Origin });
        using var http = instance.CreateClient();
        var discovery = await http.GetFromJsonAsync<JsonElement>(OAuthRegistration.DiscoveryPath, Ct);
        Assert.Equal(McpTestInstance.Origin, discovery.GetProperty("issuer").GetString());
        Assert.True(discovery.GetProperty("client_id_metadata_document_supported").GetBoolean());
        Assert.True(discovery.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        Assert.Equal(new[] { "S256" }, discovery.GetProperty("code_challenge_methods_supported")
            .EnumerateArray().Select(value => value.GetString()));
        var endpoint = discovery.GetProperty("registration_endpoint").GetString();
        using var registration = await http.PostAsJsonAsync(endpoint, new
        {
            client_name = "Native test client",
            application_type = "native",
            redirect_uris = new[] { "http://127.0.0.1:8000/callback", "https://client.example.test/oauth/callback" },
            token_endpoint_auth_method = "client_secret_basic"
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);
        Assert.True(registration.Headers.CacheControl?.NoStore);
        var document = await registration.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = document.GetProperty("client_id").GetString()!;
        var secret = document.GetProperty("client_secret").GetString()!;
        using var scope = instance.Services.CreateScope();
        var clients = scope.ServiceProvider.GetRequiredService<IOAuthClients>();
        var client = Assert.IsType<OAuthClient>(await clients.ResolveAsync(id, Ct));
        Assert.True(client.Authenticates("client_secret_basic", secret));
        Assert.False(client.Authenticates("client_secret_post", secret));
        Assert.False(client.Authenticates("none", null));
        Assert.False(client.Authenticates("client_secret_basic", "incorrect"));
        Assert.True(client.AcceptsRedirect("http://127.0.0.1:19999/callback"));
        Assert.False(client.AcceptsRedirect("http://localhost:19999/callback"));
        Assert.False(client.AcceptsRedirect("http://127.0.0.1:19999/callback/"));
        Assert.False(client.AcceptsRedirect("https://client.example.test:8443/oauth/callback"));

        // An anonymous registration that never acquired a grant expires. A later
        // registration sweeps it from storage while consenting clients keep their IDs.
        await using var db = Migrated.ContextFor(instance.ConnectionString);
        await db.Set<OAuthClient>().Where(row => row.Id == id).ExecuteUpdateAsync(
            update => update.SetProperty(row => row.RegistrationExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)), Ct);
        Assert.Null(await clients.ResolveAsync(id, Ct));
        using var newer = await http.PostAsJsonAsync(endpoint, new
        {
            redirect_uris = new[] { "http://localhost/callback" }, token_endpoint_auth_method = "none"
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, newer.StatusCode);
        Assert.False((await newer.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("client_secret", out _));
        Assert.False(await db.Set<OAuthClient>().AnyAsync(row => row.Id == id, Ct));
    }

    [Theory]
    [InlineData("http://client.example.test/callback")]
    [InlineData("https://client.example.test/*")]
    [InlineData("https://client.example.test/callback#fragment")]
    [InlineData("https://user@client.example.test/callback")]
    public async Task Registration_rejects_an_invalid_redirect(string redirect)
    {
        await using var instance = await AnInstance.ConfiguredAsync(postgres,
            new Dictionary<string, string?> { ["HOSTINGAFFE_PUBLIC_URL"] = McpTestInstance.Origin });
        using var http = instance.CreateClient();
        using var result = await http.PostAsJsonAsync(OAuthRegistration.RegistrationPath, new { redirect_uris = new[] { redirect } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("invalid_redirect_uri", (await result.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Only_published_metadata_documents_are_fetched_and_they_must_identify_themselves()
    {
        await using var instance = await AnInstance.ConfiguredAsync(postgres,
            new Dictionary<string, string?> { ["HOSTINGAFFE_PUBLIC_URL"] = McpTestInstance.Origin });
        var requests = new List<string>();
        await using var host = instance.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient("McpClientMetadata").ConfigurePrimaryHttpMessageHandler(() => new Publisher(requests))));
        using var scope = host.Services.CreateScope();
        var clients = scope.ServiceProvider.GetRequiredService<IOAuthClients>();
        Assert.Null(await clients.ResolveAsync("https://unregistered.example.test/client.json", Ct));
        Assert.Null(await clients.ResolveAsync("https://chatgpt.com/oauth/codex/client.json?callback=1", Ct));
        Assert.Empty(requests);

        const string codex = "https://chatgpt.com/oauth/codex/client.json";
        var client = Assert.IsType<OAuthClient>(await clients.ResolveAsync(codex, Ct));
        Assert.True(client.AcceptsRedirect("http://localhost:37811/callback"));
        Assert.True(client.AcceptsRedirect("http://127.0.0.1:37811/callback"));
        Assert.False(client.AcceptsRedirect("http://127.0.0.1:37811/call%62ack"));
        Assert.False(client.AcceptsRedirect("http://localhost:37811/extra/../callback"));
        Assert.True(client.Authenticates("none", null));
        Assert.False(client.Authenticates("none", "supplied"));
        Assert.NotNull(await clients.ResolveAsync(codex, Ct));
        Assert.Single(requests);
        // Same JSON document returned for a different URL must be refused.
        Assert.Null(await clients.ResolveAsync("https://claude.ai/oauth/claude-code-client-metadata", Ct));
        Assert.Equal(2, requests.Count);
    }

    private sealed class Publisher(List<string> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    client_id = "https://chatgpt.com/oauth/codex/client.json",
                    client_name = "Codex",
                    redirect_uris = new[] { "http://localhost/callback", "http://127.0.0.1/callback" },
                    token_endpoint_auth_method = "none"
                })
            });
        }
    }
}
