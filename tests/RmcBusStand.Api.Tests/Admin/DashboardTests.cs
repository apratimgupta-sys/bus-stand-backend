using System.Net;
using System.Text.Json;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Admin;

/// <summary>
/// Seeded scenario for the dashboard tests: three days d0..d2 (d1 empty), three vehicle types, two officers,
/// one void, one fee-differs pass, two clock-suspect passes (one resolved to the server time, one to the device
/// time), deposits short / excess / settled / missing, and one pass in the previous period.
/// </summary>
public abstract class DashboardTestBase : AdminApiTestBase
{
    private static int _blockCounter;

    protected DashboardTestBase(PostgresFixture postgres, bool ticketEntries) : base(postgres, ticketEntries)
    {
    }

    /// <summary>Ten days of 2058 no other test uses; the scenario lives on days 5..7, its previous period on 2..4.</summary>
    protected static DateOnly NewBlock() => new DateOnly(2058, 1, 1).AddDays(Interlocked.Increment(ref _blockCounter) * 10);

    protected sealed record Scenario(DateOnly D0, DateOnly D1, DateOnly D2, Guid OfficerA, Guid OfficerB, string OfficerAName, string OfficerBName,
        Guid VoidPass, Guid FeeDiffersPass, string BikeReg, string TempoReg)
    {
        public string Range => $"from={D0:yyyy-MM-dd}&to={D2:yyyy-MM-dd}";
    }

    protected async Task<Scenario> SeedScenarioAsync()
    {
        var b = NewBlock();
        var (d0, d1, d2) = (b.AddDays(5), b.AddDays(6), b.AddDays(7));
        var car = (await SeedVehicleAsync(VehicleSeed.Car)).Id;
        var (tempo, tempoReg) = await SeedVehicleAsync(VehicleSeed.Tempo);
        var (bike, bikeReg) = await SeedVehicleAsync(VehicleSeed.Bike);
        var a = await SeedOfficerAsync();
        var o = await SeedOfficerAsync();

        // d0 morning: car 50 (A, 09:10), tempo 20 (B, 10:30), bike 10 voided (A, 11:00)
        await SeedPassAsync(car, a, d0, 5_000, Shift.Morning, at: AtIst(d0, 9, 10));
        await SeedPassAsync(tempo, o, d0, 2_000, Shift.Morning, at: AtIst(d0, 10, 30));
        var voided = await SeedPassAsync(bike, a, d0, 1_000, Shift.Morning, voided: true, at: AtIst(d0, 11, 0));
        // d0 evening: car 50 (B, 15:00), tempo 25 fee differs (A, 18:45)
        await SeedPassAsync(car, o, d0, 5_000, Shift.Evening, at: AtIst(d0, 15, 0));
        var differs = await SeedPassAsync(tempo, a, d0, 2_500, Shift.Evening, feeDiffers: true, at: AtIst(d0, 18, 45));
        // d2 morning: bike 15 (B, 07:05); bike 10 (A) device 08:40, received 4 days later (lagging: clock_suspect, device time)
        await SeedPassAsync(bike, o, d2, 1_500, Shift.Morning, at: AtIst(d2, 7, 5));
        await SeedPassAsync(bike, a, d2, 1_000, Shift.Morning, at: AtIst(d2, 8, 40), serverAt: AtIst(d2.AddDays(4), 12, 0), clockSuspect: true);
        // d2 evening: car 60 (A, 20:00); tempo 20 (B) with a reset device clock: received d2 21:15 (server time)
        await SeedPassAsync(car, a, d2, 6_000, Shift.Evening, at: AtIst(d2, 20, 0));
        await SeedPassAsync(tempo, o, d2, 2_000, Shift.Evening, at: AtIst(new DateOnly(2025, 6, 1), 3, 0),
            serverAt: AtIst(d2, 21, 15), clockSuspect: true);
        // previous period
        await SeedPassAsync(car, a, d0.AddDays(-1), 3_000, Shift.Morning);
        // tickets: d0 morning 100
        await SeedEntryAsync(d0, 10_000, Shift.Morning);

        string? nameA = null, nameB = null;
        await using (var db = Postgres.CreateDbContext())
        {
            nameA = db.Officers.Single(x => x.Id == a).Name;
            nameB = db.Officers.Single(x => x.Id == o).Name;
        }
        return new Scenario(d0, d1, d2, a, o, nameA, nameB, voided, differs, bikeReg, tempoReg);
    }

