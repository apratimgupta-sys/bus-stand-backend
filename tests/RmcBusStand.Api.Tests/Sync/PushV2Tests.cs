using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Sync;

/// <summary>Push v2: the <c>vehicles</c> and <c>passes</c> arrays.</summary>
[Collection(PostgresCollection.Name)]
public class PushV2Tests : IDisposable
{
    // FakeClock default: 2026-12-03 10:00Z = 15:30 IST (evening), so "today" is 3 Dec.
    private static readonly DateOnly Today = new(2026, 12, 3);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Result(Guid Id, string Status, Guid? CanonicalId, string? Code);
    private sealed record Response(List<Result> Results);
    private sealed record Tokens(string AccessToken);

    private readonly PostgresFixture _postgres;
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;
    private string? _token;

    public PushV2Tests(PostgresFixture postgres)
    {
        _postgres = postgres;
        _factory = new ApiFactory(postgres.ConnectionString);
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    // ---- vehicles ----

    [Fact]
    public async Task New_vehicle_is_accepted_trimmed_keyed_and_audited_and_a_resend_is_duplicate()
    {
        var (type, _) = await NewTypeAsync(50m);
        var id = NewId();
        var regNo = $"JH01 VP-{Suffix()}";

        var results = await PushAsync(Payload(vehicles: [Vehicle(id, $"  {regNo} ", type)]));

        Assert.Equal([new Result(id, "accepted", null, null)], results);
        await using (var db = _postgres.CreateDbContext())
        {
            var vehicle = await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == id);
            Assert.Equal((regNo, Keys.RegKey(regNo), type, true, _factory.Clock.UtcNow),
                (vehicle.RegNo, vehicle.RegKey, vehicle.VehicleTypeId, vehicle.IsActive, vehicle.UpdatedAt));
            var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.Entity == "Vehicle" && a.EntityId == id);
            Assert.Equal(("Create", "Officer", "device-1"), (audit.Action, audit.ActorRole, audit.DeviceId));
        }

