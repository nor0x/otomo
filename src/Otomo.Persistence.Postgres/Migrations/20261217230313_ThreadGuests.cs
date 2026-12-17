using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Otomo.Persistence.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261217230313_ThreadGuests : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "thread_guests",
            columns: table => new
            {
                thread_id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                guest_thread_id = table.Column<Guid>(type: "uuid", nullable: false),
                first_mentioned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                last_turn_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_context_seq = table.Column<long>(type: "bigint", nullable: false),
                turn_count = table.Column<int>(type: "integer", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_thread_guests", x => new { x.thread_id, x.agent_id });
                table.ForeignKey(
                    name: "fk_thread_guests_agents_agent_id",
                    column: x => x.agent_id,
                    principalTable: "agents",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_thread_guests_threads_guest_thread_id",
                    column: x => x.guest_thread_id,
                    principalTable: "threads",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_thread_guests_threads_thread_id",
                    column: x => x.thread_id,
                    principalTable: "threads",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_thread_guests_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_thread_guests_agent_id",
            table: "thread_guests",
            column: "agent_id");

        migrationBuilder.CreateIndex(
            name: "ix_thread_guests_guest_thread_id",
            table: "thread_guests",
            column: "guest_thread_id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_thread_guests_workspace_id_agent_id_last_turn_at",
            table: "thread_guests",
            columns: new[] { "workspace_id", "agent_id", "last_turn_at" },
            descending: new[] { false, false, true });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "thread_guests");
    }
}
