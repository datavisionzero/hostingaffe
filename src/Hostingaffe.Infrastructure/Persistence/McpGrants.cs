using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Hostingaffe.Application.Ports;
using Hostingaffe.Domain;
using Hostingaffe.Domain.Identities;
using Microsoft.EntityFrameworkCore;

namespace Hostingaffe.Infrastructure.Persistence;

/// <summary>A consent decision binds one user, client, redirect, resource, and scope.</summary>
internal sealed class McpGrant
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string ClientId { get; set; }
    public required string RedirectUri { get; set; }
    public required string Resource { get; set; }
    public required string Scope { get; set; }
    public required string Challenge { get; set; }
    public required byte[] CodeHash { get; set; }
    public DateTimeOffset CodeExpiresAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public byte[]? AccessHash { get; set; }
    public DateTimeOffset? AccessExpiresAt { get; set; }
    public string? AccessScope { get; set; }
    public byte[]? RefreshHash { get; set; }
    public bool Revoked { get; set; }
}

// Retain every refresh digest until the family expires so a replay can revoke
// the current pair even when several generations of tokens have been issued.
internal sealed class McpRefreshToken
{
    public required byte[] Hash { get; set; }
    public Guid GrantId { get; set; }
}

public sealed record McpTokenPair(string AccessToken, string RefreshToken, string Scope, int ExpiresIn);

public sealed class McpGrants(HostingaffeDbContext db, TimeProvider clock)
{
    private const string CodePrefix = "mcc_";
    private const string AccessPrefix = "mca_";
    private const string RefreshPrefix = "mcr_";

