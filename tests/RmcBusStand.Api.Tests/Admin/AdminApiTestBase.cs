using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Admin;

/// <summary>Shared setup for the admin pass / shift / deposit API tests (own factory, own clients, seeded rows).</summary>
public abstract class AdminApiTestBase : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static int _dayCounter;

    protected readonly PostgresFixture Postgres;
    protected readonly ApiFactory Factory;
    protected readonly HttpClient Client;
    private string? _adminToken, _officerToken;

    protected AdminApiTestBase(PostgresFixture postgres, bool ticketEntries = true)
    {
        Postgres = postgres;
        Factory = new ApiFactory(postgres.ConnectionString, ticketEntries);
        Client = Factory.CreateClient();
        // Test days are in 2050+; deposits for future dates are refused, so "today" is later.
        Factory.Clock.UtcNow = new DateTimeOffset(2060, 1, 1, 10, 0, 0, TimeSpan.Zero);
    }

    public void Dispose()
    {
        Client.Dispose();
        Factory.Dispose();
    }

    protected static string Suffix() => Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    /// <summary>A random state-format plate whose serial 123 is padded: (BRddSSS123, BRddSSS0123).</summary>
    protected static (string Unpadded, string Padded) PlatePair()
    {
        var bytes = Guid.NewGuid().ToByteArray();
        var prefix = $"BR{10 + bytes[0] % 90}{(char)('A' + bytes[1] % 26)}{(char)('A' + bytes[2] % 26)}{(char)('A' + bytes[3] % 26)}";
        return ($"{prefix}123", $"{prefix}0123");
    }

    /// <summary>A business date no other test class uses (offset from the other classes' days).</summary>
    protected static DateOnly NewDay() => new DateOnly(2050, 1, 1).AddDays(Interlocked.Increment(ref _dayCounter) * 2);

    /// <summary>An instant on <paramref name="day"/> at the given IST hour.</summary>
    protected static DateTimeOffset AtIst(DateOnly day, int hour, int minute = 0) =>
        new DateTimeOffset(day.ToDateTime(new TimeOnly(hour, minute)), new TimeSpan(5, 30, 0)).ToUniversalTime();

    protected async Task<Guid> SeedOfficerAsync()
    {
        var suffix = Suffix();
        var now = Factory.Clock.UtcNow;
        var officer = new Officer
        {
            Id = Guid.CreateVersion7(), Name = $"Officer {suffix}", NameKey = Keys.NameKey($"Officer {suffix}"),
            IsActive = true, CreatedDeviceId = "d", CreatedAt = now, UpdatedAt = now,
        };
        await using var db = Postgres.CreateDbContext();
        db.Officers.Add(officer);
        await db.SaveChangesAsync();
        return officer.Id;
    }

    protected async Task<(Guid Id, string RegNo)> SeedVehicleAsync(Guid? typeId = null, string? regNo = null, bool active = true)
    {
        var reg = regNo ?? $"JH01V{Suffix()}";
        var now = Factory.Clock.UtcNow;
        var vehicle = new Vehicle
        {
            Id = Guid.CreateVersion7(), RegNo = reg, RegKey = Keys.RegKey(reg), VehicleTypeId = typeId ?? VehicleSeed.Car,
            IsActive = active, CreatedAt = now, UpdatedAt = now,
        };
        await using var db = Postgres.CreateDbContext();
        db.Vehicles.Add(vehicle);
        await db.SaveChangesAsync();
        return (vehicle.Id, reg);
    }

    /// <summary>A pass; with no vehicle (no registration) <paramref name="typeId"/> is required.</summary>
    protected async Task<Guid> SeedPassAsync(Guid? vehicleId, Guid officerId, DateOnly day, long feePaise,
        Shift shift = Shift.Morning, bool voided = false, bool feeDiffers = false, Guid? typeId = null, DateTimeOffset? at = null,
        DateTimeOffset? serverAt = null, bool clockSuspect = false)
    {
        await using var db = Postgres.CreateDbContext();
        var vehicle = vehicleId is null ? null : await db.Vehicles.AsNoTracking().SingleAsync(v => v.Id == vehicleId);
        var officer = await db.Officers.AsNoTracking().SingleAsync(o => o.Id == officerId);
        var type = await db.VehicleTypes.AsNoTracking().SingleAsync(t => t.Id == (typeId ?? vehicle!.VehicleTypeId));
        var when = at ?? AtIst(day, shift == Shift.Morning ? 9 : 15);
        var pass = new VehiclePass
        {
            Id = Guid.CreateVersion7(), VehicleId = vehicle?.Id, RegNoSnapshot = vehicle?.RegNo,
            VehicleTypeId = type.Id, VehicleTypeNameSnapshot = type.Name, Fee = feePaise / 100m, FeeDiffers = feeDiffers,
            OfficerId = officer.Id, OfficerNameSnapshot = officer.Name, BusinessDate = day, Shift = shift,
            DeviceCreatedAt = when, ServerReceivedAt = serverAt ?? when, DeviceId = "d", ClockSuspect = clockSuspect,
            IsVoided = voided, VoidReason = voided ? "seed" : null, UpdatedAt = when,
        };
        db.VehiclePasses.Add(pass);
        await db.SaveChangesAsync();
        return pass.Id;
    }

    protected async Task<Guid> SeedEntryAsync(DateOnly day, long amountPaise, Shift shift = Shift.Morning, bool voided = false)
    {
        var suffix = Suffix();
        var now = Factory.Clock.UtcNow;
        var officerId = await SeedOfficerAsync();
        var bus = new Bus
        {
            Id = Guid.CreateVersion7(), RegNo = $"JH01 BB-{suffix}", RegKey = Keys.RegKey($"JH01BB{suffix}"),
            BusType = BusType.Interstate, IsActive = true, CreatedDeviceId = "d", CreatedAt = now, UpdatedAt = now,
        };
        var when = AtIst(day, shift == Shift.Morning ? 9 : 15);
        await using var db = Postgres.CreateDbContext();
        var officer = await db.Officers.AsNoTracking().SingleAsync(o => o.Id == officerId);
        db.Buses.Add(bus);
        var entry = new Entry
        {
            Id = Guid.CreateVersion7(), BusId = bus.Id, OfficerId = officerId, RegNoSnapshot = bus.RegNo,
            BusTypeSnapshot = bus.BusType, OfficerNameSnapshot = officer.Name, Tickets = 1, Amount = amountPaise / 100m,
            BusinessDate = day, Shift = shift, DeviceCreatedAt = when, ServerReceivedAt = when, DeviceId = "d",
            IsVoided = voided, VoidReason = voided ? "seed" : null, UpdatedAt = when,
        };
        db.Entries.Add(entry);
        await db.SaveChangesAsync();
        return entry.Id;
    }

    protected async Task<HttpResponseMessage> AdminSendAsync(HttpMethod method, string url, object? body = null) =>
        await SendAsync(await TokenAsync(admin: true), method, url, body);

    protected Task<HttpResponseMessage> AdminGetAsync(string url) => AdminSendAsync(HttpMethod.Get, url);

    protected async Task<HttpResponseMessage> OfficerSendAsync(HttpMethod method, string url, object? body = null) =>
        await SendAsync(await TokenAsync(admin: false), method, url, body);

    private async Task<string> TokenAsync(bool admin)
    {
        if (admin ? _adminToken is null : _officerToken is null)
        {
            var (user, pw) = admin ? (TestAuth.AdminUsername, TestAuth.AdminPassword) : (TestAuth.OfficerUsername, TestAuth.OfficerPassword);
            var response = await Client.PostAsJsonAsync("/api/auth/login", new { username = user, password = pw, deviceId = "admin-api-tests" });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var token = doc.RootElement.GetProperty("accessToken").GetString()!;
            if (admin) _adminToken = token; else _officerToken = token;
        }
        return admin ? _adminToken! : _officerToken!;
    }

    private async Task<HttpResponseMessage> SendAsync(string token, HttpMethod method, string url, object? body)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await Client.SendAsync(request);
    }

    protected static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    protected static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        var body = await BodyAsync(response);
        return body.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    protected async Task<List<AuditLog>> AuditRowsAsync(Guid entityId)
    {
        await using var db = Postgres.CreateDbContext();
        return await db.AuditLogs.AsNoTracking().Where(a => a.EntityId == entityId).OrderBy(a => a.Id).ToListAsync();
    }

    protected async Task<DateTimeOffset> PassUpdatedAtAsync(Guid id)
    {
        await using var db = Postgres.CreateDbContext();
        return (await db.VehiclePasses.AsNoTracking().SingleAsync(p => p.Id == id)).UpdatedAt;
    }
}
