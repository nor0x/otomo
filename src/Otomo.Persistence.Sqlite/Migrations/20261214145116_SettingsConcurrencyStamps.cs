using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Otomo.Persistence.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20261214145116_SettingsConcurrencyStamps : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "concurrency_stamp",
            table: "workspaces",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "concurrency_stamp",
            table: "user_preferences",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "concurrency_stamp",
            table: "slash_commands",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "concurrency_stamp",
            table: "secrets",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "concurrency_stamp",
            table: "workspaces");

        migrationBuilder.DropColumn(
            name: "concurrency_stamp",
            table: "user_preferences");

        migrationBuilder.DropColumn(
            name: "concurrency_stamp",
            table: "slash_commands");

        migrationBuilder.DropColumn(
            name: "concurrency_stamp",
            table: "secrets");
    }
}
