using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Otomo.Persistence.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261214084838_ArtifactListIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "ix_artifacts_workspace_id_thread_id_updated_at",
            table: "artifacts",
            columns: new[] { "workspace_id", "thread_id", "updated_at" });

        migrationBuilder.CreateIndex(
            name: "ix_artifacts_workspace_id_updated_at",
            table: "artifacts",
            columns: new[] { "workspace_id", "updated_at" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ix_artifacts_workspace_id_thread_id_updated_at",
            table: "artifacts");

        migrationBuilder.DropIndex(
            name: "ix_artifacts_workspace_id_updated_at",
            table: "artifacts");
    }
}
