using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Admin;

[Collection(PostgresCollection.Name)]
public class AdminPassesTests : AdminApiTestBase
{
    public AdminPassesTests(PostgresFixture postgres) : base(postgres)
    {
    }

    // ---- GET /api/admin/passes ----

    [Fact]
    public async Task List_returns_the_days_passes_with_totals_per_type_and_shift_excluding_voided()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        var tempo = await SeedVehicleAsync(VehicleSeed.Tempo);
        var a = await SeedPassAsync(car.Id, officer, day, 5_000, Shift.Morning);
        var b = await SeedPassAsync(tempo.Id, officer, day, 2_000, Shift.Evening);
        var c = await SeedPassAsync(car.Id, officer, day, 5_000, Shift.Evening);
        var voided = await SeedPassAsync(car.Id, officer, day, 9_900, Shift.Morning, voided: true);
        await SeedPassAsync(car.Id, officer, day.AddDays(1), 7_700);

        var response = await AdminGetAsync($"/api/admin/passes?date={day:yyyy-MM-dd}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = await BodyAsync(response);
        Assert.Equal($"{day:yyyy-MM-dd}", root.GetProperty("date").GetString());
        var ids = root.GetProperty("passes").EnumerateArray().Select(p => p.GetProperty("id").GetGuid()).ToHashSet();
        Assert.Equal(new HashSet<Guid> { a, b, c, voided }, ids);
        var voidedRow = root.GetProperty("passes").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == voided);
        Assert.True(voidedRow.GetProperty("isVoided").GetBoolean());
        Assert.Equal("morning", voidedRow.GetProperty("shift").GetString());
        Assert.Equal(9_900, voidedRow.GetProperty("feePaise").GetInt64());

