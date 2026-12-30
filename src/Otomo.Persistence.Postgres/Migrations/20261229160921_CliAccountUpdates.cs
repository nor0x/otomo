using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Otomo.Persistence.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261229160921_CliAccountUpdates : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "cli_updated_at",
            table: "cli_accounts",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "failed_cli_version",
            table: "cli_accounts",
            type: "character varying(50)",
            maxLength: 50,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "last_update_check_at",
            table: "cli_accounts",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "last_update_error",
            table: "cli_accounts",
            type: "character varying(500)",
            maxLength: 500,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "pinned_cli_version",
            table: "cli_accounts",
            type: "character varying(50)",
            maxLength: 50,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "previous_cli_version",
            table: "cli_accounts",
            type: "character varying(50)",
            maxLength: 50,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "update_policy",
            table: "cli_accounts",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "AutomaticTested"); // existing accounts get the default policy (spec 28 §6.13)

        migrationBuilder.AddColumn<Guid>(
            name: "update_task_id",
            table: "cli_accounts",
            type: "uuid",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "cli_updated_at",
            table: "cli_accounts");

        migrationBuilder.DropColumn(
            name: "failed_cli_version",
            table: "cli_accounts");

        migrationBuilder.DropColumn(
            name: "last_update_check_at",
            table: "cli_accounts");

        migrationBuilder.DropColumn(
            name: "last_update_error",
            table: "cli_accounts");

        migrationBuilder.DropColumn(
            name: "pinned_cli_version",
            table: "cli_accounts");

        migrationBuilder.DropColumn(
            name: "previous_cli_version",
            table: "cli_accounts");

        migrationBuilder.DropColumn(
            name: "update_policy",
            table: "cli_accounts");

        migrationBuilder.DropColumn(
            name: "update_task_id",
            table: "cli_accounts");
    }
}
