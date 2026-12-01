using Hostingaffe.Application.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Hostingaffe.Infrastructure.Persistence;

public sealed class RegisteredOAuthClients(HostingaffeDbContext db, TimeProvider clock) : IRegisteredOAuthClients
{
    public async Task AddAsync(OAuthClient client, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await db.Set<OAuthClient>().Where(row => row.RegistrationExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);
        db.Add(client);
        await db.SaveChangesAsync(cancellationToken);
    }

    public Task<OAuthClient?> FindAsync(string id, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        return db.Set<OAuthClient>().AsNoTracking().SingleOrDefaultAsync(
            client => client.Id == id && (client.RegistrationExpiresAt == null || client.RegistrationExpiresAt > now),
            cancellationToken);
    }
}

internal sealed class OAuthClientConfiguration : IEntityTypeConfiguration<OAuthClient>
{
    public void Configure(EntityTypeBuilder<OAuthClient> builder)
    {
        builder.ToTable("oauth_clients");
        builder.HasKey(client => client.Id);
        builder.Property(client => client.Id).HasColumnName("id").HasMaxLength(32);
        builder.Property(client => client.Name).HasColumnName("name").HasMaxLength(120);
        builder.Property(client => client.AuthMethod).HasColumnName("auth_method").HasMaxLength(32);
        builder.Property(client => client.RedirectUris).HasColumnName("redirect_uris");
        builder.Property(client => client.RegistrationExpiresAt).HasColumnName("registration_expires_at");
        builder.HasIndex(client => client.RegistrationExpiresAt).HasDatabaseName("ix_oauth_clients_pending")
            .HasFilter("registration_expires_at IS NOT NULL");
        builder.Property(client => client.SecretDigest).HasColumnName("secret_digest");
    }
}
