using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Sync;

/// <summary>Pull v2: vehicleTypes, feeHistory, vehicles, passes and the shift on entries.</summary>
[Collection(PostgresCollection.Name)]
public class PullV2Tests : IDisposable
{
    // FakeClock default: 2026-12-03 10:00Z = 15:30 IST, so "today" is 3 Dec.
    private static readonly DateOnly Today = new(2026, 12, 3);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Tokens(string AccessToken);

    private readonly PostgresFixture _postgres;
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public PullV2Tests(PostgresFixture postgres)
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

    [Fact]
    public async Task Vehicle_types_are_all_types_in_display_order_including_deactivated()
    {
        var inactive = new VehicleType { Id = Guid.CreateVersion7(), Name = $"Old type {Suffix()}", SortOrder = 950, IsActive = false, CreatedAt = _factory.Clock.UtcNow };
        await using (var db = _postgres.CreateDbContext())
        {
            db.VehicleTypes.Add(inactive);
            await db.SaveChangesAsync();
        }

        var types = (await PullAsync()).GetProperty("vehicleTypes").EnumerateArray().ToList();

        Assert.Equal(
            ["Bus (intrastate)", "Bus (interstate)", "Car", "Goods vehicle", "Tempo"],
            types.Take(5).Select(t => t.GetProperty("name").GetString()));
        Assert.Equal(
            $$"""{"id":"{{VehicleSeed.Car}}","name":"Car","sortOrder":3,"isActive":true}""",
            types.Single(t => t.GetProperty("id").GetGuid() == VehicleSeed.Car).GetRawText());
        Assert.Equal(
            $$"""{"id":"{{inactive.Id}}","name":"{{inactive.Name}}","sortOrder":950,"isActive":false}""",
            types.Single(t => t.GetProperty("id").GetGuid() == inactive.Id).GetRawText());
        var orders = types.Select(t => t.GetProperty("sortOrder").GetInt32()).ToList();
        Assert.Equal(orders.Order(), orders);
    }

    [Fact]
    public async Task Fee_history_holds_every_row_including_future_ones_in_paise()
    {
        // A type of its own: the seeded types' fee rows must stay exactly the seed (SchemaTests).
        var type = new VehicleType { Id = Guid.CreateVersion7(), Name = $"Fee type {Suffix()}", SortOrder = 960, IsActive = true, CreatedAt = _factory.Clock.UtcNow };
        var future = new VehicleFee
        {
            Id = Guid.CreateVersion7(), VehicleTypeId = type.Id, Fee = 25.50m, EffectiveFrom = Today.AddDays(30),
            ChangedByRole = "Officer", OfficerNameSnapshot = "Fee Officer", Reason = "Revision", CreatedAt = _factory.Clock.UtcNow,
        };
        await using (var db = _postgres.CreateDbContext())
        {
            db.VehicleTypes.Add(type);
            db.VehicleFees.Add(future);
            await db.SaveChangesAsync();
        }

        var history = (await PullAsync()).GetProperty("feeHistory").EnumerateArray().ToList();

        await using var check = _postgres.CreateDbContext();
        Assert.Equal(check.VehicleFees.Count(), history.Count);
        Assert.Equal(
            $$"""{"id":"{{future.Id}}","vehicleTypeId":"{{type.Id}}","feePaise":2550,"effectiveFrom":"2027-01-02","changedByRole":"Officer","officerName":"Fee Officer","reason":"Revision","createdAt":"2026-12-03T10:00:00+00:00"}""",
            history.Single(f => f.GetProperty("id").GetGuid() == future.Id).GetRawText());
        var seededTempo = history.Single(f => f.GetProperty("id").GetGuid() == VehicleSeed.Types[4].FeeId);
        Assert.Equal((2_000L, "2000-01-01"), (seededTempo.GetProperty("feePaise").GetInt64(), seededTempo.GetProperty("effectiveFrom").GetString()));
    }

