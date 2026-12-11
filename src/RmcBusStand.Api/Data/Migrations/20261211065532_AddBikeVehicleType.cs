using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RmcBusStand.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddBikeVehicleType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                table: "vehicle_types",
                columns: new[] { "id", "created_at", "is_active", "name", "sort_order" },
                values: new object[] { new Guid("0197c000-0000-7000-8000-000000000006"), new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), true, "Bike", 6 });

            migrationBuilder.InsertData(
                table: "vehicle_fees",
                columns: new[] { "id", "changed_by_role", "changed_by_user_id", "created_at", "effective_from", "fee", "officer_id", "officer_name_snapshot", "reason", "vehicle_type_id" },
                values: new object[] { new Guid("0197c000-0000-7000-8000-0000000000f6"), "System", null, new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), new DateOnly(2000, 1, 1), 20m, null, null, "Initial fee", new Guid("0197c000-0000-7000-8000-000000000006") });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "vehicle_fees",
                keyColumn: "id",
                keyValue: new Guid("0197c000-0000-7000-8000-0000000000f6"));

            migrationBuilder.DeleteData(
                table: "vehicle_types",
                keyColumn: "id",
                keyValue: new Guid("0197c000-0000-7000-8000-000000000006"));
        }
    }
}
