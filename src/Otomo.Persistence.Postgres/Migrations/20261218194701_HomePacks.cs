using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Otomo.Persistence.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261218194701_HomePacks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "home_packs",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "character varying(81)", maxLength: 81, nullable: false),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                title = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                author = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                current_version_number = table.Column<int>(type: "integer", nullable: false),
                source = table.Column<string>(type: "jsonb", nullable: true),
                concurrency_stamp = table.Column<int>(type: "integer", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_home_packs", x => x.id);
                table.ForeignKey(
                    name: "fk_home_packs_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "home_pack_versions",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                pack_id = table.Column<Guid>(type: "uuid", nullable: false),
                number = table.Column<int>(type: "integer", nullable: false),
                manifest = table.Column<string>(type: "jsonb", nullable: false),
                files = table.Column<string>(type: "jsonb", nullable: false),
                change_note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_by_agent_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_home_pack_versions", x => x.id);
                table.ForeignKey(
                    name: "fk_home_pack_versions_home_packs_pack_id",
                    column: x => x.pack_id,
                    principalTable: "home_packs",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_home_pack_versions_pack_id_number",
            table: "home_pack_versions",
            columns: new[] { "pack_id", "number" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_home_packs_workspace_id_key",
            table: "home_packs",
            columns: new[] { "workspace_id", "key" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "home_pack_versions");

        migrationBuilder.DropTable(
            name: "home_packs");
    }
}
