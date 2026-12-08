using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ScheduleSourceNamespaceGapReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EarlyReconciliationDueAtUtc",
                table: "SourceRootScanStates",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "EarlyReconciliationRequestId",
                table: "SourceRootScanStates",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastNamespaceCoverageAtUtc",
                table: "SourceRootScanStates",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "LastNamespaceCoverageGeneration",
                table: "SourceRootScanStates",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NamespaceGapReason",
                table: "SourceRootScanStates",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WeeklyReconciliationAnchorAtUtc",
                table: "SourceRootScanStates",
                type: "datetimeoffset",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EarlyReconciliationDueAtUtc",
                table: "SourceRootScanStates");

            migrationBuilder.DropColumn(
                name: "EarlyReconciliationRequestId",
                table: "SourceRootScanStates");

            migrationBuilder.DropColumn(
                name: "LastNamespaceCoverageAtUtc",
                table: "SourceRootScanStates");

            migrationBuilder.DropColumn(
                name: "LastNamespaceCoverageGeneration",
                table: "SourceRootScanStates");

            migrationBuilder.DropColumn(
                name: "NamespaceGapReason",
                table: "SourceRootScanStates");

            migrationBuilder.DropColumn(
                name: "WeeklyReconciliationAnchorAtUtc",
                table: "SourceRootScanStates");
        }
    }
}
