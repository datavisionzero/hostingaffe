using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hostingaffe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TheInstanceAuthorizesMcpClients : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "mcp_grant",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<string>(type: "text", nullable: false),
                    redirect_uri = table.Column<string>(type: "text", nullable: false),
                    resource = table.Column<string>(type: "text", nullable: false),
                    scope = table.Column<string>(type: "text", nullable: false),
                    challenge = table.Column<string>(type: "text", nullable: false),
                    code_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    code_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    access_hash = table.Column<byte[]>(type: "bytea", nullable: true),
                    access_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    access_scope = table.Column<string>(type: "text", nullable: true),
                    refresh_hash = table.Column<byte[]>(type: "bytea", nullable: true),
                    revoked = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_mcp_grant", x => x.id);
                    table.ForeignKey(
                        name: "fk_mcp_grant_user",
                        column: x => x.user_id,
                        principalTable: "identity",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "oauth_clients",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    redirect_uris = table.Column<string[]>(type: "text[]", nullable: false),
                    auth_method = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    secret_digest = table.Column<byte[]>(type: "bytea", nullable: true),
                    registration_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oauth_clients", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "mcp_refresh_token",
                columns: table => new
                {
                    hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    grant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_mcp_refresh_token", x => x.hash);
                    table.ForeignKey(
                        name: "fk_mcp_refresh_grant",
                        column: x => x.grant_id,
                        principalTable: "mcp_grant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "mcp_grant_access",
                table: "mcp_grant",
                column: "access_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "mcp_grant_code",
                table: "mcp_grant",
                column: "code_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "mcp_grant_expiry",
                table: "mcp_grant",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "mcp_refresh_grant",
                table: "mcp_refresh_token",
                column: "grant_id");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_clients_pending",
                table: "oauth_clients",
                column: "registration_expires_at",
                filter: "registration_expires_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "mcp_refresh_token");

            migrationBuilder.DropTable(
                name: "oauth_clients");

            migrationBuilder.DropTable(
                name: "mcp_grant");
        }
    }
}
