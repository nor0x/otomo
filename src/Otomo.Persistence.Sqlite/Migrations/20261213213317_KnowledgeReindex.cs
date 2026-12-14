using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Otomo.Persistence.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20261213213317_KnowledgeReindex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "pending_embedding_dimensions",
            table: "knowledge_bases",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "pending_embedding_model",
            table: "knowledge_bases",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "pending_graph_id",
            table: "knowledge_bases",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "reindex_task_id",
            table: "knowledge_bases",
            type: "TEXT",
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
