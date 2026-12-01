using Microsoft.EntityFrameworkCore;
using Npgsql;
using Hostingaffe.Application.Ports;

namespace Hostingaffe.Infrastructure.Persistence;

/// <summary>The idempotency rows; the purge takes those older than a day.</summary>
public sealed class Idempotency(HostingaffeDbContext context, ITransactions transactions) : IIdempotency
{
    public async Task<StoredReply?> FindAsync(Guid identityId, string key, CancellationToken cancellationToken)
    {
        var row = await context.Idempotency
            .AsNoTracking()
            .SingleOrDefaultAsync(r => r.IdentityId == identityId && r.Key == key, cancellationToken);

        return row is null ? null : new StoredReply(row.RequestHash, row.Status, row.Body, row.CreatedAt);
    }

    public Task<StoredReply?> IssueOnceAsync(Guid identityId, string key, byte[] hash, DateTimeOffset now,
        Func<Task<bool>> issue, CancellationToken cancellationToken) =>
        transactions.RunAsync<StoredReply?>(async () =>
        {
            // The unique key also serializes concurrent retries. A rollback frees it.
            var claimed = await context.Database.ExecuteSqlInterpolatedAsync($"""
                insert into idempotency (identity_id, key, request_hash, status, body, created_at)
                values ({identityId}, {key}, {hash}, 410, null, {now})
                on conflict (identity_id, key) do update
                set request_hash = excluded.request_hash, status = 410, body = null, created_at = excluded.created_at
                where idempotency.created_at <= excluded.created_at - interval '24 hours'
                """, cancellationToken);
            if (claimed == 0)
                return await FindAsync(identityId, key, cancellationToken)
                    ?? throw new InvalidOperationException("The locked idempotency receipt is missing.");

            if (!await issue())
                await context.Idempotency.Where(r => r.IdentityId == identityId && r.Key == key)
                    .ExecuteDeleteAsync(cancellationToken);
            return null;
        }, cancellationToken);

    public async Task StoreAsync(Guid identityId, string key, StoredReply reply, CancellationToken cancellationToken)
    {
        // A stale row — older than a day, not yet purged — is replaced; a
        // concurrent twin of this very request loses on the primary key, and
        // the reply it got was as good as ours.
        await context.Idempotency
            .Where(r => r.IdentityId == identityId && r.Key == key && r.CreatedAt <= reply.CreatedAt.AddHours(-24))
            .ExecuteDeleteAsync(cancellationToken);

        context.Idempotency.Add(IdempotencyRecord.Of(identityId, key, reply.RequestHash, reply.Status, reply.Body, reply.CreatedAt));
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException collision) when (collision.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            context.ChangeTracker.Clear();
        }
    }
}
