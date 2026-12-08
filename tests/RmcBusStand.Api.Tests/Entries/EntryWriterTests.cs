using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Entries;

[Collection(PostgresCollection.Name)]
public class EntryWriterTests
{
    // FakeClock default: 2026-12-03 10:00Z = 15:30 IST, so "today" is 3 Dec.
    private static readonly DateOnly Today = new(2026, 12, 3);
    private static readonly DateOnly Yesterday = new(2026, 12, 2);

    private static readonly Actor OfficerActor = new(Role.Officer, "device-1", "Rakesh Kumar");
    private static readonly Actor AdminActor = new(Role.Admin, "admin-web", null);

    private readonly PostgresFixture _postgres;
    private readonly FakeClock _clock = new();
    private readonly EntryOptions _entryOptions = new();

    public EntryWriterTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    // ---- create ----

    [Fact]
    public async Task Create_writes_snapshots_and_summary_row()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, tickets: 42, amountPaise: 1_260_000);

        var result = await CreateAsync(command);

        Assert.Equal(WriteResult.Accepted, result);
        var entry = await EntryAsync(command.Id);
        Assert.Equal(bus.RegNo, entry.RegNoSnapshot);
        Assert.Equal(bus.BusType, entry.BusTypeSnapshot);
        Assert.Equal(officer.Name, entry.OfficerNameSnapshot);
        Assert.Equal(42, entry.Tickets);
        Assert.Equal(12600.00m, entry.Amount);
        Assert.Equal(Today, entry.BusinessDate);
        Assert.False(entry.ClockSuspect);
        Assert.False(entry.IsVoided);
        Assert.Equal(_clock.UtcNow, entry.ServerReceivedAt);
        Assert.Equal(_clock.UtcNow, entry.UpdatedAt);
        Assert.Equal("device-1", entry.DeviceId);

        var summary = await SummaryAsync(Today, bus.Id);
        Assert.NotNull(summary);
        Assert.Equal((1, 42, 12600.00m, BusType.Interstate), (summary.EntryCount, summary.TicketsTotal, summary.AmountTotal, summary.BusType));

        var audit = Assert.Single(await AuditAsync(command.Id));
        Assert.Equal("Create", audit.Action);
        Assert.Equal("Officer", audit.ActorRole);
        Assert.Equal("Rakesh Kumar", audit.OfficerName);
        Assert.Equal("device-1", audit.DeviceId);
        Assert.Empty(Fields(audit.OldValues));
        var created = Fields(audit.NewValues);
        Assert.Equal("42", created["tickets"]);
        Assert.Equal("1260000", created["amountPaise"]);
        Assert.Equal($"\"{bus.Id}\"", created["busId"]);
    }

    [Fact]
    public async Task Create_same_id_twice_returns_Duplicate_and_summary_unchanged()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, tickets: 42, amountPaise: 1_260_000);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        var again = await CreateAsync(command with { Tickets = 99, AmountPaise = 1 });

        Assert.Equal(WriteResult.Duplicate, again);
        var summary = await SummaryAsync(Today, bus.Id);
        Assert.NotNull(summary);
        Assert.Equal((1, 42, 12600.00m), (summary.EntryCount, summary.TicketsTotal, summary.AmountTotal));
        Assert.Equal(42, (await EntryAsync(command.Id)).Tickets);
        Assert.Single(await AuditAsync(command.Id));
    }

    [Fact]
    public async Task Two_entries_same_bus_same_day_add_up_in_summary()
    {
        var (bus, officer) = await SeedAsync();

        Assert.Equal(WriteResult.Accepted, await CreateAsync(NewCreate(bus, officer, tickets: 42, amountPaise: 1_260_000)));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(NewCreate(bus, officer, tickets: 10, amountPaise: 300_050)));

        var summary = await SummaryAsync(Today, bus.Id);
        Assert.NotNull(summary);
        Assert.Equal((2, 52, 15600.50m), (summary.EntryCount, summary.TicketsTotal, summary.AmountTotal));
    }

    [Fact]
    public async Task Device_time_six_minutes_ahead_sets_clock_suspect_and_uses_server_date()
    {
        // Server 23:57 IST on 3 Dec; device says 00:03 IST on 4 Dec.
        _clock.UtcNow = new DateTimeOffset(2026, 12, 3, 18, 27, 0, TimeSpan.Zero);
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, deviceCreatedAt: _clock.UtcNow.AddMinutes(6));

        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        var entry = await EntryAsync(command.Id);
        Assert.True(entry.ClockSuspect);
        Assert.Equal(Today, entry.BusinessDate);
        Assert.NotNull(await SummaryAsync(Today, bus.Id));
    }

    [Theory]
    [InlineData("2026-12-03T07:29:59Z", Shift.Morning)] // 12:59:59 IST
    [InlineData("2026-12-03T07:30:00Z", Shift.Evening)] // 13:00:00 IST
    public async Task Create_sets_shift_from_the_device_time_when_the_clock_is_trusted(string deviceUtc, Shift expected)
    {
        _clock.UtcNow = DateTimeOffset.Parse(deviceUtc).AddMinutes(1);
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, deviceCreatedAt: DateTimeOffset.Parse(deviceUtc));

        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        var entry = await EntryAsync(command.Id);
        Assert.False(entry.ClockSuspect);
        Assert.Equal(expected, entry.Shift);
    }

    [Fact]
    public async Task Create_sets_shift_from_the_server_time_when_the_clock_is_suspect()
    {
        // Server 10:00Z = 15:30 IST (evening). A reset device clock says 1970 (04:00 IST would be morning).
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, deviceCreatedAt: DateTimeOffset.UnixEpoch.AddHours(-1).AddMinutes(30));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));
        var entry = await EntryAsync(command.Id);
        Assert.True(entry.ClockSuspect);
        Assert.Equal(Shift.Evening, entry.Shift);

        // Server 03:00Z = 08:30 IST (morning), device far in the future (evening).
        _clock.UtcNow = new DateTimeOffset(2026, 12, 3, 3, 0, 0, TimeSpan.Zero);
        var ahead = NewCreate(bus, officer, deviceCreatedAt: _clock.UtcNow.AddHours(6));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(ahead));
        var aheadEntry = await EntryAsync(ahead.Id);
        Assert.True(aheadEntry.ClockSuspect);
        Assert.Equal(Shift.Morning, aheadEntry.Shift);
    }

    [Fact]
    public async Task Create_more_than_72h_behind_takes_shift_from_the_device_time_like_the_date()
    {
        // Server 10:00Z (evening). Device 80h earlier = 02:00Z... pick a device time of 03:00Z (08:30 IST, morning).
        _clock.UtcNow = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, deviceCreatedAt: new DateTimeOffset(2026, 11, 29, 3, 0, 0, TimeSpan.Zero));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));
        var entry = await EntryAsync(command.Id);
        Assert.Equal((new DateOnly(2026, 11, 29), true, Shift.Morning), (entry.BusinessDate, entry.ClockSuspect, entry.Shift));
    }

    [Fact]
    public async Task Device_clock_before_the_floor_uses_server_date_and_sets_clock_suspect()
    {
        // A phone whose clock reset to 1970 after a flat battery.
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, deviceCreatedAt: DateTimeOffset.UnixEpoch);

        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        var entry = await EntryAsync(command.Id);
        Assert.Equal((Today, true), (entry.BusinessDate, entry.ClockSuspect));
        Assert.Equal(DateTimeOffset.UnixEpoch, entry.DeviceCreatedAt);
        Assert.NotNull(await SummaryAsync(Today, bus.Id));
    }

    [Fact]
    public async Task Device_clock_more_than_72h_behind_keeps_device_date_and_sets_clock_suspect()
    {
        var (bus, officer) = await SeedAsync();
        var old = NewCreate(bus, officer, deviceCreatedAt: _clock.UtcNow.AddHours(-72).AddSeconds(-1));
        var recent = NewCreate(bus, officer, deviceCreatedAt: _clock.UtcNow.AddHours(-72));

        Assert.Equal(WriteResult.Accepted, await CreateAsync(old));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(recent));

        Assert.Equal((new DateOnly(2026, 11, 30), true), ((await EntryAsync(old.Id)).BusinessDate, (await EntryAsync(old.Id)).ClockSuspect));
        Assert.Equal((new DateOnly(2026, 11, 30), false), ((await EntryAsync(recent.Id)).BusinessDate, (await EntryAsync(recent.Id)).ClockSuspect));
    }

    [Fact]
    public async Task Configured_floor_replaces_the_default()
    {
        _entryOptions.MinDeviceTime = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(5.5));
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, deviceCreatedAt: new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        Assert.Equal((Today, true), ((await EntryAsync(command.Id)).BusinessDate, (await EntryAsync(command.Id)).ClockSuspect));
    }

    [Fact]
    public async Task Floor_is_read_from_Entries_MinDeviceTime_setting()
    {
        await using var factory = new ApiFactory(_postgres.ConnectionString);
        await using var configured = factory.WithWebHostBuilder(b => b.UseSetting("Entries:MinDeviceTime", "2026-06-01T00:00:00+05:30"));

        Assert.Equal(BusinessDate.DefaultMinDeviceTime, factory.Services.GetRequiredService<IOptions<EntryOptions>>().Value.MinDeviceTime);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.FromHours(5.5)),
            configured.Services.GetRequiredService<IOptions<EntryOptions>>().Value.MinDeviceTime);
    }

    [Fact]
    public async Task Create_normalises_device_time_with_offset_to_utc()
    {
        var (bus, officer) = await SeedAsync();
        var ist = new DateTimeOffset(2026, 12, 3, 15, 0, 0, TimeSpan.FromHours(5.5));
        var command = NewCreate(bus, officer, deviceCreatedAt: ist);

        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        var entry = await EntryAsync(command.Id);
        Assert.Equal(ist, entry.DeviceCreatedAt);
        Assert.Equal(Today, entry.BusinessDate);
    }

    [Fact]
    public async Task Create_rejects_negative_values_and_unknown_bus_or_officer_with_VALIDATION()
    {
        var (bus, officer) = await SeedAsync();

        Assert.Equal(WriteResult.Rejected("VALIDATION"), await CreateAsync(NewCreate(bus, officer, tickets: -1)));
        Assert.Equal(WriteResult.Rejected("VALIDATION"), await CreateAsync(NewCreate(bus, officer, amountPaise: -1)));
        Assert.Equal(WriteResult.Rejected("VALIDATION"),
            await CreateAsync(NewCreate(bus, officer) with { BusId = Guid.CreateVersion7() }));
        Assert.Equal(WriteResult.Rejected("VALIDATION"),
            await CreateAsync(NewCreate(bus, officer) with { OfficerId = Guid.CreateVersion7() }));

        Assert.Null(await SummaryAsync(Today, bus.Id));
    }

    [Fact]
    public async Task Changing_bus_type_later_leaves_old_entry_snapshot_alone()
    {
        var (bus, officer) = await SeedAsync(BusType.Interstate);
        var first = NewCreate(bus, officer);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(first));

        await using (var db = _postgres.CreateDbContext())
        {
            var stored = await db.Buses.SingleAsync(b => b.Id == bus.Id);
            stored.BusType = BusType.Intrastate;
            await db.SaveChangesAsync();
        }

        var second = NewCreate(bus, officer);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(second));

        Assert.Equal(BusType.Interstate, (await EntryAsync(first.Id)).BusTypeSnapshot);
        Assert.Equal(BusType.Intrastate, (await EntryAsync(second.Id)).BusTypeSnapshot);
    }

    // ---- update ----

    [Fact]
    public async Task Officer_update_today_changes_summary_and_audits_only_changed_fields()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, tickets: 42, amountPaise: 1_260_000);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(5);

        var result = await UpdateAsync(command.Id, new EntryChange(bus.Id, 40, 1_260_000), OfficerActor, null);

        Assert.Equal(WriteResult.Accepted, result);
        var entry = await EntryAsync(command.Id);
        Assert.Equal(40, entry.Tickets);
        Assert.Equal(_clock.UtcNow, entry.UpdatedAt);
        var summary = await SummaryAsync(Today, bus.Id);
        Assert.NotNull(summary);
        Assert.Equal((1, 40, 12600.00m), (summary.EntryCount, summary.TicketsTotal, summary.AmountTotal));

        var audit = Assert.Single(await AuditAsync(command.Id), a => a.Action == "Update");
        Assert.Equal(new Dictionary<string, string> { ["tickets"] = "42" }, Fields(audit.OldValues));
        Assert.Equal(new Dictionary<string, string> { ["tickets"] = "40" }, Fields(audit.NewValues));
        Assert.Equal("Officer", audit.ActorRole);
        Assert.Equal("Rakesh Kumar", audit.OfficerName);
    }

    [Fact]
    public async Task Officer_update_on_yesterdays_entry_returns_DAY_LOCKED_and_changes_nothing()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, tickets: 42, amountPaise: 1_260_000, deviceCreatedAt: _clock.UtcNow.AddDays(-1));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        var result = await UpdateAsync(command.Id, new EntryChange(null, 40, null), OfficerActor, "typo");

        Assert.Equal(WriteResult.Rejected("DAY_LOCKED"), result);
        Assert.Equal(42, (await EntryAsync(command.Id)).Tickets);
        var summary = await SummaryAsync(Yesterday, bus.Id);
        Assert.NotNull(summary);
        Assert.Equal(42, summary.TicketsTotal);
        Assert.DoesNotContain(await AuditAsync(command.Id), a => a.Action != "Create");
    }

    [Fact]
    public async Task Admin_update_on_yesterdays_entry_with_reason_succeeds_with_AdminUpdate_audit()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, tickets: 42, amountPaise: 1_260_000, deviceCreatedAt: _clock.UtcNow.AddDays(-1));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        var result = await UpdateAsync(command.Id, new EntryChange(null, null, 1_200_000), AdminActor, "Receipt says 12000");

        Assert.Equal(WriteResult.Accepted, result);
        Assert.Equal(12000.00m, (await EntryAsync(command.Id)).Amount);
        var summary = await SummaryAsync(Yesterday, bus.Id);
        Assert.NotNull(summary);
        Assert.Equal(12000.00m, summary.AmountTotal);

        var audit = Assert.Single(await AuditAsync(command.Id), a => a.Action == "AdminUpdate");
        Assert.Equal("Admin", audit.ActorRole);
        Assert.Equal("Receipt says 12000", audit.Reason);
        Assert.Equal("admin-web", audit.DeviceId);
        Assert.Equal(new Dictionary<string, string> { ["amountPaise"] = "1260000" }, Fields(audit.OldValues));
        Assert.Equal(new Dictionary<string, string> { ["amountPaise"] = "1200000" }, Fields(audit.NewValues));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Admin_update_without_reason_returns_VALIDATION(string? reason)
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, tickets: 42);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        var result = await UpdateAsync(command.Id, new EntryChange(null, 40, null), AdminActor, reason);

        Assert.Equal(WriteResult.Rejected("VALIDATION"), result);
        Assert.Equal(42, (await EntryAsync(command.Id)).Tickets);
    }

    [Fact]
    public async Task Moving_entry_to_another_bus_recomputes_both_summary_rows()
    {
        var (busA, officer) = await SeedAsync(BusType.Interstate);
        var busB = await SeedBusAsync(BusType.Intrastate);
        var stays = NewCreate(busA, officer, tickets: 10, amountPaise: 300_000);
        var moves = NewCreate(busA, officer, tickets: 42, amountPaise: 1_260_000);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(stays));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(moves));

        var result = await UpdateAsync(moves.Id, new EntryChange(busB.Id, null, null), OfficerActor, null);

        Assert.Equal(WriteResult.Accepted, result);
        var a = await SummaryAsync(Today, busA.Id);
        var b = await SummaryAsync(Today, busB.Id);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Equal((1, 10, 3000.00m), (a.EntryCount, a.TicketsTotal, a.AmountTotal));
        Assert.Equal((1, 42, 12600.00m, BusType.Intrastate), (b.EntryCount, b.TicketsTotal, b.AmountTotal, b.BusType));

        var entry = await EntryAsync(moves.Id);
        Assert.Equal(busB.Id, entry.BusId);
        Assert.Equal(busB.RegNo, entry.RegNoSnapshot);
        Assert.Equal(BusType.Intrastate, entry.BusTypeSnapshot);

        // Moving the last entry off a bus deletes that bus's row.
        Assert.Equal(WriteResult.Accepted, await UpdateAsync(stays.Id, new EntryChange(busB.Id, null, null), OfficerActor, null));
        Assert.Null(await SummaryAsync(Today, busA.Id));
        var both = await SummaryAsync(Today, busB.Id);
        Assert.NotNull(both);
        Assert.Equal((2, 52, 15600.00m), (both.EntryCount, both.TicketsTotal, both.AmountTotal));
    }

    [Fact]
    public async Task Update_on_voided_entry_returns_VALIDATION()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, tickets: 42);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));
        Assert.Equal(WriteResult.Accepted, await VoidAsync(command.Id, "Entered twice", OfficerActor));

        Assert.Equal(WriteResult.Rejected("VALIDATION"),
            await UpdateAsync(command.Id, new EntryChange(null, 40, null), OfficerActor, null));
        Assert.Equal(WriteResult.Rejected("VALIDATION"),
            await UpdateAsync(command.Id, new EntryChange(null, 40, null), AdminActor, "fix"));
        Assert.Equal(42, (await EntryAsync(command.Id)).Tickets);
    }

    [Fact]
    public async Task Void_of_already_voided_entry_returns_Duplicate_without_audit_even_when_day_locked()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, deviceCreatedAt: _clock.UtcNow.AddDays(-1));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));
        Assert.Equal(WriteResult.Accepted, await VoidAsync(command.Id, "Entered twice", AdminActor));
        var auditBefore = (await AuditAsync(command.Id)).Count;

        Assert.Equal(WriteResult.Duplicate, await VoidAsync(command.Id, "Entered twice", OfficerActor));
        Assert.Equal(WriteResult.Duplicate, await VoidAsync(command.Id, "again", AdminActor));

        var entry = await EntryAsync(command.Id);
        Assert.Equal((true, "Entered twice"), (entry.IsVoided, entry.VoidReason));
        Assert.Equal(auditBefore, (await AuditAsync(command.Id)).Count);
    }

    [Fact]
    public async Task Update_with_values_equal_to_current_returns_Duplicate_without_audit_even_when_day_locked_or_voided()
    {
        var (bus, officer) = await SeedAsync();
        var locked = NewCreate(bus, officer, tickets: 42, amountPaise: 1_260_000, deviceCreatedAt: _clock.UtcNow.AddDays(-1));
        var voided = NewCreate(bus, officer, tickets: 7, amountPaise: 21_000);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(locked));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(voided));
        Assert.Equal(WriteResult.Accepted, await VoidAsync(voided.Id, "Entered twice", OfficerActor));

        Assert.Equal(WriteResult.Duplicate,
            await UpdateAsync(locked.Id, new EntryChange(bus.Id, 42, 1_260_000), OfficerActor, null));
        Assert.Equal(WriteResult.Duplicate,
            await UpdateAsync(locked.Id, new EntryChange(null, 42, null), AdminActor, "same"));
        Assert.Equal(WriteResult.Duplicate,
            await UpdateAsync(voided.Id, new EntryChange(null, 7, 21_000), OfficerActor, null));

        Assert.DoesNotContain(await AuditAsync(locked.Id), a => a.Action != "Create");
        Assert.DoesNotContain(await AuditAsync(voided.Id), a => a.Action is "Update" or "AdminUpdate");
    }

    [Fact]
    public async Task Update_rejects_negative_values_and_unknown_bus_with_VALIDATION()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, tickets: 42);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        Assert.Equal(WriteResult.Rejected("VALIDATION"),
            await UpdateAsync(command.Id, new EntryChange(null, -1, null), OfficerActor, null));
        Assert.Equal(WriteResult.Rejected("VALIDATION"),
            await UpdateAsync(command.Id, new EntryChange(null, null, -1), OfficerActor, null));
        Assert.Equal(WriteResult.Rejected("VALIDATION"),
            await UpdateAsync(command.Id, new EntryChange(Guid.CreateVersion7(), null, null), OfficerActor, null));

        var entry = await EntryAsync(command.Id);
        Assert.Equal((bus.Id, 42), (entry.BusId, entry.Tickets));
    }

    [Fact]
    public async Task Create_rejects_tickets_or_amount_above_upper_bound_with_VALIDATION()
    {
        var (bus, officer) = await SeedAsync();

        Assert.Equal(WriteResult.Rejected("VALIDATION"), await CreateAsync(NewCreate(bus, officer, tickets: 10_001)));
        Assert.Equal(WriteResult.Rejected("VALIDATION"), await CreateAsync(NewCreate(bus, officer, amountPaise: 10_000_000_001)));
        Assert.Null(await SummaryAsync(Today, bus.Id));

        var atBounds = NewCreate(bus, officer, tickets: 10_000, amountPaise: 10_000_000_000);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(atBounds));
        var stored = await EntryAsync(atBounds.Id);
        Assert.Equal((10_000, 100_000_000.00m), (stored.Tickets, stored.Amount));
    }

    [Fact]
    public async Task Update_rejects_tickets_or_amount_above_upper_bound_with_VALIDATION()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, tickets: 42, amountPaise: 1_260_000);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        Assert.Equal(WriteResult.Rejected("VALIDATION"),
            await UpdateAsync(command.Id, new EntryChange(null, 10_001, null), OfficerActor, null));
        Assert.Equal(WriteResult.Rejected("VALIDATION"),
            await UpdateAsync(command.Id, new EntryChange(null, null, 10_000_000_001), AdminActor, "typo"));

        var entry = await EntryAsync(command.Id);
        Assert.Equal((42, 12600.00m), (entry.Tickets, entry.Amount));
    }

    [Fact]
    public async Task Unknown_entry_returns_NOT_FOUND()
    {
        var id = Guid.CreateVersion7();

        Assert.Equal(WriteResult.Rejected("NOT_FOUND"), await UpdateAsync(id, new EntryChange(null, 1, null), AdminActor, "x"));
        Assert.Equal(WriteResult.Rejected("NOT_FOUND"), await VoidAsync(id, "x", AdminActor));
    }

    // ---- void ----

    [Fact]
    public async Task Void_removes_entry_from_summary()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));
        Assert.NotNull(await SummaryAsync(Today, bus.Id));

        var result = await VoidAsync(command.Id, "Entered twice", OfficerActor);

        Assert.Equal(WriteResult.Accepted, result);
        Assert.Null(await SummaryAsync(Today, bus.Id));
        var entry = await EntryAsync(command.Id);
        Assert.True(entry.IsVoided);
        Assert.Equal("Entered twice", entry.VoidReason);

        var audit = Assert.Single(await AuditAsync(command.Id), a => a.Action == "Void");
        Assert.Equal("Entered twice", audit.Reason);
        Assert.Equal(new Dictionary<string, string> { ["isVoided"] = "false" }, Fields(audit.OldValues));
        Assert.Equal(new Dictionary<string, string> { ["isVoided"] = "true" }, Fields(audit.NewValues));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Void_without_reason_returns_VALIDATION(string reason)
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer);
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        Assert.Equal(WriteResult.Rejected("VALIDATION"), await VoidAsync(command.Id, reason, OfficerActor));
        Assert.Equal(WriteResult.Rejected("VALIDATION"), await VoidAsync(command.Id, reason, AdminActor));
        Assert.False((await EntryAsync(command.Id)).IsVoided);
    }

    [Fact]
    public async Task Officer_void_on_yesterdays_entry_is_DAY_LOCKED_but_admin_may_void_it()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer, deviceCreatedAt: _clock.UtcNow.AddDays(-1));
        Assert.Equal(WriteResult.Accepted, await CreateAsync(command));

        Assert.Equal(WriteResult.Rejected("DAY_LOCKED"), await VoidAsync(command.Id, "Entered twice", OfficerActor));
        Assert.NotNull(await SummaryAsync(Yesterday, bus.Id));

        Assert.Equal(WriteResult.Accepted, await VoidAsync(command.Id, "Entered twice", AdminActor));
        Assert.Null(await SummaryAsync(Yesterday, bus.Id));
        Assert.Single(await AuditAsync(command.Id), a => a.Action == "AdminVoid");
    }

    // ---- transactions and concurrency ----

    [Fact]
    public async Task Joins_callers_transaction_and_leaves_commit_to_the_caller()
    {
        var (bus, officer) = await SeedAsync();
        var command = NewCreate(bus, officer);

        await using (var db = _postgres.CreateDbContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(WriteResult.Accepted, await Writer(db).CreateAsync(command, OfficerActor, CancellationToken.None));
            Assert.Same(tx, db.Database.CurrentTransaction);
            await tx.RollbackAsync();
        }

        await using (var db = _postgres.CreateDbContext())
        {
            Assert.False(await db.Entries.AnyAsync(e => e.Id == command.Id));
            Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == command.Id));
        }
        Assert.Null(await SummaryAsync(Today, bus.Id));
    }

    [Fact]
    public async Task Concurrent_creates_same_bus_same_day_keep_summary_exact()
    {
        var (bus, officer) = await SeedAsync();
        var commands = Enumerable.Range(1, 10)
            .Select(i => NewCreate(bus, officer, tickets: i, amountPaise: i * 1_000 + 1))
            .ToList();

        var results = await Task.WhenAll(commands.Select(c => Task.Run(() => CreateAsync(c))));

        Assert.All(results, r => Assert.Equal(WriteResult.Accepted, r));
        var summary = await SummaryAsync(Today, bus.Id);
        Assert.NotNull(summary);
        Assert.Equal(
            (10, commands.Sum(c => c.Tickets), commands.Sum(c => c.AmountPaise) / 100m),
            (summary.EntryCount, summary.TicketsTotal, summary.AmountTotal));
    }

    [Fact]
    public async Task Services_are_registered_in_DI()
    {
        await using var factory = new ApiFactory(_postgres.ConnectionString);
        using var scope = factory.Services.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<EntryWriter>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AuditWriter>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SummaryUpdater>());
    }

    // ---- helpers ----

    private EntryWriter Writer(AppDbContext db) =>
        new(db, _clock, new AuditWriter(db, _clock), new SummaryUpdater(db, _clock), Options.Create(_entryOptions));

    private async Task<WriteResult> CreateAsync(EntryCreate command, Actor? actor = null)
    {
        await using var db = _postgres.CreateDbContext();
        return await Writer(db).CreateAsync(command, actor ?? OfficerActor, CancellationToken.None);
    }

    private async Task<WriteResult> UpdateAsync(Guid id, EntryChange change, Actor actor, string? reason)
    {
        await using var db = _postgres.CreateDbContext();
        return await Writer(db).UpdateAsync(id, change, actor, reason, CancellationToken.None);
    }

    private async Task<WriteResult> VoidAsync(Guid id, string reason, Actor actor)
    {
        await using var db = _postgres.CreateDbContext();
        return await Writer(db).VoidAsync(id, reason, actor, CancellationToken.None);
    }

    private EntryCreate NewCreate(
        Bus bus, Officer officer, int tickets = 42, long amountPaise = 1_260_000, DateTimeOffset? deviceCreatedAt = null) =>
        new(Guid.CreateVersion7(), bus.Id, officer.Id, tickets, amountPaise, deviceCreatedAt ?? _clock.UtcNow, "device-1");

    private async Task<(Bus Bus, Officer Officer)> SeedAsync(BusType busType = BusType.Interstate)
    {
        var bus = await SeedBusAsync(busType);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var officer = new Officer
        {
            Id = Guid.CreateVersion7(),
            Name = $"Rakesh Kumar {suffix}",
            NameKey = $"rakesh kumar {suffix}",
            CreatedDeviceId = "device-1",
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow,
        };
        await using var db = _postgres.CreateDbContext();
        db.Officers.Add(officer);
        await db.SaveChangesAsync();
        return (bus, officer);
    }

    private async Task<Bus> SeedBusAsync(BusType busType)
    {
        var key = "JH01" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var bus = new Bus
        {
            Id = Guid.CreateVersion7(),
            RegNo = key,
            RegKey = key,
            BusType = busType,
            CreatedDeviceId = "device-1",
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow,
        };
        await using var db = _postgres.CreateDbContext();
        db.Buses.Add(bus);
        await db.SaveChangesAsync();
        return bus;
    }

    private async Task<Entry> EntryAsync(Guid id)
    {
        await using var db = _postgres.CreateDbContext();
        return await db.Entries.AsNoTracking().SingleAsync(e => e.Id == id);
    }

    private async Task<DailyBusSummary?> SummaryAsync(DateOnly date, Guid busId)
    {
        await using var db = _postgres.CreateDbContext();
        return await db.DailyBusSummaries.AsNoTracking()
            .SingleOrDefaultAsync(s => s.BusinessDate == date && s.BusId == busId);
    }

    private async Task<List<AuditLog>> AuditAsync(Guid entryId)
    {
        await using var db = _postgres.CreateDbContext();
        return await db.AuditLogs.AsNoTracking()
            .Where(a => a.Entity == "Entry" && a.EntityId == entryId)
            .OrderBy(a => a.Id)
            .ToListAsync();
    }

    /// <summary>Top-level JSON properties as name → raw JSON text.</summary>
    private static Dictionary<string, string> Fields(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetRawText());
    }
}