    protected async Task DepositAsync(DateOnly day, string shift, long amountPaise)
    {
        var response = await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits",
            new { date = $"{day:yyyy-MM-dd}", shift, amountPaise });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    protected async Task<JsonElement> DashboardAsync(string query)
    {
        var response = await AdminGetAsync($"/api/admin/dashboard?{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await BodyAsync(response);
    }

    protected static long L(JsonElement e, string name) => e.GetProperty(name).GetInt64();

    protected static int I(JsonElement e, string name) => e.GetProperty(name).GetInt32();

    protected static string S(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    protected static List<JsonElement> A(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
}

[Collection(PostgresCollection.Name)]
public class DashboardTests : DashboardTestBase
{
    public DashboardTests(PostgresFixture postgres) : base(postgres, ticketEntries: true)
    {
    }

    /// <summary>The scenario plus deposits: d0 morning short (expected 170 = 100 tickets + 70), d0 evening excess, d2 evening settled, d2 morning missing.</summary>
    private async Task<Scenario> SeedWithDepositsAsync()
    {
        var s = await SeedScenarioAsync();
        await DepositAsync(s.D0, "morning", 16_000);
        await DepositAsync(s.D0, "evening", 8_000);
        await DepositAsync(s.D2, "evening", 8_000);
        return s;
    }

    [Fact]
    public async Task Echoes_the_range_previous_period_bucket_and_ticket_switch()
    {
        var s = await SeedScenarioAsync();

        var body = await DashboardAsync(s.Range);

        Assert.Equal($"{s.D0:yyyy-MM-dd}", S(body, "from"));
        Assert.Equal($"{s.D2:yyyy-MM-dd}", S(body, "to"));
        Assert.Equal("day", S(body, "bucket"));
        Assert.Equal($"{s.D0.AddDays(-3):yyyy-MM-dd}", S(body.GetProperty("previous"), "from"));
        Assert.Equal($"{s.D0.AddDays(-1):yyyy-MM-dd}", S(body.GetProperty("previous"), "to"));
        Assert.True(body.GetProperty("ticketsIncluded").GetBoolean());
    }

    [Fact]
    public async Task Kpis_cover_non_voided_passes_deposits_and_issues()
    {
        var s = await SeedWithDepositsAsync();

        var k = (await DashboardAsync(s.Range)).GetProperty("kpis");

        Assert.Equal(25_000L, L(k, "collectionPaise"));
        Assert.Equal(8, I(k, "passes"));
        Assert.Equal(32_000L, L(k, "depositedPaise"));
        Assert.Equal(17_000L + 7_500 + 2_500 + 8_000, L(k, "expectedPaise"));
        Assert.Equal(-1_000L + 500 + 0, L(k, "differencePaise"));
        Assert.Equal(1, I(k, "shiftsNotDeposited")); // d2 morning; d1 had nothing to deposit
        Assert.Equal(1, I(k, "voids"));
        Assert.Equal(1, I(k, "feeDiffers"));
        Assert.Equal(10_000L, L(k, "ticketsPaise"));
    }

    [Fact]
    public async Task Previous_kpis_come_from_the_previous_period()
    {
        var s = await SeedScenarioAsync();

        var p = (await DashboardAsync(s.Range)).GetProperty("previousKpis");

        Assert.Equal(3_000L, L(p, "collectionPaise"));
        Assert.Equal(1, I(p, "passes"));
        Assert.Equal(0L, L(p, "depositedPaise"));
        Assert.Equal(3_000L, L(p, "expectedPaise"));
        Assert.Equal(1, I(p, "shiftsNotDeposited"));
        Assert.Equal(0, I(p, "voids"));
    }

    [Fact]
    public async Task Series_has_one_entry_per_day_including_the_empty_day()
    {
        var s = await SeedScenarioAsync();

        var series = A(await DashboardAsync(s.Range), "series");

        Assert.Equal([$"{s.D0:yyyy-MM-dd}", $"{s.D1:yyyy-MM-dd}", $"{s.D2:yyyy-MM-dd}"], series.Select(x => S(x, "start")).ToList());
        Assert.Equal([14_500L, 0L, 10_500L], series.Select(x => L(x, "collectionPaise")).ToList());
        Assert.Equal([4, 0, 4], series.Select(x => I(x, "passes")).ToList());
    }

    [Fact]
    public async Task By_hour_has_24_entries_from_the_resolved_instant_in_ist()
    {
        var s = await SeedScenarioAsync();

        var hours = A(await DashboardAsync(s.Range), "byHour");

        Assert.Equal(Enumerable.Range(0, 24).ToList(), hours.Select(h => I(h, "hour")).ToList());
        Assert.Equal(8, hours.Sum(h => I(h, "passes")));
        Assert.Equal(25_000L, hours.Sum(h => L(h, "collectionPaise")));
        var byHour = hours.ToDictionary(h => I(h, "hour"), h => I(h, "passes"));
        Assert.Equal(1, byHour[7]);
        Assert.Equal(1, byHour[8]);   // lagging clock-suspect pass: device time (not the server's 12:00)
        Assert.Equal(1, byHour[9]);
        Assert.Equal(1, byHour[10]);
        Assert.Equal(0, byHour[11]);  // the void
        Assert.Equal(0, byHour[12]);
        Assert.Equal(1, byHour[15]);
        Assert.Equal(1, byHour[18]);
        Assert.Equal(1, byHour[20]);
        Assert.Equal(1, byHour[21]);  // reset device clock: the server's receive time
        Assert.Equal(0, byHour[3]);
    }

    [Fact]
    public async Task By_hour_matches_business_date_resolve_instant_for_clock_suspect_passes()
    {
        var b = NewBlock();
        var day = b.AddDays(5);
        var vehicle = (await SeedVehicleAsync(VehicleSeed.Car)).Id;
        var officer = await SeedOfficerAsync();
        var cases = new (DateTimeOffset Device, DateTimeOffset Server)[]
        {
            (AtIst(day, 6, 0), AtIst(day, 6, 2)),                      // normal
            (AtIst(new DateOnly(2025, 3, 1), 23, 0), AtIst(day, 14, 0)), // reset clock
            (AtIst(day, 16, 30), AtIst(day, 16, 20)),                  // 10 min ahead
            (AtIst(day, 17, 0), AtIst(day, 16, 55)),                   // exactly 5 min ahead: device
            (AtIst(day, 4, 0), AtIst(day.AddDays(5), 9, 0)),           // lagging > 72 h: device
        };
        foreach (var (device, server) in cases)
        {
            var (date, suspect) = BusinessDate.Resolve(device, server, BusinessDate.DefaultMinDeviceTime);
            Assert.Equal(day, date);
            var instant = BusinessDate.ResolveInstant(device, server, BusinessDate.DefaultMinDeviceTime);
            await SeedPassAsync(vehicle, officer, day, 1_000, Shifts.ShiftOf(instant), at: device, serverAt: server, clockSuspect: suspect);
        }
        var expected = cases
            .Select(c => BusinessDate.ResolveInstant(c.Device, c.Server, BusinessDate.DefaultMinDeviceTime).ToOffset(new TimeSpan(5, 30, 0)).Hour)
            .GroupBy(h => h).ToDictionary(g => g.Key, g => g.Count());

        var hours = A(await DashboardAsync($"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}"), "byHour");

        foreach (var h in hours)
            Assert.Equal(expected.GetValueOrDefault(I(h, "hour")), I(h, "passes"));
    }

    [Fact]
    public async Task By_type_and_by_officer_are_sorted_by_collection_with_snapshot_names()
    {
        var s = await SeedScenarioAsync();

        var body = await DashboardAsync(s.Range);

        var types = A(body, "byType");
        Assert.Equal(["Car", "Tempo", "Bike"], types.Select(t => S(t, "name")).ToList());
        Assert.Equal([VehicleSeed.Car, VehicleSeed.Tempo, VehicleSeed.Bike], types.Select(t => t.GetProperty("vehicleTypeId").GetGuid()).ToList());
        Assert.Equal([16_000L, 6_500L, 2_500L], types.Select(t => L(t, "collectionPaise")).ToList());
        Assert.Equal([3, 3, 2], types.Select(t => I(t, "passes")).ToList());

        var officers = A(body, "byOfficer");
        Assert.Equal([s.OfficerA, s.OfficerB], officers.Select(o => o.GetProperty("officerId").GetGuid()).ToList());
        Assert.Equal([s.OfficerAName, s.OfficerBName], officers.Select(o => S(o, "name")).ToList());
        Assert.Equal([14_500L, 10_500L], officers.Select(o => L(o, "collectionPaise")).ToList());
        Assert.Equal([4, 4], officers.Select(o => I(o, "passes")).ToList());
    }

    [Fact]
    public async Task Type_and_officer_names_are_the_latest_snapshot()
    {
        var day = NewBlock().AddDays(5);
        var vehicle = (await SeedVehicleAsync(VehicleSeed.Car)).Id;
        var officer = await SeedOfficerAsync();
        var older = await SeedPassAsync(vehicle, officer, day, 1_000, Shift.Morning, at: AtIst(day, 8, 0));
        var newer = await SeedPassAsync(vehicle, officer, day, 1_000, Shift.Morning, at: AtIst(day, 9, 0));
        await using (var db = Postgres.CreateDbContext())
        {
            var o = db.VehiclePasses.Single(p => p.Id == older);
            o.VehicleTypeNameSnapshot = "Old car";
            o.OfficerNameSnapshot = "Old name";
            var n = db.VehiclePasses.Single(p => p.Id == newer);
            n.VehicleTypeNameSnapshot = "Car (new)";
            n.OfficerNameSnapshot = "New name";
            await db.SaveChangesAsync();
        }

        var body = await DashboardAsync($"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}");

        var type = Assert.Single(A(body, "byType"));
        Assert.Equal(("Car (new)", 2, 2_000L), (S(type, "name"), I(type, "passes"), L(type, "collectionPaise")));
        var off = Assert.Single(A(body, "byOfficer"));
        Assert.Equal(("New name", 2), (S(off, "name"), I(off, "passes")));
    }

    [Fact]
    public async Task Deposit_rows_follow_the_shift_summary_newest_first()
    {
        var s = await SeedWithDepositsAsync();

        var rows = A(await DashboardAsync(s.Range), "deposits");

        var keys = rows.Select(r => (S(r, "date"), S(r, "shift"))).ToList();
        Assert.Equal(
            [($"{s.D2:yyyy-MM-dd}", "evening"), ($"{s.D2:yyyy-MM-dd}", "morning"), ($"{s.D1:yyyy-MM-dd}", "evening"),
             ($"{s.D1:yyyy-MM-dd}", "morning"), ($"{s.D0:yyyy-MM-dd}", "evening"), ($"{s.D0:yyyy-MM-dd}", "morning")],
            keys);
        foreach (var day in new[] { s.D0, s.D1, s.D2 })
        {
            var summary = A(await BodyAsync(await AdminGetAsync($"/api/admin/shifts?date={day:yyyy-MM-dd}")), "shifts");
            foreach (var shift in summary)
            {
                var row = rows.Single(r => S(r, "date") == $"{day:yyyy-MM-dd}" && S(r, "shift") == S(shift, "shift"));
                Assert.Equal(L(shift, "expectedPaise"), L(row, "expectedPaise"));
                var deposit = shift.GetProperty("deposit");
                if (deposit.ValueKind == JsonValueKind.Null)
                {
                    Assert.Equal(JsonValueKind.Null, row.GetProperty("depositedPaise").ValueKind);
                    Assert.Equal(JsonValueKind.Null, row.GetProperty("differencePaise").ValueKind);
                }
                else
                {
                    Assert.Equal(L(deposit, "amountPaise"), L(row, "depositedPaise"));
                    Assert.Equal(L(shift, "differencePaise"), L(row, "differencePaise"));
                }
            }
        }
        var d0Morning = rows.Single(r => S(r, "date") == $"{s.D0:yyyy-MM-dd}" && S(r, "shift") == "morning");
        Assert.Equal((17_000L, 16_000L, -1_000L), (L(d0Morning, "expectedPaise"), L(d0Morning, "depositedPaise"), L(d0Morning, "differencePaise")));
    }

    [Fact]
    public async Task Collection_reconciles_with_the_daily_record_totals()
    {
        var s = await SeedScenarioAsync();

        var collection = L((await DashboardAsync(s.Range)).GetProperty("kpis"), "collectionPaise");

        long sum = 0;
        foreach (var day in new[] { s.D0, s.D1, s.D2 })
            sum += L((await BodyAsync(await AdminGetAsync($"/api/admin/passes?date={day:yyyy-MM-dd}"))).GetProperty("totals"), "feePaise");
        Assert.Equal(sum, collection);
    }

    [Fact]
    public async Task Issues_list_the_void_and_the_fee_differs_pass_latest_first()
    {
        var s = await SeedScenarioAsync();

        var issues = A(await DashboardAsync(s.Range), "issues");

        Assert.Equal(2, issues.Count);
        var (first, second) = (issues[0], issues[1]);
        Assert.Equal(s.FeeDiffersPass, first.GetProperty("passId").GetGuid());
        Assert.Equal(("feeDiffers", $"{s.D0:yyyy-MM-dd}", "18:45", s.TempoReg, "Tempo", 2_500L, s.OfficerAName),
            (S(first, "kind"), S(first, "date"), S(first, "time"), S(first, "regNo"), S(first, "type"), L(first, "feePaise"), S(first, "officer")));
        Assert.Equal(s.VoidPass, second.GetProperty("passId").GetGuid());
        Assert.Equal(("void", "11:00", s.BikeReg, "Bike", 1_000L), (S(second, "kind"), S(second, "time"), S(second, "regNo"), S(second, "type"), L(second, "feePaise")));
    }

    [Fact]
    public async Task A_pass_without_a_registration_counts_and_lists_with_a_null_regNo()
    {
        var day = NewBlock().AddDays(6);
        var officer = await SeedOfficerAsync();
        await SeedPassAsync(null, officer, day, 5_000, Shift.Morning, typeId: VehicleSeed.Car);
        var voided = await SeedPassAsync(null, officer, day, 2_000, Shift.Morning, voided: true, typeId: VehicleSeed.Tempo);

        var body = await DashboardAsync($"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}");

        Assert.Equal((5_000L, 1L), (L(body.GetProperty("kpis"), "collectionPaise"), L(body.GetProperty("kpis"), "passes")));
        var issue = Assert.Single(A(body, "issues"));
        Assert.Equal(voided, issue.GetProperty("passId").GetGuid());
        Assert.Equal(JsonValueKind.Null, issue.GetProperty("regNo").ValueKind);
    }

    [Fact]
    public async Task Issues_are_capped_at_the_latest_20()
    {
        var day = NewBlock().AddDays(5);
        var vehicle = (await SeedVehicleAsync(VehicleSeed.Car)).Id;
        var officer = await SeedOfficerAsync();
        for (var i = 0; i < 23; i++)
            await SeedPassAsync(vehicle, officer, day, 1_000, Shift.Morning, voided: true, at: AtIst(day, 6, i));

        var body = await DashboardAsync($"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}");

        var issues = A(body, "issues");
        Assert.Equal(20, issues.Count);
        Assert.Equal("06:22", S(issues[0], "time"));
        Assert.Equal("06:03", S(issues[^1], "time"));
        Assert.Equal(23, I(body.GetProperty("kpis"), "voids"));
        Assert.Equal(0, I(body.GetProperty("kpis"), "passes"));
    }

    [Fact]
    public async Task Type_filter_narrows_passes_but_not_deposits()
    {
        var s = await SeedWithDepositsAsync();

        var body = await DashboardAsync($"{s.Range}&vehicleTypeId={VehicleSeed.Car}");

        var k = body.GetProperty("kpis");
        Assert.Equal((16_000L, 3), (L(k, "collectionPaise"), I(k, "passes")));
        Assert.Equal((32_000L, 35_000L, -500L), (L(k, "depositedPaise"), L(k, "expectedPaise"), L(k, "differencePaise")));
        Assert.Equal(6, A(body, "deposits").Count);
        Assert.Equal(["Car"], A(body, "byType").Select(t => S(t, "name")).ToList());
        Assert.Equal(3, A(body, "byHour").Sum(h => I(h, "passes")));
        Assert.Empty(A(body, "issues")); // the void is a bike, the fee-differs a tempo
    }

    [Fact]
    public async Task Type_filter_takes_several_values()
    {
        var s = await SeedScenarioAsync();

        var k = (await DashboardAsync($"{s.Range}&vehicleTypeId={VehicleSeed.Car}&vehicleTypeId={VehicleSeed.Bike}")).GetProperty("kpis");

        Assert.Equal((18_500L, 5, 1), (L(k, "collectionPaise"), I(k, "passes"), I(k, "voids")));
    }

    [Fact]
    public async Task Officer_filter_narrows_passes_but_not_deposits()
    {
        var s = await SeedWithDepositsAsync();

        var body = await DashboardAsync($"{s.Range}&officerId={s.OfficerA}");

        var k = body.GetProperty("kpis");
        Assert.Equal((14_500L, 4), (L(k, "collectionPaise"), I(k, "passes")));
        Assert.Equal(32_000L, L(k, "depositedPaise"));
        Assert.Equal([s.OfficerA], A(body, "byOfficer").Select(o => o.GetProperty("officerId").GetGuid()).ToList());

        var both = (await DashboardAsync($"{s.Range}&officerId={s.OfficerA}&officerId={s.OfficerB}")).GetProperty("kpis");
        Assert.Equal(25_000L, L(both, "collectionPaise"));
    }

    [Fact]
    public async Task Shift_filter_narrows_passes_and_deposits()
    {
        var s = await SeedWithDepositsAsync();

        var body = await DashboardAsync($"{s.Range}&shift=morning");

        var k = body.GetProperty("kpis");
        Assert.Equal((9_500L, 4), (L(k, "collectionPaise"), I(k, "passes")));
        Assert.Equal((16_000L, 17_000L + 2_500L, -1_000L, 1), (L(k, "depositedPaise"), L(k, "expectedPaise"), L(k, "differencePaise"), I(k, "shiftsNotDeposited")));
        Assert.Equal(10_000L, L(k, "ticketsPaise"));
        var deposits = A(body, "deposits");
        Assert.Equal(3, deposits.Count);
        Assert.All(deposits, d => Assert.Equal("morning", S(d, "shift")));
        Assert.Equal(0, A(body, "byHour").Where(h => I(h, "hour") >= 13).Sum(h => I(h, "passes")));

        var evening = (await DashboardAsync($"{s.Range}&shift=evening")).GetProperty("kpis");
        Assert.Equal((15_500L, 4, 0L), (L(evening, "collectionPaise"), I(evening, "passes"), L(evening, "ticketsPaise")));
    }

    [Theory]
    [InlineData("vehicleTypeId=00000000-0000-0000-0000-000000000099")]
    [InlineData("officerId=00000000-0000-0000-0000-000000000099")]
    [InlineData("vehicleTypeId=not-a-guid")]
    [InlineData("officerId=")]
    [InlineData("shift=night")]
    public async Task Bad_filters_are_400(string filter)
    {
        var day = NewBlock();

        var response = await AdminGetAsync($"/api/admin/dashboard?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}&{filter}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(response));
    }

    [Theory]
    [InlineData("to=2059-12-31")]
    [InlineData("from=2059-12-31")]
    [InlineData("from=2059-12-3x&to=2059-12-31")]
    [InlineData("from=2059-12-31&to=2059-12-30")]
    [InlineData("from=2060-01-01&to=2060-01-02")] // to after today (IST)
    [InlineData("from=2058-12-30&to=2059-12-31")] // 367 days
    [InlineData("from=2019-12-31&to=2020-01-02")]
    public async Task Bad_ranges_are_400(string query)
    {
        var response = await AdminGetAsync($"/api/admin/dashboard?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(response));
    }

    [Fact]
    public async Task Today_is_allowed()
    {
        var body = await DashboardAsync("from=2060-01-01&to=2060-01-01");

        Assert.Equal("2060-01-01", S(body, "to"));
    }

    [Fact]
    public async Task Week_buckets_start_on_monday_include_empty_weeks_and_sum_to_the_collection()
    {
        var body = await DashboardAsync("from=2059-01-01&to=2059-03-31");

        Assert.Equal("week", S(body, "bucket"));
        var starts = A(body, "series").Select(x => DateOnly.Parse(S(x, "start"))).ToList();
        Assert.Equal(new DateOnly(2058, 12, 30), starts[0]); // 2059-01-01 is a Wednesday
        Assert.All(starts, d => Assert.Equal(DayOfWeek.Monday, d.DayOfWeek));
        Assert.Equal(new DateOnly(2059, 3, 31), starts[^1]);
        Assert.Equal(14, starts.Count);
        Assert.Equal(L(body.GetProperty("kpis"), "collectionPaise"), A(body, "series").Sum(x => L(x, "collectionPaise")));
    }

    [Fact]
    public async Task Month_buckets_cover_a_year()
    {
        var s = await SeedScenarioAsync();
        var from = new DateOnly(s.D0.Year, 1, 1);

        var body = await DashboardAsync($"from={from:yyyy-MM-dd}&to={from.AddYears(1).AddDays(-1):yyyy-MM-dd}");

        Assert.Equal("month", S(body, "bucket"));
        var series = A(body, "series");
        Assert.Equal(12, series.Count);
        Assert.All(series, x => Assert.Equal(1, DateOnly.Parse(S(x, "start")).Day));
        Assert.Equal(L(body.GetProperty("kpis"), "collectionPaise"), series.Sum(x => L(x, "collectionPaise")));
        Assert.Equal(I(body.GetProperty("kpis"), "passes"), series.Sum(x => I(x, "passes")));
        Assert.Equal(365 * 2, A(body, "deposits").Count);
    }

    [Fact]
    public async Task Officer_is_403_and_anonymous_is_401()
    {
        var url = "/api/admin/dashboard?from=2059-01-01&to=2059-01-02";

        Assert.Equal(HttpStatusCode.Forbidden, (await OfficerSendAsync(HttpMethod.Get, url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync(url)).StatusCode);
    }
}

/// <summary>Features:TicketEntries off: tickets are left out of the expected cash, as in the Daily record.</summary>
[Collection(PostgresCollection.Name)]
public class DashboardTicketsOffTests : DashboardTestBase
{
    public DashboardTicketsOffTests(PostgresFixture postgres) : base(postgres, ticketEntries: false)
    {
    }

    [Fact]
    public async Task Tickets_are_not_included_and_expected_is_the_passes_only()
    {
        var s = await SeedScenarioAsync();
        await DepositAsync(s.D0, "morning", 6_000);

        var body = await DashboardAsync(s.Range);

        Assert.False(body.GetProperty("ticketsIncluded").GetBoolean());
        var k = body.GetProperty("kpis");
        Assert.Equal(25_000L, L(k, "collectionPaise"));
        Assert.Equal(25_000L, L(k, "expectedPaise"));
        Assert.Equal(-1_000L, L(k, "differencePaise"));
        var d0Morning = A(body, "deposits").Single(r => S(r, "date") == $"{s.D0:yyyy-MM-dd}" && S(r, "shift") == "morning");
        Assert.Equal((7_000L, -1_000L), (L(d0Morning, "expectedPaise"), L(d0Morning, "differencePaise")));
    }
}
