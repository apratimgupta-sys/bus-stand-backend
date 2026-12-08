using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Admin;

[Collection(PostgresCollection.Name)]
public class ShiftSummaryTests : AdminApiTestBase
{
    public ShiftSummaryTests(PostgresFixture postgres) : base(postgres)
    {
    }

    private async Task<JsonElement> ShiftAsync(DateOnly day, string shift)
    {
        var response = await AdminGetAsync($"/api/admin/shifts?date={day:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = await BodyAsync(response);
        Assert.Equal($"{day:yyyy-MM-dd}", root.GetProperty("date").GetString());
        return root.GetProperty("shifts").EnumerateArray().Single(s => s.GetProperty("shift").GetString() == shift);
    }

    private static long Paise(JsonElement e, string name) => e.GetProperty(name).GetInt64();

    private async Task<(Guid Vehicle, Guid Officer)> SeedBaseAsync() => ((await SeedVehicleAsync(VehicleSeed.Car)).Id, await SeedOfficerAsync());

    // ---- GET /api/admin/shifts ----

    [Fact]
    public async Task Expected_is_non_voided_tickets_plus_non_voided_passes_per_shift_for_the_date()
    {
        var day = NewDay();
        var (vehicle, officer) = await SeedBaseAsync();
        await SeedEntryAsync(day, 10_000, Shift.Morning);
        await SeedEntryAsync(day, 2_550, Shift.Morning);
        await SeedEntryAsync(day, 99_900, Shift.Morning, voided: true);
        await SeedEntryAsync(day, 4_000, Shift.Evening);
        await SeedEntryAsync(day.AddDays(1), 7_000, Shift.Morning);
        await SeedPassAsync(vehicle, officer, day, 5_000, Shift.Morning);
        await SeedPassAsync(vehicle, officer, day, 8_800, Shift.Morning, voided: true);
        await SeedPassAsync(vehicle, officer, day, 2_000, Shift.Evening);
        await SeedPassAsync(vehicle, officer, day, 5_000, Shift.Evening);
        await SeedPassAsync(vehicle, officer, day.AddDays(1), 5_000, Shift.Evening);

        var response = await AdminGetAsync($"/api/admin/shifts?date={day:yyyy-MM-dd}");

        var shifts = (await BodyAsync(response)).GetProperty("shifts").EnumerateArray().ToList();
        Assert.Equal(["morning", "evening"], shifts.Select(s => s.GetProperty("shift").GetString()).ToList());
        var (m, e) = (shifts[0], shifts[1]);
        Assert.Equal((12_550L, 5_000L, 17_550L), (Paise(m, "ticketsPaise"), Paise(m, "passesPaise"), Paise(m, "expectedPaise")));
        Assert.Equal((4_000L, 7_000L, 11_000L), (Paise(e, "ticketsPaise"), Paise(e, "passesPaise"), Paise(e, "expectedPaise")));
        foreach (var s in shifts)
        {
            Assert.Equal(JsonValueKind.Null, s.GetProperty("deposit").ValueKind);
            Assert.Equal(JsonValueKind.Null, s.GetProperty("differencePaise").ValueKind);
            Assert.Equal(JsonValueKind.Null, s.GetProperty("changedSinceDepositPaise").ValueKind);
        }
    }

    [Fact]
    public async Task A_day_with_no_records_returns_both_shifts_at_zero()
    {
        var shifts = (await BodyAsync(await AdminGetAsync($"/api/admin/shifts?date={NewDay():yyyy-MM-dd}"))).GetProperty("shifts");

        Assert.Equal(2, shifts.GetArrayLength());
        Assert.All(shifts.EnumerateArray(), s => Assert.Equal((0L, 0L, 0L), (Paise(s, "ticketsPaise"), Paise(s, "passesPaise"), Paise(s, "expectedPaise"))));
    }

    [Fact]
    public async Task Shifts_with_missing_or_invalid_date_returns_400_VALIDATION()
    {
        foreach (var url in new[] { "/api/admin/shifts", "/api/admin/shifts?date=x", "/api/admin/shifts?date=2026-02-30" })
        {
            var response = await AdminGetAsync(url);
            Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (response.StatusCode, await CodeAsync(response)));
        }
    }

    // ---- POST /api/admin/deposits ----

