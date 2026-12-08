using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RmcBusStand.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AppliedOpsForPasses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "entry_id",
                table: "applied_ops",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "pass_id",
                table: "applied_ops",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_applied_ops_pass_id",
                table: "applied_ops",
                column: "pass_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_applied_ops_target",
                table: "applied_ops",
                sql: "(entry_id IS NULL) <> (pass_id IS NULL)");

            migrationBuilder.AddForeignKey(
                name: "fk_applied_ops_vehicle_passes_pass_id",
                table: "applied_ops",
                column: "pass_id",
                principalTable: "vehicle_passes",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // entry_id becomes required again: pass ops cannot be kept.
            migrationBuilder.Sql("DELETE FROM applied_ops WHERE pass_id IS NOT NULL;");

            migrationBuilder.DropForeignKey(
                name: "fk_applied_ops_vehicle_passes_pass_id",
                table: "applied_ops");

            migrationBuilder.DropIndex(
                name: "ix_applied_ops_pass_id",
                table: "applied_ops");

            migrationBuilder.DropCheckConstraint(
                name: "ck_applied_ops_target",
                table: "applied_ops");

            migrationBuilder.DropColumn(
                name: "pass_id",
                table: "applied_ops");

            migrationBuilder.AlterColumn<Guid>(
                name: "entry_id",
                table: "applied_ops",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
