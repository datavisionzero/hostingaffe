using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Hostingaffe.Application.Ports;
using Hostingaffe.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace Hostingaffe.Api.Http;

public static class McpAuthorization
{
    public const string Path = OAuthRegistration.AuthorizationPath;

    // The form is signed for exactly the client, callback and permissions the user saw.
    // Bind it to this login as well: switching accounts must show a fresh consent screen.
    private sealed record Consent(Guid Session, string ClientId, string Redirect, string Resource,
        string Scope, string Challenge, string? State);

    public static void MapMcpAuthorization(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, BeginAsync).AllowAnonymous().ExcludeFromDescription();
        // BrowserCsrfMiddleware handles JSON requests carrying a custom header.
        // This HTML form instead proves its origin and supplies a session-bound ticket.
        endpoints.MapPost(Path, DecideAsync).WithMetadata(new BodyLimit(32 * 1024))
            .AllowAnonymous().ExcludeFromDescription();
    }

    private static async Task<IResult> BeginAsync(HttpContext http, IOAuthClients clients, McpOAuth settings,
        IDataProtectionProvider protection, CancellationToken ct)
    {
        SecureResponse(http.Response);
        var query = http.Request.Query;
        if (query.Any(pair => pair.Value.Count != 1))
            return Invalid("Each authorization parameter must appear once.");

        var id = query["client_id"].ToString();
        var redirect = query["redirect_uri"].ToString();
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(redirect))
            return Invalid("A client ID and its registered redirect URI are required.");
        var client = await clients.ResolveAsync(id, ct);
        if (client is null || !client.AcceptsRedirect(redirect))
            return Invalid("Unknown client or unregistered redirect URI.");
        var existing = QueryHelpers.ParseQuery(new Uri(redirect).Query);
        if (existing.Keys.Any(key => key is "code" or "error" or "state" or "iss"))
            return Invalid("The redirect URI already contains an OAuth response parameter.");

        var state = query.ContainsKey("state") ? query["state"].ToString() : null;
        IResult Error(string error) => Redirect(http.Response, redirect, settings.Issuer, state, "error", error);
        if (query["response_type"] != "code") return Error("unsupported_response_type");
        if (query.ContainsKey("response_mode") && query["response_mode"] != "query") return Error("invalid_request");
        if (query.ContainsKey("resource") && query["resource"] != settings.Resource.AbsoluteUri)
            return Error("invalid_target");

        var challenge = query["code_challenge"].ToString();
        if (query["code_challenge_method"] != "S256" || challenge.Length != 43
            || !challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return Error("invalid_request");

        var scopes = (query.ContainsKey("scope") ? query["scope"].ToString() : McpOAuth.Scope)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        if (!scopes.Contains(McpOAuth.Scope) ||
            scopes.Any(scope => scope is not (McpOAuth.Scope or McpOAuth.CredentialScope or McpOAuth.OfflineScope)))
            return Error("invalid_scope");

        if (http.Features.Get<Caller>() is not { SessionId: { } session } caller)
            return Results.LocalRedirect("/mcp-sign-in" + http.Request.QueryString);

        var consent = new Consent(session, client.Id, redirect, settings.Resource.AbsoluteUri,
            string.Join(' ', scopes), challenge, state);
        var ticket = Protector(protection).Protect(JsonSerializer.Serialize(consent), TimeSpan.FromMinutes(10));
        return Results.Content(ConsentPage(caller.Name, client.Name, consent, ticket), "text/html; charset=utf-8");
    }

    private static async Task<IResult> DecideAsync(HttpContext http, IOAuthClients clients, McpOAuth settings,
        McpGrants grants, IDataProtectionProvider protection, CancellationToken ct)
    {
        SecureResponse(http.Response);
        var origin = settings.Resource.GetLeftPart(UriPartial.Authority);
        if (!string.Equals(http.Request.Headers.Origin.ToString(), origin, StringComparison.OrdinalIgnoreCase)
            || http.Features.Get<Caller>() is not { SessionId: { } session } caller)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!string.Equals(http.Request.ContentType?.Split(';')[0].Trim(), "application/x-www-form-urlencoded",
                StringComparison.OrdinalIgnoreCase))
            return Invalid("Submit the authorization form from this instance.");

        var form = await http.Request.ReadFormAsync(ct);
        if (form["ticket"].Count != 1 || form["decision"].Count != 1
            || form["decision"].ToString() is not ("allow" or "deny"))
            return Invalid("Choose whether to allow this client.");

        Consent? consent;
        try
        {
            consent = JsonSerializer.Deserialize<Consent>(Protector(protection).Unprotect(form["ticket"].ToString()));
        }
        catch (CryptographicException)
        {
            return Invalid("This authorization request has expired or is invalid. Start again from the client.");
        }

        if (consent is null || consent.Session != session || consent.Resource != settings.Resource.AbsoluteUri)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        var client = await clients.ResolveAsync(consent.ClientId, ct);
        if (client is null || !client.AcceptsRedirect(consent.Redirect))
            return Invalid("The client registration has changed. Start again from the client.");

        if (form["decision"] == "deny")
            return Redirect(http.Response, consent.Redirect, settings.Issuer, consent.State, "error", "access_denied");
        var code = await grants.AuthorizeAsync(caller.Id, consent.ClientId, consent.Redirect,
            consent.Resource, consent.Scope, consent.Challenge, ct);
        return Redirect(http.Response, consent.Redirect, settings.Issuer, consent.State, "code", code);
    }

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider provider) =>
        provider.CreateProtector("Hostingaffe.Mcp.BrowserConsent.v1").ToTimeLimitedDataProtector();

    private static IResult Invalid(string message) =>
        Results.BadRequest(new { error = "invalid_request", error_description = message });

    private static IResult Redirect(HttpResponse response, string uri, string issuer, string? state,
        string parameter, string value)
    {
        var parameters = new Dictionary<string, string?> { [parameter] = value, ["iss"] = issuer, ["state"] = state };
        response.Headers.Location = QueryHelpers.AddQueryString(uri, parameters);
        return Results.StatusCode(StatusCodes.Status303SeeOther);
    }

    private static void SecureResponse(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "strict-origin";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'";
        response.Headers.XFrameOptions = "DENY";
        response.Headers.XContentTypeOptions = "nosniff";
    }

    private static string ConsentPage(string user, string name, Consent consent, string ticket)
    {
        var credentialPermission = consent.Scope.Split(' ').Contains(McpOAuth.CredentialScope)
            ? "<li>Issue long-lived credentials and grant account access within your permissions. Issued credentials may outlive this connection.</li>"
            : "";
        var publisher = Uri.TryCreate(consent.ClientId, UriKind.Absolute, out var document)
            ? $"<dt>Published by</dt><dd><bdi>{WebUtility.HtmlEncode(document.IdnHost)}</bdi></dd>"
            : "";
        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Authorize an MCP client · hostingaffe</title>
            <style>
            :root { color-scheme: light dark; font: 1rem/1.5 system-ui,sans-serif; }
            body { max-width: 34rem; margin: 8vh auto; padding: 1.5rem; }
            h1 { font-size: 1.65rem; line-height: 1.2; } dt { font-weight: 600; }
            dd { margin: 0 0 .75rem; overflow-wrap: anywhere; } bdi { overflow-wrap: anywhere; }
            li { margin: .4rem 0; } form { display: flex; gap: .75rem; margin-top: 1.5rem; }
            button { font: inherit; padding: .5rem 1rem; border-radius: .4rem; cursor: pointer; }
            </style></head>
            <body><main><p>hostingaffe</p><h1>Authorize an MCP client</h1>
            <p>Signed in as <bdi>{{WebUtility.HtmlEncode(user)}}</bdi>.</p>
            <dl><dt>Name supplied by the client</dt><dd><bdi>{{WebUtility.HtmlEncode(name)}}</bdi></dd>
            {{publisher}}
            <dt>Client ID</dt><dd><bdi>{{WebUtility.HtmlEncode(consent.ClientId)}}</bdi></dd>
            <dt>Return address</dt><dd><bdi>{{WebUtility.HtmlEncode(consent.Redirect)}}</bdi></dd></dl>
            <p>Check that the client and return address match the connection you started. Allowing access lets this client</p>
            <ul><li>Read and change the hostingaffe record with your account's permissions, including deleting records.</li>
            {{credentialPermission}}<li>Stay connected for up to 30 days.</li></ul>
            <form method="post" action="{{Path}}"><input type="hidden" name="ticket" value="{{WebUtility.HtmlEncode(ticket)}}">
            <button type="submit" name="decision" value="deny">Deny</button>
            <button type="submit" name="decision" value="allow">Allow access</button></form></main></body></html>
            """;
    }
}