    public async Task<string> AuthorizeAsync(Guid userId, string clientId, string redirectUri, string resource,
        string scope, string codeChallenge, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var code = NewSecret(CodePrefix);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (Guid.TryParseExact(clientId, "N", out _))
        {
            // Keep a dynamic registration once a person has approved it. Eligibility
            // and promotion must still hold when storing the grant.
            var registered = await db.Set<OAuthClient>().Where(c => c.Id == clientId
                    && (c.RegistrationExpiresAt == null || c.RegistrationExpiresAt > now))
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.RegistrationExpiresAt, (DateTimeOffset?)null), ct);
            if (registered != 1) throw Refusal.Validation("client_id", "The client registration has expired.");
        }
        await PurgeExpiredAsync(db, ct);
        db.Add(new McpGrant
        {
            Id = Guid.CreateVersion7(), UserId = userId, ClientId = clientId, RedirectUri = redirectUri,
            Resource = resource, Scope = scope, Challenge = codeChallenge, CodeHash = Hash(code),
            CodeExpiresAt = now.AddMinutes(5), ExpiresAt = now.AddMinutes(5)
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return code;
    }

    public async Task<McpTokenPair?> RedeemAsync(string code, string clientId, string? redirect, string resource,
        string verifier, CancellationToken ct)
    {
        if (!IsSecret(code, CodePrefix) || verifier.Length is < 43 or > 128 ||
            !verifier.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~'))
            return null;

        var digest = Hash(code);
        var challenge = Base64Url.EncodeToString(Hash(verifier));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var grant = await db.Set<McpGrant>()
            .FromSqlInterpolated($"SELECT * FROM mcp_grant WHERE code_hash = {digest} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        var now = clock.GetUtcNow();
        if (grant is null || grant.Revoked || grant.ClientId != clientId || grant.Resource != resource ||
            (redirect is not null && grant.RedirectUri != redirect) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(grant.Challenge), Encoding.ASCII.GetBytes(challenge)))
            return null;

        // Once redeemed, replay with all the right bindings is evidence that
        // both parties possess the grant. Invalidate the tokens already issued.
        if (grant.RefreshHash is not null)
        {
            await RevokeAsync(grant, ct);
            await tx.CommitAsync(ct);
            return null;
        }
        if (grant.CodeExpiresAt <= now || !await ActiveAsync(grant.UserId, ct))
            return null;

        grant.ExpiresAt = now.AddDays(30);
        var pair = await RotateAsync(grant, grant.Scope, now, ct);
        await tx.CommitAsync(ct);
        return pair;
    }

    public async Task<McpTokenPair?> RefreshAsync(string token, string clientId, string resource,
        string? scope, CancellationToken ct)
    {
        if (!IsSecret(token, RefreshPrefix)) return null;
        var digest = Hash(token);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var grant = await LockByRefreshAsync(digest, ct);
        var now = clock.GetUtcNow();
        if (grant is null || grant.ClientId != clientId || grant.Resource != resource ||
            grant.Revoked || grant.ExpiresAt <= now || grant.RefreshHash is null)
            return null;

        if (!CryptographicOperations.FixedTimeEquals(digest, grant.RefreshHash))
        {
            await RevokeAsync(grant, ct);
            await tx.CommitAsync(ct);
            return null;
        }
        if (!await ActiveAsync(grant.UserId, ct)) return null;
        if (scope is not null && (string.IsNullOrWhiteSpace(scope)
            || scope.Split(' ').Except(grant.Scope.Split(' '), StringComparer.Ordinal).Any()))
            throw new McpInvalidScopeException();

        var pair = await RotateAsync(grant, scope ?? grant.Scope, now, ct);
        await tx.CommitAsync(ct);
        return pair;
    }

    public async Task RevokeAsync(string token, string clientId, CancellationToken ct)
    {
        var refresh = IsSecret(token, RefreshPrefix);
        if (!refresh && !IsSecret(token, AccessPrefix)) return;
        var digest = Hash(token);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var grant = refresh ? await LockByRefreshAsync(digest, ct)
            : await db.Set<McpGrant>().FromSqlInterpolated($"SELECT * FROM mcp_grant WHERE access_hash = {digest} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
        if (grant is not null && grant.ClientId == clientId)
            await RevokeAsync(grant, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<(Caller Caller, string Scope)?> AuthenticateAsync(string token, string resource, CancellationToken ct)
    {
        if (!IsSecret(token, AccessPrefix)) return null;
        var digest = Hash(token);
        var now = clock.GetUtcNow();
        var admitted = await (from g in db.Set<McpGrant>().AsNoTracking()
            join u in db.Users.AsNoTracking() on g.UserId equals u.Id
            where !g.Revoked && g.Resource == resource && g.AccessHash == digest &&
                g.AccessExpiresAt > now && g.ExpiresAt > now && u.State == UserState.Active
            select new { User = u, g.AccessScope }).SingleOrDefaultAsync(ct);
        if (admitted is null) return null;
        var user = admitted.User;
        return (new Caller(user.Id, user.Kind, user.Name, user.Administrator, null, Guid.Empty, string.Empty, default),
            admitted.AccessScope!);
    }

    internal static Task PurgeExpiredAsync(HostingaffeDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            DELETE FROM mcp_grant WHERE id IN (
                SELECT id FROM mcp_grant WHERE expires_at <= now() ORDER BY expires_at
                LIMIT {Transactions.Batch} FOR UPDATE SKIP LOCKED)
            """, ct);

    private Task<McpGrant?> LockByRefreshAsync(byte[] digest, CancellationToken ct) =>
        db.Set<McpGrant>().FromSqlInterpolated(
            $"""
            SELECT * FROM mcp_grant WHERE id = (
                SELECT grant_id FROM mcp_refresh_token WHERE hash = {digest}
            ) FOR UPDATE
            """).SingleOrDefaultAsync(ct);

    private Task<bool> ActiveAsync(Guid userId, CancellationToken ct) =>
        db.Users.AnyAsync(user => user.Id == userId && user.State == UserState.Active, ct);

    private async Task<McpTokenPair> RotateAsync(McpGrant grant, string scope, DateTimeOffset now, CancellationToken ct)
    {
        var access = NewSecret(AccessPrefix);
        var refresh = NewSecret(RefreshPrefix);
        grant.AccessHash = Hash(access);
        grant.AccessScope = scope;
        grant.AccessExpiresAt = now.AddMinutes(15) < grant.ExpiresAt ? now.AddMinutes(15) : grant.ExpiresAt;
        grant.RefreshHash = Hash(refresh);
        db.Add(new McpRefreshToken { Hash = grant.RefreshHash, GrantId = grant.Id });
        await db.SaveChangesAsync(ct);
        return new(access, refresh, scope, (int)(grant.AccessExpiresAt.Value - now).TotalSeconds);
    }

    private async Task RevokeAsync(McpGrant grant, CancellationToken ct)
    {
        grant.Revoked = true;
        await db.SaveChangesAsync(ct);
    }

    private static string NewSecret(string prefix) => prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    private static bool IsSecret(string token, string prefix) => token.Length == prefix.Length + 43 && token.StartsWith(prefix, StringComparison.Ordinal);
    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

public sealed class McpInvalidScopeException : Exception;