    [Fact]
    public async Task Vehicles_are_the_active_ones_only()
    {
        var now = _factory.Clock.UtcNow;
        var active = new Vehicle { Id = Guid.CreateVersion7(), RegNo = $"JH20PA{Suffix()}", VehicleTypeId = VehicleSeed.Car, IsActive = true, CreatedAt = now, UpdatedAt = now };
        var inactive = new Vehicle { Id = Guid.CreateVersion7(), RegNo = $"JH20PI{Suffix()}", VehicleTypeId = VehicleSeed.Tempo, IsActive = false, CreatedAt = now, UpdatedAt = now };
        active.RegKey = Keys.RegKey(active.RegNo);
        inactive.RegKey = Keys.RegKey(inactive.RegNo);
        await using (var db = _postgres.CreateDbContext())
        {
            db.Vehicles.AddRange(active, inactive);
            await db.SaveChangesAsync();
        }

        var vehicles = (await PullAsync()).GetProperty("vehicles").EnumerateArray().ToList();

        Assert.Equal(
            $$"""{"id":"{{active.Id}}","regNo":"{{active.RegNo}}","vehicleTypeId":"{{VehicleSeed.Car}}","isActive":true}""",
            vehicles.Single(v => v.GetProperty("id").GetGuid() == active.Id).GetRawText());
        Assert.DoesNotContain(vehicles, v => v.GetProperty("id").GetGuid() == inactive.Id);
        Assert.All(vehicles, v => Assert.True(v.GetProperty("isActive").GetBoolean()));
    }

    [Fact]
    public async Task Passes_are_today_and_yesterday_voided_included_with_every_field()
    {
        var (officer, vehicle) = await SeedMastersAsync();
        var now = _factory.Clock.UtcNow;
        var older = await SeedPassAsync(officer, vehicle, Today.AddDays(-2), now.AddDays(-2));
        var yesterday = await SeedPassAsync(officer, vehicle, Today.AddDays(-1), now.AddDays(-1), shift: Shift.Morning);
        var today = await SeedPassAsync(officer, vehicle, Today, now, fee: 45.50m, feeDiffers: true, isVoided: true, voidReason: "Wrong vehicle");
        var tomorrow = await SeedPassAsync(officer, vehicle, Today.AddDays(1), now.AddDays(1));

        var passes = (await PullAsync()).GetProperty("passes").EnumerateArray().ToList();

        var mine = passes.Where(p => p.GetProperty("vehicleId").ValueKind == JsonValueKind.String && p.GetProperty("vehicleId").GetGuid() == vehicle.Id).ToList();
        Assert.Equal([today.Id, yesterday.Id], mine.Select(p => p.GetProperty("id").GetGuid()));
        Assert.DoesNotContain(passes, p => p.GetProperty("id").GetGuid() == older.Id || p.GetProperty("id").GetGuid() == tomorrow.Id);
        Assert.Equal(
            $$"""{"id":"{{today.Id}}","vehicleId":"{{vehicle.Id}}","regNoSnapshot":"{{vehicle.RegNo}}","vehicleTypeId":"{{VehicleSeed.Car}}","vehicleTypeNameSnapshot":"Car","feePaise":4550,"feeDiffers":true,"officerId":"{{officer.Id}}","officerNameSnapshot":"{{officer.Name}}","businessDate":"2026-12-03","shift":"evening","deviceCreatedAt":"2026-12-03T10:00:00+00:00","isVoided":true,"voidReason":"Wrong vehicle","updatedAt":"2026-12-03T10:00:00+00:00"}""",
            mine[0].GetRawText());
        Assert.Equal(("morning", "2026-12-02", false, 5_000L),
            (mine[1].GetProperty("shift").GetString(), mine[1].GetProperty("businessDate").GetString(),
                mine[1].GetProperty("feeDiffers").GetBoolean(), mine[1].GetProperty("feePaise").GetInt64()));
    }

