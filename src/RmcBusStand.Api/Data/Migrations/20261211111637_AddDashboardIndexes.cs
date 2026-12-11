using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RmcBusStand.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDashboardIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_vehicle_passes_issues",
                table: "vehicle_passes",
                column: "business_date",
                filter: "is_voided OR fee_differs")
                .Annotation("Npgsql:IndexInclude", new[] { "is_voided", "fee_differs" });

            migrationBuilder.CreateIndex(
                name: "ix_vehicle_passes_live_business_date_shift",
                table: "vehicle_passes",
                columns: new[] { "business_date", "shift" },
                filter: "NOT is_voided")
                .Annotation("Npgsql:IndexInclude", new[] { "fee" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_vehicle_passes_issues",
                table: "vehicle_passes");

            migrationBuilder.DropIndex(
                name: "ix_vehicle_passes_live_business_date_shift",
                table: "vehicle_passes");
        }
    }
}
