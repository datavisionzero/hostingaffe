using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hostingaffe.Application.Ports;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace Hostingaffe.Api.Http;

internal sealed class OAuthClientRegistry(
    IRegisteredOAuthClients registrations, IHttpClientFactory clients, IMemoryCache cache, McpOAuth settings) : IOAuthClients
{
    internal const string HttpClientName = "McpClientMetadata";

    public async Task<OAuthClient?> ResolveAsync(string clientId, CancellationToken cancellationToken)
    {
        if (Guid.TryParseExact(clientId, "N", out _))
            return await registrations.FindAsync(clientId, cancellationToken);

        // These are publisher-controlled document URLs. No caller-chosen host or arbitrary
        // path can trigger an outbound request, and the HTTP handler never follows redirects.
        if (!IsPublishedDocument(clientId)) return null;
        if (cache.TryGetValue(clientId, out OAuthClient? cached)) return cached;

        try
        {
            using var http = clients.CreateClient(HttpClientName);
            using var response = await http.GetAsync(clientId, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            var metadata = await response.Content.ReadFromJsonAsync<OAuthClientMetadata>(
                OAuthClientMetadata.Json, cancellationToken);
            if (metadata?.ClientId != clientId || !metadata.HasNameAndRedirects() ||
                !metadata.SupportsPublicAuthorizationCode()) return null;
            var client = new OAuthClient
            {
                Id = clientId, Name = metadata.ClientName!, AuthMethod = "none", RedirectUris = metadata.RedirectUris!
            };
            var control = response.Headers.CacheControl;
            var lifetime = control?.MaxAge ?? TimeSpan.FromMinutes(5);
            lifetime -= response.Headers.Age ?? TimeSpan.Zero;
            if (control?.NoStore != true && control?.NoCache != true && lifetime > TimeSpan.Zero)
                cache.Set(clientId, client, lifetime < TimeSpan.FromHours(1) ? lifetime : TimeSpan.FromHours(1));
            return client;
        }
        catch (Exception error) when (error is JsonException or HttpRequestException ||
                                     (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    // RFC 6890 special-purpose networks within public unicast space, plus IPv4
    // multicast and reserved space. For IPv6, only global unicast is eligible.
    private static readonly IPNetwork[] SpecialPurpose = Array.ConvertAll(
        """
        0.0.0.0/8 10.0.0.0/8 100.64.0.0/10 127.0.0.0/8 169.254.0.0/16 172.16.0.0/12
        192.0.0.0/24 192.0.2.0/24 192.31.196.0/24 192.52.193.0/24 192.88.99.0/24
        192.168.0.0/16 192.175.48.0/24 198.18.0.0/15 198.51.100.0/24 203.0.113.0/24 224.0.0.0/3
        2001::/23 2001:db8::/32 2002::/16 2620:4f:8000::/48 3fff::/20
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), IPNetwork.Parse);
    private static readonly IPNetwork GlobalUnicast = IPNetwork.Parse("2000::/3");

    internal static async ValueTask<Stream> ConnectPublisherAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        if (addresses.Length == 0 || addresses.Any(address =>
            (address.AddressFamily == AddressFamily.InterNetworkV6 && !GlobalUnicast.Contains(address))
            || SpecialPurpose.Any(network => network.Contains(address))))
            throw new HttpRequestException("The publisher must have public unicast addresses.");

        // Use the checked addresses for the connection itself. Resolving a second time
        // would permit a changed DNS answer between the address check and the TLS handshake.
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private bool IsPublishedDocument(string id)
    {
        if (id is "https://claude.ai/oauth/mcp-oauth-client-metadata"
            or "https://claude.ai/oauth/claude-code-client-metadata"
            or "https://chatgpt.com/oauth/client.json"
            or "https://chatgpt.com/oauth/codex/client.json")
            return true;

        // Callback-specific identities use the leading nine bytes of the resource URL digest.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(settings.Resource.AbsoluteUri));
        var callbackId = WebEncoders.Base64UrlEncode(hash, 0, 9);
        return id == $"https://chatgpt.com/oauth/{callbackId}/client.json"
            || id == $"https://chatgpt.com/oauth/codex/{callbackId}/client.json";
    }
}

internal sealed record OAuthClientMetadata(
    string? ClientId, string? ClientName, string[]? RedirectUris, string? TokenEndpointAuthMethod,
    string[]? GrantTypes, string[]? ResponseTypes, string? ApplicationType,
    string[]? TokenEndpointAuthMethodsSupported, JsonElement ClientSecret, JsonElement ClientSecretExpiresAt,
    JsonElement Jwks, JsonElement JwksUri)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false,
        MaxDepth = 16
    };

    // A CIMD may offer several token authentication methods. A document offering none
    // explicitly, or omitting both method properties, can identify a public PKCE client.
    internal bool SupportsPublicAuthorizationCode()
    {
        if (ClientSecret.ValueKind != JsonValueKind.Undefined || ClientSecretExpiresAt.ValueKind != JsonValueKind.Undefined
            || (Jwks.ValueKind != JsonValueKind.Undefined && JwksUri.ValueKind != JsonValueKind.Undefined)
            || (GrantTypes is not null && !GrantTypes.Contains("authorization_code"))
            || (ResponseTypes is not null && !ResponseTypes.Contains("code"))) return false;

        if (TokenEndpointAuthMethodsSupported is not { } methods)
            return TokenEndpointAuthMethod is null or "none";
        return methods.Contains("none") && !methods.Any(method => method?.StartsWith("client_secret_", StringComparison.Ordinal) == true)
            && (TokenEndpointAuthMethod is null || methods.Contains(TokenEndpointAuthMethod));
    }

    internal bool HasNameAndRedirects() =>
        !string.IsNullOrWhiteSpace(ClientName) && ClientName.Length <= 120 && !ClientName.Any(char.IsControl)
        && RedirectUris is { Length: > 0 and <= 16 } && RedirectUris.All(OAuthClient.IsRedirectUri);
}
