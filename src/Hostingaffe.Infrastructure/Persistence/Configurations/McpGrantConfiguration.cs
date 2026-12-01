using Hostingaffe.Domain.Identities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Hostingaffe.Infrastructure.Persistence.Configurations;

internal sealed class McpGrantConfiguration : IEntityTypeConfiguration<McpGrant>
{
    public void Configure(EntityTypeBuilder<McpGrant> builder)
    {
        builder.ToTable("mcp_grant");
        builder.HasKey(g => g.Id).HasName("pk_mcp_grant");
        builder.Property(g => g.Id).HasColumnName("id");
        builder.Property(g => g.UserId).HasColumnName("user_id");
        builder.Property(g => g.ClientId).HasColumnName("client_id");
        builder.Property(g => g.RedirectUri).HasColumnName("redirect_uri");
        builder.Property(g => g.Resource).HasColumnName("resource");
        builder.Property(g => g.Scope).HasColumnName("scope");
        builder.Property(g => g.Challenge).HasColumnName("challenge");
        builder.Property(g => g.CodeHash).HasColumnName("code_hash");
        builder.Property(g => g.CodeExpiresAt).HasColumnName("code_expires_at");
        builder.Property(g => g.ExpiresAt).HasColumnName("expires_at");
        builder.Property(g => g.AccessHash).HasColumnName("access_hash");
        builder.Property(g => g.AccessScope).HasColumnName("access_scope");
        builder.Property(g => g.AccessExpiresAt).HasColumnName("access_expires_at");
        builder.Property(g => g.RefreshHash).HasColumnName("refresh_hash");
        builder.Property(g => g.Revoked).HasColumnName("revoked");
        builder.HasOne<User>().WithMany().HasForeignKey(g => g.UserId).HasConstraintName("fk_mcp_grant_user").OnDelete(DeleteBehavior.NoAction);
        builder.HasIndex(g => g.CodeHash).IsUnique().HasDatabaseName("mcp_grant_code");
        builder.HasIndex(g => g.AccessHash).IsUnique().HasDatabaseName("mcp_grant_access");
        builder.HasIndex(g => g.ExpiresAt).HasDatabaseName("mcp_grant_expiry");
    }
}

internal sealed class McpRefreshTokenConfiguration : IEntityTypeConfiguration<McpRefreshToken>
{
    public void Configure(EntityTypeBuilder<McpRefreshToken> builder)
    {
        builder.ToTable("mcp_refresh_token");
        builder.HasKey(t => t.Hash).HasName("pk_mcp_refresh_token");
        builder.Property(t => t.Hash).HasColumnName("hash");
        builder.Property(t => t.GrantId).HasColumnName("grant_id");
        builder.HasIndex(t => t.GrantId).HasDatabaseName("mcp_refresh_grant");
        builder.HasOne<McpGrant>().WithMany().HasForeignKey(t => t.GrantId)
            .HasConstraintName("fk_mcp_refresh_grant").OnDelete(DeleteBehavior.Cascade);
    }
}
