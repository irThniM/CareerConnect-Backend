using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CareerConnect.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddJobInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "job_invitations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    CandidateProfileId = table.Column<long>(type: "bigint", nullable: false),
                    InvitedByMemberId = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Message = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RespondedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_job_invitations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_job_invitations_candidate_profiles_CandidateProfileId",
                        column: x => x.CandidateProfileId,
                        principalTable: "candidate_profiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_job_invitations_company_members_InvitedByMemberId",
                        column: x => x.InvitedByMemberId,
                        principalTable: "company_members",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_job_invitations_jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_job_applications_InvitationId",
                table: "job_applications",
                column: "InvitationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_job_invitations_CandidateProfileId",
                table: "job_invitations",
                column: "CandidateProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_job_invitations_InvitedByMemberId",
                table: "job_invitations",
                column: "InvitedByMemberId");

            migrationBuilder.CreateIndex(
                name: "UX_job_invitations_job_candidate",
                table: "job_invitations",
                columns: new[] { "JobId", "CandidateProfileId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_job_applications_job_invitations_InvitationId",
                table: "job_applications",
                column: "InvitationId",
                principalTable: "job_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_job_applications_job_invitations_InvitationId",
                table: "job_applications");

            migrationBuilder.DropTable(
                name: "job_invitations");

            migrationBuilder.DropIndex(
                name: "IX_job_applications_InvitationId",
                table: "job_applications");
        }
    }
}
