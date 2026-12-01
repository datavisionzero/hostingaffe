using System.Security.Claims;
using System.Text.Json;
using Hostingaffe.Application.Ports;
using Hostingaffe.Domain.Identities;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Protocol;

namespace Hostingaffe.Api.Http;

/// <summary>The protected resource and its single trusted authorization server (RFC 9728).</summary>
public sealed record McpOAuth(string Issuer, Uri Resource, IReadOnlyDictionary<string, Guid> Subjects)
{
    public const string Path = "/api/mcp";
    public const string DiscoveryPath = "/.well-known/oauth-protected-resource" + Path;
    public const string Policy = "McpOAuth";
    public const string Scheme = "McpAccessToken";
    public const string Scope = "hostingaffe.mcp";
    public const string CredentialScope = "hostingaffe.credentials";
    public const string IssuerVariable = "HOSTINGAFFE_MCP_ISSUER";
    public const string SubjectsVariable = "HOSTINGAFFE_MCP_SUBJECTS";

    public Uri Discovery => new(Resource, DiscoveryPath);

    public static bool HasCredentialScope(ClaimsPrincipal principal) => HasScope(principal, CredentialScope);

    internal static bool HasScope(ClaimsPrincipal principal, string scope) =>
        principal.FindAll("scope").Any(claim => claim.Value.Split(' ').Contains(scope, StringComparer.Ordinal));

    public static McpOAuth? FromConfiguration(IConfiguration configuration)
    {
        var issuer = configuration[IssuerVariable];
        var bindings = configuration[SubjectsVariable];
        if (string.IsNullOrWhiteSpace(issuer) && string.IsNullOrWhiteSpace(bindings))
            return null;

        if (!IsHttpsUri(issuer, out _))
            throw new ArgumentException($"{IssuerVariable} must identify the HTTPS OAuth issuer.");
        if (!IsHttpsUri(configuration[SmtpSettings.PublicUrlVariable], out var origin) || origin!.AbsolutePath != "/")
            throw new ArgumentException($"{SmtpSettings.PublicUrlVariable} must be the public HTTPS origin for MCP.");

        // Use the issuer's opaque subject exactly as issued. A mutable name or
        // email address must never acquire a local account's authority.
        var subjects = new Dictionary<string, Guid>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(bindings ?? string.Empty);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw InvalidSubjects();
            foreach (var binding in document.RootElement.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(binding.Name) || binding.Value.ValueKind != JsonValueKind.String
                    || !Guid.TryParseExact(binding.Value.GetString(), "D", out var id)
                    || id == Guid.Empty || !subjects.TryAdd(binding.Name, id))
                    throw InvalidSubjects();
            }
        }
        catch (JsonException)
        {
            throw InvalidSubjects();
        }
        if (subjects.Count == 0) throw InvalidSubjects();

        return new(issuer!, new Uri(origin, Path), subjects);
    }

    private static ArgumentException InvalidSubjects() => new(
        $"{SubjectsVariable} must be a non-empty JSON object mapping unique issuer subjects to local user UUIDs.");

    private static bool IsHttpsUri(string? text, out Uri? uri) =>
        Uri.TryCreate(text, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}

