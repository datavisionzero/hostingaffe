using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Hostingaffe.Api.Http;
using Hostingaffe.Domain.Identities;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Hostingaffe.IntegrationTests;

internal sealed class McpTestInstance : IAsyncDisposable
{
    internal const string Origin = "https://record.example.test";
    internal const string Issuer = "https://issuer.example.test/tenant";
    internal const string Audience = Origin + McpOAuth.Path;

    private readonly RSA signingKey = RSA.Create(2048);
    private readonly AnInstance instance;
    private readonly WebApplicationFactory<Program> host;

    public HttpClient Client { get; }
    public string ConnectionString => instance.ConnectionString;
    public string LocalToken { get; }

    private McpTestInstance(string connectionString, Guid userId, string localToken)
    {
        LocalToken = localToken;
        instance = new AnInstance(connectionString, null, null, new Dictionary<string, string?>
        {
            ["HOSTINGAFFE_PUBLIC_URL"] = Origin,
            [McpOAuth.IssuerVariable] = Issuer,
            [McpOAuth.SubjectsVariable] = JsonSerializer.Serialize(new { person = userId }),
        });
        host = instance.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Configure<JwtBearerOptions>(McpOAuth.Scheme, options =>
                options.BackchannelHttpHandler = new IssuerDiscovery(signingKey.ExportParameters(false)))));
        Client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Origin) });
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Issue());
    }

    internal static async Task<McpTestInstance> StartAsync(PostgresFixture postgres)
    {
        await using var database = await Migrated.EmptyAsync(postgres);
        var now = DateTimeOffset.UtcNow;
        var user = User.Create("operator", "operator@example.test", false, now);
        var secret = TokenSecret.Generate();
        database.Context.Users.Add(user);
        database.Context.Tokens.Add(Token.Issue(user, secret, now));
        await database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return new McpTestInstance(database.ConnectionString, user.Id, secret);
    }

    internal string Issue(string issuer = Issuer, string audience = Audience, string scope = McpOAuth.Scope,
        string subject = "person", string type = "at+JWT", RSA? signer = null, bool expired = false,
        string clientId = "fixture")
    {
        var issued = DateTime.UtcNow.AddMinutes(expired ? -20 : -1);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = new Dictionary<string, object> { ["scope"] = scope, ["sub"] = subject,
                ["client_id"] = clientId, ["jti"] = Guid.NewGuid().ToString() },
            IssuedAt = issued,
            NotBefore = issued,
            Expires = issued.AddMinutes(10),
            TokenType = type,
            SigningCredentials = new SigningCredentials(
                new RsaSecurityKey(signer ?? signingKey) { KeyId = "fixture" }, SecurityAlgorithms.RsaSha256),
        });
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await host.DisposeAsync();
        await instance.DisposeAsync();
        signingKey.Dispose();
    }

    // Let the real bearer handler discover the issuer and obtain its public key.
    // All HTTP requests this authority can receive are enumerated here.
    private sealed class IssuerDiscovery(RSAParameters key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.RequestUri?.AbsoluteUri switch
            {
                Issuer + "/.well-known/openid-configuration" =>
                    JsonContent.Create(new { issuer = Issuer, jwks_uri = Issuer + "/keys" }),
                Issuer + "/keys" => JsonContent.Create(new
                {
                    keys = new[] { new { kty = "RSA", kid = "fixture", use = "sig", alg = "RS256",
                        n = Base64UrlEncoder.Encode(key.Modulus!), e = Base64UrlEncoder.Encode(key.Exponent!) } }
                }),
                _ => null
            };
            return Task.FromResult(new HttpResponseMessage(content is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
                { Content = content });
        }
    }
}
