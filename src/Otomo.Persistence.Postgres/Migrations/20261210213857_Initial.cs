using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Otomo.Persistence.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261210213857_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "log_events",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: true),
                timestamp = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                level = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                category = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                message = table.Column<string>(type: "text", nullable: false),
                exception = table.Column<string>(type: "text", nullable: true),
                agent_id = table.Column<Guid>(type: "uuid", nullable: true),
                run_id = table.Column<Guid>(type: "uuid", nullable: true),
                sandbox_id = table.Column<Guid>(type: "uuid", nullable: true),
                trace_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                properties = table.Column<string>(type: "jsonb", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_log_events", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "roles",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                normalized_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                concurrency_stamp = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_roles", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "users",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                display_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                last_login_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                normalized_user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                normalized_email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                email_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                password_hash = table.Column<string>(type: "text", nullable: true),
                security_stamp = table.Column<string>(type: "text", nullable: true),
                concurrency_stamp = table.Column<string>(type: "text", nullable: true),
                phone_number = table.Column<string>(type: "text", nullable: true),
                phone_number_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                two_factor_enabled = table.Column<bool>(type: "boolean", nullable: false),
                lockout_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                lockout_enabled = table.Column<bool>(type: "boolean", nullable: false),
                access_failed_count = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_users", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "workspaces",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                slug = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                settings = table.Column<string>(type: "jsonb", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_workspaces", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "role_claims",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                role_id = table.Column<Guid>(type: "uuid", nullable: false),
                claim_type = table.Column<string>(type: "text", nullable: true),
                claim_value = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_role_claims", x => x.id);
                table.ForeignKey(
                    name: "fk_role_claims_roles_role_id",
                    column: x => x.role_id,
                    principalTable: "roles",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_claims",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                claim_type = table.Column<string>(type: "text", nullable: true),
                claim_value = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_user_claims", x => x.id);
                table.ForeignKey(
                    name: "fk_user_claims_users_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_logins",
            columns: table => new
            {
                login_provider = table.Column<string>(type: "text", nullable: false),
                provider_key = table.Column<string>(type: "text", nullable: false),
                provider_display_name = table.Column<string>(type: "text", nullable: true),
                user_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_user_logins", x => new { x.login_provider, x.provider_key });
                table.ForeignKey(
                    name: "fk_user_logins_users_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_roles",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                role_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_user_roles", x => new { x.user_id, x.role_id });
                table.ForeignKey(
                    name: "fk_user_roles_roles_role_id",
                    column: x => x.role_id,
                    principalTable: "roles",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_user_roles_users_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_tokens",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                login_provider = table.Column<string>(type: "text", nullable: false),
                name = table.Column<string>(type: "text", nullable: false),
                value = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_user_tokens", x => new { x.user_id, x.login_provider, x.name });
                table.ForeignKey(
                    name: "fk_user_tokens_users_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "agents",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                slug = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                appearance = table.Column<string>(type: "jsonb", nullable: false),
                harness_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                current_version_id = table.Column<Guid>(type: "uuid", nullable: false),
                sandbox_id = table.Column<Guid>(type: "uuid", nullable: true),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                source_template_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                archived_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                concurrency_stamp = table.Column<int>(type: "integer", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_agents", x => x.id);
                table.ForeignKey(
                    name: "fk_agents_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "artifacts",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                thread_id = table.Column<Guid>(type: "uuid", nullable: true),
                run_id = table.Column<Guid>(type: "uuid", nullable: true),
                output_type_id = table.Column<Guid>(type: "uuid", nullable: true),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                current_version_id = table.Column<Guid>(type: "uuid", nullable: false),
                pinned = table.Column<bool>(type: "boolean", nullable: false),
                archived_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_artifacts", x => x.id);
                table.ForeignKey(
                    name: "fk_artifacts_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "devices",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                platform = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                token_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_devices", x => x.id);
                table.ForeignKey(
                    name: "fk_devices_users_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_devices_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "files",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                blob_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                mime_type = table.Column<string>(type: "character varying(127)", maxLength: 127, nullable: false),
                size_bytes = table.Column<long>(type: "bigint", nullable: false),
                origin = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_files", x => x.id);
                table.ForeignKey(
                    name: "fk_files_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "input_requests",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                thread_id = table.Column<Guid>(type: "uuid", nullable: false),
                run_id = table.Column<Guid>(type: "uuid", nullable: false),
                tool_call_id = table.Column<Guid>(type: "uuid", nullable: true),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                payload = table.Column<string>(type: "jsonb", nullable: false),
                response = table.Column<string>(type: "jsonb", nullable: true),
                answered_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                answered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_input_requests", x => x.id);
                table.ForeignKey(
                    name: "fk_input_requests_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "knowledge_bases",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                graph_id = table.Column<Guid>(type: "uuid", nullable: false),
                embedding_model = table.Column<string>(type: "jsonb", nullable: false),
                embedding_dimensions = table.Column<int>(type: "integer", nullable: false),
                chunking = table.Column<string>(type: "jsonb", nullable: false),
                graph_extraction = table.Column<string>(type: "jsonb", nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                document_count = table.Column<int>(type: "integer", nullable: false),
                chunk_count = table.Column<int>(type: "integer", nullable: false),
                concurrency_stamp = table.Column<int>(type: "integer", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_knowledge_bases", x => x.id);
                table.ForeignKey(
                    name: "fk_knowledge_bases_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "mcp_servers",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                transport = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                command = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                args = table.Column<string>(type: "jsonb", nullable: false),
                env = table.Column<string>(type: "jsonb", nullable: false),
                secret_env = table.Column<string>(type: "jsonb", nullable: false),
                url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                headers = table.Column<string>(type: "jsonb", nullable: false),
                secret_headers = table.Column<string>(type: "jsonb", nullable: false),
                auth = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                o_auth_token_secret_id = table.Column<Guid>(type: "uuid", nullable: true),
                default_approval = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                tool_cache = table.Column<string>(type: "jsonb", nullable: false),
                tool_cache_updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                concurrency_stamp = table.Column<int>(type: "integer", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_mcp_servers", x => x.id);
                table.ForeignKey(
                    name: "fk_mcp_servers_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "notifications",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                body = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                route = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                read_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_notifications", x => x.id);
                table.ForeignKey(
                    name: "fk_notifications_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "output_types",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                contract = table.Column<string>(type: "text", nullable: false),
                json_schema = table.Column<string>(type: "text", nullable: true),
                template_file_id = table.Column<Guid>(type: "uuid", nullable: true),
                skill_id = table.Column<Guid>(type: "uuid", nullable: true),
                validation = table.Column<string>(type: "jsonb", nullable: false),
                is_built_in = table.Column<bool>(type: "boolean", nullable: false),
                concurrency_stamp = table.Column<int>(type: "integer", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_output_types", x => x.id);
                table.ForeignKey(
                    name: "fk_output_types_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "provider_connections",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                base_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                api_key_secret_id = table.Column<Guid>(type: "uuid", nullable: true),
                extra_headers = table.Column<string>(type: "jsonb", nullable: false),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                last_tested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_test_error = table.Column<string>(type: "text", nullable: true),
                concurrency_stamp = table.Column<int>(type: "integer", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_provider_connections", x => x.id);
                table.ForeignKey(
                    name: "fk_provider_connections_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "push_subscriptions",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                device_id = table.Column<Guid>(type: "uuid", nullable: true),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                endpoint = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                p256dh = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                auth = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                native_token = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_push_subscriptions", x => x.id);
                table.ForeignKey(
                    name: "fk_push_subscriptions_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "sandbox_templates",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                base_image = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                dockerfile_fragment = table.Column<string>(type: "text", nullable: true),
                setup_script = table.Column<string>(type: "text", nullable: true),
                startup_script = table.Column<string>(type: "text", nullable: true),
                env_vars = table.Column<string>(type: "jsonb", nullable: false),
                secret_env_vars = table.Column<string>(type: "jsonb", nullable: false),
                repos = table.Column<string>(type: "jsonb", nullable: false),
                revision = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                is_built_in = table.Column<bool>(type: "boolean", nullable: false),
                concurrency_stamp = table.Column<int>(type: "integer", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_sandbox_templates", x => x.id);
                table.ForeignKey(
                    name: "fk_sandbox_templates_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "secrets",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                cipher_text = table.Column<byte[]>(type: "bytea", nullable: false),
                hint = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_secrets", x => x.id);
                table.ForeignKey(
                    name: "fk_secrets_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "skills",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                description = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                package_file_id = table.Column<Guid>(type: "uuid", nullable: false),
                manifest = table.Column<string>(type: "jsonb", nullable: false),
                skill_md = table.Column<string>(type: "text", nullable: false),
                content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                version = table.Column<int>(type: "integer", nullable: false),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_skills", x => x.id);
                table.ForeignKey(
                    name: "fk_skills_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "slash_commands",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                prompt_template = table.Column<string>(type: "text", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: true),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_slash_commands", x => x.id);
                table.ForeignKey(
                    name: "fk_slash_commands_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "usage_records",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: true),
                run_id = table.Column<Guid>(type: "uuid", nullable: true),
                step_id = table.Column<Guid>(type: "uuid", nullable: true),
                connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                model_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                purpose = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                input_tokens = table.Column<long>(type: "bigint", nullable: false),
                output_tokens = table.Column<long>(type: "bigint", nullable: false),
                cached_input_tokens = table.Column<long>(type: "bigint", nullable: false),
                cost_micro_usd = table.Column<long>(type: "bigint", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_usage_records", x => x.id);
                table.ForeignKey(
                    name: "fk_usage_records_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_preferences",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                value = table.Column<string>(type: "jsonb", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_user_preferences", x => x.id);
                table.ForeignKey(
                    name: "fk_user_preferences_users_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_user_preferences_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "workspace_members",
            columns: table => new
            {
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_workspace_members", x => new { x.workspace_id, x.user_id });
                table.ForeignKey(
                    name: "fk_workspace_members_users_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_workspace_members_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "agent_runtime_states",
            columns: table => new
            {
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                active_run_count = table.Column<int>(type: "integer", nullable: false),
                pending_input_count = table.Column<int>(type: "integer", nullable: false),
                current_activity = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                last_activity_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                last_error_message = table.Column<string>(type: "text", nullable: true),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_agent_runtime_states", x => x.agent_id);
                table.ForeignKey(
                    name: "fk_agent_runtime_states_agents_agent_id",
                    column: x => x.agent_id,
                    principalTable: "agents",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "agent_versions",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                number = table.Column<int>(type: "integer", nullable: false),
                config = table.Column<string>(type: "jsonb", nullable: false),
                change_note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_agent_versions", x => x.id);
                table.ForeignKey(
                    name: "fk_agent_versions_agents_agent_id",
                    column: x => x.agent_id,
                    principalTable: "agents",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "jobs",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                prompt_template = table.Column<string>(type: "text", nullable: false),
                thread_policy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                fixed_thread_id = table.Column<Guid>(type: "uuid", nullable: true),
                output_type_id = table.Column<Guid>(type: "uuid", nullable: true),
                concurrency_policy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                max_attempts = table.Column<int>(type: "integer", nullable: false),
                timeout_minutes = table.Column<int>(type: "integer", nullable: false),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                archived_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                concurrency_stamp = table.Column<int>(type: "integer", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_jobs", x => x.id);
                table.ForeignKey(
                    name: "fk_jobs_agents_agent_id",
                    column: x => x.agent_id,
                    principalTable: "agents",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_jobs_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "sandboxes",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                template_id = table.Column<Guid>(type: "uuid", nullable: false),
                template_revision = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                provider_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                provider_ref = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                image_tag = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                volume_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                host_port = table.Column<int>(type: "integer", nullable: true),
                resources = table.Column<string>(type: "jsonb", nullable: false),
                last_active_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                last_error_message = table.Column<string>(type: "text", nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_sandboxes", x => x.id);
                table.ForeignKey(
                    name: "fk_sandboxes_agents_agent_id",
                    column: x => x.agent_id,
                    principalTable: "agents",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_sandboxes_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "threads",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                origin = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                parent_thread_id = table.Column<Guid>(type: "uuid", nullable: true),
                job_id = table.Column<Guid>(type: "uuid", nullable: true),
                pinned = table.Column<bool>(type: "boolean", nullable: false),
                last_entry_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                external_session_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                archived_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_threads", x => x.id);
                table.ForeignKey(
                    name: "fk_threads_agents_agent_id",
                    column: x => x.agent_id,
                    principalTable: "agents",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_threads_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "artifact_versions",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                artifact_id = table.Column<Guid>(type: "uuid", nullable: false),
                number = table.Column<int>(type: "integer", nullable: false),
                files = table.Column<string>(type: "jsonb", nullable: false),
                entry_path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                preview_file_id = table.Column<Guid>(type: "uuid", nullable: true),
                metadata = table.Column<string>(type: "jsonb", nullable: true),
                created_by_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_artifact_versions", x => x.id);
                table.ForeignKey(
                    name: "fk_artifact_versions_artifacts_artifact_id",
                    column: x => x.artifact_id,
                    principalTable: "artifacts",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "knowledge_documents",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                knowledge_base_id = table.Column<Guid>(type: "uuid", nullable: false),
                title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                source_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                source_uri = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                file_id = table.Column<Guid>(type: "uuid", nullable: false),
                content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                error_message = table.Column<string>(type: "text", nullable: true),
                chunk_count = table.Column<int>(type: "integer", nullable: false),
                graph_node_id = table.Column<Guid>(type: "uuid", nullable: true),
                ingest_task_id = table.Column<Guid>(type: "uuid", nullable: true),
                indexed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_knowledge_documents", x => x.id);
                table.ForeignKey(
                    name: "fk_knowledge_documents_knowledge_bases_knowledge_base_id",
                    column: x => x.knowledge_base_id,
                    principalTable: "knowledge_bases",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_knowledge_documents_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "model_infos",
            columns: table => new
            {
                connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                model_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                display_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                context_window = table.Column<int>(type: "integer", nullable: true),
                max_output_tokens = table.Column<int>(type: "integer", nullable: true),
                supports_tools = table.Column<bool>(type: "boolean", nullable: false),
                supports_vision = table.Column<bool>(type: "boolean", nullable: false),
                supports_reasoning = table.Column<bool>(type: "boolean", nullable: false),
                is_embedding = table.Column<bool>(type: "boolean", nullable: false),
                embedding_dimensions = table.Column<int>(type: "integer", nullable: true),
                input_price_per_m_tok_micro_usd = table.Column<long>(type: "bigint", nullable: true),
                output_price_per_m_tok_micro_usd = table.Column<long>(type: "bigint", nullable: true),
                cached_input_price_per_m_tok_micro_usd = table.Column<long>(type: "bigint", nullable: true),
                source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                hidden = table.Column<bool>(type: "boolean", nullable: false),
                fetched_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_model_infos", x => new { x.connection_id, x.model_id });
                table.ForeignKey(
                    name: "fk_model_infos_provider_connections_connection_id",
                    column: x => x.connection_id,
                    principalTable: "provider_connections",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "job_runs",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                job_id = table.Column<Guid>(type: "uuid", nullable: false),
                trigger_id = table.Column<Guid>(type: "uuid", nullable: true),
                trigger_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                occurrence_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                attempt = table.Column<int>(type: "integer", nullable: false),
                input = table.Column<string>(type: "jsonb", nullable: true),
                thread_id = table.Column<Guid>(type: "uuid", nullable: true),
                run_id = table.Column<Guid>(type: "uuid", nullable: true),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                error_message = table.Column<string>(type: "text", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_job_runs", x => x.id);
                table.ForeignKey(
                    name: "fk_job_runs_jobs_job_id",
                    column: x => x.job_id,
                    principalTable: "jobs",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "job_triggers",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                job_id = table.Column<Guid>(type: "uuid", nullable: false),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                cron_expression = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                time_zone = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                webhook_token_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                next_fire_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_fired_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                durable_task_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_job_triggers", x => x.id);
                table.ForeignKey(
                    name: "fk_job_triggers_jobs_job_id",
                    column: x => x.job_id,
                    principalTable: "jobs",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "runs",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_version_id = table.Column<Guid>(type: "uuid", nullable: false),
                thread_id = table.Column<Guid>(type: "uuid", nullable: false),
                submission_id = table.Column<Guid>(type: "uuid", nullable: false),
                origin = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                parent_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                job_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                error_message = table.Column<string>(type: "text", nullable: true),
                step_count = table.Column<int>(type: "integer", nullable: false),
                input_tokens = table.Column<long>(type: "bigint", nullable: false),
                output_tokens = table.Column<long>(type: "bigint", nullable: false),
                cached_input_tokens = table.Column<long>(type: "bigint", nullable: false),
                cost_micro_usd = table.Column<long>(type: "bigint", nullable: false),
                durable_task_id = table.Column<Guid>(type: "uuid", nullable: false),
                trace_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_runs", x => x.id);
                table.ForeignKey(
                    name: "fk_runs_threads_thread_id",
                    column: x => x.thread_id,
                    principalTable: "threads",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_runs_workspaces_workspace_id",
                    column: x => x.workspace_id,
                    principalTable: "workspaces",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "run_steps",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                run_id = table.Column<Guid>(type: "uuid", nullable: false),
                index = table.Column<int>(type: "integer", nullable: false),
                connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                model_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                input_tokens = table.Column<long>(type: "bigint", nullable: false),
                output_tokens = table.Column<long>(type: "bigint", nullable: false),
                cached_input_tokens = table.Column<long>(type: "bigint", nullable: false),
                cost_micro_usd = table.Column<long>(type: "bigint", nullable: false),
                finish_reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                assistant_entry_seq = table.Column<long>(type: "bigint", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_run_steps", x => x.id);
                table.ForeignKey(
                    name: "fk_run_steps_runs_run_id",
                    column: x => x.run_id,
                    principalTable: "runs",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "tool_calls",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                provider_call_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                run_id = table.Column<Guid>(type: "uuid", nullable: false),
                step_id = table.Column<Guid>(type: "uuid", nullable: false),
                tool_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                arguments_json = table.Column<string>(type: "jsonb", nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                approval_request_id = table.Column<Guid>(type: "uuid", nullable: true),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                result_preview = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                result_entry_seq = table.Column<long>(type: "bigint", nullable: true),
                durable_task_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_tool_calls", x => x.id);
                table.ForeignKey(
                    name: "fk_tool_calls_runs_run_id",
                    column: x => x.run_id,
                    principalTable: "runs",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_agent_versions_agent_id_number",
            table: "agent_versions",
            columns: new[] { "agent_id", "number" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_agents_workspace_id_slug",
            table: "agents",
            columns: new[] { "workspace_id", "slug" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_artifact_versions_artifact_id_number",
            table: "artifact_versions",
            columns: new[] { "artifact_id", "number" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_artifacts_workspace_id_agent_id_created_at",
            table: "artifacts",
            columns: new[] { "workspace_id", "agent_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_devices_token_hash",
            table: "devices",
            column: "token_hash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_devices_user_id",
            table: "devices",
            column: "user_id");

        migrationBuilder.CreateIndex(
            name: "ix_devices_workspace_id",
            table: "devices",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_files_blob_hash",
            table: "files",
            column: "blob_hash");

        migrationBuilder.CreateIndex(
            name: "ix_files_workspace_id",
            table: "files",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_input_requests_thread_id",
            table: "input_requests",
            column: "thread_id");

        migrationBuilder.CreateIndex(
            name: "ix_input_requests_workspace_id_status_created_at",
            table: "input_requests",
            columns: new[] { "workspace_id", "status", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_job_runs_job_id_occurrence_key",
            table: "job_runs",
            columns: new[] { "job_id", "occurrence_key" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_job_triggers_job_id",
            table: "job_triggers",
            column: "job_id");

        migrationBuilder.CreateIndex(
            name: "ix_jobs_agent_id",
            table: "jobs",
            column: "agent_id");

        migrationBuilder.CreateIndex(
            name: "ix_jobs_workspace_id",
            table: "jobs",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_knowledge_bases_workspace_id",
            table: "knowledge_bases",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_knowledge_documents_knowledge_base_id_content_hash",
            table: "knowledge_documents",
            columns: new[] { "knowledge_base_id", "content_hash" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_knowledge_documents_workspace_id",
            table: "knowledge_documents",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_log_events_agent_id_timestamp",
            table: "log_events",
            columns: new[] { "agent_id", "timestamp" });

        migrationBuilder.CreateIndex(
            name: "ix_log_events_run_id",
            table: "log_events",
            column: "run_id");

        migrationBuilder.CreateIndex(
            name: "ix_log_events_timestamp",
            table: "log_events",
            column: "timestamp");

        migrationBuilder.CreateIndex(
            name: "ix_mcp_servers_workspace_id_name",
            table: "mcp_servers",
            columns: new[] { "workspace_id", "name" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_notifications_user_id_read_at_created_at",
            table: "notifications",
            columns: new[] { "user_id", "read_at", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_notifications_workspace_id",
            table: "notifications",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_output_types_workspace_id",
            table: "output_types",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_provider_connections_workspace_id",
            table: "provider_connections",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_push_subscriptions_workspace_id",
            table: "push_subscriptions",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_role_claims_role_id",
            table: "role_claims",
            column: "role_id");

        migrationBuilder.CreateIndex(
            name: "RoleNameIndex",
            table: "roles",
            column: "normalized_name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_run_steps_run_id_index",
            table: "run_steps",
            columns: new[] { "run_id", "index" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_runs_status",
            table: "runs",
            column: "status");

        migrationBuilder.CreateIndex(
            name: "ix_runs_thread_id_created_at",
            table: "runs",
            columns: new[] { "thread_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_runs_workspace_id_agent_id_created_at",
            table: "runs",
            columns: new[] { "workspace_id", "agent_id", "created_at" },
            descending: new[] { false, false, true });

        migrationBuilder.CreateIndex(
            name: "ix_sandbox_templates_workspace_id_name",
            table: "sandbox_templates",
            columns: new[] { "workspace_id", "name" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_sandboxes_agent_id",
            table: "sandboxes",
            column: "agent_id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_sandboxes_workspace_id",
            table: "sandboxes",
            column: "workspace_id");

        migrationBuilder.CreateIndex(
            name: "ix_secrets_workspace_id_name",
            table: "secrets",
            columns: new[] { "workspace_id", "name" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_skills_workspace_id_name",
            table: "skills",
            columns: new[] { "workspace_id", "name" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_slash_commands_workspace_id_name",
            table: "slash_commands",
            columns: new[] { "workspace_id", "name" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_threads_agent_id",
            table: "threads",
            column: "agent_id");

        migrationBuilder.CreateIndex(
            name: "ix_threads_workspace_id_agent_id_archived_at_last_entry_at",
            table: "threads",
            columns: new[] { "workspace_id", "agent_id", "archived_at", "last_entry_at" },
            descending: new[] { false, false, false, true });

        migrationBuilder.CreateIndex(
            name: "ix_tool_calls_run_id",
            table: "tool_calls",
            column: "run_id");

        migrationBuilder.CreateIndex(
            name: "ix_usage_records_agent_id_created_at",
            table: "usage_records",
            columns: new[] { "agent_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_usage_records_workspace_id_created_at",
            table: "usage_records",
            columns: new[] { "workspace_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_user_claims_user_id",
            table: "user_claims",
            column: "user_id");

        migrationBuilder.CreateIndex(
            name: "ix_user_logins_user_id",
            table: "user_logins",
            column: "user_id");

        migrationBuilder.CreateIndex(
            name: "ix_user_preferences_user_id",
            table: "user_preferences",
            column: "user_id");

        migrationBuilder.CreateIndex(
            name: "ix_user_preferences_workspace_id_user_id_key",
            table: "user_preferences",
            columns: new[] { "workspace_id", "user_id", "key" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_user_roles_role_id",
            table: "user_roles",
            column: "role_id");

        migrationBuilder.CreateIndex(
            name: "EmailIndex",
            table: "users",
            column: "normalized_email");

        migrationBuilder.CreateIndex(
            name: "UserNameIndex",
            table: "users",
            column: "normalized_user_name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_workspace_members_user_id",
            table: "workspace_members",
            column: "user_id");

        migrationBuilder.CreateIndex(
            name: "ix_workspaces_slug",
            table: "workspaces",
            column: "slug",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "agent_runtime_states");

        migrationBuilder.DropTable(
            name: "agent_versions");

        migrationBuilder.DropTable(
            name: "artifact_versions");

        migrationBuilder.DropTable(
            name: "devices");

        migrationBuilder.DropTable(
            name: "files");

        migrationBuilder.DropTable(
            name: "input_requests");

        migrationBuilder.DropTable(
            name: "job_runs");

        migrationBuilder.DropTable(
            name: "job_triggers");

        migrationBuilder.DropTable(
            name: "knowledge_documents");

        migrationBuilder.DropTable(
            name: "log_events");

        migrationBuilder.DropTable(
            name: "mcp_servers");

        migrationBuilder.DropTable(
            name: "model_infos");

        migrationBuilder.DropTable(
            name: "notifications");

        migrationBuilder.DropTable(
            name: "output_types");

        migrationBuilder.DropTable(
            name: "push_subscriptions");

        migrationBuilder.DropTable(
            name: "role_claims");

        migrationBuilder.DropTable(
            name: "run_steps");

        migrationBuilder.DropTable(
            name: "sandbox_templates");

        migrationBuilder.DropTable(
            name: "sandboxes");

        migrationBuilder.DropTable(
            name: "secrets");

        migrationBuilder.DropTable(
            name: "skills");

        migrationBuilder.DropTable(
            name: "slash_commands");

        migrationBuilder.DropTable(
            name: "tool_calls");

        migrationBuilder.DropTable(
            name: "usage_records");

        migrationBuilder.DropTable(
            name: "user_claims");

        migrationBuilder.DropTable(
            name: "user_logins");

        migrationBuilder.DropTable(
            name: "user_preferences");

        migrationBuilder.DropTable(
            name: "user_roles");

        migrationBuilder.DropTable(
            name: "user_tokens");

        migrationBuilder.DropTable(
            name: "workspace_members");

        migrationBuilder.DropTable(
            name: "artifacts");

        migrationBuilder.DropTable(
            name: "jobs");

        migrationBuilder.DropTable(
            name: "knowledge_bases");

        migrationBuilder.DropTable(
            name: "provider_connections");

        migrationBuilder.DropTable(
            name: "runs");

        migrationBuilder.DropTable(
            name: "roles");

        migrationBuilder.DropTable(
            name: "users");

        migrationBuilder.DropTable(
            name: "threads");

        migrationBuilder.DropTable(
            name: "agents");

        migrationBuilder.DropTable(
            name: "workspaces");
    }
}