public static class McpOAuthExtensions
{
    public static IServiceCollection AddMcpOAuth(this IServiceCollection services, McpOAuth settings)
    {
        services.AddSingleton(settings);
        services.AddAuthentication().AddJwtBearer(McpOAuth.Scheme, options =>
        {
            options.Authority = settings.Issuer;
            options.MapInboundClaims = false;
            options.SaveToken = false;
            options.IncludeErrorDetails = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                ValidateIssuer = true,
                // Pin the configured issuer even if the discovery document
                // names another issuer sharing its keys.
                IssuerValidator = (issuer, _, _) => issuer == settings.Issuer
                    ? issuer : throw new SecurityTokenInvalidIssuerException(),
                ValidateAudience = true,
                ValidAudience = settings.Resource.AbsoluteUri,
                IgnoreTrailingSlashWhenValidatingAudience = false,
                RequireExpirationTime = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,
                TypeValidator = (type, _, _) =>
                    string.Equals(type, "at+jwt", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(type, "application/at+jwt", StringComparison.OrdinalIgnoreCase)
                        ? type : throw new SecurityTokenInvalidTypeException(),
                ValidAlgorithms = ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"],
            };
            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    var subject = context.Principal?.FindFirst("sub")?.Value;
                    var client = context.Principal?.FindFirst("client_id")?.Value;
                    if (subject is not null && !string.IsNullOrWhiteSpace(client)
                        && subject != client && settings.Subjects.TryGetValue(subject, out var userId))
                    {
                        var identities = context.HttpContext.RequestServices.GetRequiredService<IIdentities>();
                        if (await identities.FindUserAsync(userId, context.HttpContext.RequestAborted)
                            is { State: UserState.Active } user)
                        {
                            context.HttpContext.Features.Set(new Caller(user.Id, user.Kind, user.Name,
                                user.Administrator, null, Guid.Empty, string.Empty, default));
                            return;
                        }
                    }
                    context.Fail("The subject has no active local account.");
                },
                OnChallenge = context =>
                {
                    context.HandleResponse();
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    SetChallenge(context.Response, settings, context.AuthenticateFailure is null ? null : "invalid_token");
                    return Task.CompletedTask;
                },
                OnForbidden = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    var scopes = context.HttpContext.Features.Get<CredentialScopeRequired>() is null
                        ? McpOAuth.Scope : $"{McpOAuth.Scope} {McpOAuth.CredentialScope}";
                    SetChallenge(context.Response, settings, "insufficient_scope", scopes);
                    return Task.CompletedTask;
                },
            };
        });
        services.AddAuthorizationBuilder().AddPolicy(McpOAuth.Policy, policy =>
        {
            policy.AddAuthenticationSchemes(McpOAuth.Scheme).RequireAuthenticatedUser();
            policy.RequireAssertion(async context =>
            {
                if (!McpOAuth.HasScope(context.User, McpOAuth.Scope) || context.Resource is not HttpContext http)
                    return false;
                if (McpOAuth.HasCredentialScope(context.User) || !await CallsCredentialTool(http.Request))
                    return true;
                http.Features.Set(new CredentialScopeRequired());
                return false;
            });
        });
        return services;
    }

    public static void MapMcpDiscovery(this IEndpointRouteBuilder endpoints, McpOAuth settings)
    {
        endpoints.MapGet(McpOAuth.DiscoveryPath, (HttpContext context) =>
        {
            // Metadata is public, including to a browser-based OAuth client.
            context.Response.Headers.AccessControlAllowOrigin = "*";
            return Results.Json(new
            {
                resource = settings.Resource.AbsoluteUri,
                authorization_servers = new[] { settings.Issuer },
                scopes_supported = new[] { McpOAuth.Scope },
                bearer_methods_supported = new[] { "header" },
            });
        }).WithMetadata(new McpOAuthEndpoint()).AllowAnonymous().ExcludeFromDescription();
    }

    private sealed class CredentialScopeRequired;

    private static async Task<bool> CallsCredentialTool(HttpRequest request)
    {
        // Modern clients mirror these fields in headers, which the transport
        // verifies against the body. The tool also checks its actual name at
        // invocation. This earlier check allows an HTTP scope challenge.
        if (request.Headers["MCP-Protocol-Version"] == "2026-07-28"
            && request.Headers.TryGetValue("Mcp-Method", out var method))
            return method == "tools/call"
                && McpTools.RequiresCredentialScope(McpHeaderEncoder.DecodeValue(request.Headers["Mcp-Name"].ToString()));

        // Earlier Streamable HTTP revisions carry only the JSON-RPC fields.
        // Leave malformed messages to the transport's protocol error handling.
        if (!request.HasJsonContentType()) return false;
        request.EnableBuffering();
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("method", out var rpcMethod)
                && rpcMethod.ValueKind == JsonValueKind.String && rpcMethod.ValueEquals("tools/call")
                && root.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && McpTools.RequiresCredentialScope(name.GetString());
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            request.Body.Position = 0;
        }
    }

    private static void SetChallenge(HttpResponse response, McpOAuth settings, string? error, string scopes = McpOAuth.Scope)
    {
        var challenge = $"Bearer resource_metadata=\"{settings.Discovery.AbsoluteUri}\", scope=\"{scopes}\"";
        response.Headers.WWWAuthenticate = error is null ? challenge : $"{challenge}, error=\"{error}\"";
    }
}