        var totals = root.GetProperty("totals");
        Assert.Equal((3, 12_000L), (totals.GetProperty("count").GetInt32(), totals.GetProperty("feePaise").GetInt64()));
        var byType = totals.GetProperty("byType").EnumerateArray().ToDictionary(
            t => t.GetProperty("vehicleTypeId").GetGuid(), t => (t.GetProperty("count").GetInt32(), t.GetProperty("feePaise").GetInt64()));
        Assert.Equal((2, 10_000L), byType[VehicleSeed.Car]);
        Assert.Equal((1, 2_000L), byType[VehicleSeed.Tempo]);
        Assert.Equal(2, byType.Count);
        var byShift = totals.GetProperty("byShift").EnumerateArray().ToDictionary(
            s => s.GetProperty("shift").GetString()!, s => (s.GetProperty("count").GetInt32(), s.GetProperty("feePaise").GetInt64()));
        Assert.Equal((1, 5_000L), byShift["morning"]);
        Assert.Equal((2, 7_000L), byShift["evening"]);
    }

    [Fact]
    public async Task List_feeDiffers_filter_narrows_passes_but_not_totals()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        await SeedPassAsync(car.Id, officer, day, 5_000);
        var odd = await SeedPassAsync(car.Id, officer, day, 4_000, feeDiffers: true);

        var only = await BodyAsync(await AdminGetAsync($"/api/admin/passes?date={day:yyyy-MM-dd}&feeDiffers=true"));
        var rest = await BodyAsync(await AdminGetAsync($"/api/admin/passes?date={day:yyyy-MM-dd}&feeDiffers=false"));

        Assert.Equal([odd], only.GetProperty("passes").EnumerateArray().Select(p => p.GetProperty("id").GetGuid()).ToList());
        Assert.True(only.GetProperty("passes")[0].GetProperty("feeDiffers").GetBoolean());
        Assert.Single(rest.GetProperty("passes").EnumerateArray());
        Assert.Equal(9_000, only.GetProperty("totals").GetProperty("feePaise").GetInt64());
    }

    [Fact]
    public async Task List_with_missing_or_invalid_date_or_feeDiffers_returns_400_VALIDATION()
    {
        foreach (var url in new[]
                 {
                     "/api/admin/passes", "/api/admin/passes?date=nope", "/api/admin/passes?date=2026-13-40",
                     "/api/admin/passes?date=2026-12-03&feeDiffers=maybe",
                 })
        {
            var response = await AdminGetAsync(url);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("VALIDATION", await CodeAsync(response));
        }
    }

    // ---- PUT /api/admin/passes/{id} ----

    [Fact]
    public async Task Edit_fee_on_a_past_day_updates_recomputes_FeeDiffers_and_audits()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        var id = await SeedPassAsync(car.Id, officer, day, 5_000);

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 6_000, reason = "Wrong amount" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal((6_000L, true), (body.GetProperty("feePaise").GetInt64(), body.GetProperty("feeDiffers").GetBoolean()));
        var audit = (await AuditRowsAsync(id)).Single();
        Assert.Equal(("AdminUpdate", "Admin", "Wrong amount", null, null), (audit.Action, audit.ActorRole, audit.Reason, audit.OfficerName, audit.DeviceId));
        Assert.Equal(5_000, JsonDocument.Parse(audit.OldValues).RootElement.GetProperty("feePaise").GetInt64());
        Assert.Equal(6_000, JsonDocument.Parse(audit.NewValues).RootElement.GetProperty("feePaise").GetInt64());

        // Back to the list fee clears the flag again.
        var back = await BodyAsync(await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 5_000, reason = "Revert" }));
        Assert.False(back.GetProperty("feeDiffers").GetBoolean());
    }

    [Fact]
    public async Task Edit_type_keeps_fee_and_moves_the_type_snapshot()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        var id = await SeedPassAsync(car.Id, officer, day, 5_000);

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { vehicleTypeId = VehicleSeed.Tempo, reason = "Was a tempo" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal(VehicleSeed.Tempo, body.GetProperty("vehicleTypeId").GetGuid());
        Assert.Equal("Tempo", body.GetProperty("vehicleTypeNameSnapshot").GetString());
        Assert.Equal(5_000, body.GetProperty("feePaise").GetInt64()); // fee kept
        Assert.True(body.GetProperty("feeDiffers").GetBoolean()); // Tempo's list fee is 20.00
    }

    [Fact]
    public async Task Edit_regNo_of_an_existing_vehicle_moves_the_pass_and_its_type_but_keeps_the_fee()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        var tempo = await SeedVehicleAsync(VehicleSeed.Tempo);
        var id = await SeedPassAsync(car.Id, officer, day, 5_000);

        // Spaces and case in the typed registration do not matter (same key rules as buses).
        var typed = tempo.RegNo.ToLowerInvariant().Insert(2, " ");
        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { regNo = typed, reason = "Wrong vehicle" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal((tempo.Id, tempo.RegNo), (body.GetProperty("vehicleId").GetGuid(), body.GetProperty("regNoSnapshot").GetString()));
        Assert.Equal((VehicleSeed.Tempo, 5_000L), (body.GetProperty("vehicleTypeId").GetGuid(), body.GetProperty("feePaise").GetInt64()));
        Assert.True(body.GetProperty("feeDiffers").GetBoolean()); // moved to a type whose list fee differs
    }

    [Fact]
    public async Task Edit_regNo_unknown_creates_the_vehicle_with_the_passes_type_and_audits_it()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        var id = await SeedPassAsync(car.Id, officer, day, 5_000);
        var reg = $"JH09N{Suffix()}";

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}",
            new { regNo = $" {reg} ", vehicleTypeId = VehicleSeed.GoodsVehicle, reason = "Typo in reg" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal(reg, body.GetProperty("regNoSnapshot").GetString());
        Assert.Equal(VehicleSeed.GoodsVehicle, body.GetProperty("vehicleTypeId").GetGuid());
        await using var db = Postgres.CreateDbContext();
        var vehicle = await db.Vehicles.AsNoTracking().SingleAsync(v => v.RegKey == Keys.RegKey(reg));
        Assert.Equal((body.GetProperty("vehicleId").GetGuid(), VehicleSeed.GoodsVehicle, true), (vehicle.Id, vehicle.VehicleTypeId, vehicle.IsActive));
        Assert.Single(await AuditRowsAsync(vehicle.Id), a => a.Action == "Create" && a.Entity == "Vehicle");
        // The old vehicle is untouched.
        Assert.Equal(VehicleSeed.Car, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == car.Id)).VehicleTypeId);
    }

    [Fact]
    public async Task Pass_without_a_registration_lists_with_null_and_can_be_edited_or_given_one()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        var id = await SeedPassAsync(null, officer, day, 5_000, typeId: VehicleSeed.Car);

        var listed = (await BodyAsync(await AdminGetAsync($"/api/admin/passes?date={day:yyyy-MM-dd}")))
            .GetProperty("passes").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == id);
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (listed.GetProperty("vehicleId").ValueKind, listed.GetProperty("regNoSnapshot").ValueKind));

        // A type change keeps it without a registration.
        var typed = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { vehicleTypeId = VehicleSeed.Tempo, reason = "Was a tempo" });
        Assert.Equal(HttpStatusCode.OK, typed.StatusCode);
        var afterType = await BodyAsync(typed);
        Assert.Equal((JsonValueKind.Null, VehicleSeed.Tempo), (afterType.GetProperty("regNoSnapshot").ValueKind, afterType.GetProperty("vehicleTypeId").GetGuid()));

        // Typing a registration links the vehicle and takes its type, as for any pass.
        var linked = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { regNo = car.RegNo, reason = "Number found" });
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        var body = await BodyAsync(linked);
        Assert.Equal((car.Id, car.RegNo, VehicleSeed.Car),
            (body.GetProperty("vehicleId").GetGuid(), body.GetProperty("regNoSnapshot").GetString(), body.GetProperty("vehicleTypeId").GetGuid()));
    }

    [Fact]
    public async Task Edit_regNo_under_either_spelling_reuses_the_legacy_vehicle_and_creates_none()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        var (unpadded, padded) = PlatePair();
        // Saved before the format check: the typed (unpadded) spelling.
        var legacy = await SeedVehicleAsync(VehicleSeed.Tempo, regNo: unpadded);
        var first = await SeedPassAsync(car.Id, officer, day, 5_000);
        var second = await SeedPassAsync(car.Id, officer, day, 5_000);

        // The admin form sends the canonical (padded) form; an admin may also type the plate as listed.
        var viaPadded = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{first}", new { regNo = padded, reason = "Wrong vehicle" });
        var viaTyped = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{second}",
            new { regNo = unpadded.ToLowerInvariant().Insert(2, " "), reason = "Wrong vehicle" });

        foreach (var response in new[] { viaPadded, viaTyped })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await BodyAsync(response);
            Assert.Equal((legacy.Id, unpadded, VehicleSeed.Tempo),
                (body.GetProperty("vehicleId").GetGuid(), body.GetProperty("regNoSnapshot").GetString(), body.GetProperty("vehicleTypeId").GetGuid()));
        }
        await using var db = Postgres.CreateDbContext();
        Assert.False(await db.Vehicles.AnyAsync(v => v.RegKey == padded));
    }

    [Fact]
    public async Task Edit_with_unknown_regNo_whose_write_is_rejected_leaves_no_vehicle_behind()
    {
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        var id = await SeedPassAsync(car.Id, officer, NewDay(), 5_000);
        var reg = $"JH09R{Suffix()}";

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { regNo = reg, feePaise = 0, reason = "r" });

        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (response.StatusCode, await CodeAsync(response)));
        await using var db = Postgres.CreateDbContext();
        Assert.False(await db.Vehicles.AnyAsync(v => v.RegKey == Keys.RegKey(reg)));
        Assert.Equal(car.Id, (await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == id)).VehicleId);
        Assert.Empty(await AuditRowsAsync(id));
    }

    [Fact]
    public async Task Edit_regNo_of_an_inactive_vehicle_reactivates_it_and_audits()
    {
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        var dormant = await SeedVehicleAsync(VehicleSeed.Car, active: false);
        var id = await SeedPassAsync(car.Id, officer, NewDay(), 5_000);

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { regNo = dormant.RegNo, reason = "  Wrong vehicle  " });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(dormant.Id, (await BodyAsync(response)).GetProperty("vehicleId").GetGuid());
        await using var db = Postgres.CreateDbContext();
        Assert.True((await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == dormant.Id)).IsActive);
        Assert.Single(await AuditRowsAsync(dormant.Id), a => a.Action == "MasterUpdate");
        Assert.Equal("Wrong vehicle", (await AuditRowsAsync(id)).Single().Reason);
    }

    [Fact]
    public async Task Edit_with_invalid_regNo_or_unknown_type_returns_400_and_creates_nothing()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync(VehicleSeed.Car);
        var id = await SeedPassAsync(car.Id, officer, day, 5_000);
        var reg = $"JH09X{Suffix()}";

        var longReg = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { regNo = reg.PadRight(21, 'X'), reason = "r" });
        var blankReg = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { regNo = "  - ", reason = "r" });
        var badType = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { regNo = reg, vehicleTypeId = Guid.NewGuid(), reason = "r" });
        var badFee = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 0, reason = "r" });

        foreach (var r in new[] { longReg, blankReg, badType, badFee })
            Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (r.StatusCode, await CodeAsync(r)));
        await using var db = Postgres.CreateDbContext();
        Assert.False(await db.Vehicles.AnyAsync(v => v.RegKey == Keys.RegKey(reg)));
        Assert.Empty(await AuditRowsAsync(id));
    }

    [Fact]
    public async Task Edit_without_reason_or_with_reason_over_500_returns_400_VALIDATION()
    {
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync();
        var id = await SeedPassAsync(car.Id, officer, NewDay(), 5_000);

        var none = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 6_000 });
        var blank = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 6_000, reason = "  " });
        var tooLong = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 6_000, reason = new string('r', 501) });

        foreach (var r in new[] { none, blank, tooLong })
            Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (r.StatusCode, await CodeAsync(r)));
        Assert.Empty(await AuditRowsAsync(id));
        var ok = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 6_000, reason = new string('r', 500) });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task Edit_of_unknown_pass_returns_404_NOT_FOUND()
    {
        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{Guid.CreateVersion7()}", new { feePaise = 100, reason = "x" });

        Assert.Equal((HttpStatusCode.NotFound, "NOT_FOUND"), (response.StatusCode, await CodeAsync(response)));
    }

    [Fact]
    public async Task Edit_with_stale_updatedAt_returns_409_CONFLICT_and_changes_nothing()
    {
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync();
        var id = await SeedPassAsync(car.Id, officer, NewDay(), 5_000);
        var current = await PassUpdatedAtAsync(id);

        var stale = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}",
            new { feePaise = 6_000, reason = "r", updatedAt = current.AddMinutes(-1) });

        Assert.Equal((HttpStatusCode.Conflict, "CONFLICT"), (stale.StatusCode, await CodeAsync(stale)));
        Assert.Equal(5_000, FeeOf(await ReloadAsync(id)));
        Assert.Empty(await AuditRowsAsync(id));

        var fresh = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}",
            new { feePaise = 6_000, reason = "r", updatedAt = current });
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        // The response carries the new updatedAt, which is what the next edit must send.
        var next = (await BodyAsync(fresh)).GetProperty("updatedAt").GetDateTimeOffset();
        Assert.NotEqual(current, next);
        var again = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}",
            new { feePaise = 7_000, reason = "r", updatedAt = current });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var chained = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}",
            new { feePaise = 7_000, reason = "r", updatedAt = next });
        Assert.Equal(HttpStatusCode.OK, chained.StatusCode);
    }

    [Fact]
    public async Task Edit_that_changes_nothing_returns_200_without_audit()
    {
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync();
        var id = await SeedPassAsync(car.Id, officer, NewDay(), 5_000);

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 5_000, reason = "Check" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await AuditRowsAsync(id));
    }

    [Fact]
    public async Task Edit_of_a_voided_pass_returns_400_VALIDATION()
    {
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync();
        var id = await SeedPassAsync(car.Id, officer, NewDay(), 5_000, voided: true);

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 6_000, reason = "r" });

        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (response.StatusCode, await CodeAsync(response)));
    }

    // ---- POST /api/admin/passes/{id}/void ----

    [Fact]
    public async Task Void_on_a_past_day_marks_voided_and_audits_AdminVoid()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync();
        var id = await SeedPassAsync(car.Id, officer, day, 5_000);

        var response = await AdminSendAsync(HttpMethod.Post, $"/api/admin/passes/{id}/void", new { reason = "Duplicate pass" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal((true, "Duplicate pass"), (body.GetProperty("isVoided").GetBoolean(), body.GetProperty("voidReason").GetString()));
        var audit = (await AuditRowsAsync(id)).Single();
        Assert.Equal(("AdminVoid", "Admin", "Duplicate pass"), (audit.Action, audit.ActorRole, audit.Reason));
        var list = await BodyAsync(await AdminGetAsync($"/api/admin/passes?date={day:yyyy-MM-dd}"));
        Assert.Equal(0, list.GetProperty("totals").GetProperty("count").GetInt32());
        Assert.Single(list.GetProperty("passes").EnumerateArray()); // still listed
    }

    [Fact]
    public async Task Void_validation_unknown_stale_and_repeat()
    {
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync();
        var id = await SeedPassAsync(car.Id, officer, NewDay(), 5_000);
        var current = await PassUpdatedAtAsync(id);

        var noReason = await AdminSendAsync(HttpMethod.Post, $"/api/admin/passes/{id}/void", new { updatedAt = current });
        var longReason = await AdminSendAsync(HttpMethod.Post, $"/api/admin/passes/{id}/void", new { reason = new string('r', 501) });
        var unknown = await AdminSendAsync(HttpMethod.Post, $"/api/admin/passes/{Guid.CreateVersion7()}/void", new { reason = "x" });
        var stale = await AdminSendAsync(HttpMethod.Post, $"/api/admin/passes/{id}/void", new { reason = "x", updatedAt = current.AddSeconds(-5) });

        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (noReason.StatusCode, await CodeAsync(noReason)));
        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (longReason.StatusCode, await CodeAsync(longReason)));
        Assert.Equal((HttpStatusCode.NotFound, "NOT_FOUND"), (unknown.StatusCode, await CodeAsync(unknown)));
        Assert.Equal((HttpStatusCode.Conflict, "CONFLICT"), (stale.StatusCode, await CodeAsync(stale)));
        Assert.False((await ReloadAsync(id)).IsVoided);

        var ok = await AdminSendAsync(HttpMethod.Post, $"/api/admin/passes/{id}/void", new { reason = "x", updatedAt = current });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var repeat = await AdminSendAsync(HttpMethod.Post, $"/api/admin/passes/{id}/void", new { reason = "x" });
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Single(await AuditRowsAsync(id));
    }

    // ---- GET /api/admin/passes/{id}/audit ----

    [Fact]
    public async Task Pass_audit_lists_the_passes_rows_newest_first_and_404s_for_unknown()
    {
        var officer = await SeedOfficerAsync();
        var car = await SeedVehicleAsync();
        var other = await SeedPassAsync(car.Id, officer, NewDay(), 1_000);
        var id = await SeedPassAsync(car.Id, officer, NewDay(), 5_000);
        await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 6_000, reason = "first" });
        await AdminSendAsync(HttpMethod.Post, $"/api/admin/passes/{id}/void", new { reason = "second" });
        await AdminSendAsync(HttpMethod.Put, $"/api/admin/passes/{other}", new { feePaise = 1_100, reason = "other" });

        var response = await AdminGetAsync($"/api/admin/passes/{id}/audit");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = (await BodyAsync(response)).EnumerateArray().ToList();
        Assert.Equal(["AdminVoid", "AdminUpdate"], rows.Select(r => r.GetProperty("action").GetString()).ToList());
        Assert.All(rows, r => Assert.Equal(id, r.GetProperty("entityId").GetGuid()));
        Assert.Equal("second", rows[0].GetProperty("reason").GetString());
        Assert.Equal(6_000, rows[1].GetProperty("newValues").GetProperty("feePaise").GetInt64());
        Assert.Equal(HttpStatusCode.NotFound, (await AdminGetAsync($"/api/admin/passes/{Guid.CreateVersion7()}/audit")).StatusCode);
    }

    // ---- PUT /api/admin/vehicles/{id} ----

    [Fact]
    public async Task Vehicle_edit_rekeys_changes_type_audits_and_leaves_pass_snapshots()
    {
        var officer = await SeedOfficerAsync();
        var vehicle = await SeedVehicleAsync(VehicleSeed.Car);
        var passId = await SeedPassAsync(vehicle.Id, officer, NewDay(), 5_000);
        var newReg = $"JH 02 Z-{Suffix()}";

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/vehicles/{vehicle.Id}",
            new { regNo = newReg, vehicleTypeId = VehicleSeed.GoodsVehicle });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal((vehicle.Id, newReg, VehicleSeed.GoodsVehicle, true),
            (body.GetProperty("id").GetGuid(), body.GetProperty("regNo").GetString(), body.GetProperty("vehicleTypeId").GetGuid(), body.GetProperty("isActive").GetBoolean()));
        await using var db = Postgres.CreateDbContext();
        var row = await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == vehicle.Id);
        Assert.Equal(Keys.RegKey(newReg), row.RegKey);
        var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
        Assert.Equal((vehicle.RegNo, VehicleSeed.Car, "Car"), (pass.RegNoSnapshot, pass.VehicleTypeId, pass.VehicleTypeNameSnapshot));
        var audit = (await AuditRowsAsync(vehicle.Id)).Single();
        Assert.Equal(("Vehicle", "MasterUpdate", "Admin"), (audit.Entity, audit.Action, audit.ActorRole));
        Assert.Contains(newReg, audit.NewValues);
    }

    [Fact]
    public async Task Vehicle_edit_to_an_existing_registration_returns_409_CONFLICT()
    {
        var a = await SeedVehicleAsync();
        var b = await SeedVehicleAsync();

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/vehicles/{a.Id}", new { regNo = b.RegNo.ToLowerInvariant() });

        Assert.Equal((HttpStatusCode.Conflict, "CONFLICT"), (response.StatusCode, await CodeAsync(response)));
        await using var db = Postgres.CreateDbContext();
        Assert.Equal(a.RegNo, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == a.Id)).RegNo);
    }

    [Fact]
    public async Task Vehicle_edit_to_another_spelling_of_an_existing_registration_returns_409_CONFLICT()
    {
        var (unpadded, padded) = PlatePair();
        var (unpadded2, padded2) = PlatePair();
        var legacy = await SeedVehicleAsync(regNo: unpadded);
        var canonical = await SeedVehicleAsync(regNo: padded2);
        var other = await SeedVehicleAsync();

        var toPadded = await AdminSendAsync(HttpMethod.Put, $"/api/admin/vehicles/{other.Id}", new { regNo = padded });
        var toUnpadded = await AdminSendAsync(HttpMethod.Put, $"/api/admin/vehicles/{other.Id}", new { regNo = unpadded2.Insert(4, " ") });
        // A vehicle may take the other spelling of its own number (no other vehicle holds it).
        var own = await AdminSendAsync(HttpMethod.Put, $"/api/admin/vehicles/{legacy.Id}", new { regNo = padded });

        foreach (var r in new[] { toPadded, toUnpadded })
            Assert.Equal((HttpStatusCode.Conflict, "CONFLICT"), (r.StatusCode, await CodeAsync(r)));
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        await using var db = Postgres.CreateDbContext();
        Assert.Equal(other.RegNo, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == other.Id)).RegNo);
        Assert.Equal(padded2, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == canonical.Id)).RegKey);
        Assert.Equal(padded, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == legacy.Id)).RegKey);
    }

    [Fact]
    public async Task Vehicle_edit_keeping_its_own_key_is_allowed_and_validation_and_404()
    {
        var v = await SeedVehicleAsync();

        var same = await AdminSendAsync(HttpMethod.Put, $"/api/admin/vehicles/{v.Id}", new { regNo = v.RegNo.Insert(2, " ") });
        var longReg = await AdminSendAsync(HttpMethod.Put, $"/api/admin/vehicles/{v.Id}", new { regNo = new string('A', 21) });
        var blank = await AdminSendAsync(HttpMethod.Put, $"/api/admin/vehicles/{v.Id}", new { regNo = " " });
        var badType = await AdminSendAsync(HttpMethod.Put, $"/api/admin/vehicles/{v.Id}", new { vehicleTypeId = Guid.NewGuid() });
        var unknown = await AdminSendAsync(HttpMethod.Put, $"/api/admin/vehicles/{Guid.CreateVersion7()}", new { regNo = "ZZ99" });

        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        foreach (var r in new[] { longReg, blank, badType })
            Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (r.StatusCode, await CodeAsync(r)));
        Assert.Equal((HttpStatusCode.NotFound, "NOT_FOUND"), (unknown.StatusCode, await CodeAsync(unknown)));
    }

    // ---- GET /api/admin/vehicles ----

    [Fact]
    public async Task Vehicle_list_returns_active_and_inactive_vehicles_in_the_edit_shape_ordered_by_registration()
    {
        var tag = Suffix();
        var b = await SeedVehicleAsync(VehicleSeed.Tempo, $"JH09 B {tag}", active: false);
        var a = await SeedVehicleAsync(VehicleSeed.Car, $"JH09 A {tag}");

        var response = await AdminGetAsync($"/api/admin/vehicles?q={tag}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = (await BodyAsync(response)).EnumerateArray().ToList();
        Assert.Equal(new[] { a.Id, b.Id }, rows.Select(r => r.GetProperty("id").GetGuid()).ToArray());
        Assert.Equal((a.RegNo, VehicleSeed.Car, true), (rows[0].GetProperty("regNo").GetString(), rows[0].GetProperty("vehicleTypeId").GetGuid(), rows[0].GetProperty("isActive").GetBoolean()));
        Assert.False(rows[1].GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task Vehicle_list_q_ignores_case_spaces_and_punctuation_and_matches_inside()
    {
        var tag = Suffix();
        var v = await SeedVehicleAsync(VehicleSeed.Car, $"JH 05-C {tag}");
        await SeedVehicleAsync(VehicleSeed.Car, $"JH 06-D {tag}");

        var hit = await BodyAsync(await AdminGetAsync($"/api/admin/vehicles?q={Uri.EscapeDataString($"jh05 c {tag.ToLowerInvariant()}")}"));
        var inner = await BodyAsync(await AdminGetAsync($"/api/admin/vehicles?q={Uri.EscapeDataString("05c" + tag[..3].ToLowerInvariant())}"));
        var none = await BodyAsync(await AdminGetAsync($"/api/admin/vehicles?q=NOSUCH{tag}"));

        Assert.Equal(new[] { v.Id }, hit.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToArray());
        Assert.Contains(v.Id, inner.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()));
        Assert.Empty(none.EnumerateArray());
    }

    [Fact]
    public async Task Vehicle_list_is_capped_at_200_rows()
    {
        var tag = Suffix();
        await using (var db = Postgres.CreateDbContext())
        {
            var now = Factory.Clock.UtcNow;
            db.Vehicles.AddRange(Enumerable.Range(0, 205).Select(i => new Vehicle
            {
                Id = Guid.CreateVersion7(), RegNo = $"CAP{tag}{i:000}", RegKey = Keys.RegKey($"CAP{tag}{i:000}"),
                VehicleTypeId = VehicleSeed.Car, IsActive = true, CreatedAt = now, UpdatedAt = now,
            }));
            await db.SaveChangesAsync();
        }

        var rows = (await BodyAsync(await AdminGetAsync($"/api/admin/vehicles?q=CAP{tag}"))).GetArrayLength();

        Assert.Equal(200, rows);
    }

    // ---- roles ----

    [Fact]
    public async Task Officer_gets_403_and_anonymous_401_on_every_new_admin_route()
    {
        var id = Guid.CreateVersion7();
        var calls = new (HttpMethod Method, string Url, object? Body)[]
        {
            (HttpMethod.Get, "/api/admin/passes?date=2026-12-03", null),
            (HttpMethod.Put, $"/api/admin/passes/{id}", new { feePaise = 100, reason = "x" }),
            (HttpMethod.Post, $"/api/admin/passes/{id}/void", new { reason = "x" }),
            (HttpMethod.Get, $"/api/admin/passes/{id}/audit", null),
            (HttpMethod.Get, "/api/admin/vehicles", null),
            (HttpMethod.Put, $"/api/admin/vehicles/{id}", new { regNo = "X1" }),
            (HttpMethod.Get, "/api/admin/shifts?date=2026-12-03", null),
            (HttpMethod.Post, "/api/admin/deposits", new { date = "2026-12-03", shift = "morning", amountPaise = 100 }),
            (HttpMethod.Put, $"/api/admin/deposits/{id}", new { amountPaise = 100, reason = "x" }),
        };
        foreach (var (method, url, body) in calls)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await OfficerSendAsync(method, url, body)).StatusCode);
            var anonymous = new HttpRequestMessage(method, url);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Client.SendAsync(anonymous)).StatusCode);
        }
    }

    private async Task<VehiclePass> ReloadAsync(Guid id)
    {
        await using var db = Postgres.CreateDbContext();
        return await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == id);
    }

    private static long FeeOf(VehiclePass pass) => (long)(pass.Fee * 100m);
}
