using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RmcBusStand.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class MakePassVehicleOptional : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "vehicle_id",
                table: "vehicle_passes",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<string>(
                name: "reg_no_snapshot",
                table: "vehicle_passes",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddCheckConstraint(
                name: "ck_vehicle_passes_reg_with_vehicle",
                table: "vehicle_passes",
                sql: "(vehicle_id IS NULL) = (reg_no_snapshot IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_vehicle_passes_reg_with_vehicle",
                table: "vehicle_passes");

            migrationBuilder.AlterColumn<Guid>(
                name: "vehicle_id",
                table: "vehicle_passes",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "reg_no_snapshot",
                table: "vehicle_passes",
                type: "text",
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);
        }
    }
}