        Assert.Equal([new Result(id, "duplicate", null, null)], await PushAsync(Payload(vehicles: [Vehicle(id, regNo, type)])));
        await using (var db = _postgres.CreateDbContext())
            Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EntityId == id));
    }

    [Fact]
    public async Task Same_registration_from_two_devices_with_different_types_merges_and_the_first_type_stays()
    {
        var suffix = Suffix();
        var (car, _) = await NewTypeAsync(50m);
        var (tempo, _) = await NewTypeAsync(20m);
        var (first, second) = (NewId(), NewId());
        await PushAsync(Payload(vehicles: [Vehicle(first, $"JH05VM{suffix}", car)]));

        var results = await PushAsync(Payload(vehicles: [Vehicle(second, $"jh-05 vm {suffix.ToLowerInvariant()}", tempo)], deviceId: "device-2"));

        Assert.Equal([new Result(second, "merged", first, null)], results);
        await using (var db = _postgres.CreateDbContext())
        {
            Assert.False(await db.Vehicles.AnyAsync(v => v.Id == second));
            Assert.Equal(car, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == first)).VehicleTypeId);
            Assert.Equal(first, (await db.VehicleAliases.AsNoTracking().SingleAsync(a => a.AliasId == second)).CanonicalId);
            var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.Entity == "Vehicle" && a.EntityId == first && a.Action == "VehicleMerge");
            Assert.Equal(("Officer", "device-2"), (audit.ActorRole, audit.DeviceId));
        }

        // A resend of the merged id is a duplicate that still names the canonical vehicle.
        Assert.Equal([new Result(second, "duplicate", first, null)],
            await PushAsync(Payload(vehicles: [Vehicle(second, $"JH05VM{suffix}", tempo)], deviceId: "device-2")));
    }

    [Fact]
    public async Task Merge_into_a_deactivated_vehicle_reactivates_it()
    {
        var suffix = Suffix();
        var (type, _) = await NewTypeAsync(50m);
        var (first, second) = (NewId(), NewId());
        await PushAsync(Payload(vehicles: [Vehicle(first, $"JH06VD{suffix}", type)]));
        await using (var db = _postgres.CreateDbContext())
            await db.Vehicles.Where(v => v.Id == first).ExecuteUpdateAsync(u => u.SetProperty(v => v.IsActive, false));

        Assert.Equal([new Result(second, "merged", first, null)],
            await PushAsync(Payload(vehicles: [Vehicle(second, $"JH06VD{suffix}", type)])));

        await using var check = _postgres.CreateDbContext();
        Assert.True((await check.Vehicles.AsNoTracking().SingleAsync(v => v.Id == first)).IsActive);
        Assert.True(await check.AuditLogs.AnyAsync(a => a.Entity == "Vehicle" && a.EntityId == first && a.Action == "MasterUpdate"));
    }

    [Fact]
    public async Task Invalid_vehicles_are_rejected_VALIDATION_and_stored()
    {
        var suffix = Suffix();
        var (type, _) = await NewTypeAsync(50m);
        var (blank, symbols, at20, at21, unknownType, noType, good) = (NewId(), NewId(), NewId(), NewId(), NewId(), NewId(), NewId());
        var reg20 = ("JV" + suffix).PadRight(20, 'X');
        var reg21 = ("JW" + suffix).PadRight(21, 'Y');

        var results = await PushAsync(Payload(vehicles:
        [
            Vehicle(blank, "   ", type),
            Vehicle(symbols, "--", type),
            Vehicle(at20, $"  {reg20}  ", type),
            Vehicle(at21, reg21, type),
            Vehicle(unknownType, $"JH07VU{suffix}", NewId()),
            new { id = noType, regNo = $"JH07VN{suffix}", createdAt = _factory.Clock.UtcNow },
            Vehicle(good, $"JH07VG{suffix}", type),
        ]));

        Assert.Equal(
            [
                new Result(blank, "rejected", null, "VALIDATION"), new Result(symbols, "rejected", null, "VALIDATION"),
                new Result(at20, "accepted", null, null), new Result(at21, "rejected", null, "VALIDATION"),
                new Result(unknownType, "rejected", null, "VALIDATION"), new Result(noType, "rejected", null, "VALIDATION"),
                new Result(good, "accepted", null, null),
            ],
            results);
        await using var db = _postgres.CreateDbContext();
        var rows = await db.RejectedItems.AsNoTracking()
            .Where(r => new[] { blank, symbols, at21, unknownType, noType }.Contains(r.ItemId)).OrderBy(r => r.Id).ToListAsync();
        Assert.Equal(
            new[] { blank, symbols, at21, unknownType, noType }.Select(id => (id, "vehicle", "create", "VALIDATION", "device-1")),
            rows.Select(r => (r.ItemId, r.Kind, r.Op, r.Code, r.DeviceId)));
        using var payload = JsonDocument.Parse(rows[2].Payload);
        Assert.Equal(reg21, payload.RootElement.GetProperty("regNo").GetString());
    }

    [Fact]
    public async Task Vehicle_with_a_deactivated_type_is_accepted()
    {
        var (type, _) = await NewTypeAsync(50m, active: false);
        var id = NewId();

        Assert.Equal([new Result(id, "accepted", null, null)], await PushAsync(Payload(vehicles: [Vehicle(id, $"JH08VI{Suffix()}", type)])));
    }

    [Fact]
    public async Task Data_exception_in_a_vehicle_is_rejected_VALIDATION_and_the_rest_are_kept()
    {
        var suffix = Suffix();
        var (type, _) = await NewTypeAsync(50m);
        var (bad, good) = (NewId(), NewId());

        // PostgreSQL text cannot hold U+0000 (SQLSTATE 22021); the key strips it, the stored text cannot.
        var results = await PushAsync(Payload(vehicles: [Vehicle(bad, $"JH09\u0000VX{suffix}", type), Vehicle(good, $"JH09VY{suffix}", type)]));

        Assert.Equal([new Result(bad, "rejected", null, "VALIDATION"), new Result(good, "accepted", null, null)], results);
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Vehicles.AnyAsync(v => v.Id == bad));
        Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == bad));
        var stored = await db.RejectedItems.AsNoTracking().SingleAsync(r => r.ItemId == bad);
        using var payload = JsonDocument.Parse(stored.Payload);
        Assert.Equal($"JH09�VX{suffix}", payload.RootElement.GetProperty("regNo").GetString());
    }

    // ---- passes: create ----

    // ---- vehicles: setType ----

    private object SetType(Guid id, Guid? vehicleTypeId, Guid? officerId = null) =>
        new { op = "setType", id, vehicleTypeId, officerId };

    [Fact]
    public async Task SetType_changes_the_type_and_audits_old_new_and_officer_and_a_repeat_adds_nothing()
    {
        var (car, _) = await NewTypeAsync(50m);
        var (tempo, _) = await NewTypeAsync(80m);
        var (officerId, vehicleId) = (NewId(), NewId());
        var officerName = $"Relist Officer {Suffix()}";
        await PushAsync(Payload(officers: [Officer(officerId, officerName)], vehicles: [Vehicle(vehicleId, $"JH12ST{Suffix()}", car)]));

        Assert.Equal([new Result(vehicleId, "accepted", null, null)],
            await PushAsync(Payload(vehicles: [SetType(vehicleId, tempo, officerId)])));

        await using var db = _postgres.CreateDbContext();
        Assert.Equal(tempo, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == vehicleId)).VehicleTypeId);
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.Entity == "Vehicle" && a.EntityId == vehicleId && a.Action == "CounterUpdate");
        Assert.Equal((officerName, "device-1"), (audit.OfficerName, audit.DeviceId));
        using var oldValues = JsonDocument.Parse(audit.OldValues!);
        using var newValues = JsonDocument.Parse(audit.NewValues!);
        Assert.Equal(car, oldValues.RootElement.GetProperty("vehicleTypeId").GetGuid());
        Assert.Equal(tempo, newValues.RootElement.GetProperty("vehicleTypeId").GetGuid());

        // Repeating the same op is accepted and writes no second audit row.
        Assert.Equal([new Result(vehicleId, "accepted", null, null)],
            await PushAsync(Payload(vehicles: [SetType(vehicleId, tempo, officerId)])));
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EntityId == vehicleId && a.Action == "CounterUpdate"));
    }

    [Fact]
    public async Task SetType_on_an_alias_id_changes_the_canonical_vehicle()
    {
        var (car, _) = await NewTypeAsync(50m);
        var (tempo, _) = await NewTypeAsync(80m);
        var suffix = Suffix();
        var (canonical, alias) = (NewId(), NewId());
        await PushAsync(Payload(vehicles: [Vehicle(canonical, $"JH13AL{suffix}", car)]));
        await PushAsync(Payload(vehicles: [Vehicle(alias, $"jh 13 al {suffix.ToLowerInvariant()}", car)], deviceId: "device-2"));

        Assert.Equal([new Result(alias, "accepted", null, null)], await PushAsync(Payload(vehicles: [SetType(alias, tempo)])));

        await using var db = _postgres.CreateDbContext();
        Assert.Equal(tempo, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == canonical)).VehicleTypeId);
        Assert.True(await db.AuditLogs.AnyAsync(a => a.EntityId == canonical && a.Action == "CounterUpdate"));
    }

    [Fact]
    public async Task Create_then_setType_in_one_push_both_apply_also_through_a_merge()
    {
        var (car, _) = await NewTypeAsync(50m);
        var (tempo, _) = await NewTypeAsync(80m);
        var suffix = Suffix();
        var (fresh, existing, alias) = (NewId(), NewId(), NewId());
        await PushAsync(Payload(vehicles: [Vehicle(existing, $"JH16EX{suffix}", car)]));

        // The counter added two vehicles offline and relisted both; the creates precede the setTypes in one push.
        var results = await PushAsync(Payload(vehicles:
        [
            Vehicle(fresh, $"JH16FR{suffix}", car),
            Vehicle(alias, $"jh 16 ex {suffix.ToLowerInvariant()}", car),
            SetType(fresh, tempo),
            SetType(alias, tempo),
        ], deviceId: "device-2"));

        Assert.Equal(
            [new Result(fresh, "accepted", null, null), new Result(alias, "merged", existing, null),
                new Result(fresh, "accepted", null, null), new Result(alias, "accepted", null, null)],
            results);
        await using var db = _postgres.CreateDbContext();
        Assert.Equal(tempo, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == fresh)).VehicleTypeId);
        Assert.Equal(tempo, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == existing)).VehicleTypeId);
        Assert.True(await db.AuditLogs.AnyAsync(a => a.EntityId == existing && a.Action == "CounterUpdate"));
    }

    // ---- vehicles: registration spellings (JH01AB123 = JH01AB0123) ----

    [Fact]
    public async Task Padded_create_merges_into_a_legacy_unpadded_vehicle_and_the_reverse_too()
    {
        var (car, _) = await NewTypeAsync(50m);
        var (tempo, _) = await NewTypeAsync(80m);
        var (unpadded, padded) = PlatePair();
        var (legacy, device) = (NewId(), NewId());
        // A row saved before the format check keeps its typed (unpadded) spelling.
        await PushAsync(Payload(vehicles: [Vehicle(legacy, unpadded, car)]));

        Assert.Equal([new Result(device, "merged", legacy, null)],
            await PushAsync(Payload(vehicles: [Vehicle(device, padded, tempo)], deviceId: "device-2")));

        // The reverse: a canonical row exists and a stale client sends the unpadded spelling.
        var (unpadded2, padded2) = PlatePair();
        var (canonical, stale) = (NewId(), NewId());
        await PushAsync(Payload(vehicles: [Vehicle(canonical, padded2, car)]));
        Assert.Equal([new Result(stale, "merged", canonical, null)],
            await PushAsync(Payload(vehicles: [Vehicle(stale, $" {unpadded2.ToLowerInvariant()} ", car)], deviceId: "device-2")));

        await using var db = _postgres.CreateDbContext();
        var keys = new[] { unpadded, padded, unpadded2, padded2 };
        var rows = await db.Vehicles.AsNoTracking().Where(v => keys.Contains(v.RegKey)).ToListAsync();
        Assert.Equal([(legacy, unpadded, car), (canonical, padded2, car)],
            rows.OrderBy(v => v.Id == canonical).Select(v => (v.Id, v.RegKey, v.VehicleTypeId)).ToList());
        Assert.Equal(legacy, (await db.VehicleAliases.AsNoTracking().SingleAsync(a => a.AliasId == device)).CanonicalId);
        Assert.Equal(canonical, (await db.VehicleAliases.AsNoTracking().SingleAsync(a => a.AliasId == stale)).CanonicalId);
    }

    [Fact]
    public async Task Spelling_match_prefers_the_canonical_row_when_both_spellings_exist()
    {
        var (car, _) = await NewTypeAsync(50m);
        var (unpadded, padded) = PlatePair();
        var (legacy, canonical, device) = (NewId(), NewId(), NewId());
        // A duplicate made before this rule: both spellings are rows. A new create goes to the canonical one.
        await using (var db = _postgres.CreateDbContext())
        {
            foreach (var (id, reg) in new[] { (legacy, unpadded), (canonical, padded) })
                db.Vehicles.Add(new Vehicle
                {
                    Id = id, RegNo = reg, RegKey = reg, VehicleTypeId = car, IsActive = true,
                    CreatedAt = _factory.Clock.UtcNow, UpdatedAt = _factory.Clock.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        Assert.Equal([new Result(device, "merged", canonical, null)],
            await PushAsync(Payload(vehicles: [Vehicle(device, unpadded, car)])));
    }

    [Fact]
    public async Task SetType_rejects_an_unknown_type_an_unknown_vehicle_and_an_unknown_op_with_VALIDATION()
    {
        var (car, _) = await NewTypeAsync(50m);
        var (vehicleId, unknownVehicle, badOp) = (NewId(), NewId(), NewId());
        await PushAsync(Payload(vehicles: [Vehicle(vehicleId, $"JH14SV{Suffix()}", car)]));

        var results = await PushAsync(Payload(vehicles:
        [
            SetType(vehicleId, NewId()),
            SetType(vehicleId, null),
            SetType(unknownVehicle, car),
            new { op = "rename", id = badOp, vehicleTypeId = car },
        ]));

        Assert.Equal(
            [new Result(vehicleId, "rejected", null, "VALIDATION"), new Result(vehicleId, "rejected", null, "VALIDATION"),
                new Result(unknownVehicle, "rejected", null, "VALIDATION"), new Result(badOp, "rejected", null, "VALIDATION")],
            results);
        await using var db = _postgres.CreateDbContext();
        Assert.Equal(car, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == vehicleId)).VehicleTypeId);
        Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == vehicleId && a.Action == "CounterUpdate"));
    }

    [Fact]
    public async Task Vehicle_with_an_explicit_create_op_or_no_op_creates_the_vehicle()
    {
        var (type, _) = await NewTypeAsync(50m);
        var (explicitId, implicitId) = (NewId(), NewId());
        var results = await PushAsync(Payload(vehicles:
        [
            new { op = "create", id = explicitId, regNo = $"JH15EX{Suffix()}", vehicleTypeId = type },
            Vehicle(implicitId, $"JH15IM{Suffix()}", type),
        ]));
        Assert.Equal(["accepted", "accepted"], results.Select(r => r.Status));
        await using var db = _postgres.CreateDbContext();
        Assert.True(await db.Vehicles.AnyAsync(v => v.Id == explicitId));
        Assert.True(await db.Vehicles.AnyAsync(v => v.Id == implicitId));
    }

    [Fact]
    public async Task V1_push_without_vehicles_is_unchanged()
    {
        var id = NewId();
        var results = await PushAsync(new { deviceId = "device-1", officers = new object[] { Officer(id, $"V1 Officer {Suffix()}") }, buses = new object[0], entries = new object[0] });
        Assert.Equal([new Result(id, "accepted", null, null)], results);
    }

    [Fact]
    public async Task New_pass_snapshots_vehicle_type_and_officer_and_stores_the_device_fee()
    {
        var (type, typeName) = await NewTypeAsync(50m);
        var (officerId, vehicleId, passId) = (NewId(), NewId(), NewId());
        var officerName = $"Pass Officer {Suffix()}";
        var regNo = $"JH10PS{Suffix()}";

        var results = await PushAsync(Payload(
            officers: [Officer(officerId, officerName)],
            vehicles: [Vehicle(vehicleId, regNo, type)],
            passes: [PassCreate(passId, vehicleId, officerId, type, feePaise: 5_000)]));

        Assert.All(results, r => Assert.Equal("accepted", r.Status));
        await using var db = _postgres.CreateDbContext();
        var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
        Assert.Equal((vehicleId, regNo, type, typeName, 50.00m, false, officerId, officerName, Today),
            (pass.VehicleId, pass.RegNoSnapshot, pass.VehicleTypeId, pass.VehicleTypeNameSnapshot, pass.Fee, pass.FeeDiffers,
                pass.OfficerId, pass.OfficerNameSnapshot, pass.BusinessDate));
        Assert.Equal((Shift.Evening, _factory.Clock.UtcNow, _factory.Clock.UtcNow, "device-1", false, false, _factory.Clock.UtcNow),
            (pass.Shift, pass.DeviceCreatedAt, pass.ServerReceivedAt, pass.DeviceId, pass.ClockSuspect, pass.IsVoided, pass.UpdatedAt));
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.Entity == "VehiclePass" && a.EntityId == passId);
        Assert.Equal(("Create", "Officer", officerName, "device-1"), (audit.Action, audit.ActorRole, audit.OfficerName, audit.DeviceId));
        using var values = JsonDocument.Parse(audit.NewValues);
        Assert.Equal((5_000L, false, "evening"),
            (values.RootElement.GetProperty("feePaise").GetInt64(), values.RootElement.GetProperty("feeDiffers").GetBoolean(),
                values.RootElement.GetProperty("shift").GetString()));

        // A resend of the create is a duplicate and adds nothing.
        Assert.Equal([new Result(passId, "duplicate", null, null)],
            await PushAsync(Payload(passes: [PassCreate(passId, vehicleId, officerId, type, feePaise: 5_000)])));
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EntityId == passId));
    }

    [Fact]
    public async Task Pass_without_a_vehicle_is_stored_with_no_registration_and_a_later_update_can_link_one()
    {
        var (type, typeName) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var passId = NewId();

        var results = await PushAsync(Payload(passes:
            [new { op = "create", id = passId, officerId, vehicleTypeId = type, feePaise = 4_000L, deviceCreatedAt = _factory.Clock.UtcNow }]));

        Assert.Equal([new Result(passId, "accepted", null, null)], results);
        await using var db = _postgres.CreateDbContext();
        var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
        Assert.Equal(((Guid?)null, (string?)null, type, typeName, 40.00m, true),
            (pass.VehicleId, pass.RegNoSnapshot, pass.VehicleTypeId, pass.VehicleTypeNameSnapshot, pass.Fee, pass.FeeDiffers));
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.Entity == "VehiclePass" && a.EntityId == passId);
        using (var values = JsonDocument.Parse(audit.NewValues))
            Assert.Equal(JsonValueKind.Null, values.RootElement.GetProperty("regNoSnapshot").ValueKind);

        // The counter can still attach a vehicle later; the type comes along unless one is given.
        Assert.Equal([new Result(passId, "accepted", null, null)], await PushAsync(Payload(passes: [PassUpdate(passId, vehicleId: vehicleId)])));
        var linked = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
        Assert.Equal(vehicleId, linked.VehicleId);
        Assert.NotNull(linked.RegNoSnapshot);
    }

    [Fact]
    public async Task Fee_differs_when_the_device_fee_is_not_the_fee_list_fee_for_the_business_date()
    {
        var (type, _) = await NewTypeAsync(30m);
        var (noFees, _) = await NewTypeAsync(null);
        var (changed, _) = await NewTypeAsync(30m);
        await AddFeeAsync(changed, 40m, Today);                 // in force today, made later: wins over the 2000 row
        await AddFeeAsync(type, 99m, Today.AddDays(1));         // future: does not count today
        var (officerId, vehicleId) = await MastersAsync(type);
        var (same, differs, none, newFee, oldFee, yesterday) = (NewId(), NewId(), NewId(), NewId(), NewId(), NewId());

        var results = await PushAsync(Payload(passes:
        [
            PassCreate(same, vehicleId, officerId, type, feePaise: 3_000),
            PassCreate(differs, vehicleId, officerId, type, feePaise: 2_500),
            PassCreate(none, vehicleId, officerId, noFees, feePaise: 1_000),
            PassCreate(newFee, vehicleId, officerId, changed, feePaise: 4_000),
            PassCreate(oldFee, vehicleId, officerId, changed, feePaise: 3_000),
            PassCreate(yesterday, vehicleId, officerId, changed, feePaise: 3_000, deviceCreatedAt: _factory.Clock.UtcNow.AddDays(-1)),
        ]));

        Assert.All(results, r => Assert.Equal("accepted", r.Status));
        await using var db = _postgres.CreateDbContext();
        var flags = await db.VehiclePasses.AsNoTracking().Where(p => p.VehicleId == vehicleId).ToDictionaryAsync(p => p.Id, p => (p.FeeDiffers, p.Fee));
        Assert.Equal((false, 30.00m), flags[same]);
        Assert.Equal((true, 25.00m), flags[differs]);
        Assert.Equal((true, 10.00m), flags[none]);
        Assert.Equal((false, 40.00m), flags[newFee]);
        Assert.Equal((true, 30.00m), flags[oldFee]);
        Assert.Equal((false, 30.00m), flags[yesterday]);    // yesterday the 2000 row (₹30) was in force
    }

    [Fact]
    public async Task Pass_keeps_its_fee_and_type_snapshot_after_a_fee_change_and_a_type_rename()
    {
        var (type, typeName) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var passId = NewId();
        await PushAsync(Payload(passes: [PassCreate(passId, vehicleId, officerId, type, feePaise: 5_000)]));

        await AddFeeAsync(type, 70m, Today);
        await using (var db = _postgres.CreateDbContext())
            await db.VehicleTypes.Where(t => t.Id == type).ExecuteUpdateAsync(u => u.SetProperty(t => t.Name, typeName + " renamed"));

        await using var check = _postgres.CreateDbContext();
        var pass = await check.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
        Assert.Equal((50.00m, false, typeName), (pass.Fee, pass.FeeDiffers, pass.VehicleTypeNameSnapshot));
        var pulled = (await PullAsync()).GetProperty("passes").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == passId);
        Assert.Equal((5_000L, typeName), (pulled.GetProperty("feePaise").GetInt64(), pulled.GetProperty("vehicleTypeNameSnapshot").GetString()));
    }

    [Fact]
    public async Task Pass_with_a_deactivated_type_is_accepted()
    {
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        await using (var db = _postgres.CreateDbContext())
            await db.VehicleTypes.Where(t => t.Id == type).ExecuteUpdateAsync(u => u.SetProperty(t => t.IsActive, false));
        var passId = NewId();

        Assert.Equal([new Result(passId, "accepted", null, null)],
            await PushAsync(Payload(passes: [PassCreate(passId, vehicleId, officerId, type, feePaise: 5_000)])));
    }

    [Fact]
    public async Task Vehicle_merged_earlier_in_the_same_push_remaps_the_pass_which_keeps_its_own_type_and_fee()
    {
        var suffix = Suffix();
        var (car, _) = await NewTypeAsync(50m);
        var (tempo, tempoName) = await NewTypeAsync(20m);
        var (officerId, canonical, local, passId, passOnLocal) = (NewId(), NewId(), NewId(), NewId(), NewId());
        var canonicalReg = $"JH11MG{suffix}";
        await PushAsync(Payload(officers: [Officer(officerId, $"Merge Officer {suffix}")], vehicles: [Vehicle(canonical, canonicalReg, car)]));

        // Device 2 added the same registration offline as a Tempo and charged a Tempo pass on its own id.
        var results = await PushAsync(Payload(
            vehicles: [Vehicle(local, $"jh 11 mg {suffix.ToLowerInvariant()}", tempo)],
            passes: [PassCreate(passId, local, officerId, tempo, feePaise: 2_000)],
            deviceId: "device-2"));

        Assert.Equal([new Result(local, "merged", canonical, null), new Result(passId, "accepted", null, null)], results);
        await using var db = _postgres.CreateDbContext();
        var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
        Assert.Equal((canonical, canonicalReg, tempo, tempoName, 20.00m, false),
            (pass.VehicleId, pass.RegNoSnapshot, pass.VehicleTypeId, pass.VehicleTypeNameSnapshot, pass.Fee, pass.FeeDiffers));
        Assert.Equal(car, (await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == canonical)).VehicleTypeId);

        // Both vehicles new in one push: the second merges into the first, and its pass follows.
        var (a, b) = (NewId(), NewId());
        var both = await PushAsync(Payload(
            vehicles: [Vehicle(a, $"JH12MG{suffix}", car), Vehicle(b, $"JH-12-MG-{suffix}", tempo)],
            passes: [PassCreate(passOnLocal, b, officerId, tempo, feePaise: 2_000)]));
        Assert.Equal([new Result(a, "accepted", null, null), new Result(b, "merged", a, null), new Result(passOnLocal, "accepted", null, null)], both);
        Assert.Equal(a, (await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passOnLocal)).VehicleId);
    }

    [Fact]
    public async Task Pass_on_a_vehicle_rejected_in_the_same_push_is_rejected_VALIDATION_and_nothing_is_stored()
    {
        var suffix = Suffix();
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, badVehicle, passId) = (NewId(), NewId(), NewId());
        var reg21 = ("JR" + suffix).PadRight(21, 'Z');

        var results = await PushAsync(Payload(
            officers: [Officer(officerId, $"Reject Officer {suffix}")],
            vehicles: [Vehicle(badVehicle, reg21, type)],
            passes: [PassCreate(passId, badVehicle, officerId, type, feePaise: 5_000)]));

        Assert.Equal(
            [
                new Result(officerId, "accepted", null, null),
                new Result(badVehicle, "rejected", null, "VALIDATION"),
                new Result(passId, "rejected", null, "VALIDATION"),
            ],
            results);
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Vehicles.AnyAsync(v => v.Id == badVehicle));
        Assert.False(await db.VehicleAliases.AnyAsync(a => a.AliasId == badVehicle));
        Assert.False(await db.VehiclePasses.AnyAsync(p => p.Id == passId));
        Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == badVehicle || a.EntityId == passId));
        Assert.False(await db.AppliedOps.AnyAsync(o => o.PassId == passId));
        var rejected = await db.RejectedItems.AsNoTracking()
            .Where(r => r.ItemId == badVehicle || r.ItemId == passId).OrderBy(r => r.Id).ToListAsync();
        Assert.Equal([(badVehicle, "vehicle", "create", "VALIDATION"), (passId, "pass", "create", "VALIDATION")],
            rejected.Select(r => (r.ItemId, r.Kind, r.Op, r.Code)));
    }

    [Fact]
    public async Task Pass_resolves_a_merged_officer_id_to_the_canonical_officer()
    {
        var suffix = Suffix();
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, aliasOfficer, vehicleId, passId) = (NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(officers: [Officer(officerId, $"Alias Officer {suffix}")]));

        var results = await PushAsync(Payload(
            officers: [Officer(aliasOfficer, $"alias officer {suffix.ToLowerInvariant()}")],
            vehicles: [Vehicle(vehicleId, $"JH13AO{suffix}", type)],
            passes: [PassCreate(passId, vehicleId, aliasOfficer, type, feePaise: 5_000)]));

        Assert.Equal(["merged", "accepted", "accepted"], results.Select(r => r.Status));
        await using var db = _postgres.CreateDbContext();
        Assert.Equal(officerId, (await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId)).OfficerId);
    }

    [Theory]
    [InlineData(7, 29, 59, Shift.Morning)]     // 12:59:59 IST
    [InlineData(7, 30, 0, Shift.Evening)]      // 13:00:00 IST
    [InlineData(0, 0, 0, Shift.Morning)]       // 05:30 IST
    [InlineData(9, 59, 0, Shift.Evening)]      // 15:29 IST
    public async Task Pass_shift_comes_from_the_IST_time_of_the_device_clock(int hour, int minute, int second, Shift expected)
    {
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var passId = NewId();
        var madeAt = new DateTimeOffset(2026, 12, 3, hour, minute, second, TimeSpan.Zero);

        Assert.Equal("accepted", Assert.Single(await PushAsync(Payload(passes:
            [PassCreate(passId, vehicleId, officerId, type, feePaise: 5_000, deviceCreatedAt: madeAt)]))).Status);

        await using var db = _postgres.CreateDbContext();
        var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
        Assert.Equal((expected, Today, false), (pass.Shift, pass.BusinessDate, pass.ClockSuspect));
        var pulled = (await PullAsync()).GetProperty("passes").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == passId);
        Assert.Equal(Shifts.Wire(expected), pulled.GetProperty("shift").GetString());
    }

    [Fact]
    public async Task Clock_suspect_pass_takes_its_shift_and_date_from_the_server_time()
    {
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var (ahead, reset, lagging) = (NewId(), NewId(), NewId());
        _factory.Clock.UtcNow = new DateTimeOffset(2026, 12, 3, 6, 0, 0, TimeSpan.Zero); // 11:30 IST: morning
        _token = null;

        var results = await PushAsync(Payload(passes:
        [
            // 13:30 IST on the device, 2 hours ahead: server time (morning).
            PassCreate(ahead, vehicleId, officerId, type, feePaise: 5_000, deviceCreatedAt: new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero)),
            // A reset clock in 2025 at 20:00 IST: server time (morning, today).
            PassCreate(reset, vehicleId, officerId, type, feePaise: 5_000, deviceCreatedAt: new DateTimeOffset(2025, 6, 1, 14, 30, 0, TimeSpan.Zero)),
            // Four days behind at 18:00 IST: suspect, but the date and shift stay the device's.
            PassCreate(lagging, vehicleId, officerId, type, feePaise: 5_000, deviceCreatedAt: new DateTimeOffset(2026, 11, 29, 12, 30, 0, TimeSpan.Zero)),
        ]));

        Assert.All(results, r => Assert.Equal("accepted", r.Status));
        await using var db = _postgres.CreateDbContext();
        var rows = await db.VehiclePasses.AsNoTracking().Where(p => p.VehicleId == vehicleId).ToDictionaryAsync(p => p.Id);
        Assert.Equal((Shift.Morning, Today, true), (rows[ahead].Shift, rows[ahead].BusinessDate, rows[ahead].ClockSuspect));
        Assert.Equal((Shift.Morning, Today, true), (rows[reset].Shift, rows[reset].BusinessDate, rows[reset].ClockSuspect));
        Assert.Equal((Shift.Evening, new DateOnly(2026, 11, 29), true), (rows[lagging].Shift, rows[lagging].BusinessDate, rows[lagging].ClockSuspect));
    }

    [Fact]
    public async Task Invalid_pass_creates_are_rejected_VALIDATION_and_stored()
    {
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var ids = Enumerable.Range(0, 9).Select(_ => NewId()).ToArray();
        var max = NewId();

        var results = await PushAsync(Payload(passes:
        [
            PassCreate(ids[0], vehicleId, officerId, type, feePaise: 0),
            PassCreate(ids[1], vehicleId, officerId, type, feePaise: 10_000_000_001),
            PassCreate(ids[2], NewId(), officerId, type, feePaise: 5_000),
            PassCreate(ids[3], vehicleId, NewId(), type, feePaise: 5_000),
            PassCreate(ids[4], vehicleId, officerId, NewId(), feePaise: 5_000),
            new { op = "create", id = ids[5], vehicleId, officerId, vehicleTypeId = type, feePaise = 5_000 },
            new { op = "create", id = ids[6], vehicleId, officerId, feePaise = 5_000, deviceCreatedAt = _factory.Clock.UtcNow },
            new { op = "create", id = ids[7], vehicleId, officerId, vehicleTypeId = type, deviceCreatedAt = _factory.Clock.UtcNow },
            new { op = "rename", id = ids[8], vehicleId, officerId, vehicleTypeId = type, feePaise = 5_000, deviceCreatedAt = _factory.Clock.UtcNow },
            PassCreate(max, vehicleId, officerId, type, feePaise: 10_000_000_000),
        ]));

        Assert.Equal(ids.Select(id => new Result(id, "rejected", null, "VALIDATION")).Append(new Result(max, "accepted", null, null)), results);
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.VehiclePasses.AnyAsync(p => ids.Contains(p.Id)));
        var rows = await db.RejectedItems.AsNoTracking().Where(r => ids.Contains(r.ItemId)).OrderBy(r => r.Id).ToListAsync();
        Assert.Equal(ids.Select((id, i) => (id, "pass", i == 8 ? "invalid" : "create", "VALIDATION")),
            rows.Select(r => (r.ItemId, r.Kind, r.Op, r.Code)));
        using var payload = JsonDocument.Parse(rows[1].Payload);
        Assert.Equal(10_000_000_001L, payload.RootElement.GetProperty("feePaise").GetInt64());
    }

    // ---- passes: update and void ----

    [Fact]
    public async Task Update_changes_fee_and_vehicle_recomputes_fee_differs_and_audits_the_on_duty_officer()
    {
        var suffix = Suffix();
        var (car, _) = await NewTypeAsync(50m);
        var (tempo, tempoName) = await NewTypeAsync(20m);
        var (officerId, vehicleId) = await MastersAsync(car);
        var (tempoVehicle, tempoAlias, passId, onDuty) = (NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(
            officers: [Officer(onDuty, $"On Duty {suffix}")],
            vehicles: [Vehicle(tempoVehicle, $"JH14TV{suffix}", tempo), Vehicle(tempoAlias, $"jh14tv{suffix.ToLowerInvariant()}", car)],
            passes: [PassCreate(passId, vehicleId, officerId, car, feePaise: 5_000)]));

        var fee = await PushAsync(Payload(passes: [PassUpdate(passId, feePaise: 4_500, officerId: onDuty)]));
        Assert.Equal([new Result(passId, "accepted", null, null)], fee);
        await using (var db = _postgres.CreateDbContext())
        {
            var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
            Assert.Equal((45.00m, true, Shift.Evening), (pass.Fee, pass.FeeDiffers, pass.Shift));
        }

        // Moving it to another vehicle (sent by its merged id) without a type takes that vehicle's type.
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMinutes(1);
        var move = await PushAsync(Payload(passes: [PassUpdate(passId, vehicleId: tempoAlias, feePaise: 2_000, officerId: onDuty)]));
        Assert.Equal([new Result(passId, "accepted", null, null)], move);
        await using (var db = _postgres.CreateDbContext())
        {
            var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
            Assert.Equal((tempoVehicle, $"JH14TV{suffix}", tempo, tempoName, 20.00m, false, _factory.Clock.UtcNow),
                (pass.VehicleId, pass.RegNoSnapshot, pass.VehicleTypeId, pass.VehicleTypeNameSnapshot, pass.Fee, pass.FeeDiffers, pass.UpdatedAt));
            Assert.Equal((Today, Shift.Evening, officerId), (pass.BusinessDate, pass.Shift, pass.OfficerId));
            var audits = await db.AuditLogs.AsNoTracking().Where(a => a.EntityId == passId && a.Action == "Update").OrderBy(a => a.Id).ToListAsync();
            Assert.Equal(2, audits.Count);
            Assert.All(audits, a => Assert.Equal(($"On Duty {suffix}", "Officer", "device-1"), (a.OfficerName, a.ActorRole, a.DeviceId)));
            using var oldValues = JsonDocument.Parse(audits[0].OldValues);
            using var newValues = JsonDocument.Parse(audits[0].NewValues);
            Assert.Equal((5_000L, false), (oldValues.RootElement.GetProperty("feePaise").GetInt64(), oldValues.RootElement.GetProperty("feeDiffers").GetBoolean()));
            Assert.Equal((4_500L, true), (newValues.RootElement.GetProperty("feePaise").GetInt64(), newValues.RootElement.GetProperty("feeDiffers").GetBoolean()));
        }

        // An explicit type wins over the vehicle's type.
        var retype = await PushAsync(Payload(passes: [PassUpdate(passId, vehicleTypeId: car)]));
        Assert.Equal("accepted", Assert.Single(retype).Status);
        await using (var db = _postgres.CreateDbContext())
        {
            var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
            Assert.Equal((car, 20.00m, true), (pass.VehicleTypeId, pass.Fee, pass.FeeDiffers));
        }
    }

    [Fact]
    public async Task Void_of_todays_pass_is_accepted_and_audited()
    {
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var passId = NewId();
        await PushAsync(Payload(passes: [PassCreate(passId, vehicleId, officerId, type, feePaise: 5_000)]));

        Assert.Equal([new Result(passId, "accepted", null, null)],
            await PushAsync(Payload(passes: [PassVoid(passId, "Wrong vehicle", officerId: officerId)])));

        await using var db = _postgres.CreateDbContext();
        var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
        Assert.Equal((true, "Wrong vehicle", 50.00m), (pass.IsVoided, pass.VoidReason, pass.Fee));
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.EntityId == passId && a.Action == "Void");
        Assert.Equal("Wrong vehicle", audit.Reason);

        // Updating a voided pass is refused.
        var update = await PushRawAsync(Payload(passes: [PassUpdate(passId, feePaise: 4_000)]));
        var result = Assert.Single(await ResultsJsonAsync(update));
        Assert.Equal(("rejected", "VALIDATION"), (result.GetProperty("status").GetString(), result.GetProperty("code").GetString()));
        Assert.True(result.GetProperty("pass").GetProperty("isVoided").GetBoolean());
    }

    [Fact]
    public async Task Resent_update_and_void_are_duplicate_and_do_not_replay_an_older_value()
    {
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var (updated, voided) = (NewId(), NewId());
        await PushAsync(Payload(passes: [PassCreate(updated, vehicleId, officerId, type, 5_000), PassCreate(voided, vehicleId, officerId, type, 5_000)]));
        var (op1, op2, opVoid) = (NewId(), NewId(), NewId());
        var first = PassUpdate(updated, feePaise: 4_000, opId: op1);
        var second = PassUpdate(updated, feePaise: 3_000, opId: op2);
        var voidOp = PassVoid(voided, "Entered twice", opId: opVoid);
        Assert.All(await PushAsync(Payload(passes: [first, second, voidOp])), r => Assert.Equal("accepted", r.Status));
        var auditBefore = await AuditCountAsync(updated, voided);

        var again = await PushAsync(Payload(passes: [first, second, voidOp]));

        Assert.Equal([new Result(updated, "duplicate", null, null), new Result(updated, "duplicate", null, null), new Result(voided, "duplicate", null, null)], again);
        await using var db = _postgres.CreateDbContext();
        Assert.Equal(30.00m, (await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == updated)).Fee);
        Assert.Equal(auditBefore, await AuditCountAsync(updated, voided));
        var recorded = await db.AppliedOps.Where(o => o.PassId == updated).Select(o => o.OpId).ToListAsync();
        Assert.Equal(new[] { op1, op2 }.Order(), recorded.Order());
        Assert.Null((await db.AppliedOps.AsNoTracking().SingleAsync(o => o.OpId == opVoid)).EntryId);
    }

    [Fact]
    public async Task Op_id_used_by_another_pass_or_by_an_entry_is_rejected_VALIDATION()
    {
        var suffix = Suffix();
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var (p1, p2, busId, entryId, passOp, entryOp) = (NewId(), NewId(), NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(
            buses: [new { id = busId, regNo = $"JH15OB{suffix}", busType = 2, createdAt = _factory.Clock.UtcNow }],
            entries: [new { op = "create", id = entryId, busId, officerId, tickets = 1, amountPaise = 100, deviceCreatedAt = _factory.Clock.UtcNow }],
            passes: [PassCreate(p1, vehicleId, officerId, type, 5_000), PassCreate(p2, vehicleId, officerId, type, 5_000)]));
        Assert.Equal("accepted", Assert.Single(await PushAsync(Payload(passes: [PassUpdate(p1, feePaise: 4_000, opId: passOp)]))).Status);
        Assert.Equal("accepted", Assert.Single(await PushAsync(Payload(
            entries: [new { op = "update", id = entryId, opId = entryOp, tickets = 2 }]))).Status);

        var results = await PushAsync(Payload(
            entries: [new { op = "update", id = entryId, opId = passOp, tickets = 3 }],
            passes: [PassUpdate(p2, feePaise: 4_000, opId: passOp), PassVoid(p2, "x", opId: entryOp)]));

        Assert.Equal(
            [new Result(entryId, "rejected", null, "VALIDATION"), new Result(p2, "rejected", null, "VALIDATION"), new Result(p2, "rejected", null, "VALIDATION")],
            results);
        await using var db = _postgres.CreateDbContext();
        var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == p2);
        Assert.Equal((50.00m, false), (pass.Fee, pass.IsVoided));
        Assert.Equal(2, (await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entryId)).Tickets);
    }

    [Fact]
    public async Task Update_and_void_without_opId_are_rejected_VALIDATION_with_the_server_pass()
    {
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var passId = NewId();
        await PushAsync(Payload(passes: [PassCreate(passId, vehicleId, officerId, type, 5_000)]));

        var raw = await PushRawAsync(Payload(passes:
        [
            new { op = "update", id = passId, feePaise = 4_000 },
            new { op = "void", id = passId, opId = Guid.Empty, voidReason = "x" },
        ]));

        foreach (var r in await ResultsJsonAsync(raw))
        {
            Assert.Equal(("rejected", "VALIDATION"), (r.GetProperty("status").GetString(), r.GetProperty("code").GetString()));
            Assert.Equal((passId, 5_000L), (r.GetProperty("pass").GetProperty("id").GetGuid(), r.GetProperty("pass").GetProperty("feePaise").GetInt64()));
            Assert.False(r.TryGetProperty("entry", out _));
        }
    }

    [Fact]
    public async Task Update_and_void_of_yesterdays_pass_are_DAY_LOCKED_with_the_server_pass_and_resends_after_midnight_are_duplicate()
    {
        var (type, typeName) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var (locked, updated, voided) = (NewId(), NewId(), NewId());
        await PushAsync(Payload(passes:
        [
            PassCreate(locked, vehicleId, officerId, type, 5_000, deviceCreatedAt: _factory.Clock.UtcNow.AddDays(-1)),
            PassCreate(updated, vehicleId, officerId, type, 5_000),
            PassCreate(voided, vehicleId, officerId, type, 5_000),
        ]));
        var applied = Payload(passes: [PassUpdate(updated, feePaise: 4_000), PassVoid(voided, "Entered twice")]);
        Assert.All(await PushAsync(applied), r => Assert.Equal("accepted", r.Status));

        var raw = await PushRawAsync(Payload(passes: [PassUpdate(locked, feePaise: 4_000), PassVoid(locked, "Wrong")]));
        foreach (var r in await ResultsJsonAsync(raw))
        {
            Assert.Equal(("rejected", "DAY_LOCKED"), (r.GetProperty("status").GetString(), r.GetProperty("code").GetString()));
            var pass = r.GetProperty("pass");
            Assert.Equal((locked, vehicleId, typeName, 5_000L, "2026-12-02", "evening", false),
                (pass.GetProperty("id").GetGuid(), pass.GetProperty("vehicleId").GetGuid(), pass.GetProperty("vehicleTypeNameSnapshot").GetString(),
                    pass.GetProperty("feePaise").GetInt64(), pass.GetProperty("businessDate").GetString(),
                    pass.GetProperty("shift").GetString(), pass.GetProperty("isVoided").GetBoolean()));
        }
        await using (var db = _postgres.CreateDbContext())
            Assert.Equal(2, await db.RejectedItems.CountAsync(r => r.ItemId == locked && r.Code == "DAY_LOCKED" && r.Kind == "pass"));

        // 2026-12-04 00:30 IST: the applied ops resent are duplicates; a new change is DAY_LOCKED.
        _factory.Clock.UtcNow = new DateTimeOffset(2026, 12, 3, 19, 0, 0, TimeSpan.Zero);
        _token = null;
        Assert.Equal([new Result(updated, "duplicate", null, null), new Result(voided, "duplicate", null, null)], await PushAsync(applied));
        Assert.Equal([new Result(updated, "rejected", null, "DAY_LOCKED")], await PushAsync(Payload(passes: [PassUpdate(updated, feePaise: 3_000)])));
    }

    [Fact]
    public async Task Update_or_void_of_an_unknown_pass_is_NOT_FOUND_without_a_pass()
    {
        var unknown = NewId();

        var raw = await PushRawAsync(Payload(passes: [PassUpdate(unknown, feePaise: 4_000), PassVoid(unknown, "gone")]));

        var results = await ResultsJsonAsync(raw);
        Assert.All(results, r =>
        {
            Assert.Equal(("rejected", "NOT_FOUND"), (r.GetProperty("status").GetString(), r.GetProperty("code").GetString()));
            Assert.False(r.TryGetProperty("pass", out _));
        });
        await using var db = _postgres.CreateDbContext();
        Assert.Equal(["update", "void"], await db.RejectedItems.Where(r => r.ItemId == unknown).OrderBy(r => r.Id).Select(r => r.Op).ToListAsync());
    }

    [Fact]
    public async Task Invalid_changes_are_rejected_VALIDATION()
    {
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var passId = NewId();
        await PushAsync(Payload(passes: [PassCreate(passId, vehicleId, officerId, type, 5_000)]));

        var results = await PushAsync(Payload(passes:
        [
            PassUpdate(passId, feePaise: 0),
            PassUpdate(passId, feePaise: 10_000_000_001),
            PassUpdate(passId, vehicleId: NewId()),
            PassUpdate(passId, vehicleTypeId: NewId()),
            PassVoid(passId, "   "),
            PassVoid(passId, new string('r', 501)),
            PassVoid(passId, "Wrong\u0000vehicle"),
        ]));

        Assert.All(results, r => Assert.Equal(new Result(passId, "rejected", null, "VALIDATION"), r));
        await using var db = _postgres.CreateDbContext();
        var pass = await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == passId);
        Assert.Equal((50.00m, vehicleId, type, false), (pass.Fee, pass.VehicleId, pass.VehicleTypeId, pass.IsVoided));
        Assert.False(await db.AppliedOps.AnyAsync(o => o.PassId == passId));
    }

    // ---- the push as a whole ----

    [Fact]
    public async Task Results_come_in_the_order_officers_buses_entries_vehicles_passes_whatever_the_json_order()
    {
        var suffix = Suffix();
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, busId, entryId, vehicleId, passId) = (NewId(), NewId(), NewId(), NewId(), NewId());
        var now = _factory.Clock.UtcNow;
        var body = $$"""
            {"passes":[{"op":"create","id":"{{passId}}","vehicleId":"{{vehicleId}}","officerId":"{{officerId}}","vehicleTypeId":"{{type}}","feePaise":5000,"deviceCreatedAt":"{{now:O}}"}],
             "vehicles":[{"id":"{{vehicleId}}","regNo":"JH16RO{{suffix}}","vehicleTypeId":"{{type}}","createdAt":"{{now:O}}"}],
             "entries":[{"op":"create","id":"{{entryId}}","busId":"{{busId}}","officerId":"{{officerId}}","tickets":1,"amountPaise":100,"deviceCreatedAt":"{{now:O}}"}],
             "buses":[{"id":"{{busId}}","regNo":"JH16RB{{suffix}}","busType":1,"createdAt":"{{now:O}}"}],
             "officers":[{"id":"{{officerId}}","name":"Order Officer {{suffix}}","createdAt":"{{now:O}}"}],
             "deviceId":"device-1"}
            """;

        var response = await PushTextRawAsync(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            $$"""{"results":[{"id":"{{officerId}}","status":"accepted"},{"id":"{{busId}}","status":"accepted"},{"id":"{{entryId}}","status":"accepted"},{"id":"{{vehicleId}}","status":"accepted"},{"id":"{{passId}}","status":"accepted"}]}""",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task More_than_500_items_across_all_five_arrays_returns_400_VALIDATION()
    {
        var suffix = Suffix();
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var officers = Enumerable.Range(0, 100).Select(i => Officer(NewId(), $"Cap Officer {suffix} {i}")).ToArray();
        var buses = Enumerable.Range(0, 100).Select(i => (object)new { id = NewId(), regNo = $"JH17CB{suffix}{i}", busType = 1, createdAt = _factory.Clock.UtcNow }).ToArray();
        var entries = Enumerable.Range(0, 100).Select(_ => (object)new { op = "void", id = NewId(), opId = NewId(), voidReason = "x" }).ToArray();
        var vehicleIds = Enumerable.Range(0, 100).Select(_ => NewId()).ToList();
        var vehicles = vehicleIds.Select((id, i) => Vehicle(id, $"JH17CV{suffix}{i}", type)).ToArray();
        var passes = Enumerable.Range(0, 101).Select(_ => PassCreate(NewId(), vehicleId, officerId, type, 5_000)).ToArray();

        var tooMany = await PushRawAsync(Payload(officers, buses, entries, vehicles, passes));

        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (tooMany.StatusCode, await CodeOf(tooMany)));
        await using (var db = _postgres.CreateDbContext())
            Assert.False(await db.Vehicles.AnyAsync(v => vehicleIds.Contains(v.Id)));

        // Exactly 500 is allowed.
        var ok = await PushRawAsync(Payload(officers, buses, entries, vehicles, passes[..100]));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(500, (await ResultsJsonAsync(ok)).Count);
    }

    [Fact]
    public async Task Null_vehicle_or_pass_item_returns_400_VALIDATION()
    {
        foreach (var body in new[]
                 {
                     """{"deviceId":"device-1","vehicles":[null]}""",
                     """{"deviceId":"device-1","passes":[null]}""",
                 })
        {
            var response = await PushTextRawAsync(body);
            Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (response.StatusCode, await CodeOf(response)));
        }
    }

    [Fact]
    public async Task Unexpected_error_on_a_pass_aborts_the_whole_push_with_503_RETRY_and_persists_nothing()
    {
        var suffix = Suffix();
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId, good, faulty) = (NewId(), NewId(), NewId(), NewId());
        await using var faulted = _factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(new FaultOnParameter(faulty)))));
        using var client = faulted.CreateClient();

        var response = await PushRawAsync(Payload(
            officers: [Officer(officerId, $"Fault Officer {suffix}")],
            vehicles: [Vehicle(vehicleId, $"JH18FV{suffix}", type)],
            passes: [PassCreate(good, vehicleId, officerId, type, 5_000), PassCreate(faulty, vehicleId, officerId, type, 5_000)]), client);

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "RETRY"), (response.StatusCode, await CodeOf(response)));
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Officers.AnyAsync(o => o.Id == officerId));
        Assert.False(await db.Vehicles.AnyAsync(v => v.Id == vehicleId));
        Assert.False(await db.VehiclePasses.AnyAsync(p => p.Id == good || p.Id == faulty));
        Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == vehicleId || a.EntityId == good));
    }

    [Fact]
    public async Task Constraint_violation_on_a_pass_is_rejected_VALIDATION_and_the_rest_are_kept()
    {
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var (good, faulty) = (NewId(), NewId());
        await using var faulted = _factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(new FaultOnParameter(faulty,
                () => new Npgsql.PostgresException("injected", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.CheckViolation))))));
        using var client = faulted.CreateClient();

        var response = await PushRawAsync(Payload(passes:
            [PassCreate(faulty, vehicleId, officerId, type, 5_000), PassCreate(good, vehicleId, officerId, type, 5_000)]), client);

        var results = await ResultsJsonAsync(response);
        Assert.Equal([("rejected", "VALIDATION"), ("accepted", (string?)null)],
            results.Select(r => (r.GetProperty("status").GetString(), r.TryGetProperty("code", out var c) ? c.GetString() : null)));
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.VehiclePasses.AnyAsync(p => p.Id == faulty));
        Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == faulty));
        Assert.True(await db.VehiclePasses.AnyAsync(p => p.Id == good));
        Assert.True(await db.RejectedItems.AnyAsync(r => r.ItemId == faulty && r.Kind == "pass" && r.Code == "VALIDATION"));
    }

    [Fact]
    public async Task Concurrent_pushes_of_one_registration_under_two_ids_yield_one_accepted_and_one_merged()
    {
        var suffix = Suffix();
        var (type, _) = await NewTypeAsync(50m);
        var (a, b) = (NewId(), NewId());

        // Hold the type row so both pushes pass the key lookup and block inside their insert (on the
        // FK check, then one on the other's uncommitted reg_key): the loser re-runs and merges.
        var responses = await WhileHoldingRowsAsync("vehicle_types", [type], waiters: 2, () =>
        [
            PushRawAsync(Payload(vehicles: [Vehicle(a, $"JH23CC{suffix}", type)])),
            PushRawAsync(Payload(vehicles: [Vehicle(b, $"jh-23-cc-{suffix}", type)], deviceId: "device-2")),
        ]);

        var results = new List<Result>();
        foreach (var r in responses)
            results.Add(Assert.Single((await r.Content.ReadFromJsonAsync<Response>(Json))!.Results));
        Assert.Equal(["accepted", "merged"], results.Select(r => r.Status).Order());
        var winner = results.Single(r => r.Status == "accepted").Id;
        Assert.Equal(winner, results.Single(r => r.Status == "merged").CanonicalId);
        await using var db = _postgres.CreateDbContext();
        Assert.Equal(1, await db.Vehicles.CountAsync(v => v.Id == a || v.Id == b));
    }

    [Fact]
    public async Task Concurrent_resends_of_one_pass_yield_one_accepted_and_one_duplicate()
    {
        var (type, _) = await NewTypeAsync(50m);
        var (officerId, vehicleId) = await MastersAsync(type);
        var passId = NewId();
        var payload = Payload(passes: [PassCreate(passId, vehicleId, officerId, type, 5_000)]);

        var responses = await WhileHoldingRowsAsync("vehicles", [vehicleId], waiters: 2, () => [PushRawAsync(payload), PushRawAsync(payload)]);

        var statuses = new List<string>();
        foreach (var r in responses)
            statuses.Add(Assert.Single((await r.Content.ReadFromJsonAsync<Response>(Json))!.Results).Status);
        Assert.Equal(["accepted", "duplicate"], statuses.Order());
        await using var db = _postgres.CreateDbContext();
        Assert.Equal(1, await db.VehiclePasses.CountAsync(p => p.Id == passId));
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EntityId == passId));
    }

    // ---- helpers ----

    private static Guid NewId() => Guid.CreateVersion7();

    private static string Suffix() => Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    /// <summary>A random state-format plate whose serial 123 is padded: (JHddSSS123, JHddSSS0123).</summary>
    private static (string Unpadded, string Padded) PlatePair()
    {
        var bytes = Guid.NewGuid().ToByteArray();
        var prefix = $"JH{10 + bytes[0] % 90}{(char)('A' + bytes[1] % 26)}{(char)('A' + bytes[2] % 26)}{(char)('A' + bytes[3] % 26)}";
        return ($"{prefix}123", $"{prefix}0123");
    }

    /// <summary>A vehicle type of its own (so other tests' fee changes cannot move its fee), with a fee from 2000-01-01.</summary>
    private async Task<(Guid Id, string Name)> NewTypeAsync(decimal? fee, bool active = true)
    {
        var type = new VehicleType { Id = NewId(), Name = $"Type {Suffix()}", SortOrder = 900, IsActive = active, CreatedAt = _factory.Clock.UtcNow };
        await using var db = _postgres.CreateDbContext();
        db.VehicleTypes.Add(type);
        await db.SaveChangesAsync();
        if (fee is { } f)
            await AddFeeAsync(type.Id, f, new DateOnly(2000, 1, 1));
        return (type.Id, type.Name);
    }

    private async Task AddFeeAsync(Guid typeId, decimal fee, DateOnly from)
    {
        await using var db = _postgres.CreateDbContext();
        db.VehicleFees.Add(new VehicleFee
        {
            Id = NewId(), VehicleTypeId = typeId, Fee = fee, EffectiveFrom = from, ChangedByRole = "Admin",
            CreatedAt = _factory.Clock.UtcNow.AddSeconds(db.VehicleFees.Count(f => f.VehicleTypeId == typeId)),
        });
        await db.SaveChangesAsync();
    }

    /// <summary>An officer and a vehicle of the given type, pushed.</summary>
    private async Task<(Guid OfficerId, Guid VehicleId)> MastersAsync(Guid typeId)
    {
        var (officerId, vehicleId) = (NewId(), NewId());
        var results = await PushAsync(Payload(
            officers: [Officer(officerId, $"Officer {Suffix()}")],
            vehicles: [Vehicle(vehicleId, $"JH99{Suffix()}", typeId)]));
        Assert.All(results, r => Assert.Equal("accepted", r.Status));
        return (officerId, vehicleId);
    }

    private async Task<int> AuditCountAsync(params Guid[] ids)
    {
        await using var db = _postgres.CreateDbContext();
        return await db.AuditLogs.CountAsync(a => ids.Contains(a.EntityId));
    }

    private object Officer(Guid id, string name) => new { id, name, createdAt = _factory.Clock.UtcNow };

    private object Vehicle(Guid id, string regNo, Guid vehicleTypeId) => new { id, regNo, vehicleTypeId, createdAt = _factory.Clock.UtcNow };

    private object PassCreate(Guid id, Guid vehicleId, Guid officerId, Guid vehicleTypeId, long feePaise, DateTimeOffset? deviceCreatedAt = null) =>
        new { op = "create", id, vehicleId, officerId, vehicleTypeId, feePaise, deviceCreatedAt = deviceCreatedAt ?? _factory.Clock.UtcNow };

    /// <summary>Each call is a new outbox op (new opId) unless one is given; resending the same object resends the op.</summary>
    private static object PassUpdate(Guid id, Guid? vehicleId = null, Guid? vehicleTypeId = null, long? feePaise = null, Guid? opId = null, Guid? officerId = null) =>
        new { op = "update", id, opId = opId ?? NewId(), officerId, vehicleId, vehicleTypeId, feePaise };

    private static object PassVoid(Guid id, string voidReason, Guid? opId = null, Guid? officerId = null) =>
        new { op = "void", id, opId = opId ?? NewId(), officerId, voidReason };

    private static object Payload(
        object[]? officers = null, object[]? buses = null, object[]? entries = null, object[]? vehicles = null, object[]? passes = null,
        string deviceId = "device-1") =>
        new { deviceId, officers = officers ?? [], buses = buses ?? [], entries = entries ?? [], vehicles = vehicles ?? [], passes = passes ?? [] };

    private async Task<string> TokenAsync()
    {
        if (_token is not null)
            return _token;
        var response = await _client.PostAsJsonAsync("/api/auth/login",
            new { username = TestAuth.OfficerUsername, password = TestAuth.OfficerPassword, deviceId = "device-1" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return _token = (await response.Content.ReadFromJsonAsync<Tokens>(Json))!.AccessToken;
    }

    private async Task<HttpResponseMessage> PushRawAsync(object payload, HttpClient? client = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/sync/push") { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        return await (client ?? _client).SendAsync(request);
    }

    private async Task<HttpResponseMessage> PushTextRawAsync(string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/sync/push") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        return await _client.SendAsync(request);
    }

    private async Task<List<Result>> PushAsync(object payload)
    {
        var response = await PushRawAsync(payload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Response>(Json))!.Results;
    }

    private static async Task<List<JsonElement>> ResultsJsonAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("results").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private async Task<JsonElement> PullAsync()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/sync/pull?v=2");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Locks the rows in a separate transaction, starts the pushes, waits until the given number of
    /// other sessions are blocked on a lock, then releases and awaits the pushes.
    /// </summary>
    private async Task<HttpResponseMessage[]> WhileHoldingRowsAsync(
        string table, Guid[] ids, int waiters, Func<Task<HttpResponseMessage>[]> start)
    {
        await TokenAsync(); // log in first so the pushes go straight to the database

        await using var connection = new Npgsql.NpgsqlConnection(_postgres.ConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var lockRows = new Npgsql.NpgsqlCommand($"SELECT 1 FROM {table} WHERE id = ANY(@ids) FOR UPDATE", connection, tx))
        {
            lockRows.Parameters.AddWithValue("ids", ids);
            await lockRows.ExecuteNonQueryAsync();
        }

        var pushes = start();

        await using var monitor = new Npgsql.NpgsqlConnection(_postgres.ConnectionString);
        await monitor.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            await using var probe = new Npgsql.NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", monitor);
            if ((long)(await probe.ExecuteScalarAsync())! >= waiters)
                break;
            Assert.DoesNotContain(pushes, p => p.IsCompleted);
            Assert.True(DateTime.UtcNow < deadline, "pushes never blocked on the held rows");
            await Task.Delay(20);
        }

        await tx.CommitAsync();
        var responses = await Task.WhenAll(pushes);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        return responses;
    }

    /// <summary>
    /// Throws for any pass insert that carries the given id as a parameter: by default a
    /// non-Postgres exception (a server bug), or the given fault.
    /// </summary>
    private sealed class FaultOnParameter(Guid id, Func<Exception>? fault = null) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Check(DbCommand command)
        {
            if (command.CommandText.Contains("INSERT INTO vehicle_passes", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid g && g == id))
                throw fault?.Invoke() ?? new InvalidOperationException("injected fault");
        }
    }
}
