using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IndexSuppressedPhysicalSourceCandidates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_SourceRevisions_SuppressedPhysical",
                table: "SourceRevisions",
                columns: new[] { "SourceRootId", "Id" },
                filter: "[OriginKind] = 0 AND [SuppressedAtUtc] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "SuppressedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SourceRevisions_SuppressedPhysical",
                table: "SourceRevisions");
        }
    }
}
