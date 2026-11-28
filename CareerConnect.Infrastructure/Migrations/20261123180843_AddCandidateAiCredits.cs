using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CareerConnect.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCandidateAiCredits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "candidate_ai_analyses",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ResultJson = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_candidate_ai_analyses", x => x.Id);
                    table.ForeignKey(
                        name: "FK_candidate_ai_analyses_jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_candidate_ai_analyses_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "candidate_ai_orders",
                columns: table => new
                {
                    Reference = table.Column<string>(type: "character varying(35)", maxLength: 35, nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Credits = table.Column<int>(type: "integer", nullable: false),
                    Amount = table.Column<long>(type: "bigint", nullable: false),
                    LinesJson = table.Column<string>(type: "jsonb", nullable: false),
                    Status = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_candidate_ai_orders", x => x.Reference);
                    table.ForeignKey(
                        name: "FK_candidate_ai_orders_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "candidate_ai_wallets",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Credits = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_candidate_ai_wallets", x => x.UserId);
                    table.CheckConstraint("ck_candidate_ai_wallet_credits", "\"Credits\" >= 0");
                    table.ForeignKey(
                        name: "FK_candidate_ai_wallets_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_candidate_ai_analyses_JobId",
                table: "candidate_ai_analyses",
                column: "JobId");

            migrationBuilder.CreateIndex(
                name: "IX_candidate_ai_analyses_UserId",
                table: "candidate_ai_analyses",
                column: "UserId",
                unique: true,
                filter: "\"ResultJson\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_candidate_ai_analyses_UserId_JobId_Fingerprint",
                table: "candidate_ai_analyses",
                columns: new[] { "UserId", "JobId", "Fingerprint" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_candidate_ai_orders_UserId_CreatedAt",
                table: "candidate_ai_orders",
                columns: new[] { "UserId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "candidate_ai_analyses");

            migrationBuilder.DropTable(
                name: "candidate_ai_orders");

            migrationBuilder.DropTable(
                name: "candidate_ai_wallets");
        }
    }
}
