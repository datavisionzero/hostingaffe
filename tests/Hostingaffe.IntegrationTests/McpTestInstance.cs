using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hostingaffe.Api.Http;
using Hostingaffe.Domain.Identities;
using Hostingaffe.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Hostingaffe.IntegrationTests;

/// <summary>A real hostingaffe issuer, browser session, public client and protected resource on TestServer.</summary>
internal sealed class McpTestInstance : IAsyncDisposable
{
    internal const string Origin = "https://record.example.test";
    internal const string Issuer = Origin;
    internal const string Audience = Origin + McpOAuth.Path;
    internal const string Redirect = "http://127.0.0.1:49111/callback";
    private const string Email = "operator@example.test";
    private readonly AnInstance instance;
    internal HttpClient Client { get; }
    internal HttpClient Browser { get; }
    internal string ConnectionString => instance.ConnectionString;
    internal string LocalToken { get; }
    internal string ClientId { get; private set; } = null!;
    internal JsonElement Tokens { get; private set; }
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private McpTestInstance(string connectionString, string localToken, Func<HttpMessageHandler>? publisher)
    {
        LocalToken = localToken;
        instance = new AnInstance(connectionString, null, null, new Dictionary<string, string?>
        {
            ["HOSTINGAFFE_PUBLIC_URL"] = Origin
        });
        var options = new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Origin), AllowAutoRedirect = false };
        var host = publisher is null ? instance : instance.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddHttpClient("McpClientMetadata")
                .ConfigurePrimaryHttpMessageHandler(publisher)));
        Client = host.CreateClient(options);
        Browser = host.CreateClient(options);
    }

    internal static async Task<McpTestInstance> StartAsync(PostgresFixture postgres, Func<HttpMessageHandler>? publisher = null)
    {
        await using var database = await Migrated.EmptyAsync(postgres);
        var now = DateTimeOffset.UtcNow;
        var user = User.Create("operator", Email, false, now);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
        user.SetPassword(await new Argon2idPasswordHasher().HashAsync(password, Ct));
        var secret = TokenSecret.Generate();
        database.Context.Users.Add(user);
        database.Context.Tokens.Add(Token.Issue(user, secret, now));
        await database.Context.SaveChangesAsync(Ct);
        var host = new McpTestInstance(database.ConnectionString, secret, publisher);
        try
        {
            using var registration = await host.Client.PostAsJsonAsync("/api/oauth/register", new
            {
                client_name = "Test client",
                redirect_uris = new[] { Redirect },
                token_endpoint_auth_method = "none",
                grant_types = new[] { "authorization_code", "refresh_token" },
                response_types = new[] { "code" }
            }, Ct);
            registration.EnsureSuccessStatusCode();
            host.ClientId = (await registration.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("client_id").GetString()!;
            using var login = await host.Browser.PostAsJsonAsync("/api/session", new { email = Email, password }, Ct);
            login.EnsureSuccessStatusCode();
            host.Tokens = await host.IssueAsync(McpOAuth.Scope);
            host.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                host.Tokens.GetProperty("access_token").GetString());
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    internal async Task<JsonElement> IssueAsync(string scope)
    {
        var (callback, verifier) = await ConsentAsync(scope, "allow");
        var code = QueryHelpers.ParseQuery(callback.Query)["code"].ToString();
        using var tokens = await PostTokenAsync(CodeExchange(code, verifier));
        tokens.EnsureSuccessStatusCode();
        return await tokens.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    internal async Task<(Uri Callback, string Verifier)> ConsentAsync(string scope, string decision,
        string? clientId = null, string redirect = Redirect, string? resource = Audience)
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var state = Guid.NewGuid().ToString();
        var url = QueryHelpers.AddQueryString("/api/oauth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = clientId ?? ClientId, ["redirect_uri"] = redirect,
            ["scope"] = scope, ["resource"] = resource, ["state"] = state,
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256"
        });
        var html = await Browser.GetStringAsync(url, Ct);
        var ticket = Regex.Match(html, @"name=""ticket""\s+value=""([^""]+)""");
        Assert.True(ticket.Success, "The authorization page must carry a consent ticket.");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/oauth/authorize")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["ticket"] = WebUtility.HtmlDecode(ticket.Groups[1].Value), ["decision"] = decision
            })
        };
        request.Headers.Add("Origin", Origin);
        using var result = await Browser.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.SeeOther, result.StatusCode);
        var callback = result.Headers.Location!;
        Assert.Equal(redirect, callback.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(callback.Query);
        Assert.Equal(state, query["state"].ToString());
        Assert.Equal(Issuer, query["iss"].ToString());
        return (callback, verifier);
    }

    internal Dictionary<string, string> CodeExchange(string code, string verifier) => new()
    {
        ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier,
        ["client_id"] = ClientId, ["resource"] = Audience, ["redirect_uri"] = Redirect
    };

    internal Task<HttpResponseMessage> PostTokenAsync(Dictionary<string, string> fields) =>
        Browser.PostAsync("/api/oauth/token", new FormUrlEncodedContent(fields), Ct);

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        Browser.Dispose();
        await instance.DisposeAsync();
    }
}
