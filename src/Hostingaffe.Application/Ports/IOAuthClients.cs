using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Hostingaffe.Application.Ports;

/// <summary>A registered OAuth client. Its name is supplied by the client and is displayed at consent.</summary>
public sealed partial class OAuthClient
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string[] RedirectUris { get; init; }
    public required string AuthMethod { get; init; }
    public byte[]? SecretDigest { get; init; }
    public DateTimeOffset? RegistrationExpiresAt { get; init; }

    public bool Authenticates(string method, string? secret)
    {
        if (AuthMethod != method) return false;
        if (method == "none") return secret is null;
        return secret is { Length: > 0 and <= 256 } && SecretDigest is not null &&
            CryptographicOperations.FixedTimeEquals(SecretDigest, Digest(secret));
    }

    public static byte[] Digest(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    public bool AcceptsRedirect(string candidate)
    {
        if (!IsRedirectUri(candidate)) return false;
        if (RedirectUris.Contains(candidate, StringComparer.Ordinal)) return true;

        // RFC 8252 permits a native application to bind an ephemeral loopback port.
        // Match every other character literally, including the host spelling and escaped path.
        var callback = Loopback().Match(candidate);
        return callback.Success && RedirectUris.Any(registered =>
        {
            var allowed = Loopback().Match(registered);
            return allowed.Success && allowed.Groups["host"].Value == callback.Groups["host"].Value
                && allowed.Groups["tail"].Value == callback.Groups["tail"].Value;
        });
    }

    public static bool IsRedirectUri(string? address)
    {
        if (address is not { Length: > 0 and <= 2048 } || address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            || address.Contains('\\') || address.Contains('#') || address.Contains('*')
            || !Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || !uri.IsWellFormedOriginalString() || uri.UserInfo.Length != 0 || uri.Host.Length == 0)
            return false;
        return uri.Scheme == "https" || Loopback().IsMatch(address);
    }

    [GeneratedRegex(@"\Ahttp://(?<host>localhost|127\.0\.0\.1|\[::1\])(?::[0-9]{1,5})?(?<tail>[/?].*|)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Loopback();
}

public interface IOAuthClients
{
    Task<OAuthClient?> ResolveAsync(string clientId, CancellationToken cancellationToken);
}

/// <summary>Dynamic registrations at this installation, including only a digest of a confidential client's secret.</summary>
public interface IRegisteredOAuthClients
{
    Task AddAsync(OAuthClient client, CancellationToken cancellationToken);
    Task<OAuthClient?> FindAsync(string id, CancellationToken cancellationToken);
}
