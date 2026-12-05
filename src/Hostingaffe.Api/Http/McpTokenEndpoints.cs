using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Hostingaffe.Application.Ports;
using Hostingaffe.Infrastructure.Persistence;

namespace Hostingaffe.Api.Http;

public static class McpTokenEndpoints
{
    public static void MapMcpTokens(this IEndpointRouteBuilder endpoints, McpOAuth settings)
    {
        var group = endpoints.MapGroup(string.Empty).AllowAnonymous().ExcludeFromDescription()
            .WithMetadata(new McpOAuthEndpoint(), new BodyLimit(16 * 1024));
        group.MapPost(OAuthRegistration.TokenPath, (HttpContext http, IOAuthClients clients, McpGrants grants) =>
            HandleAsync(http, clients, grants, settings, revoke: false));
        group.MapPost(OAuthRegistration.RevocationPath, (HttpContext http, IOAuthClients clients, McpGrants grants) =>
            HandleAsync(http, clients, grants, settings, revoke: true));
    }

    private static async Task<IResult> HandleAsync(HttpContext http, IOAuthClients clients, McpGrants grants,
        McpOAuth settings, bool revoke)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type)
            || !string.Equals(type.MediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            return Error("invalid_request");

        var ct = http.RequestAborted;
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(ct); }
        catch (InvalidDataException) { return Error("invalid_request"); }
        catch (BadHttpRequestException ex) { return Error("invalid_request", ex.StatusCode); }
        if (form.Any(field => field.Value.Count != 1)) return Error("invalid_request");

        var credentials = ReadClientCredentials(http.Request, form);
        if (credentials is null) return Error("invalid_request");
        var (id, method, secret) = credentials.Value;
        var client = await clients.ResolveAsync(id, ct);
        if (client is null || !client.Authenticates(method, secret))
        {
            if (method == "client_secret_basic") http.Response.Headers.WWWAuthenticate = "Basic realm=\"hostingaffe\"";
            return Error("invalid_client", method == "client_secret_basic" ? 401 : 400);
        }

        string? Value(string name) => form.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value.ToString() : null;
        if (revoke)
        {
            if (Value("token") is not { } token) return Error("invalid_request");
            await grants.RevokeAsync(token, client.Id, ct);
            return Results.Ok();
        }

        McpTokenPair? pair;
        var resource = settings.Resource.AbsoluteUri;
        if (form.ContainsKey("resource") && form["resource"] != resource) return Error("invalid_target");
        switch (Value("grant_type"))
        {
            case "authorization_code":
                if (Value("code") is not { } code ||
                    Value("code_verifier") is not { } verifier) return Error("invalid_request");
                // OAuth 2.1 omits redirect_uri at exchange. Older clients repeat it
                // and must use the exact callback bound to the code.
                pair = await grants.RedeemAsync(code, client.Id, Value("redirect_uri"), resource, verifier, ct);
                break;
            case "refresh_token":
                if (Value("refresh_token") is not { } refresh) return Error("invalid_request");
                try { pair = await grants.RefreshAsync(refresh, client.Id, resource, Value("scope"), ct); }
                catch (McpInvalidScopeException) { return Error("invalid_scope"); }
                break;
            case null: return Error("invalid_request");
            default: return Error("unsupported_grant_type");
        }

        return pair is null ? Error("invalid_grant") : Results.Json(new
        {
            access_token = pair.AccessToken, token_type = "Bearer", expires_in = pair.ExpiresIn,
            refresh_token = pair.RefreshToken, scope = pair.Scope
        });
    }

    private static (string Id, string Method, string? Secret)? ReadClientCredentials(HttpRequest request, IFormCollection form)
    {
        // A signed assertion requests a different method from a public PKCE exchange.
        if (form.ContainsKey("client_assertion") || form.ContainsKey("client_assertion_type")) return null;
        var id = form["client_id"].ToString();
        if (!request.Headers.TryGetValue("Authorization", out var header))
        {
            if (id.Length == 0) return null;
            return form.TryGetValue("client_secret", out var secret)
                ? (id, "client_secret_post", secret.ToString()) : (id, "none", null);
        }
        if (form.ContainsKey("client_secret") || header.Count != 1 ||
            !AuthenticationHeaderValue.TryParse(header.ToString(), out var parsed) ||
            !parsed.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase) || parsed.Parameter is null)
            return null;

        string decoded;
        try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(parsed.Parameter)); }
        catch (FormatException) { return null; }
        var separator = decoded.IndexOf(':');
        if (separator <= 0) return null;
        var basicId = WebUtility.UrlDecode(decoded[..separator]);
        return id.Length == 0 || id == basicId
            ? (basicId, "client_secret_basic", WebUtility.UrlDecode(decoded[(separator + 1)..])) : null;
    }

    private static IResult Error(string error, int status = 400) => Results.Json(new { error }, statusCode: status);
}
