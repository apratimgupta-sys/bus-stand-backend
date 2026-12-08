using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace RmcBusStand.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddVehiclePassShiftsDeposits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<short>(
                name: "shift",
                table: "entries",
                type: "smallint",
                nullable: false,
                defaultValue: (short)1);

            // Backfill: Morning (1) when the IST time of day is before 13:00, else Evening (2), taken from
            // the same instant the business date came from (BusinessDate.ResolveInstant): the server
            // receive time when the device clock was ahead by more than 5 minutes or reset (its IST date
            // is not the business date), otherwise the device time. A clock_suspect row that was only
            // more than 72 hours late kept its device date, so it keeps the device time here too.
            migrationBuilder.Sql(@"
                UPDATE entries
                SET shift = CASE
                    WHEN (((CASE
                              WHEN clock_suspect AND (
                                   device_created_at - server_received_at > interval '5 minutes'
                                   OR ((device_created_at AT TIME ZONE 'UTC') + interval '5 hours 30 minutes')::date <> business_date)
                              THEN server_received_at
                              ELSE device_created_at END)
                           AT TIME ZONE 'UTC') + interval '5 hours 30 minutes')::time < time '13:00'
                    THEN 1 ELSE 2 END;");

            // The DEFAULT 1 stays: during a deploy the old API (which does not know the column) may still
            // insert entries after this migration has run; without a default those inserts would fail
            // (not-null) and come back to the phones as rejected. The current writer always sets it.

            migrationBuilder.CreateTable(
                name: "shift_deposits",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    business_date = table.Column<DateOnly>(type: "date", nullable: false),
                    shift = table.Column<short>(type: "smallint", nullable: false),
                    amount = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    expected_at_recording = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    note = table.Column<string>(type: "text", nullable: true),
                    recorded_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_shift_deposits", x => x.id);
                    table.CheckConstraint("ck_shift_deposits_amount", "amount >= 0");
                    table.CheckConstraint("ck_shift_deposits_shift", "shift IN (1, 2)");
                });

            migrationBuilder.CreateTable(
                name: "vehicle_types",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vehicle_types", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "vehicle_fees",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    vehicle_type_id = table.Column<Guid>(type: "uuid", nullable: false),
                    fee = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    effective_from = table.Column<DateOnly>(type: "date", nullable: false),
                    changed_by_role = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    changed_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    officer_id = table.Column<Guid>(type: "uuid", nullable: true),
                    officer_name_snapshot = table.Column<string>(type: "text", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vehicle_fees", x => x.id);
                    table.CheckConstraint("ck_vehicle_fees_fee", "fee >= 0");
                    table.ForeignKey(
                        name: "fk_vehicle_fees_vehicle_types_vehicle_type_id",
                        column: x => x.vehicle_type_id,
                        principalTable: "vehicle_types",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "vehicles",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    reg_no = table.Column<string>(type: "text", nullable: false),
                    reg_key = table.Column<string>(type: "text", nullable: false),
                    vehicle_type_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vehicles", x => x.id);
                    table.ForeignKey(
                        name: "fk_vehicles_vehicle_types_vehicle_type_id",
                        column: x => x.vehicle_type_id,
                        principalTable: "vehicle_types",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "vehicle_aliases",
                columns: table => new
                {
                    alias_id = table.Column<Guid>(type: "uuid", nullable: false),
                    canonical_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vehicle_aliases", x => x.alias_id);
                    table.ForeignKey(
                        name: "fk_vehicle_aliases_vehicles_canonical_id",
                        column: x => x.canonical_id,
                        principalTable: "vehicles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "vehicle_passes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    vehicle_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reg_no_snapshot = table.Column<string>(type: "text", nullable: false),
                    vehicle_type_id = table.Column<Guid>(type: "uuid", nullable: false),
                    vehicle_type_name_snapshot = table.Column<string>(type: "text", nullable: false),
                    fee = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    fee_differs = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    officer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    officer_name_snapshot = table.Column<string>(type: "text", nullable: false),
                    business_date = table.Column<DateOnly>(type: "date", nullable: false),
                    shift = table.Column<short>(type: "smallint", nullable: false),
                    device_created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    server_received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    device_id = table.Column<string>(type: "text", nullable: false),
                    clock_suspect = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    is_voided = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    void_reason = table.Column<string>(type: "text", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vehicle_passes", x => x.id);
                    table.CheckConstraint("ck_vehicle_passes_fee", "fee >= 0");
                    table.CheckConstraint("ck_vehicle_passes_shift", "shift IN (1, 2)");
                    table.ForeignKey(
                        name: "fk_vehicle_passes_officers_officer_id",
                        column: x => x.officer_id,
                        principalTable: "officers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_vehicle_passes_vehicle_types_vehicle_type_id",
                        column: x => x.vehicle_type_id,
                        principalTable: "vehicle_types",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_vehicle_passes_vehicles_vehicle_id",
                        column: x => x.vehicle_id,
                        principalTable: "vehicles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "vehicle_types",
                columns: new[] { "id", "created_at", "is_active", "name", "sort_order" },
                values: new object[,]
                {
                    { new Guid("0197c000-0000-7000-8000-000000000001"), new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), true, "Bus (intrastate)", 1 },
                    { new Guid("0197c000-0000-7000-8000-000000000002"), new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), true, "Bus (interstate)", 2 },
                    { new Guid("0197c000-0000-7000-8000-000000000003"), new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), true, "Car", 3 },
                    { new Guid("0197c000-0000-7000-8000-000000000004"), new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), true, "Goods vehicle", 4 },
                    { new Guid("0197c000-0000-7000-8000-000000000005"), new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), true, "Tempo", 5 }
                });

            migrationBuilder.InsertData(
                table: "vehicle_fees",
                columns: new[] { "id", "changed_by_role", "changed_by_user_id", "created_at", "effective_from", "fee", "officer_id", "officer_name_snapshot", "reason", "vehicle_type_id" },
                values: new object[,]
                {
                    { new Guid("0197c000-0000-7000-8000-0000000000f1"), "System", null, new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), new DateOnly(2000, 1, 1), 150m, null, null, "Initial fee", new Guid("0197c000-0000-7000-8000-000000000001") },
                    { new Guid("0197c000-0000-7000-8000-0000000000f2"), "System", null, new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), new DateOnly(2000, 1, 1), 150m, null, null, "Initial fee", new Guid("0197c000-0000-7000-8000-000000000002") },
                    { new Guid("0197c000-0000-7000-8000-0000000000f3"), "System", null, new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), new DateOnly(2000, 1, 1), 50m, null, null, "Initial fee", new Guid("0197c000-0000-7000-8000-000000000003") },
                    { new Guid("0197c000-0000-7000-8000-0000000000f4"), "System", null, new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), new DateOnly(2000, 1, 1), 50m, null, null, "Initial fee", new Guid("0197c000-0000-7000-8000-000000000004") },
                    { new Guid("0197c000-0000-7000-8000-0000000000f5"), "System", null, new DateTimeOffset(new DateTime(2026, 12, 8, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), new DateOnly(2000, 1, 1), 20m, null, null, "Initial fee", new Guid("0197c000-0000-7000-8000-000000000005") }
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_entries_shift",
                table: "entries",
                sql: "shift IN (1, 2)");

            migrationBuilder.CreateIndex(
                name: "ix_shift_deposits_business_date_shift",
                table: "shift_deposits",
                columns: new[] { "business_date", "shift" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_vehicle_aliases_canonical_id",
                table: "vehicle_aliases",
                column: "canonical_id");

            migrationBuilder.CreateIndex(
                name: "ix_vehicle_fees_vehicle_type_id_effective_from",
                table: "vehicle_fees",
                columns: new[] { "vehicle_type_id", "effective_from" });

            migrationBuilder.CreateIndex(
                name: "ix_vehicle_passes_business_date",
                table: "vehicle_passes",
                column: "business_date");

            migrationBuilder.CreateIndex(
                name: "ix_vehicle_passes_officer_id",
                table: "vehicle_passes",
                column: "officer_id");

            migrationBuilder.CreateIndex(
                name: "ix_vehicle_passes_vehicle_id_business_date",
                table: "vehicle_passes",
                columns: new[] { "vehicle_id", "business_date" });

            migrationBuilder.CreateIndex(
                name: "ix_vehicle_passes_vehicle_type_id",
                table: "vehicle_passes",
                column: "vehicle_type_id");

            migrationBuilder.CreateIndex(
                name: "ix_vehicles_reg_key",
                table: "vehicles",
                column: "reg_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_vehicles_vehicle_type_id",
                table: "vehicles",
                column: "vehicle_type_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "shift_deposits");

            migrationBuilder.DropTable(
                name: "vehicle_aliases");

            migrationBuilder.DropTable(
                name: "vehicle_fees");

            migrationBuilder.DropTable(
                name: "vehicle_passes");

            migrationBuilder.DropTable(
                name: "vehicles");

            migrationBuilder.DropTable(
                name: "vehicle_types");

            migrationBuilder.DropCheckConstraint(
                name: "ck_entries_shift",
                table: "entries");

            migrationBuilder.DropColumn(
                name: "shift",
                table: "entries");
        }
    }
}
