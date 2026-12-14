using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Otomo.Persistence.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261213213320_KnowledgeReindex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "pending_embedding_dimensions",
            table: "knowledge_bases",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "pending_embedding_model",
            table: "knowledge_bases",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "pending_graph_id",
            table: "knowledge_bases",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "reindex_task_id",
            table: "knowledge_bases",
            type: "uuid",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "pending_embedding_dimensions",
            table: "knowledge_bases");

        migrationBuilder.DropColumn(
            name: "pending_embedding_model",
            table: "knowledge_bases");

        migrationBuilder.DropColumn(
            name: "pending_graph_id",
            table: "knowledge_bases");

        migrationBuilder.DropColumn(
            name: "reindex_task_id",
            table: "knowledge_bases");
    }
}
