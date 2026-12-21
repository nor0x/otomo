using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Otomo.Persistence.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20261220212212_CliAccounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "cli_account_id",
            table: "usage_records",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "value_micro_usd",
            table: "usage_records",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.AlterColumn<Guid>(
            name: "agent_id",
            table: "sandboxes",
            type: "TEXT",
            nullable: true,
            oldClrType: typeof(Guid),
            oldType: "TEXT");

        migrationBuilder.AddColumn<Guid>(
            name: "cli_account_id",
            table: "sandboxes",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "mount_revision",
            table: "sandboxes",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "purpose",
            table: "sandboxes",
            type: "TEXT",
            maxLength: 32,
            nullable: false,
            defaultValue: "Agent");

        migrationBuilder.AddColumn<string>(
            name: "balance",
            table: "provider_connections",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "cli_accounts",
            columns: table => new
            {
                id = table.Column<Guid>(type: "TEXT", nullable: false),
                name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                cli = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                auth = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                api_key_secret_id = table.Column<Guid>(type: "TEXT", nullable: true),
                is_default = table.Column<bool>(type: "INTEGER", nullable: false),
                share_with_all_sandboxes = table.Column<bool>(type: "INTEGER", nullable: false),
                warn_at_percent = table.Column<int>(type: "INTEGER", nullable: false),
                volume_name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                sandbox_id = table.Column<Guid>(type: "TEXT", nullable: true),
                status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                cli_version = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                plan = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                signed_in_at = table.Column<long>(type: "INTEGER", nullable: true),
                credential_expires_at = table.Column<long>(type: "INTEGER", nullable: true),
                terms_acknowledged_at = table.Column<long>(type: "INTEGER", nullable: true),
                limits = table.Column<string>(type: "TEXT", nullable: true),
                warned_windows = table.Column<string>(type: "TEXT", nullable: false),
                last_checked_at = table.Column<long>(type: "INTEGER", nullable: true),
                last_check_error = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                concurrency_stamp = table.Column<int>(type: "INTEGER", nullable: false),
                workspace_id = table.Column<Guid>(type: "TEXT", nullable: false),
                created_at = table.Column<long>(type: "INTEGER", nullable: false),
                updated_at = table.Column<long>(type: "INTEGER", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_cli_accounts", x => x.id);
                table.ForeignKey(
                    name: "fk_cli_accounts_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_usage_records_cli_account_id_created_at",
            table: "usage_records",
            columns: new[] { "cli_account_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_usage_records_connection_id_created_at",
            table: "usage_records",
            columns: new[] { "connection_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_sandboxes_cli_account_id",
            table: "sandboxes",
            column: "cli_account_id");

        migrationBuilder.CreateIndex(
            name: "ix_cli_accounts_workspace_id_cli",
            table: "cli_accounts",
            columns: new[] { "workspace_id", "cli" });

        migrationBuilder.CreateIndex(
            name: "ix_cli_accounts_workspace_id_cli1",
            table: "cli_accounts",
            columns: new[] { "workspace_id", "cli" },
            unique: true,
            filter: "is_default");

        migrationBuilder.CreateIndex(
            name: "ix_cli_accounts_workspace_id_name",
            table: "cli_accounts",
            columns: new[] { "workspace_id", "name" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "cli_accounts");

        migrationBuilder.DropIndex(
            name: "ix_usage_records_cli_account_id_created_at",
            table: "usage_records");

        migrationBuilder.DropIndex(
            name: "ix_usage_records_connection_id_created_at",
            table: "usage_records");

        migrationBuilder.DropIndex(
            name: "ix_sandboxes_cli_account_id",
            table: "sandboxes");

        migrationBuilder.DropColumn(
            name: "cli_account_id",
            table: "usage_records");

        migrationBuilder.DropColumn(
            name: "value_micro_usd",
            table: "usage_records");

        migrationBuilder.DropColumn(
            name: "cli_account_id",
            table: "sandboxes");

        migrationBuilder.DropColumn(
            name: "mount_revision",
            table: "sandboxes");

        migrationBuilder.DropColumn(
            name: "purpose",
            table: "sandboxes");

        migrationBuilder.DropColumn(
            name: "balance",
            table: "provider_connections");

        migrationBuilder.AlterColumn<Guid>(
            name: "agent_id",
            table: "sandboxes",
            type: "TEXT",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
            oldClrType: typeof(Guid),
            oldType: "TEXT",
            oldNullable: true);
    }
}