    [Fact]
    public async Task Recording_a_deposit_stores_expected_at_recording_and_shows_the_difference()
    {
        var day = NewDay();
        var (vehicle, officer) = await SeedBaseAsync();
        await SeedEntryAsync(day, 10_000, Shift.Morning);
        await SeedPassAsync(vehicle, officer, day, 5_000, Shift.Morning);
        await SeedEntryAsync(day, 3_000, Shift.Evening);

        var response = await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits",
            new { date = $"{day:yyyy-MM-dd}", shift = "morning", amountPaise = 14_000, note = "Bank slip 17" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await BodyAsync(response);
        Assert.Equal((14_000L, 15_000L, "Bank slip 17", "morning"),
            (Paise(created, "amountPaise"), Paise(created, "expectedAtRecordingPaise"), created.GetProperty("note").GetString(), created.GetProperty("shift").GetString()));
        var depositId = created.GetProperty("id").GetGuid();

        var morning = await ShiftAsync(day, "morning");
        Assert.Equal(15_000, Paise(morning, "expectedPaise"));
        var deposit = morning.GetProperty("deposit");
        Assert.Equal((depositId, 14_000L, 15_000L, "Bank slip 17"),
            (deposit.GetProperty("id").GetGuid(), Paise(deposit, "amountPaise"), Paise(deposit, "expectedAtRecordingPaise"), deposit.GetProperty("note").GetString()));
        Assert.Equal(Factory.Clock.UtcNow, deposit.GetProperty("recordedAt").GetDateTimeOffset());
        Assert.Equal(-1_000, Paise(morning, "differencePaise")); // shortfall
        Assert.Equal(0, Paise(morning, "changedSinceDepositPaise"));
        // The evening has no deposit yet.
        Assert.Equal(JsonValueKind.Null, (await ShiftAsync(day, "evening")).GetProperty("deposit").ValueKind);

        await using var db = Postgres.CreateDbContext();
        var row = await db.ShiftDeposits.AsNoTracking().SingleAsync(d => d.Id == depositId);
        Assert.Equal((day, Shift.Morning, 140.00m, 150.00m), (row.BusinessDate, row.Shift, row.Amount, row.ExpectedAtRecording));
        Assert.NotEqual(Guid.Empty, row.RecordedByUserId);
        var audit = (await AuditRowsAsync(depositId)).Single();
        Assert.Equal(("ShiftDeposit", "Create", "Admin"), (audit.Entity, audit.Action, audit.ActorRole));
    }

    [Fact]
    public async Task Excess_deposit_gives_a_positive_difference()
    {
        var day = NewDay();
        await SeedEntryAsync(day, 10_000, Shift.Evening);

        await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits", new { date = $"{day:yyyy-MM-dd}", shift = "evening", amountPaise = 10_500 });

        var evening = await ShiftAsync(day, "evening");
        Assert.Equal(500, Paise(evening, "differencePaise"));
        Assert.Equal(JsonValueKind.Null, evening.GetProperty("deposit").GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task A_pass_added_after_the_deposit_shows_as_changed_since_deposit_and_moves_the_difference()
    {
        var day = NewDay();
        var (vehicle, officer) = await SeedBaseAsync();
        await SeedEntryAsync(day, 10_000, Shift.Morning);
        await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits", new { date = $"{day:yyyy-MM-dd}", shift = "morning", amountPaise = 10_000 });

        await SeedPassAsync(vehicle, officer, day, 5_000, Shift.Morning); // late sync

        var morning = await ShiftAsync(day, "morning");
        Assert.Equal(15_000, Paise(morning, "expectedPaise"));
        Assert.Equal(5_000, Paise(morning, "changedSinceDepositPaise")); // the pass's fee
        Assert.Equal(-5_000, Paise(morning, "differencePaise"));
        Assert.Equal(10_000, Paise(morning.GetProperty("deposit"), "expectedAtRecordingPaise")); // unchanged

        // A void after the deposit shows as a negative change.
        await using (var db = Postgres.CreateDbContext())
        {
            var entry = await db.Entries.SingleAsync(e => e.BusinessDate == day && e.Shift == Shift.Morning);
            entry.IsVoided = true;
            await db.SaveChangesAsync();
        }
        var after = await ShiftAsync(day, "morning");
        Assert.Equal(-5_000, Paise(after, "changedSinceDepositPaise"));
        Assert.Equal(5_000, Paise(after, "differencePaise"));
    }

    [Fact]
    public async Task One_deposit_per_date_and_shift_second_returns_409_CONFLICT_and_other_shift_is_allowed()
    {
        var day = NewDay();
        var body = new { date = $"{day:yyyy-MM-dd}", shift = "morning", amountPaise = 100 };
        Assert.Equal(HttpStatusCode.Created, (await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits", body)).StatusCode);

        var second = await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits", body with { amountPaise = 200 });
        var other = await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits", new { date = $"{day:yyyy-MM-dd}", shift = "evening", amountPaise = 300 });

        Assert.Equal((HttpStatusCode.Conflict, "CONFLICT"), (second.StatusCode, await CodeAsync(second)));
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
        Assert.Equal(100, Paise((await ShiftAsync(day, "morning")).GetProperty("deposit"), "amountPaise"));
    }

    [Fact]
    public async Task Deposit_validation()
    {
        var day = $"{NewDay():yyyy-MM-dd}";
        var bodies = new object[]
        {
            new { shift = "morning", amountPaise = 100 },
            new { date = "nope", shift = "morning", amountPaise = 100 },
            new { date = day, shift = "noon", amountPaise = 100 },
            new { date = day, amountPaise = 100 },
            new { date = day, shift = "morning" },
            new { date = day, shift = "morning", amountPaise = -1 },
            new { date = day, shift = "morning", amountPaise = FeeMax + 1 },
            new { date = day, shift = "morning", amountPaise = 100, note = new string('n', 501) },
        };
        foreach (var body in bodies)
        {
            var response = await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits", body);
            Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (response.StatusCode, await CodeAsync(response)));
        }
        await using var db = Postgres.CreateDbContext();
        Assert.False(await db.ShiftDeposits.AnyAsync(d => d.BusinessDate == DateOnly.Parse(day)));
        // Zero is a valid deposit (nothing to deposit).
        Assert.Equal(HttpStatusCode.Created,
            (await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits", new { date = day, shift = "morning", amountPaise = 0 })).StatusCode);
    }

    [Fact]
    public async Task Deposit_for_a_date_after_today_ist_is_refused_but_today_is_allowed()
    {
        // 2060-01-01 10:00 UTC is 15:30 IST on 2060-01-01; at 20:00 UTC it is already 2060-01-02 in IST.
        Factory.Clock.UtcNow = new DateTimeOffset(2060, 1, 1, 20, 0, 0, TimeSpan.Zero);

        var tomorrow = await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits", new { date = "2060-01-03", shift = "morning", amountPaise = 100 });
        var today = await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits", new { date = "2060-01-02", shift = "morning", amountPaise = 100 });

        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (tomorrow.StatusCode, await CodeAsync(tomorrow)));
        Assert.Equal(HttpStatusCode.Created, today.StatusCode);
        await using var db = Postgres.CreateDbContext();
        Assert.False(await db.ShiftDeposits.AnyAsync(d => d.BusinessDate == new DateOnly(2060, 1, 3)));
    }

    private const long FeeMax = 10_000_000_000;

    // ---- PUT /api/admin/deposits/{id} ----

    [Fact]
    public async Task Correcting_a_deposit_updates_amount_and_note_audits_with_reason_and_resnapshots_expected()
    {
        var day = NewDay();
        await SeedEntryAsync(day, 10_000, Shift.Morning);
        var created = await BodyAsync(await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits",
            new { date = $"{day:yyyy-MM-dd}", shift = "morning", amountPaise = 9_000, note = "slip 1" }));
        var id = created.GetProperty("id").GetGuid();
        await SeedEntryAsync(day, 700, Shift.Morning); // expected is now 10_700
        var before = await ShiftAsync(day, "morning");
        Assert.Equal((-1_700L, 700L), (Paise(before, "differencePaise"), Paise(before, "changedSinceDepositPaise")));

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/deposits/{id}",
            new { amountPaise = 10_700, note = "slip 1 + 2", reason = "Second slip found" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal((10_700L, 10_700L, "slip 1 + 2"), (Paise(body, "amountPaise"), Paise(body, "expectedAtRecordingPaise"), body.GetProperty("note").GetString()));
        var morning = await ShiftAsync(day, "morning");
        Assert.Equal((0L, 0L), (Paise(morning, "differencePaise"), Paise(morning, "changedSinceDepositPaise")));
        var audit = (await AuditRowsAsync(id)).Last();
        Assert.Equal(("ShiftDeposit", "AdminUpdate", "Second slip found", "Admin"), (audit.Entity, audit.Action, audit.Reason, audit.ActorRole));
        using var oldValues = JsonDocument.Parse(audit.OldValues);
        using var newValues = JsonDocument.Parse(audit.NewValues);
        Assert.Equal((9_000L, 10_000L), (oldValues.RootElement.GetProperty("amountPaise").GetInt64(), oldValues.RootElement.GetProperty("expectedAtRecordingPaise").GetInt64()));
        Assert.Equal((10_700L, 10_700L), (newValues.RootElement.GetProperty("amountPaise").GetInt64(), newValues.RootElement.GetProperty("expectedAtRecordingPaise").GetInt64()));
        await using var db = Postgres.CreateDbContext();
        Assert.Equal(107.00m, (await db.ShiftDeposits.AsNoTracking().SingleAsync(d => d.Id == id)).ExpectedAtRecording);
    }

    [Fact]
    public async Task Correcting_with_the_same_amount_after_a_late_record_only_resnapshots_expected_and_audits_it()
    {
        var day = NewDay();
        await SeedEntryAsync(day, 10_000, Shift.Evening);
        var created = await BodyAsync(await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits",
            new { date = $"{day:yyyy-MM-dd}", shift = "evening", amountPaise = 10_000 }));
        var id = created.GetProperty("id").GetGuid();
        await SeedEntryAsync(day, 500, Shift.Evening);

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/deposits/{id}", new { amountPaise = 10_000, reason = "Late entry seen" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var evening = await ShiftAsync(day, "evening");
        Assert.Equal((10_500L, -500L, 0L), (Paise(evening.GetProperty("deposit"), "expectedAtRecordingPaise"), Paise(evening, "differencePaise"), Paise(evening, "changedSinceDepositPaise")));
        Assert.Equal(2, (await AuditRowsAsync(id)).Count);
    }

    [Fact]
    public async Task Concurrent_corrections_of_one_deposit_both_succeed_and_the_last_write_wins()
    {
        var day = NewDay();
        var created = await BodyAsync(await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits",
            new { date = $"{day:yyyy-MM-dd}", shift = "morning", amountPaise = 1_000 }));
        var id = created.GetProperty("id").GetGuid();

        var responses = await Task.WhenAll(Enumerable.Range(1, 3).Select(i =>
            AdminSendAsync(HttpMethod.Put, $"/api/admin/deposits/{id}", new { amountPaise = 1_000 + i, reason = $"fix {i}" })));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var amount = Paise((await ShiftAsync(day, "morning")).GetProperty("deposit"), "amountPaise");
        Assert.InRange(amount, 1_001L, 1_003L);
    }

    [Fact]
    public async Task Correcting_a_deposit_requires_a_reason_and_valid_amount_and_known_id()
    {
        var day = NewDay();
        var created = await BodyAsync(await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits",
            new { date = $"{day:yyyy-MM-dd}", shift = "morning", amountPaise = 1_000 }));
        var id = created.GetProperty("id").GetGuid();

        var bodies = new object[]
        {
            new { amountPaise = 2_000 },
            new { amountPaise = 2_000, reason = "  " },
            new { amountPaise = 2_000, reason = new string('r', 501) },
            new { reason = "x" },
            new { amountPaise = -5, reason = "x" },
            new { amountPaise = 2_000, note = new string('n', 501), reason = "x" },
        };
        foreach (var body in bodies)
        {
            var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/deposits/{id}", body);
            Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (response.StatusCode, await CodeAsync(response)));
        }
        var unknown = await AdminSendAsync(HttpMethod.Put, $"/api/admin/deposits/{Guid.CreateVersion7()}", new { amountPaise = 1, reason = "x" });
        Assert.Equal((HttpStatusCode.NotFound, "NOT_FOUND"), (unknown.StatusCode, await CodeAsync(unknown)));
        Assert.Single(await AuditRowsAsync(id)); // only the Create row
        Assert.Equal(1_000, Paise((await ShiftAsync(day, "morning")).GetProperty("deposit"), "amountPaise"));
    }

    [Fact]
    public async Task Correcting_a_deposit_with_the_same_values_returns_200_without_audit()
    {
        var day = NewDay();
        var created = await BodyAsync(await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits",
            new { date = $"{day:yyyy-MM-dd}", shift = "evening", amountPaise = 1_000, note = "n" }));
        var id = created.GetProperty("id").GetGuid();

        var response = await AdminSendAsync(HttpMethod.Put, $"/api/admin/deposits/{id}", new { amountPaise = 1_000, note = "n", reason = "Check" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(await AuditRowsAsync(id));
    }
}
