using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CareerConnect.Infrastructure.Migrations
{
    [DbContext(typeof(AppDbContext))]
    [Migration("20261103130000_AddPackageDiscounts")]
    public partial class AddPackageDiscounts : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "UpgradeDiscountPercent",
                table: "packages",
                type: "integer",
                nullable: false,
                defaultValue: 10);

            migrationBuilder.AddColumn<string>(
                name: "PromotionName",
                table: "packages",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PromotionDiscountPercent",
                table: "packages",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PromotionStartsAt",
                table: "packages",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PromotionEndsAt",
                table: "packages",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PromotionIsActive",
                table: "packages",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "UpgradeDiscountPercent", table: "packages");
            migrationBuilder.DropColumn(name: "PromotionName", table: "packages");
            migrationBuilder.DropColumn(name: "PromotionDiscountPercent", table: "packages");
            migrationBuilder.DropColumn(name: "PromotionStartsAt", table: "packages");
            migrationBuilder.DropColumn(name: "PromotionEndsAt", table: "packages");
            migrationBuilder.DropColumn(name: "PromotionIsActive", table: "packages");
        }
    }
}
