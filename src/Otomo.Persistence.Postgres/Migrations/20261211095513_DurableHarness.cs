using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Otomo.Persistence.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261211095513_DurableHarness : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "durable_conversations",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                next_seq = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                metadata = table.Column<string>(type: "jsonb", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_durable_conversations", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "durable_entries",
            columns: table => new
            {
                conversation_id = table.Column<Guid>(type: "uuid", nullable: false),
                seq = table.Column<long>(type: "bigint", nullable: false),
                id = table.Column<Guid>(type: "uuid", nullable: false),
                type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                payload = table.Column<string>(type: "jsonb", nullable: false),
                run_id = table.Column<Guid>(type: "uuid", nullable: true),
                state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                task_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_durable_entries", x => new { x.conversation_id, x.seq });
            });

        migrationBuilder.CreateTable(
            name: "durable_memos",
            columns: table => new
            {
                task_id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                value = table.Column<string>(type: "jsonb", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_durable_memos", x => new { x.task_id, x.key });
            });

        migrationBuilder.CreateTable(
            name: "durable_outbox",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                topic = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                data = table.Column<string>(type: "jsonb", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_durable_outbox", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "durable_signals",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                task_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                value = table.Column<string>(type: "jsonb", nullable: true),
                consumed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_durable_signals", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "durable_state_docs",
            columns: table => new
            {
                scope_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                value = table.Column<string>(type: "jsonb", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_durable_state_docs", x => new { x.scope_id, x.name });
            });

        migrationBuilder.CreateTable(
            name: "durable_submissions",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                conversation_id = table.Column<Guid>(type: "uuid", nullable: false),
                request_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                payload = table.Column<string>(type: "jsonb", nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                task_id = table.Column<Guid>(type: "uuid", nullable: true),
                result = table.Column<string>(type: "jsonb", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_durable_submissions", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "durable_tasks",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                kind_version = table.Column<int>(type: "integer", nullable: false),
                conversation_id = table.Column<Guid>(type: "uuid", nullable: true),
                parent_task_id = table.Column<Guid>(type: "uuid", nullable: true),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                phase = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                state = table.Column<string>(type: "jsonb", nullable: false),
                restart_count = table.Column<int>(type: "integer", nullable: false),
                phase_attempt = table.Column<int>(type: "integer", nullable: false),
                wake_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                waits = table.Column<string>(type: "jsonb", nullable: true),
                cancel_requested = table.Column<bool>(type: "boolean", nullable: false),
                cancel_reason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                lease_owner = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                priority = table.Column<int>(type: "integer", nullable: false, defaultValue: 100),
                result = table.Column<string>(type: "jsonb", nullable: true),
                error = table.Column<string>(type: "jsonb", nullable: true),
                row_version = table.Column<long>(type: "bigint", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_durable_tasks", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_durable_entries_id",
            table: "durable_entries",
            column: "id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_durable_outbox_published_at",
            table: "durable_outbox",
            column: "published_at");

        migrationBuilder.CreateIndex(
            name: "ix_durable_signals_consumed_at",
            table: "durable_signals",
            column: "consumed_at");

        migrationBuilder.CreateIndex(
            name: "ix_durable_signals_task_id_name_key",
            table: "durable_signals",
            columns: new[] { "task_id", "name", "key" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_durable_submissions_conversation_id_request_id",
            table: "durable_submissions",
            columns: new[] { "conversation_id", "request_id" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_durable_submissions_task_id",
            table: "durable_submissions",
            column: "task_id");

        migrationBuilder.CreateIndex(
            name: "ix_durable_tasks_conversation_id",
            table: "durable_tasks",
            column: "conversation_id");

        migrationBuilder.CreateIndex(
            name: "ix_durable_tasks_parent_task_id",
            table: "durable_tasks",
            column: "parent_task_id");

        migrationBuilder.CreateIndex(
            name: "ix_durable_tasks_status_lease_expires_at",
            table: "durable_tasks",
            columns: new[] { "status", "lease_expires_at" });

        migrationBuilder.CreateIndex(
            name: "ix_durable_tasks_status_wake_at",
            table: "durable_tasks",
            columns: new[] { "status", "wake_at" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "durable_conversations");

        migrationBuilder.DropTable(
            name: "durable_entries");

        migrationBuilder.DropTable(
            name: "durable_memos");

        migrationBuilder.DropTable(
            name: "durable_outbox");

        migrationBuilder.DropTable(
            name: "durable_signals");

        migrationBuilder.DropTable(
            name: "durable_state_docs");

        migrationBuilder.DropTable(
            name: "durable_submissions");

        migrationBuilder.DropTable(
            name: "durable_tasks");
    }
}
