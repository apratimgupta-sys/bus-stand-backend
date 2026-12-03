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

[Collection(PostgresCollection.Name)]
public class AdminTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static int _dayCounter;

    private sealed record Tokens(string AccessToken, string RefreshToken);

    private readonly PostgresFixture _postgres;
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public AdminTests(PostgresFixture postgres)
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

    // ---- brief tests ----

    [Fact]
    public async Task Day_entries_return_rows_and_totals_without_voided()
    {
        var day = NewDay();
        var (bus, officer) = await SeedMastersAsync();
        var a = await SeedEntryAsync(bus, officer, day, tickets: 10, amountPaise: 10_000, createdAt: At(day, 1));
        var b = await SeedEntryAsync(bus, officer, day, tickets: 5, amountPaise: 2_550, createdAt: At(day, 2));
        var v = await SeedEntryAsync(bus, officer, day, tickets: 99, amountPaise: 99_900, createdAt: At(day, 3), voided: true);
        await SeedEntryAsync(bus, officer, day.AddDays(1), tickets: 1, amountPaise: 100, createdAt: At(day.AddDays(1), 1));

        var response = await AdminGetAsync($"/api/admin/entries?date={day:yyyy-MM-dd}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal($"{day:yyyy-MM-dd}", root.GetProperty("date").GetString());
        var ids = root.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ToList();
        Assert.Equal([v, b, a], ids); // newest first, voided included
        var voidedRow = root.GetProperty("entries")[0];
        Assert.True(voidedRow.GetProperty("isVoided").GetBoolean());
        Assert.Equal(99_900, voidedRow.GetProperty("amountPaise").GetInt64());
        Assert.False(voidedRow.GetProperty("clockSuspect").GetBoolean());
        Assert.Equal(voidedRow.GetProperty("serverReceivedAt").GetDateTimeOffset(), voidedRow.GetProperty("updatedAt").GetDateTimeOffset());
        var totals = root.GetProperty("totals");
        Assert.Equal((2, 15, 12_550L),
            (totals.GetProperty("entryCount").GetInt32(), totals.GetProperty("tickets").GetInt32(), totals.GetProperty("amountPaise").GetInt64()));
    }

    [Fact]
    public async Task Day_entries_with_missing_or_invalid_date_returns_400_VALIDATION()
    {
        foreach (var url in new[] { "/api/admin/entries", "/api/admin/entries?date=nope", "/api/admin/entries?date=2026-13-40" })
        {
            var response = await AdminGetAsync(url);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("VALIDATION", await CodeAsync(response));
        }
    }

    [Fact]
    public async Task Edit_with_reason_updates_and_audits()
    {
        var day = NewDay();
        var (bus, officer) = await SeedMastersAsync();
        var id = await SeedEntryAsync(bus, officer, day, tickets: 10, amountPaise: 10_000);

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/entries/{id}",
            new { tickets = 12, amountPaise = 12_500, reason = "Counted again" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal((12, 12_500L), (doc.RootElement.GetProperty("tickets").GetInt32(), doc.RootElement.GetProperty("amountPaise").GetInt64()));
        await using var db = _postgres.CreateDbContext();
        var entry = await db.Entries.AsNoTracking().SingleAsync(e => e.Id == id);
        Assert.Equal((12, 125.00m), (entry.Tickets, entry.Amount));
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.EntityId == id && a.Action == "AdminUpdate");
        Assert.Equal(("Admin", "Counted again", null, null), (audit.ActorRole, audit.Reason, audit.OfficerName, audit.DeviceId));
    }

    [Fact]
    public async Task Edit_resolves_bus_alias_ids()
    {
        var day = NewDay();
        var (bus, officer) = await SeedMastersAsync();
        var (other, _) = await SeedMastersAsync(busType: BusType.Intrastate);
        var alias = Guid.CreateVersion7();
        await using (var db = _postgres.CreateDbContext())
        {
            db.BusAliases.Add(new BusAlias { AliasId = alias, BusId = other });
            await db.SaveChangesAsync();
        }
        var id = await SeedEntryAsync(bus, officer, day, tickets: 3, amountPaise: 300);

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/entries/{id}", new { busId = alias, reason = "Wrong bus" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var check = _postgres.CreateDbContext();
        var entry = await check.Entries.AsNoTracking().SingleAsync(e => e.Id == id);
        Assert.Equal((other, BusType.Intrastate), (entry.BusId, entry.BusTypeSnapshot));
    }

    [Fact]
    public async Task Edit_without_reason_returns_400_VALIDATION()
    {
        var (bus, officer) = await SeedMastersAsync();
        var id = await SeedEntryAsync(bus, officer, NewDay(), tickets: 10, amountPaise: 10_000);

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/entries/{id}", new { tickets = 11 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(response));
        await using var db = _postgres.CreateDbContext();
        Assert.Equal(10, (await db.Entries.AsNoTracking().SingleAsync(e => e.Id == id)).Tickets);
    }

    [Fact]
    public async Task Reason_longer_than_500_returns_400_VALIDATION()
    {
        var (bus, officer) = await SeedMastersAsync();
        var id = await SeedEntryAsync(bus, officer, NewDay(), tickets: 10, amountPaise: 10_000);

        var edit = await AdminSendAsync(HttpMethod.Put, $"/api/admin/entries/{id}", new { tickets = 11, reason = new string('r', 501) });
        var voided = await AdminSendAsync(HttpMethod.Post, $"/api/admin/entries/{id}/void", new { reason = new string('r', 501) });

        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (edit.StatusCode, await CodeAsync(edit)));
        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (voided.StatusCode, await CodeAsync(voided)));
        await using (var db = _postgres.CreateDbContext())
        {
            var entry = await db.Entries.AsNoTracking().SingleAsync(e => e.Id == id);
            Assert.Equal((10, false), (entry.Tickets, entry.IsVoided));
        }
        var ok = await AdminSendAsync(HttpMethod.Put, $"/api/admin/entries/{id}", new { tickets = 11, reason = new string('r', 500) });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task Bus_reg_longer_than_20_or_officer_name_longer_than_80_returns_400_VALIDATION()
    {
        var (bus, officer) = await SeedMastersAsync();
        var suffix = Suffix();

        var longReg = await AdminSendAsync(HttpMethod.Put, $"/api/admin/buses/{bus}", new { regNo = ("JH" + suffix).PadRight(21, 'X') });
        var longName = await AdminSendAsync(HttpMethod.Put, $"/api/admin/officers/{officer}", new { name = ("N " + suffix + " ").PadRight(81, 'n') });

        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (longReg.StatusCode, await CodeAsync(longReg)));
        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (longName.StatusCode, await CodeAsync(longName)));
        Assert.Equal(HttpStatusCode.OK,
            (await AdminSendAsync(HttpMethod.Put, $"/api/admin/buses/{bus}", new { regNo = ("JH" + suffix).PadRight(20, 'X') })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await AdminSendAsync(HttpMethod.Put, $"/api/admin/officers/{officer}", new { name = ("N " + suffix + " ").PadRight(80, 'n') })).StatusCode);
    }

    [Fact]
    public async Task Edit_of_unknown_entry_returns_404_NOT_FOUND()
    {
        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/entries/{Guid.CreateVersion7()}", new { tickets = 1, reason = "x" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("NOT_FOUND", await CodeAsync(response));
    }

    [Fact]
    public async Task Edit_that_changes_nothing_returns_200()
    {
        var (bus, officer) = await SeedMastersAsync();
        var id = await SeedEntryAsync(bus, officer, NewDay(), tickets: 10, amountPaise: 10_000);

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/entries/{id}", new { tickets = 10, amountPaise = 10_000, reason = "Check" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(id, doc.RootElement.GetProperty("id").GetGuid());
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == id));
    }

    [Fact]
    public async Task Void_audits_AdminVoid()
    {
        var (bus, officer) = await SeedMastersAsync();
        var id = await SeedEntryAsync(bus, officer, NewDay(), tickets: 10, amountPaise: 10_000);

        var response = await AdminSendAsync(HttpMethod.Post, $"/api/admin/entries/{id}/void", new { reason = "Entered twice" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("isVoided").GetBoolean());
        await using var db = _postgres.CreateDbContext();
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.EntityId == id && a.Action == "AdminVoid");
        Assert.Equal(("Admin", "Entered twice"), (audit.ActorRole, audit.Reason));

        var again = await AdminSendAsync(HttpMethod.Post, $"/api/admin/entries/{id}/void", new { reason = "Entered twice" });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var noReason = await AdminSendAsync(HttpMethod.Post, $"/api/admin/entries/{id}/void", new { });
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(noReason));
    }

    [Fact]
    public async Task Audit_query_filters_by_entity_and_dates()
    {
        var entityId = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        var t0 = new DateTimeOffset(2030, 5, 1, 0, 0, 0, TimeSpan.Zero);
        await using (var db = _postgres.CreateDbContext())
        {
            db.AuditLogs.AddRange(
                Audit("Entry", entityId, "Create", t0.AddHours(1)),
                Audit("Entry", entityId, "AdminUpdate", t0.AddHours(2), reason: "fix", oldValues: """{"tickets":1}""", newValues: """{"tickets":2}"""),
                Audit("Entry", entityId, "AdminVoid", t0.AddHours(30)),
                Audit("Bus", entityId, "MasterUpdate", t0.AddHours(3)),
                Audit("Entry", other, "Create", t0.AddHours(4)));
            await db.SaveChangesAsync();
        }

        var all = await AuditAsync($"entity=Entry&entityId={entityId}");
        Assert.Equal(["AdminVoid", "AdminUpdate", "Create"], all.Select(r => r.GetProperty("action").GetString()));

        var window = await AuditAsync($"entity=Entry&entityId={entityId}&from=2030-05-01T00:00:00Z&to=2030-05-01T12:00:00Z");
        Assert.Equal(["AdminUpdate", "Create"], window.Select(r => r.GetProperty("action").GetString()));
        var row = window[0];
        Assert.Equal(2, row.GetProperty("newValues").GetProperty("tickets").GetInt32());
        Assert.Equal(1, row.GetProperty("oldValues").GetProperty("tickets").GetInt32());
        Assert.Equal(("fix", "Admin", "Entry"),
            (row.GetProperty("reason").GetString(), row.GetProperty("actorRole").GetString(), row.GetProperty("entity").GetString()));
        Assert.Equal(entityId, row.GetProperty("entityId").GetGuid());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("officerName").ValueKind);

        var bus = await AuditAsync($"entity=Bus&entityId={entityId}");
        Assert.Equal(["MasterUpdate"], bus.Select(r => r.GetProperty("action").GetString()));

        var bad = await AdminGetAsync("/api/admin/audit?from=yesterday");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(bad));
    }

    [Fact]
    public async Task Date_only_from_and_to_mean_whole_IST_days()
    {
        var entityId = Guid.CreateVersion7();
        var ist = TimeSpan.FromHours(5.5);
        var before = new DateTimeOffset(2030, 6, 30, 23, 50, 0, ist).ToUniversalTime();
        var start = new DateTimeOffset(2030, 7, 1, 0, 10, 0, ist).ToUniversalTime();
        var end = new DateTimeOffset(2030, 7, 1, 23, 59, 59, ist).AddTicks(9_999_990).ToUniversalTime(); // last microsecond
        var after = new DateTimeOffset(2030, 7, 2, 0, 0, 0, ist).ToUniversalTime();
        var items = new[] { Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7() };
        await using (var db = _postgres.CreateDbContext())
        {
            db.AuditLogs.AddRange(
                Audit("Entry", entityId, "Before", before), Audit("Entry", entityId, "Start", start),
                Audit("Entry", entityId, "End", end), Audit("Entry", entityId, "After", after));
            db.RejectedItems.AddRange(new[] { before, start, end, after }.Select((at, i) => Rejected(items[i], "entry", "create", "VALIDATION", at, "{}")));
            await db.SaveChangesAsync();
        }

        var audit = await AuditAsync($"entityId={entityId}&from=2030-07-01&to=2030-07-01");
        Assert.Equal(["End", "Start"], audit.Select(r => r.GetProperty("action").GetString()));

        var response = await AdminGetAsync("/api/admin/rejected-items?from=2030-07-01&to=2030-07-01");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rejected = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.EnumerateArray()
            .Select(r => r.GetProperty("itemId").GetGuid()).Where(items.Contains).ToList();
        Assert.Equal([items[2], items[1]], rejected);
    }

    [Fact]
    public async Task Audit_query_is_capped_at_500_rows()
    {
        var entityId = Guid.CreateVersion7();
        var t0 = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using (var db = _postgres.CreateDbContext())
        {
            db.AuditLogs.AddRange(Enumerable.Range(0, 510).Select(i => Audit("Entry", entityId, "Update", t0.AddMinutes(i))));
            await db.SaveChangesAsync();
        }

        Assert.Equal(500, (await AuditAsync($"entityId={entityId}")).Count);
    }

    [Fact]
    public async Task Rejected_items_list_is_admin_only_newest_first_filtered_and_capped()
    {
        var t0 = new DateTimeOffset(2032, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var (older, newer, outside) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var db = _postgres.CreateDbContext())
        {
            db.RejectedItems.AddRange(
                Rejected(older, "entry", "create", "VALIDATION", t0.AddHours(1), """{"tickets":-1}"""),
                Rejected(newer, "entry", "update", "DAY_LOCKED", t0.AddHours(2), """{"tickets":5}"""),
                Rejected(outside, "bus", "create", "VALIDATION", t0.AddDays(3), "{}"));
            await db.SaveChangesAsync();
        }

        var response = await AdminGetAsync("/api/admin/rejected-items?from=2032-03-01T00:00:00Z&to=2032-03-01T12:00:00Z");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.EnumerateArray().ToList();
        Assert.Equal([newer, older], rows.Select(r => r.GetProperty("itemId").GetGuid()));
        var first = rows[0];
        Assert.Equal(("entry", "update", "DAY_LOCKED", "device-x"),
            (first.GetProperty("kind").GetString(), first.GetProperty("op").GetString(), first.GetProperty("code").GetString(),
                first.GetProperty("deviceId").GetString()));
        Assert.Equal(5, first.GetProperty("payload").GetProperty("tickets").GetInt32());
        Assert.Equal(t0.AddHours(2), first.GetProperty("at").GetDateTimeOffset());

        await using (var db = _postgres.CreateDbContext())
        {
            var t1 = new DateTimeOffset(2033, 1, 1, 0, 0, 0, TimeSpan.Zero);
            db.RejectedItems.AddRange(Enumerable.Range(0, 510).Select(i =>
                Rejected(Guid.CreateVersion7(), "entry", "create", "VALIDATION", t1.AddMinutes(i), "{}")));
            await db.SaveChangesAsync();
        }
        var capped = await AdminGetAsync("/api/admin/rejected-items?from=2033-01-01T00:00:00Z&to=2033-01-02T00:00:00Z");
        Assert.Equal(500, JsonDocument.Parse(await capped.Content.ReadAsStringAsync()).RootElement.GetArrayLength());

        var bad = await AdminGetAsync("/api/admin/rejected-items?to=soon");
        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (bad.StatusCode, await CodeAsync(bad)));

        var officer = await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/admin/rejected-items");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", officer);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Renaming_bus_to_existing_reg_key_returns_409_CONFLICT()
    {
        var (busA, _) = await SeedMastersAsync();
        var (busB, _) = await SeedMastersAsync();
        string regA;
        await using (var db = _postgres.CreateDbContext())
            regA = (await db.Buses.AsNoTracking().SingleAsync(b => b.Id == busA)).RegNo;

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/buses/{busB}",
            new { regNo = regA.ToLowerInvariant().Insert(2, " -") });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("CONFLICT", await CodeAsync(response));
    }

    [Fact]
    public async Task Bus_update_changes_fields_recomputes_key_and_audits_changed_fields_only()
    {
        var (bus, _) = await SeedMastersAsync();
        var suffix = Suffix();

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/buses/{bus}",
            new { regNo = $" jh 09-zz {suffix} ", isActive = false });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal($"jh 09-zz {suffix}", doc.RootElement.GetProperty("regNo").GetString());
        Assert.False(doc.RootElement.GetProperty("isActive").GetBoolean());
        await using var db = _postgres.CreateDbContext();
        var row = await db.Buses.AsNoTracking().SingleAsync(b => b.Id == bus);
        Assert.Equal(Keys.RegKey($"jh 09-zz {suffix}"), row.RegKey);
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.EntityId == bus && a.Action == "MasterUpdate");
        Assert.Equal(("Bus", "Admin", null, null), (audit.Entity, audit.ActorRole, audit.OfficerName, audit.DeviceId));
        using var oldValues = JsonDocument.Parse(audit.OldValues);
        using var newValues = JsonDocument.Parse(audit.NewValues);
        Assert.Equal(["isActive", "regNo"], newValues.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.False(oldValues.RootElement.TryGetProperty("busType", out _));
        Assert.True(oldValues.RootElement.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task Bus_update_with_invalid_type_or_blank_reg_returns_400_and_unknown_returns_404()
    {
        var (bus, _) = await SeedMastersAsync();

        var badType = await AdminSendAsync(HttpMethod.Put, $"/api/admin/buses/{bus}", new { busType = 3 });
        var blank = await AdminSendAsync(HttpMethod.Put, $"/api/admin/buses/{bus}", new { regNo = " -- " });
        var missing = await AdminSendAsync(HttpMethod.Put, $"/api/admin/buses/{Guid.CreateVersion7()}", new { isActive = false });

        Assert.Equal(HttpStatusCode.BadRequest, badType.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(badType));
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("NOT_FOUND", await CodeAsync(missing));
    }

    [Fact]
    public async Task Bus_type_change_does_not_rewrite_entry_snapshots()
    {
        var (bus, officer) = await SeedMastersAsync(busType: BusType.Interstate);
        var id = await SeedEntryAsync(bus, officer, NewDay(), tickets: 4, amountPaise: 400);
        string regBefore;
        await using (var db = _postgres.CreateDbContext())
            regBefore = (await db.Entries.AsNoTracking().SingleAsync(e => e.Id == id)).RegNoSnapshot;

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/buses/{bus}", new { regNo = $"NEW {Suffix()}", busType = 1 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var check = _postgres.CreateDbContext();
        Assert.Equal(BusType.Intrastate, (await check.Buses.AsNoTracking().SingleAsync(b => b.Id == bus)).BusType);
        var entry = await check.Entries.AsNoTracking().SingleAsync(e => e.Id == id);
        Assert.Equal((BusType.Interstate, regBefore), (entry.BusTypeSnapshot, entry.RegNoSnapshot));
    }

    [Fact]
    public async Task Buses_list_includes_inactive()
    {
        var (bus, _) = await SeedMastersAsync();
        await AdminSendAsync(HttpMethod.Put, $"/api/admin/buses/{bus}", new { isActive = false });

        var response = await AdminGetAsync("/api/admin/buses");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var row = doc.RootElement.EnumerateArray().Single(b => b.GetProperty("id").GetGuid() == bus);
        Assert.False(row.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task Officer_rename_and_clash()
    {
        var (_, officerA) = await SeedMastersAsync();
        var (_, officerB) = await SeedMastersAsync();
        string nameA;
        await using (var db = _postgres.CreateDbContext())
            nameA = (await db.Officers.AsNoTracking().SingleAsync(o => o.Id == officerA)).Name;

        var clash = await AdminSendAsync(HttpMethod.Put, $"/api/admin/officers/{officerB}", new { name = $"  {nameA.ToUpperInvariant()}  " });
        Assert.Equal(HttpStatusCode.Conflict, clash.StatusCode);
        Assert.Equal("CONFLICT", await CodeAsync(clash));

        var newName = $"Renamed  Officer {Suffix()}";
        var ok = await AdminSendAsync(HttpMethod.Put, $"/api/admin/officers/{officerB}", new { name = newName });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        await using var check = _postgres.CreateDbContext();
        var row = await check.Officers.AsNoTracking().SingleAsync(o => o.Id == officerB);
        Assert.Equal((newName, Keys.NameKey(newName)), (row.Name, row.NameKey));
        var audit = await check.AuditLogs.AsNoTracking().SingleAsync(a => a.EntityId == officerB && a.Action == "MasterUpdate");
        Assert.Equal(("Officer", "Admin"), (audit.Entity, audit.ActorRole));

        var blank = await AdminSendAsync(HttpMethod.Put, $"/api/admin/officers/{officerB}", new { name = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
    }

    [Fact]
    public async Task Deactivated_officer_is_missing_from_pull()
    {
        var (_, officer) = await SeedMastersAsync();
        var officerToken = await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);
        Assert.Contains(officer, await PullOfficerIdsAsync(officerToken));

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/officers/{officer}", new { isActive = false });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(officer, await PullOfficerIdsAsync(officerToken));
        var list = await AdminGetAsync("/api/admin/officers");
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var row = doc.RootElement.EnumerateArray().Single(o => o.GetProperty("id").GetGuid() == officer);
        Assert.False(row.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task Officer_password_change_revokes_officer_refresh_tokens_and_old_password_fails()
    {
        var officer = await LoginFullAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);
        var admin = await LoginFullAsync(TestAuth.AdminUsername, TestAuth.AdminPassword);
        const string newPassword = "brand-new-pw-1";

        var response = await AdminSendAsync(HttpMethod.Put, "/api/admin/officer-password", new { newPassword });

        try
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = officer.RefreshToken })).StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = admin.RefreshToken })).StatusCode);
            var old = await _client.PostAsJsonAsync("/api/auth/login",
                new { username = TestAuth.OfficerUsername, password = TestAuth.OfficerPassword, deviceId = "d" });
            Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
            var fresh = await _client.PostAsJsonAsync("/api/auth/login",
                new { username = TestAuth.OfficerUsername, password = newPassword, deviceId = "d" });
            Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);

            await using var db = _postgres.CreateDbContext();
            var audit = await db.AuditLogs.AsNoTracking().OrderByDescending(a => a.Id).FirstAsync(a => a.Action == "PasswordChange");
            Assert.Equal(("User", "Admin", "{}", "{}"), (audit.Entity, audit.ActorRole, audit.OldValues, audit.NewValues));
            Assert.DoesNotContain(newPassword, audit.NewValues + audit.OldValues + audit.Reason);
        }
        finally
        {
            // The fixture database is shared: put the officer password back for other tests.
            await AdminSendAsync(HttpMethod.Put, "/api/admin/officer-password", new { newPassword = TestAuth.OfficerPassword });
        }
    }

    // ---- further coverage ----

    [Fact]
    public async Task Password_shorter_than_8_returns_400()
    {
        foreach (var body in new object[] { new { newPassword = "short" }, new { newPassword = "       " }, new { } })
        {
            var response = await AdminSendAsync(HttpMethod.Put, "/api/admin/officer-password", body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("VALIDATION", await CodeAsync(response));
        }
        var still = await _client.PostAsJsonAsync("/api/auth/login",
            new { username = TestAuth.OfficerUsername, password = TestAuth.OfficerPassword, deviceId = "d" });
        Assert.Equal(HttpStatusCode.OK, still.StatusCode);
    }

    [Fact]
    public async Task Officer_token_gets_403_on_admin_routes()
    {
        var token = await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);
        var id = Guid.CreateVersion7();
        var calls = new (HttpMethod Method, string Url)[]
        {
            (HttpMethod.Get, "/api/admin/entries?date=2026-12-03"),
            (HttpMethod.Put, $"/api/admin/entries/{id}"),
            (HttpMethod.Post, $"/api/admin/entries/{id}/void"),
            (HttpMethod.Get, "/api/admin/audit"),
            (HttpMethod.Get, "/api/admin/buses"),
            (HttpMethod.Put, $"/api/admin/buses/{id}"),
            (HttpMethod.Get, "/api/admin/officers"),
            (HttpMethod.Put, $"/api/admin/officers/{id}"),
            (HttpMethod.Put, "/api/admin/officer-password"),
        };

        foreach (var (method, url) in calls)
        {
            var request = new HttpRequestMessage(method, url);
            if (method != HttpMethod.Get)
                request.Content = JsonContent.Create(new { reason = "x", newPassword = "long-enough-pw" });
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(request)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/admin/buses")).StatusCode);
    }

    // ---- helpers ----

    private static string Suffix() => Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    /// <summary>A business date no other test uses, so day totals are not shared.</summary>
    private static DateOnly NewDay() => new DateOnly(2040, 1, 1).AddDays(Interlocked.Increment(ref _dayCounter) * 2);

    private static DateTimeOffset At(DateOnly day, int hour) =>
        new DateTimeOffset(day.ToDateTime(new TimeOnly(hour + 5, 0)), TimeSpan.Zero);

    private static AuditLog Audit(string entity, Guid entityId, string action, DateTimeOffset at,
        string? reason = null, string oldValues = "{}", string newValues = "{}") => new()
    {
        Entity = entity, EntityId = entityId, Action = action, Reason = reason, At = at,
        OldValues = oldValues, NewValues = newValues, ActorRole = "Admin",
    };

    private static RejectedItem Rejected(Guid itemId, string kind, string op, string code, DateTimeOffset at, string payload) => new()
    {
        ItemId = itemId, Kind = kind, Op = op, Code = code, DeviceId = "device-x", Payload = payload, At = at,
    };

    private async Task<(Guid Bus, Guid Officer)> SeedMastersAsync(BusType busType = BusType.Interstate)
    {
        var suffix = Suffix();
        var now = _factory.Clock.UtcNow;
        var bus = new Bus
        {
            Id = Guid.CreateVersion7(), RegNo = $"JH01 AB-{suffix}", RegKey = Keys.RegKey($"JH01AB{suffix}"),
            BusType = busType, IsActive = true, CreatedDeviceId = "d", CreatedAt = now, UpdatedAt = now,
        };
        var officer = new Officer
        {
            Id = Guid.CreateVersion7(), Name = $"Officer {suffix}", NameKey = Keys.NameKey($"Officer {suffix}"),
            IsActive = true, CreatedDeviceId = "d", CreatedAt = now, UpdatedAt = now,
        };
        await using var db = _postgres.CreateDbContext();
        db.Buses.Add(bus);
        db.Officers.Add(officer);
        await db.SaveChangesAsync();
        return (bus.Id, officer.Id);
    }

    private async Task<Guid> SeedEntryAsync(Guid busId, Guid officerId, DateOnly day, int tickets, long amountPaise,
        DateTimeOffset? createdAt = null, bool voided = false)
    {
        await using var db = _postgres.CreateDbContext();
        var bus = await db.Buses.AsNoTracking().SingleAsync(b => b.Id == busId);
        var officer = await db.Officers.AsNoTracking().SingleAsync(o => o.Id == officerId);
        var at = createdAt ?? At(day, 1);
        var entry = new Entry
        {
            Id = Guid.CreateVersion7(), BusId = busId, OfficerId = officerId,
            RegNoSnapshot = bus.RegNo, BusTypeSnapshot = bus.BusType, OfficerNameSnapshot = officer.Name,
            Tickets = tickets, Amount = amountPaise / 100m, BusinessDate = day,
            DeviceCreatedAt = at, ServerReceivedAt = at, DeviceId = "d", IsVoided = voided,
            VoidReason = voided ? "seed" : null, UpdatedAt = at,
        };
        db.Entries.Add(entry);
        await db.SaveChangesAsync();
        return entry.Id;
    }

    private async Task<Tokens> LoginFullAsync(string username, string password)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { username, password, deviceId = "admin-tests" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Tokens>(Json))!;
    }

    private async Task<string> LoginAsync(string username, string password) => (await LoginFullAsync(username, password)).AccessToken;

    private string? _adminToken;

    private async Task<HttpResponseMessage> AdminSendAsync(HttpMethod method, string url, object? body = null)
    {
        _adminToken ??= await LoginAsync(TestAuth.AdminUsername, TestAuth.AdminPassword);
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        return await _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> AdminGetAsync(string url) => AdminSendAsync(HttpMethod.Get, url);

    private async Task<List<JsonElement>> AuditAsync(string query)
    {
        var response = await AdminGetAsync($"/api/admin/audit?{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private async Task<List<Guid>> PullOfficerIdsAsync(string officerToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/sync/pull");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", officerToken);
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("officers").EnumerateArray().Select(o => o.GetProperty("id").GetGuid()).ToList();
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }
}
