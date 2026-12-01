using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Hostingaffe.Infrastructure.Persistence.Migrations;

[DbContext(typeof(HostingaffeDbContext))]
[Migration("20261201220000_KeepCredentialReceiptsWithoutSecrets")]
public sealed class KeepCredentialReceiptsWithoutSecrets : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            update idempotency set status = 410, body = null
            where body ? 'secret' or body->'token' ? 'secret' or body ? 'device_code'
               or body ? 'access_token' or body ? 'refresh_token' or body ? 'client_secret'
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Discarded credentials cannot be recovered.");
}
