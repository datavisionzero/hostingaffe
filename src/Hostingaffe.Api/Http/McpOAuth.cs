using System.Security.Claims;
using System.Text.Json;
using Hostingaffe.Application.Ports;
using Hostingaffe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using System.Text.Encodings.Web;
using ModelContextProtocol.Protocol;

namespace Hostingaffe.Api.Http;

/// <summary>The protected resource and its single trusted authorization server (RFC 9728).</summary>
public sealed record McpOAuth(string Issuer, Uri Resource)
{
    public const string Path = "/api/mcp";
    public const string DiscoveryPath = "/.well-known/oauth-protected-resource" + Path;
    public const string Policy = "McpOAuth";
    public const string Scheme = "McpAccessToken";
    public const string Scope = "hostingaffe.mcp";
    public const string CredentialScope = "hostingaffe.credentials";
    public const string OfflineScope = "offline_access";

    public Uri Discovery => new(Resource, DiscoveryPath);

    public static bool HasCredentialScope(ClaimsPrincipal principal) => HasScope(principal, CredentialScope);

    internal static bool HasScope(ClaimsPrincipal principal, string scope) =>
        principal.FindAll("scope").Any(claim => claim.Value.Split(' ').Contains(scope, StringComparer.Ordinal));

    public static McpOAuth? FromConfiguration(IConfiguration configuration)
    {
        var configured = configuration[SmtpSettings.PublicUrlVariable];
        if (string.IsNullOrWhiteSpace(configured)) return null;
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var origin) || origin.UserInfo.Length != 0
            || origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.AbsolutePath != "/"
            || origin.Scheme is not ("http" or "https"))
            throw new ArgumentException($"{SmtpSettings.PublicUrlVariable} must be the public instance origin.");
        return origin.Scheme == "https" ? new(origin.GetLeftPart(UriPartial.Authority), new Uri(origin, Path)) : null;
    }
}

public static class McpOAuthExtensions
{
    public static IServiceCollection AddMcpOAuth(this IServiceCollection services, McpOAuth settings)
    {
        services.AddSingleton(settings);
        services.AddScoped<McpGrants>();
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, McpAccessTokenHandler>(McpOAuth.Scheme, null);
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
        IResult Metadata(HttpContext context)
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
        }
        foreach (var path in new[] { McpOAuth.DiscoveryPath, "/.well-known/oauth-protected-resource" })
            endpoints.MapGet(path, Metadata).WithMetadata(new McpOAuthEndpoint()).AllowAnonymous().ExcludeFromDescription();
    }

    internal sealed class CredentialScopeRequired;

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

    internal static void SetChallenge(HttpResponse response, McpOAuth settings, string? error, string scopes = McpOAuth.Scope)
    {
        var challenge = $"Bearer resource_metadata=\"{settings.Discovery.AbsoluteUri}\", scope=\"{scopes}\"";
        response.Headers.WWWAuthenticate = error is null ? challenge : $"{challenge}, error=\"{error}\"";
    }
}


internal sealed class McpAccessTokenHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    McpOAuth settings, McpGrants grants) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var header)) return AuthenticateResult.NoResult();
        var value = header.ToString();
        if (header.Count != 1 || !value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.Fail("An MCP bearer access token is required.");
        var admitted = await grants.AuthenticateAsync(value[7..], settings.Resource.AbsoluteUri, Context.RequestAborted);
        if (admitted is not { } grant) return AuthenticateResult.Fail("Invalid MCP access token.");
        Context.Features.Set(grant.Caller);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, grant.Caller.Id.ToString()), new Claim("scope", grant.Scope)
        ], Scheme.Name));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        McpOAuthExtensions.SetChallenge(Response, settings, Request.Headers.ContainsKey("Authorization") ? "invalid_token" : null);
        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        var scopes = Context.Features.Get<McpOAuthExtensions.CredentialScopeRequired>() is null
            ? McpOAuth.Scope : $"{McpOAuth.Scope} {McpOAuth.CredentialScope}";
        McpOAuthExtensions.SetChallenge(Response, settings, "insufficient_scope", scopes);
        return Task.CompletedTask;
    }
}
