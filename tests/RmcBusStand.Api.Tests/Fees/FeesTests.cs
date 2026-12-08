using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Fees;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Fees;

[Collection(PostgresCollection.Name)]
public class FeesTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Guid CarType = VehicleSeed.Car;
    private static int _counter;

    private readonly PostgresFixture _postgres;
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;
    private string? _adminToken, _officerToken;

    public FeesTests(PostgresFixture postgres)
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

    // FakeClock: 2026-12-03 10:00 UTC = 15:30 IST, so today (IST) is 2026-12-03.
    private static readonly DateOnly Today = new(2026, 12, 3);

    // ---- auth ----

    [Fact]
    public async Task Anonymous_gets_401_on_every_route()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/fees")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("/api/fees/changes", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("/api/vehicle-types", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PutAsJsonAsync($"/api/vehicle-types/{Guid.NewGuid()}/active", new { isActive = false })).StatusCode);
    }

    // ---- GET /api/fees ----

    [Fact]
    public async Task Get_returns_seeded_types_and_history_for_both_roles()
    {
        foreach (var role in new[] { "admin", "officer" })
        {
            var response = await SendAsync(role, HttpMethod.Get, "/api/fees");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var types = doc.RootElement.GetProperty("types").EnumerateArray().ToList();
            var car = types.Single(t => t.GetProperty("id").GetGuid() == CarType);
            Assert.Equal("Car", car.GetProperty("name").GetString());
            Assert.True(car.GetProperty("isActive").GetBoolean());
            Assert.True(car.TryGetProperty("sortOrder", out _));
            var seeded = doc.RootElement.GetProperty("history").EnumerateArray()
                .Single(h => h.GetProperty("vehicleTypeId").GetGuid() == CarType && h.GetProperty("effectiveFrom").GetString() == "2000-01-01");
            Assert.Equal(5_000, seeded.GetProperty("feePaise").GetInt64());
        }
    }

    [Fact]
    public async Task History_is_newest_first_and_carries_attribution()
    {
        var type = await CreateTypeAsync();
        _factory.Clock.UtcNow = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var first = await ChangeAsync("admin", new { vehicleTypeId = type, feePaise = 6000, effectiveFrom = "2026-12-10", reason = "first" });
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMinutes(5);
        var second = await ChangeAsync("admin", new { vehicleTypeId = type, feePaise = 7000, effectiveFrom = "2026-12-05" });

        var rows = (await HistoryOfAsync(type));
        Assert.Equal(3, rows.Count); // initial + 2 changes
        Assert.Equal(second, rows[0].GetProperty("id").GetGuid()); // by createdAt, not effectiveFrom
        Assert.Equal(first, rows[1].GetProperty("id").GetGuid());
        Assert.Equal("first", rows[1].GetProperty("reason").GetString());
        Assert.Equal("Admin", rows[0].GetProperty("changedByRole").GetString());
    }

    // ---- POST /api/fees/changes ----

    [Fact]
    public async Task Admin_change_returns_201_row_without_officer_and_writes_audit()
    {
        var type = await CreateTypeAsync();
        var response = await SendAsync("admin", HttpMethod.Post, "/api/fees/changes",
            new { vehicleTypeId = type, feePaise = 12_345, effectiveFrom = "2026-12-03", reason = "Revised" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var row = doc.RootElement;
        Assert.Equal(type, row.GetProperty("vehicleTypeId").GetGuid());
        Assert.Equal(12_345, row.GetProperty("feePaise").GetInt64());
        Assert.Equal("2026-12-03", row.GetProperty("effectiveFrom").GetString());
        Assert.Equal("Admin", row.GetProperty("changedByRole").GetString());
        Assert.Equal("Revised", row.GetProperty("reason").GetString());
        Assert.True(row.GetProperty("officerName").ValueKind is JsonValueKind.Null);

        await using var db = _postgres.CreateDbContext();
        var stored = db.VehicleFees.Single(f => f.Id == row.GetProperty("id").GetGuid());
        Assert.Equal(123.45m, stored.Fee);
        Assert.NotNull(stored.ChangedByUserId);
        Assert.Null(stored.OfficerId);
        var audit = db.AuditLogs.Where(a => a.Entity == "VehicleFee" && a.EntityId == stored.Id).ToList();
        Assert.Single(audit);
        Assert.Equal("Admin", audit[0].ActorRole);
    }

    [Fact]
    public async Task Admin_change_with_officer_id_stores_the_officer_snapshot()
    {
        var type = await CreateTypeAsync();
        var (officerId, name) = await SeedOfficerAsync();
        var id = await ChangeAsync("admin", new { vehicleTypeId = type, feePaise = 100, effectiveFrom = "2026-12-04", officerId });
        await using var db = _postgres.CreateDbContext();
        var stored = db.VehicleFees.Single(f => f.Id == id);
        Assert.Equal((officerId, name), (stored.OfficerId, stored.OfficerNameSnapshot));
    }

    [Fact]
    public async Task Officer_change_requires_an_active_officer_and_stores_attribution()
    {
        var type = await CreateTypeAsync();
        var (officerId, name) = await SeedOfficerAsync();
        var (inactiveId, _) = await SeedOfficerAsync(active: false);

        foreach (var officer in new object?[] { null, Guid.NewGuid(), inactiveId })
        {
            var bad = await SendAsync("officer", HttpMethod.Post, "/api/fees/changes",
                new { vehicleTypeId = type, feePaise = 100, effectiveFrom = "2026-12-04", officerId = officer });
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Equal("VALIDATION", await CodeAsync(bad));
        }

        var response = await SendAsync("officer", HttpMethod.Post, "/api/fees/changes",
            new { vehicleTypeId = type, feePaise = 100, effectiveFrom = "2026-12-04", officerId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Officer", doc.RootElement.GetProperty("changedByRole").GetString());
        Assert.Equal(name, doc.RootElement.GetProperty("officerName").GetString());

        await using var db = _postgres.CreateDbContext();
        var stored = db.VehicleFees.Single(f => f.Id == doc.RootElement.GetProperty("id").GetGuid());
        Assert.Equal(officerId, stored.OfficerId);
        Assert.NotNull(stored.ChangedByUserId);
        var audit = db.AuditLogs.Single(a => a.Entity == "VehicleFee" && a.EntityId == stored.Id);
        Assert.Equal(("Officer", name), (audit.ActorRole, audit.OfficerName));
    }

    [Fact]
    public async Task Past_effective_date_is_refused_but_today_and_future_are_accepted()
    {
        var type = await CreateTypeAsync();
        var past = await SendAsync("admin", HttpMethod.Post, "/api/fees/changes",
            new { vehicleTypeId = type, feePaise = 100, effectiveFrom = "2026-12-02" });
        Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(past));

        // Today is measured in IST: 2026-12-03 19:00 UTC is already 2026-12-04 IST.
        _factory.Clock.UtcNow = new DateTimeOffset(2026, 12, 3, 19, 0, 0, TimeSpan.Zero);
        _adminToken = null; // tokens are issued against the fake clock
        var yesterdayIst = await SendAsync("admin", HttpMethod.Post, "/api/fees/changes",
            new { vehicleTypeId = type, feePaise = 100, effectiveFrom = "2026-12-03" });
        Assert.Equal("VALIDATION", await CodeAsync(yesterdayIst));
        Assert.Equal(HttpStatusCode.Created, (await SendAsync("admin", HttpMethod.Post, "/api/fees/changes",
            new { vehicleTypeId = type, feePaise = 100, effectiveFrom = "2026-12-04" })).StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10_000_000_001)]
    public async Task Fee_out_of_range_is_refused(long feePaise)
    {
        var type = await CreateTypeAsync();
        var response = await SendAsync("admin", HttpMethod.Post, "/api/fees/changes",
            new { vehicleTypeId = type, feePaise, effectiveFrom = "2026-12-05" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(response));
    }

    [Fact]
    public async Task Fee_at_the_upper_bound_is_accepted()
    {
        var type = await CreateTypeAsync();
        Assert.Equal(HttpStatusCode.Created, (await SendAsync("admin", HttpMethod.Post, "/api/fees/changes",
            new { vehicleTypeId = type, feePaise = 10_000_000_000, effectiveFrom = "2026-12-05" })).StatusCode);
    }

    [Fact]
    public async Task Bad_or_missing_date_is_refused()
    {
        var type = await CreateTypeAsync();
        foreach (var date in new object?[] { null, "nope", "2026-13-40" })
        {
            var response = await SendAsync("admin", HttpMethod.Post, "/api/fees/changes",
                new { vehicleTypeId = type, feePaise = 100, effectiveFrom = date });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("VALIDATION", await CodeAsync(response));
        }
    }

    [Fact]
    public async Task Unknown_type_is_404_and_inactive_type_is_400()
    {
        var unknown = await SendAsync("admin", HttpMethod.Post, "/api/fees/changes",
            new { vehicleTypeId = Guid.NewGuid(), feePaise = 100, effectiveFrom = "2026-12-05" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("NOT_FOUND", await CodeAsync(unknown));

        var type = await CreateTypeAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("admin", HttpMethod.Put, $"/api/vehicle-types/{type}/active", new { isActive = false })).StatusCode);
        var inactive = await SendAsync("admin", HttpMethod.Post, "/api/fees/changes",
            new { vehicleTypeId = type, feePaise = 100, effectiveFrom = "2026-12-05" });
        Assert.Equal(HttpStatusCode.BadRequest, inactive.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(inactive));
    }

    [Fact]
    public async Task Reason_longer_than_the_limit_is_refused()
    {
        var type = await CreateTypeAsync();
        var response = await SendAsync("admin", HttpMethod.Post, "/api/fees/changes",
            new { vehicleTypeId = type, feePaise = 100, effectiveFrom = "2026-12-05", reason = new string('x', Limits.Reason + 1) });
        Assert.Equal("VALIDATION", await CodeAsync(response));
    }

    // ---- FeeService.FeeFor ----

    [Fact]
    public async Task FeeFor_picks_the_latest_effective_row_and_ignores_future_changes()
    {
        var type = await CreateTypeAsync(feePaise: 2_000); // effective today
        await ChangeAsync("admin", new { vehicleTypeId = type, feePaise = 3_000, effectiveFrom = "2026-12-10" });

        Assert.Null(await FeeForAsync(type, Today.AddDays(-1)));
        Assert.Equal(2_000, (await FeeForAsync(type, Today))!.Value);
        Assert.Equal(2_000, (await FeeForAsync(type, new DateOnly(2026, 12, 9)))!.Value);
        Assert.Equal(3_000, (await FeeForAsync(type, new DateOnly(2026, 12, 10)))!.Value);
        Assert.Equal(3_000, (await FeeForAsync(type, new DateOnly(2027, 1, 1)))!.Value);
        Assert.Null(await FeeForAsync(Guid.NewGuid(), Today));
    }

    [Fact]
    public async Task FeeFor_seeded_types_cover_old_dates()
    {
        Assert.Equal(15_000, (await FeeForAsync(VehicleSeed.BusIntrastate, new DateOnly(2026, 1, 1)))!.Value);
        Assert.Equal(2_000, (await FeeForAsync(VehicleSeed.Tempo, new DateOnly(2000, 1, 1)))!.Value);
    }

    [Fact]
    public async Task FeeFor_tie_on_effective_from_is_won_by_the_latest_created_row()
    {
        var type = await CreateTypeAsync(feePaise: 1_000);
        var date = new DateOnly(2026, 12, 20);
        var t0 = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        // Insert the later row first so insertion order cannot explain the result.
        await SeedFeeAsync(type, 9_000, date, t0.AddMinutes(10));
        await SeedFeeAsync(type, 8_000, date, t0);
        Assert.Equal(9_000, (await FeeForAsync(type, date))!.Value);
    }

    [Fact]
    public async Task Second_api_change_for_the_same_date_wins_even_within_the_same_instant()
    {
        var type = await CreateTypeAsync();
        await ChangeAsync("admin", new { vehicleTypeId = type, feePaise = 4_000, effectiveFrom = "2026-12-15" });
        await ChangeAsync("admin", new { vehicleTypeId = type, feePaise = 4_500, effectiveFrom = "2026-12-15" }); // same fake instant
        Assert.Equal(4_500, (await FeeForAsync(type, new DateOnly(2026, 12, 15)))!.Value);

        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMinutes(1);
        await ChangeAsync("admin", new { vehicleTypeId = type, feePaise = 5_000, effectiveFrom = "2026-12-15" });
        Assert.Equal(5_000, (await FeeForAsync(type, new DateOnly(2026, 12, 15)))!.Value);
    }

    // ---- POST /api/vehicle-types ----

    [Fact]
    public async Task Create_type_adds_type_with_next_sort_order_and_first_fee_today()
    {
        var name = $"Mini bus {Next()}";
        var response = await SendAsync("admin", HttpMethod.Post, "/api/vehicle-types", new { name = $"  {name}  ", feePaise = 8_000 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        var id = root.GetProperty("id").GetGuid();
        Assert.Equal(name, root.GetProperty("name").GetString());
        Assert.True(root.GetProperty("isActive").GetBoolean());
        Assert.Equal("2026-12-03", root.GetProperty("fee").GetProperty("effectiveFrom").GetString());
        Assert.Equal(8_000, root.GetProperty("fee").GetProperty("feePaise").GetInt64());

        await using var db = _postgres.CreateDbContext();
        var max = db.VehicleTypes.Where(t => t.Id != id).Max(t => t.SortOrder);
        Assert.True(root.GetProperty("sortOrder").GetInt32() > max);
        Assert.Equal(8_000, (await FeeForAsync(id, Today))!.Value);
        Assert.Single(db.AuditLogs.Where(a => a.Entity == "VehicleType" && a.EntityId == id));
        Assert.Single(db.VehicleFees.Where(f => f.VehicleTypeId == id));
    }

    [Fact]
    public async Task Create_type_name_is_unique_ignoring_case_and_validated()
    {
        var name = $"Truck {Next()}";
        Assert.Equal(HttpStatusCode.Created, (await SendAsync("admin", HttpMethod.Post, "/api/vehicle-types", new { name, feePaise = 100 })).StatusCode);

        var dup = await SendAsync("admin", HttpMethod.Post, "/api/vehicle-types", new { name = name.ToUpperInvariant(), feePaise = 100 });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        Assert.Equal("CONFLICT", await CodeAsync(dup));
        Assert.Equal("CONFLICT", await CodeAsync(await SendAsync("admin", HttpMethod.Post, "/api/vehicle-types", new { name = "car", feePaise = 100 })));

        foreach (var bad in new object[]
        {
            new { name = "  ", feePaise = 100 },
            new { name = new string('a', 61), feePaise = 100 },
            new { name = $"Ok {Next()}", feePaise = 0 },
            new { name = $"Ok {Next()}", feePaise = 10_000_000_001 },
        })
        {
            var response = await SendAsync("admin", HttpMethod.Post, "/api/vehicle-types", bad);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("VALIDATION", await CodeAsync(response));
        }
    }

    [Fact]
    public async Task Officer_create_type_requires_officer_id_and_attributes_the_fee()
    {
        var (officerId, name) = await SeedOfficerAsync();
        var missing = await SendAsync("officer", HttpMethod.Post, "/api/vehicle-types", new { name = $"E-rickshaw {Next()}", feePaise = 100 });
        Assert.Equal("VALIDATION", await CodeAsync(missing));

        var response = await SendAsync("officer", HttpMethod.Post, "/api/vehicle-types", new { name = $"E-rickshaw {Next()}", feePaise = 100, officerId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(name, doc.RootElement.GetProperty("fee").GetProperty("officerName").GetString());
        Assert.Equal("Officer", doc.RootElement.GetProperty("fee").GetProperty("changedByRole").GetString());
    }

    // ---- PUT /api/vehicle-types/{id}/active ----

    [Fact]
    public async Task Set_active_toggles_and_audits_for_both_roles_and_keeps_history()
    {
        var type = await CreateTypeAsync();
        var (officerId, _) = await SeedOfficerAsync();
        var off = await SendAsync("officer", HttpMethod.Put, $"/api/vehicle-types/{type}/active", new { isActive = false, officerId });
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        using (var doc = JsonDocument.Parse(await off.Content.ReadAsStringAsync()))
            Assert.False(doc.RootElement.GetProperty("isActive").GetBoolean());

        var on = await SendAsync("admin", HttpMethod.Put, $"/api/vehicle-types/{type}/active", new { isActive = true });
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);

        await using var db = _postgres.CreateDbContext();
        Assert.True(db.VehicleTypes.Single(t => t.Id == type).IsActive);
        Assert.Equal(3, db.AuditLogs.Count(a => a.Entity == "VehicleType" && a.EntityId == type)); // create + 2 toggles
        Assert.Single(db.VehicleFees.Where(f => f.VehicleTypeId == type));
    }

    [Fact]
    public async Task Officer_set_active_requires_an_active_officer_and_audits_name_and_user()
    {
        var type = await CreateTypeAsync();
        var (officerId, name) = await SeedOfficerAsync();
        var (inactiveId, _) = await SeedOfficerAsync(active: false);
        foreach (var officer in new object?[] { null, Guid.NewGuid(), inactiveId })
        {
            var bad = await SendAsync("officer", HttpMethod.Put, $"/api/vehicle-types/{type}/active", new { isActive = false, officerId = officer });
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Equal("VALIDATION", await CodeAsync(bad));
        }
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync("officer", HttpMethod.Put, $"/api/vehicle-types/{type}/active", new { isActive = false, officerId })).StatusCode);

        await using var db = _postgres.CreateDbContext();
        Assert.True(!db.VehicleTypes.Single(t => t.Id == type).IsActive);
        var audit = db.AuditLogs.Single(a => a.Entity == "VehicleType" && a.EntityId == type && a.Action == "SetActive");
        Assert.Equal(("Officer", name), (audit.ActorRole, audit.OfficerName));
        using var values = JsonDocument.Parse(audit.NewValues);
        Assert.Equal(officerId, values.RootElement.GetProperty("officerId").GetGuid());
        Assert.NotEqual(Guid.Empty, values.RootElement.GetProperty("changedByUserId").GetGuid());
    }

    [Fact]
    public async Task Admin_set_active_may_omit_officer_but_a_given_one_is_checked()
    {
        var type = await CreateTypeAsync();
        var bad = await SendAsync("admin", HttpMethod.Put, $"/api/vehicle-types/{type}/active", new { isActive = false, officerId = Guid.NewGuid() });
        Assert.Equal("VALIDATION", await CodeAsync(bad));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("admin", HttpMethod.Put, $"/api/vehicle-types/{type}/active", new { isActive = false })).StatusCode);
    }

    [Fact]
    public async Task Audit_rows_for_fee_changes_keep_the_callers_user_id()
    {
        var type = await CreateTypeAsync();
        var id = await ChangeAsync("admin", new { vehicleTypeId = type, feePaise = 100, effectiveFrom = "2026-12-04" });
        await using var db = _postgres.CreateDbContext();
        var stored = db.VehicleFees.Single(f => f.Id == id);
        var audit = db.AuditLogs.Single(a => a.Entity == "VehicleFee" && a.EntityId == id);
        using var values = JsonDocument.Parse(audit.NewValues);
        Assert.Equal(stored.ChangedByUserId, values.RootElement.GetProperty("changedByUserId").GetGuid());
    }

    [Fact]
    public async Task Set_active_unknown_type_is_404_and_missing_flag_is_400()
    {
        var unknown = await SendAsync("admin", HttpMethod.Put, $"/api/vehicle-types/{Guid.NewGuid()}/active", new { isActive = false });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("NOT_FOUND", await CodeAsync(unknown));

        var type = await CreateTypeAsync();
        var missing = await SendAsync("admin", HttpMethod.Put, $"/api/vehicle-types/{type}/active", new { });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(missing));
    }

    // ---- helpers ----

    private static int Next() => Interlocked.Increment(ref _counter);

    private async Task<string> TokenAsync(string role)
    {
        if (role == "admin")
            return _adminToken ??= await LoginAsync(TestAuth.AdminUsername, TestAuth.AdminPassword);
        return _officerToken ??= await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);
    }

    private async Task<string> LoginAsync(string username, string password)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { username, password, deviceId = "fees-tests" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("accessToken").GetString()!;
    }

    private async Task<HttpResponseMessage> SendAsync(string role, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(role));
        return await _client.SendAsync(request);
    }

    private async Task<Guid> CreateTypeAsync(long feePaise = 5_000)
    {
        var response = await SendAsync("admin", HttpMethod.Post, "/api/vehicle-types", new { name = $"Test type {Next()}-{Guid.NewGuid():N}"[..40], feePaise });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    private async Task<Guid> ChangeAsync(string role, object body)
    {
        var response = await SendAsync(role, HttpMethod.Post, "/api/fees/changes", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    private async Task<List<JsonElement>> HistoryOfAsync(Guid type)
    {
        var response = await SendAsync("admin", HttpMethod.Get, "/api/fees");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("history").EnumerateArray()
            .Where(h => h.GetProperty("vehicleTypeId").GetGuid() == type).Select(h => h.Clone()).ToList();
    }

    private async Task<long?> FeeForAsync(Guid type, DateOnly date)
    {
        using var scope = _factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<FeeService>().FeeForAsync(type, date, CancellationToken.None);
        return row is null ? null : FeeService.ToPaise(row.Fee);
    }

    private async Task SeedFeeAsync(Guid type, long paise, DateOnly effectiveFrom, DateTimeOffset createdAt)
    {
        await using var db = _postgres.CreateDbContext();
        db.VehicleFees.Add(new VehicleFee
        {
            Id = Guid.CreateVersion7(), VehicleTypeId = type, Fee = paise / 100m, EffectiveFrom = effectiveFrom,
            ChangedByRole = "Admin", CreatedAt = createdAt,
        });
        await db.SaveChangesAsync();
    }

    private async Task<(Guid Id, string Name)> SeedOfficerAsync(bool active = true)
    {
        var n = Next();
        var now = _factory.Clock.UtcNow;
        var officer = new Officer
        {
            Id = Guid.CreateVersion7(), Name = $"Fee Officer {n}-{Guid.NewGuid():N}"[..30], IsActive = active,
            CreatedDeviceId = "d", CreatedAt = now, UpdatedAt = now,
        };
        officer.NameKey = Keys.NameKey(officer.Name);
        await using var db = _postgres.CreateDbContext();
        db.Officers.Add(officer);
        await db.SaveChangesAsync();
        return (officer.Id, officer.Name);
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }
}
