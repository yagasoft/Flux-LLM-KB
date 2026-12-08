using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckpointExecutionLineage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PipelineRecords_SourceRevisionId",
                table: "PipelineRecords");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CheckpointSupersededAtUtc",
                table: "PipelineRecords",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PipelineRecords_SourceRevisionId",
                table: "PipelineRecords",
                column: "SourceRevisionId",
                unique: true,
                filter: "[SourceRevisionId] IS NOT NULL AND [CheckpointSupersededAtUtc] IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PipelineRecords_CheckpointSuperseded",
                table: "PipelineRecords",
                sql: "[CheckpointSupersededAtUtc] IS NULL OR ([IsDeleted] = 1 AND [SourceRevisionId] IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM dbo.PipelineRecords WHERE CheckpointSupersededAtUtc IS NOT NULL)
                    THROW 51000, 'Checkpoint execution history requires a coordinated rollback.', 1;
                """);
            migrationBuilder.DropIndex(
                name: "IX_PipelineRecords_SourceRevisionId",
                table: "PipelineRecords");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PipelineRecords_CheckpointSuperseded",
                table: "PipelineRecords");

            migrationBuilder.DropColumn(
                name: "CheckpointSupersededAtUtc",
                table: "PipelineRecords");

            migrationBuilder.CreateIndex(
                name: "IX_PipelineRecords_SourceRevisionId",
                table: "PipelineRecords",
                column: "SourceRevisionId",
                unique: true,
                filter: "[SourceRevisionId] IS NOT NULL");
        }
    }
}
