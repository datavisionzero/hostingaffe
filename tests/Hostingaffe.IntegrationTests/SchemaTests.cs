using Microsoft.EntityFrameworkCore;
using Npgsql;
using Hostingaffe.Infrastructure.Persistence;

namespace Hostingaffe.IntegrationTests;

/// <summary>
/// The schema against a real Postgres. EF Core owning the migrations is what
/// lets an installation be <c>docker compose up</c> and nothing else, so the
/// thing worth proving is that they apply — that applying them twice is
/// uneventful, because two containers starting at once is an ordinary event —
/// and that what they create is what <c>docs/storage.md</c> says.
/// </summary>
[Collection(nameof(PostgresCollection))]
public sealed class SchemaTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Migrations_apply_to_an_empty_database()
    {
        var connectionString = await postgres.CreateDatabaseAsync();

        await using (var context = Migrated.ContextFor(connectionString))
        {
            Assert.NotEmpty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
            await Migrated.MigratorFor(context).ApplyAsync(TestContext.Current.CancellationToken);
        }

        await using (var context = Migrated.ContextFor(connectionString))
        {
            Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
            Assert.NotEmpty(await context.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task Applying_twice_finds_nothing_to_do()
    {
        var connectionString = await postgres.CreateDatabaseAsync();

        await using var first = Migrated.ContextFor(connectionString);
        await Migrated.MigratorFor(first).ApplyAsync(TestContext.Current.CancellationToken);

        await using var second = Migrated.ContextFor(connectionString);
        await Migrated.MigratorFor(second).ApplyAsync(TestContext.Current.CancellationToken);

        Assert.Empty(await second.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Migrations only run forward (ADR 0011), so an old image in front of a
    /// database a later version migrated has to refuse rather than serve.
    /// Asking for pending migrations cannot say that — there are none.
    /// </summary>
    [Fact]
    public async Task A_schema_from_a_newer_hostingaffe_is_refused()
    {
        var connectionString = await postgres.CreateDatabaseAsync();

        await using (var context = Migrated.ContextFor(connectionString))
        {
            await Migrated.MigratorFor(context).ApplyAsync(TestContext.Current.CancellationToken);

            await context.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
                VALUES ('29991231235959_SomethingThisVersionNeverHeardOf', '10.0.0')
                """,
                TestContext.Current.CancellationToken);
        }

        await using (var context = Migrated.ContextFor(connectionString))
        {
            var refusal = await Assert.ThrowsAsync<SchemaIsNewerException>(
                () => Migrated.MigratorFor(context).ApplyAsync(TestContext.Current.CancellationToken));

            Assert.Equal(["29991231235959_SomethingThisVersionNeverHeardOf"], refusal.Migrations);
        }
    }

    [Fact]
    public async Task The_tables_are_the_ones_storage_md_declares()
    {
        await using var migrated = await Migrated.EmptyAsync(postgres);

        var tables = await NamesAsync(
            migrated.ConnectionString,
            "select table_name from information_schema.tables where table_schema = 'public' and table_type = 'BASE TABLE'");

        Assert.Equal(
            [
                "__EFMigrationsHistory",
                "assigned_key", "browser_session", "deployment", "device_login", "file", "file_revision",
                "history", "idempotency",
                "identity", "identity_metadata", "installation", "installation_depends_on",
                "installation_port", "installation_secret",
                "machine", "machine_port", "machine_report", "machine_token",
                "mcp_grant", "mcp_refresh_token", "oauth_clients", "one_time_secret", "page", "provider", "software", "token",
            ],
            tables);
    }

    /// <summary>
    /// Every index is declared, none is inferred: the list is the one in
    /// <c>docs/storage.md</c>, plus a primary key per table. The one the model
    /// cannot express — the expression index on the identity's name — is SQL in
    /// the migration, and this is what proves it arrived.
    /// </summary>
    [Fact]
    public async Task The_indexes_are_the_ones_storage_md_declares()
    {
        await using var migrated = await Migrated.EmptyAsync(postgres);

        var indexes = await NamesAsync(
            migrated.ConnectionString,
            "select indexname from pg_indexes where schemaname = 'public'");

        Assert.Equal(
            [
                "AK_provider_key",
                "PK___EFMigrationsHistory", "PK_oauth_clients",
                "browser_session_hash", "browser_session_user",
                "deployment_letters", "deployment_number", "deployment_search", "deployment_when",
                "device_login_code_hash", "device_login_user_code",
                "file_letters", "file_on_installation", "file_on_machine",
                "file_revision_letters", "file_revision_search", "file_search",
                "history_subject", "history_when",
                "identity_email", "identity_metadata_identity", "identity_name",
                "installation_depends_on_target",
                "installation_key", "installation_letters", "installation_machine", "installation_search",
                "installation_secret_letters", "installation_secret_search", "installation_software",
                "ix_oauth_clients_pending",
                "machine_host", "machine_key", "machine_letters", "machine_provider",
                "machine_report_number", "machine_report_when",
                "machine_search", "machine_token_machine", "machine_token_secret_hash",
                "mcp_grant_access", "mcp_grant_code", "mcp_grant_expiry", "mcp_refresh_grant",
                "one_live_secret_per_purpose", "one_time_secret_hash",
                "page_body_letters", "page_on_installation", "page_on_machine", "page_search",
                "page_slug", "page_title_letters",
                "pk_assigned_key", "pk_browser_session", "pk_deployment", "pk_device_login",
                "pk_file", "pk_file_revision", "pk_history", "pk_idempotency",
                "pk_identity", "pk_identity_metadata", "pk_installation",
                "pk_installation_depends_on", "pk_installation_port", "pk_installation_secret",
                "pk_machine", "pk_machine_port", "pk_machine_report", "pk_machine_token",
                "pk_mcp_grant", "pk_mcp_refresh_token", "pk_one_time_secret", "pk_page", "pk_provider", "pk_software", "pk_token",
                "provider_key", "provider_letters", "provider_search",
                "software_key", "software_letters", "software_search", "token_agent", "token_secret_hash",
            ],
            indexes);

        Assert.Empty(await NamesAsync(migrated.ConnectionString, "select viewname from pg_views where schemaname = 'public'"));
    }

    private static async Task<IReadOnlyList<string>> NamesAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);

        var names = new List<string>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            names.Add(reader.GetString(0));
        }

        return [.. names.Order(StringComparer.Ordinal)];
    }
}
