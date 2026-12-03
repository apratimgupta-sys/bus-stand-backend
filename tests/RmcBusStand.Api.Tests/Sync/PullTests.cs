using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Sync;

[Collection(PostgresCollection.Name)]
public class PullTests : IDisposable
{
    // FakeClock default: 2026-12-03 10:00Z = 15:30 IST, so "today" is 3 Dec.
    private static readonly DateOnly Today = new(2026, 12, 3);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record BusRow(Guid Id, string RegNo, int BusType, bool IsActive);
    private sealed record OfficerRow(Guid Id, string Name);
    private sealed record EntryRow(
        Guid Id, Guid BusId, Guid OfficerId, string RegNoSnapshot, int BusTypeSnapshot, string OfficerNameSnapshot,
        int Tickets, long AmountPaise, string BusinessDate, DateTimeOffset DeviceCreatedAt, bool IsVoided, string? VoidReason);
    private sealed record PullBody(
        DateTimeOffset ServerTime, string BusinessDate, List<BusRow> Buses, List<OfficerRow> Officers, List<EntryRow> Entries);
    private sealed record Tokens(string AccessToken);

    private readonly PostgresFixture _postgres;
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public PullTests(PostgresFixture postgres)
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
    public async Task Returns_today_and_yesterday_entries_only()
    {
        var (officer, bus) = await SeedMastersAsync();
        var now = _factory.Clock.UtcNow;
        var older = await SeedEntryAsync(bus, officer, Today.AddDays(-2), now.AddDays(-2));
        var yesterday = await SeedEntryAsync(bus, officer, Today.AddDays(-1), now.AddDays(-1));
        var today = await SeedEntryAsync(bus, officer, Today, now);
        var tomorrow = await SeedEntryAsync(bus, officer, Today.AddDays(1), now.AddDays(1));

        var body = await PullAsync();

        Assert.Equal("2026-12-03", body.BusinessDate);
        Assert.Equal(now, body.ServerTime);
        var mine = body.Entries.Where(e => e.BusId == bus.Id).ToList();
        Assert.Equal([today.Id, yesterday.Id], mine.Select(e => e.Id));
        Assert.DoesNotContain(body.Entries, e => e.Id == older.Id || e.Id == tomorrow.Id);
        Assert.All(body.Entries, e => Assert.Contains(e.BusinessDate, new[] { "2026-12-03", "2026-12-02" }));
        var first = mine[0];
        Assert.Equal((bus.RegNo, 2, officer.Name, officer.Id, bus.Id), (first.RegNoSnapshot, first.BusTypeSnapshot, first.OfficerNameSnapshot, first.OfficerId, first.BusId));
    }

    [Fact]
    public async Task Includes_voided_entries_flagged()
    {
        var (officer, bus) = await SeedMastersAsync();
        var voided = await SeedEntryAsync(bus, officer, Today, _factory.Clock.UtcNow, isVoided: true, voidReason: "Wrong bus");

        var body = await PullAsync();

        var row = Assert.Single(body.Entries, e => e.Id == voided.Id);
        Assert.True(row.IsVoided);
        Assert.Equal("Wrong bus", row.VoidReason);
    }

    [Fact]
    public async Task Returns_all_buses_and_only_active_officers()
    {
        var (activeOfficer, activeBus) = await SeedMastersAsync();
        var (inactiveOfficer, inactiveBus) = await SeedMastersAsync(officerActive: false, busActive: false);

        var body = await PullAsync();

        Assert.Contains(body.Buses, b => b.Id == activeBus.Id && b.IsActive);
        Assert.Contains(body.Buses, b => b.Id == inactiveBus.Id && !b.IsActive);
        Assert.Contains(body.Officers, o => o.Id == activeOfficer.Id && o.Name == activeOfficer.Name);
        Assert.DoesNotContain(body.Officers, o => o.Id == inactiveOfficer.Id);
    }

