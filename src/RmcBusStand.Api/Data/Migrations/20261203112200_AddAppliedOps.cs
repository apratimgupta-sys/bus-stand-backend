using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RmcBusStand.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAppliedOps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "applied_ops",
                columns: table => new
                {
                    op_id = table.Column<Guid>(type: "uuid", nullable: false),
                    entry_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_applied_ops", x => x.op_id);
                    table.CheckConstraint("ck_applied_ops_kind", "kind IN ('update', 'void')");
                    table.ForeignKey(
                        name: "fk_applied_ops_entries_entry_id",
                        column: x => x.entry_id,
                        principalTable: "entries",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_applied_ops_entry_id",
                table: "applied_ops",
                column: "entry_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "applied_ops");
        }
    }
}
