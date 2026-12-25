using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Otomo.Persistence.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261225120651_AgentMemory : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "memory_items",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: true),
                scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                text = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                trust = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                pinned = table.Column<bool>(type: "boolean", nullable: false),
                provenance = table.Column<string>(type: "jsonb", nullable: false),
                idempotency_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                use_count = table.Column<int>(type: "integer", nullable: false),
                embedding = table.Column<byte[]>(type: "bytea", nullable: true),
                embedding_model = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                stale_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                concurrency_stamp = table.Column<int>(type: "integer", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_memory_items", x => x.id);
                table.ForeignKey(
                    name: "fk_memory_items_agents_agent_id",
                    column: x => x.agent_id,
                    principalTable: "agents",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_memory_items_users_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_memory_items_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "memory_reflections",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                occurrence_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                watermark = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                report = table.Column<string>(type: "jsonb", nullable: true),
                error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_memory_reflections", x => x.id);
                table.ForeignKey(
                    name: "fk_memory_reflections_agents_agent_id",
                    column: x => x.agent_id,
                    principalTable: "agents",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_memory_reflections_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_memory_items_agent_id_idempotency_key",
            table: "memory_items",
            columns: new[] { "agent_id", "idempotency_key" },
            unique: true,
            filter: "idempotency_key IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ix_memory_items_agent_id_status",
            table: "memory_items",
            columns: new[] { "agent_id", "status" });

        migrationBuilder.CreateIndex(
            name: "ix_memory_items_agent_id_user_id",
            table: "memory_items",
            columns: new[] { "agent_id", "user_id" });

        migrationBuilder.CreateIndex(
            name: "ix_memory_items_user_id",
            table: "memory_items",
            column: "user_id");

        migrationBuilder.CreateIndex(
            name: "ix_memory_items_workspace_id",
            table: "memory_items",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_memory_reflections_agent_id_occurrence_key",
            table: "memory_reflections",
            columns: new[] { "agent_id", "occurrence_key" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_memory_reflections_workspace_id",
            table: "memory_reflections",
            column: "workspace_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "memory_items");

        migrationBuilder.DropTable(
            name: "memory_reflections");
    }
}