    [Fact]
    public async Task Amount_12600_00_is_sent_as_1260000_paise()
    {
        var (officer, bus) = await SeedMastersAsync();
        var big = await SeedEntryAsync(bus, officer, Today, _factory.Clock.UtcNow, amount: 12600.00m);
        var odd = await SeedEntryAsync(bus, officer, Today, _factory.Clock.UtcNow.AddMinutes(-1), amount: 0.29m);

        var body = await PullAsync();

        Assert.Equal(1_260_000L, body.Entries.Single(e => e.Id == big.Id).AmountPaise);
        Assert.Equal(29L, body.Entries.Single(e => e.Id == odd.Id).AmountPaise);
    }

    [Fact]
    public async Task Entries_carry_clock_and_edit_timestamps()
    {
        var (officer, bus) = await SeedMastersAsync();
        var created = _factory.Clock.UtcNow.AddMinutes(-30);
        var entry = await SeedEntryAsync(bus, officer, Today, created);
        await using (var db = _postgres.CreateDbContext())
        {
            var row = await db.Entries.FindAsync(entry.Id);
            row!.ClockSuspect = true;
            row.UpdatedAt = created.AddMinutes(10);
            await db.SaveChangesAsync();
        }

        var token = await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);
        var response = await GetAsync(token);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var json = doc.RootElement.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == entry.Id);

        Assert.True(json.GetProperty("clockSuspect").GetBoolean());
        Assert.Equal(created.UtcDateTime, json.GetProperty("serverReceivedAt").GetDateTimeOffset().UtcDateTime);
        Assert.Equal(created.AddMinutes(10).UtcDateTime, json.GetProperty("updatedAt").GetDateTimeOffset().UtcDateTime);
    }

    [Fact]
    public async Task Admin_token_gets_403()
    {
        var token = await LoginAsync(TestAuth.AdminUsername, TestAuth.AdminPassword);

        var response = await GetAsync(token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var anonymous = await _client.GetAsync("/api/sync/pull");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    // ---- helpers ----

    private async Task<(Officer Officer, Bus Bus)> SeedMastersAsync(bool officerActive = true, bool busActive = true)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var now = _factory.Clock.UtcNow;
        var officer = new Officer
        {
            Id = Guid.CreateVersion7(), Name = $"Pull Officer {suffix}", NameKey = Keys.NameKey($"Pull Officer {suffix}"),
            IsActive = officerActive, CreatedDeviceId = "device-1", CreatedAt = now, UpdatedAt = now,
        };
        var bus = new Bus
        {
            Id = Guid.CreateVersion7(), RegNo = $"JH09PL{suffix}", RegKey = Keys.RegKey($"JH09PL{suffix}"),
            BusType = BusType.Interstate, IsActive = busActive, CreatedDeviceId = "device-1", CreatedAt = now, UpdatedAt = now,
        };
        await using var db = _postgres.CreateDbContext();
        db.Officers.Add(officer);
        db.Buses.Add(bus);
        await db.SaveChangesAsync();
        return (officer, bus);
    }

    private async Task<Entry> SeedEntryAsync(
        Bus bus, Officer officer, DateOnly businessDate, DateTimeOffset deviceCreatedAt,
        decimal amount = 100.00m, bool isVoided = false, string? voidReason = null)
    {
        var entry = new Entry
        {
            Id = Guid.CreateVersion7(), BusId = bus.Id, OfficerId = officer.Id,
            RegNoSnapshot = bus.RegNo, BusTypeSnapshot = bus.BusType, OfficerNameSnapshot = officer.Name,
            Tickets = 10, Amount = amount, BusinessDate = businessDate, DeviceCreatedAt = deviceCreatedAt,
            ServerReceivedAt = deviceCreatedAt, DeviceId = "device-1", IsVoided = isVoided, VoidReason = voidReason,
            UpdatedAt = deviceCreatedAt,
        };
        await using var db = _postgres.CreateDbContext();
        db.Entries.Add(entry);
        await db.SaveChangesAsync();
        return entry;
    }

    private async Task<string> LoginAsync(string username, string password)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { username, password, deviceId = "device-1" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Tokens>(Json))!.AccessToken;
    }

    private async Task<HttpResponseMessage> GetAsync(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/sync/pull");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    private async Task<PullBody> PullAsync()
    {
        var token = await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);
        var response = await GetAsync(token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PullBody>(Json))!;
    }
}
