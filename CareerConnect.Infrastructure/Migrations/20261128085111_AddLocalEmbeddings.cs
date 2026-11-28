using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

#nullable disable

namespace CareerConnect.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddLocalEmbeddings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Vector>(
                name: "LocalEmbedding",
                table: "job_profiles",
                type: "vector(24)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LocalEmbeddingVersion",
                table: "job_profiles",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Vector>(
                name: "LocalEmbedding",
                table: "candidate_profiles",
                type: "vector(24)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LocalEmbeddingVersion",
                table: "candidate_profiles",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LocalEmbedding",
                table: "job_profiles");

            migrationBuilder.DropColumn(
                name: "LocalEmbeddingVersion",
                table: "job_profiles");

            migrationBuilder.DropColumn(
                name: "LocalEmbedding",
                table: "candidate_profiles");

            migrationBuilder.DropColumn(
                name: "LocalEmbeddingVersion",
                table: "candidate_profiles");
        }
    }
}