    [Fact]
    public async Task Pass_without_a_vehicle_is_pulled_with_null_vehicle_and_registration()
    {
        var (officer, _) = await SeedMastersAsync();
        var now = _factory.Clock.UtcNow;
        var pass = new VehiclePass
        {
            Id = Guid.CreateVersion7(), VehicleId = null, RegNoSnapshot = null, VehicleTypeId = VehicleSeed.Car,
            VehicleTypeNameSnapshot = "Car", Fee = 50m, OfficerId = officer.Id, OfficerNameSnapshot = officer.Name,
            BusinessDate = Today, Shift = Shift.Evening, DeviceCreatedAt = now, ServerReceivedAt = now, DeviceId = "device-1", UpdatedAt = now,
        };
        await using (var db = _postgres.CreateDbContext())
        {
            db.VehiclePasses.Add(pass);
            await db.SaveChangesAsync();
        }

        var row = (await PullAsync()).GetProperty("passes").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == pass.Id);

        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null),
            (row.GetProperty("vehicleId").ValueKind, row.GetProperty("regNoSnapshot").ValueKind));
    }

    [Fact]
    public async Task Entries_carry_their_shift()
    {
        var (officer, _) = await SeedMastersAsync();
        var now = _factory.Clock.UtcNow;
        var bus = new Bus
        {
            Id = Guid.CreateVersion7(), RegNo = $"JH21PB{Suffix()}", BusType = BusType.Intrastate, IsActive = true,
            CreatedDeviceId = "device-1", CreatedAt = now, UpdatedAt = now,
        };
        bus.RegKey = Keys.RegKey(bus.RegNo);
        Entry Make(Shift shift) => new()
        {
            Id = Guid.CreateVersion7(), BusId = bus.Id, OfficerId = officer.Id, RegNoSnapshot = bus.RegNo, BusTypeSnapshot = bus.BusType,
            OfficerNameSnapshot = officer.Name, Tickets = 1, Amount = 10m, BusinessDate = Today, Shift = shift,
            DeviceCreatedAt = now, ServerReceivedAt = now, DeviceId = "device-1", UpdatedAt = now,
        };
        var (morning, evening) = (Make(Shift.Morning), Make(Shift.Evening));
        await using (var db = _postgres.CreateDbContext())
        {
            db.Buses.Add(bus);
            db.Entries.AddRange(morning, evening);
            await db.SaveChangesAsync();
        }

        var entries = (await PullAsync()).GetProperty("entries").EnumerateArray().ToList();

        Assert.Equal("morning", entries.Single(e => e.GetProperty("id").GetGuid() == morning.Id).GetProperty("shift").GetString());
        Assert.Equal("evening", entries.Single(e => e.GetProperty("id").GetGuid() == evening.Id).GetProperty("shift").GetString());
    }

    // ---- helpers ----

    private static string Suffix() => Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private async Task<(Officer Officer, Vehicle Vehicle)> SeedMastersAsync()
    {
        var suffix = Suffix();
        var now = _factory.Clock.UtcNow;
        var officer = new Officer
        {
            Id = Guid.CreateVersion7(), Name = $"Pull V2 Officer {suffix}", NameKey = Keys.NameKey($"Pull V2 Officer {suffix}"),
            IsActive = true, CreatedDeviceId = "device-1", CreatedAt = now, UpdatedAt = now,
        };
        var vehicle = new Vehicle
        {
            Id = Guid.CreateVersion7(), RegNo = $"JH22PV{suffix}", RegKey = Keys.RegKey($"JH22PV{suffix}"),
            VehicleTypeId = VehicleSeed.Car, IsActive = true, CreatedAt = now, UpdatedAt = now,
        };
        await using var db = _postgres.CreateDbContext();
        db.Officers.Add(officer);
        db.Vehicles.Add(vehicle);
        await db.SaveChangesAsync();
        return (officer, vehicle);
    }

    private async Task<VehiclePass> SeedPassAsync(
        Officer officer, Vehicle vehicle, DateOnly businessDate, DateTimeOffset deviceCreatedAt, decimal fee = 50m,
        bool feeDiffers = false, Shift shift = Shift.Evening, bool isVoided = false, string? voidReason = null)
    {
        var pass = new VehiclePass
        {
            Id = Guid.CreateVersion7(), VehicleId = vehicle.Id, RegNoSnapshot = vehicle.RegNo, VehicleTypeId = VehicleSeed.Car,
            VehicleTypeNameSnapshot = "Car", Fee = fee, FeeDiffers = feeDiffers, OfficerId = officer.Id, OfficerNameSnapshot = officer.Name,
            BusinessDate = businessDate, Shift = shift, DeviceCreatedAt = deviceCreatedAt, ServerReceivedAt = deviceCreatedAt,
            DeviceId = "device-1", IsVoided = isVoided, VoidReason = voidReason, UpdatedAt = deviceCreatedAt,
        };
        await using var db = _postgres.CreateDbContext();
        db.VehiclePasses.Add(pass);
        await db.SaveChangesAsync();
        return pass;
    }

    private async Task<JsonElement> PullAsync()
    {
        var login = await _client.PostAsJsonAsync("/api/auth/login",
            new { username = TestAuth.OfficerUsername, password = TestAuth.OfficerPassword, deviceId = "device-1" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = (await login.Content.ReadFromJsonAsync<Tokens>(Json))!.AccessToken;
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/sync/pull?v=2");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }
}
