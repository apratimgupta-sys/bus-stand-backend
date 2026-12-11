using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Admin;

/// <summary>Features:TicketEntries off (the default): expected cash is the vehicle passes only; ticketsPaise stays the real total.</summary>
[Collection(PostgresCollection.Name)]
public class ShiftSummaryTicketsOffTests : AdminApiTestBase
{
    public ShiftSummaryTicketsOffTests(PostgresFixture postgres) : base(postgres, ticketEntries: false)
    {
    }

    private static long Paise(JsonElement e, string name) => e.GetProperty(name).GetInt64();

    private async Task<JsonElement> ShiftAsync(DateOnly day, string shift)
    {
        var response = await AdminGetAsync($"/api/admin/shifts?date={day:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await BodyAsync(response)).GetProperty("shifts").EnumerateArray().Single(s => s.GetProperty("shift").GetString() == shift);
    }

    [Fact]
    public async Task Expected_is_the_passes_only_and_tickets_are_still_reported()
    {
        var day = NewDay();
        var vehicle = (await SeedVehicleAsync(VehicleSeed.Car)).Id;
        var officer = await SeedOfficerAsync();
        await SeedEntryAsync(day, 10_000, Shift.Morning);
        await SeedEntryAsync(day, 4_000, Shift.Evening);
        await SeedPassAsync(vehicle, officer, day, 5_000, Shift.Morning);
        await SeedPassAsync(vehicle, officer, day, 7_000, Shift.Evening);

        var m = await ShiftAsync(day, "morning");
        var e = await ShiftAsync(day, "evening");

        Assert.Equal((10_000L, 5_000L, 5_000L), (Paise(m, "ticketsPaise"), Paise(m, "passesPaise"), Paise(m, "expectedPaise")));
        Assert.Equal((4_000L, 7_000L, 7_000L), (Paise(e, "ticketsPaise"), Paise(e, "passesPaise"), Paise(e, "expectedPaise")));
    }

    [Fact]
    public async Task Deposit_difference_expected_at_recording_and_changed_since_deposit_use_the_passes_only()
    {
        var day = NewDay();
        var vehicle = (await SeedVehicleAsync(VehicleSeed.Car)).Id;
        var officer = await SeedOfficerAsync();
        await SeedEntryAsync(day, 10_000, Shift.Morning);
        await SeedPassAsync(vehicle, officer, day, 5_000, Shift.Morning);

        var response = await AdminSendAsync(HttpMethod.Post, "/api/admin/deposits",
            new { date = $"{day:yyyy-MM-dd}", shift = "morning", amountPaise = 4_000 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(5_000L, Paise(await BodyAsync(response), "expectedAtRecordingPaise"));
        var morning = await ShiftAsync(day, "morning");
        Assert.Equal((-1_000L, 0L), (Paise(morning, "differencePaise"), Paise(morning, "changedSinceDepositPaise")));
        await using var db = Postgres.CreateDbContext();
        Assert.Equal(50.00m, (await db.ShiftDeposits.AsNoTracking().SingleAsync(d => d.BusinessDate == day)).ExpectedAtRecording);

        // A late ticket does not move the shift; a late pass does.
        await SeedEntryAsync(day, 2_500, Shift.Morning);
        Assert.Equal(0L, Paise(await ShiftAsync(day, "morning"), "changedSinceDepositPaise"));
        await SeedPassAsync(vehicle, officer, day, 2_000, Shift.Morning);
        Assert.Equal(2_000L, Paise(await ShiftAsync(day, "morning"), "changedSinceDepositPaise"));
    }
}
