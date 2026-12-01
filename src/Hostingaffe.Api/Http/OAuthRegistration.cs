using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.RateLimiting;
using Hostingaffe.Application.Ports;
using Microsoft.AspNetCore.WebUtilities;

namespace Hostingaffe.Api.Http;

public static class OAuthRegistration
{
    public const string DiscoveryPath = "/.well-known/oauth-authorization-server";
    public const string RegistrationPath = "/api/oauth/register";
    public const string AuthorizationPath = "/api/oauth/authorize";
    public const string TokenPath = "/api/oauth/token";
    public const string RevocationPath = "/api/oauth/revoke";
    private static readonly string[] AuthMethods = ["none", "client_secret_basic", "client_secret_post"];
    private static readonly string[] Grants = ["authorization_code", "refresh_token"];

    public static void AddHostingaffeOAuthClients(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddHttpClient(OAuthClientRegistry.HttpClientName, http =>
        {
            http.Timeout = TimeSpan.FromSeconds(4);
            http.MaxResponseContentBufferSize = 5 * 1024;
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            http.DefaultRequestHeaders.UserAgent.ParseAdd("hostingaffe");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = OAuthClientRegistry.ConnectPublisherAsync,
            AllowAutoRedirect = false,
            UseCookies = false
        });
        services.AddScoped<IOAuthClients, OAuthClientRegistry>();
        // Open registration creates durable rows. Bound the total write rate independently of
        // client-provided addresses and leave all previously registered clients available.
        services.AddSingleton(_ => new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60,
            Window = TimeSpan.FromMinutes(1)
        }));
    }

    public static void MapHostingaffeOAuthClients(this IEndpointRouteBuilder endpoints, McpOAuth settings)
    {
        var issuer = settings.Issuer;
        endpoints.MapGet(DiscoveryPath, (HttpContext http) =>
        {
            http.Response.Headers.AccessControlAllowOrigin = "*";
            return Results.Json(new
            {
                issuer,
                authorization_endpoint = issuer + AuthorizationPath,
                token_endpoint = issuer + TokenPath,
                registration_endpoint = issuer + RegistrationPath,
                revocation_endpoint = issuer + RevocationPath,
                grant_types_supported = Grants,
                scopes_supported = new[] { McpOAuth.Scope, McpOAuth.CredentialScope, McpOAuth.OfflineScope },
                response_types_supported = new[] { "code" },
                response_modes_supported = new[] { "query" },
                code_challenge_methods_supported = new[] { "S256" },
                authorization_response_iss_parameter_supported = true,
                client_id_metadata_document_supported = true,
                token_endpoint_auth_methods_supported = AuthMethods,
                revocation_endpoint_auth_methods_supported = AuthMethods
            });
        }).AllowAnonymous().ExcludeFromDescription().WithMetadata(new McpOAuthEndpoint());

        endpoints.MapPost(RegistrationPath, RegisterAsync).AllowAnonymous().ExcludeFromDescription()
            .WithMetadata(new McpOAuthEndpoint(), new BodyLimit(32 * 1024));
    }

    private static async Task<IResult> RegisterAsync(
        HttpContext http, IRegisteredOAuthClients clients, FixedWindowRateLimiter limiter, TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.HasJsonContentType())
            return Error("invalid_client_metadata", "Client registration takes a JSON object.");

        OAuthClientMetadata? metadata;
        try
        {
            metadata = await JsonSerializer.DeserializeAsync<OAuthClientMetadata>(http.Request.Body, OAuthClientMetadata.Json, ct);
        }
        catch (JsonException)
        {
            return Error("invalid_client_metadata", "The registration document could not be read.");
        }

        if (metadata?.RedirectUris is not { Length: > 0 and <= 16 } || !metadata.RedirectUris.All(OAuthClient.IsRedirectUri))
            return Error("invalid_redirect_uri", "Register HTTPS redirects or HTTP loopback callbacks, without fragments or wildcards.");

        metadata = metadata with { ClientName = metadata.ClientName ?? "OAuth client" };
        if (!metadata.HasNameAndRedirects() || metadata.ClientId is not null)
            return Error("invalid_client_metadata", "The client name is invalid or a client_id was supplied.");

        var method = metadata.TokenEndpointAuthMethod ?? "client_secret_basic";
        if (!AuthMethods.Contains(method) || metadata.ApplicationType is not (null or "native" or "web")
            || (metadata.GrantTypes is { } grants && (!grants.Contains("authorization_code") || grants.Except(Grants).Any()))
            || (metadata.ResponseTypes is { } responses && (responses.Length != 1 || responses[0] != "code")))
            return Error("invalid_client_metadata", "Register for authorization code with S256 PKCE and a supported authentication method.");

        using var lease = limiter.AttemptAcquire();
        if (!lease.IsAcquired)
        {
            http.Response.Headers.RetryAfter = "60";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        var secret = method == "none" ? null : WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var client = new OAuthClient
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = metadata.ClientName!,
            RegistrationExpiresAt = clock.GetUtcNow().AddDays(1),
            RedirectUris = metadata.RedirectUris!,
            AuthMethod = method,
            SecretDigest = secret is null ? null : OAuthClient.Digest(secret)
        };
        await clients.AddAsync(client, ct);
        var registration = new Dictionary<string, object?>
        {
            ["client_id"] = client.Id,
            ["client_name"] = client.Name,
            ["redirect_uris"] = client.RedirectUris,
            ["token_endpoint_auth_method"] = client.AuthMethod,
            ["grant_types"] = Grants,
            ["response_types"] = new[] { "code" }
        };
        if (metadata.ApplicationType is not null) registration["application_type"] = metadata.ApplicationType;
        if (secret is not null)
        {
            registration["client_secret"] = secret;
            registration["client_secret_expires_at"] = 0;
        }
        return Results.Json(registration, statusCode: StatusCodes.Status201Created);
    }

    private static IResult Error(string code, string description) =>
        Results.BadRequest(new { error = code, error_description = description });
}
