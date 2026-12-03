using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Sync;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Sync;

[Collection(PostgresCollection.Name)]
public class PushTests : IDisposable
{
    // FakeClock default: 2026-12-03 10:00Z = 15:30 IST, so "today" is 3 Dec.
    private static readonly DateOnly Today = new(2026, 12, 3);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Result(Guid Id, string Status, Guid? CanonicalId, string? Code);
    private sealed record Response(List<Result> Results);
    private sealed record Tokens(string AccessToken);

    private readonly PostgresFixture _postgres;
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;
    private string? _officerToken;

    public PushTests(PostgresFixture postgres)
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
    public async Task New_bus_officer_and_entry_are_all_accepted()
    {
        var (officerId, busId, entryId) = (NewId(), NewId(), NewId());
        var suffix = Suffix();
        var name = $"Rakesh Kumar {suffix}";
        var regNo = $"JH01 AB-{suffix}";

        var raw = await PushRawAsync(Payload(
            officers: [Officer(officerId, $"  {name} ")],
            buses: [Bus(busId, $" {regNo}  ", busType: 2)],
            entries: [Create(entryId, busId, officerId, tickets: 42, amountPaise: 1_260_000)]));

        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
        var body = await raw.Content.ReadAsStringAsync();
        Assert.DoesNotContain("canonicalId", body);
        Assert.DoesNotContain("\"code\"", body);
        var results = JsonSerializer.Deserialize<Response>(body, Json)!.Results;
        Assert.Equal(
            [new Result(officerId, "accepted", null, null), new Result(busId, "accepted", null, null), new Result(entryId, "accepted", null, null)],
            results);

        await using var db = _postgres.CreateDbContext();
        var bus = await db.Buses.AsNoTracking().SingleAsync(b => b.Id == busId);
        Assert.Equal(regNo, bus.RegNo);
        Assert.Equal(Keys.RegKey(regNo), bus.RegKey);
        Assert.Equal(BusType.Interstate, bus.BusType);
        Assert.Equal("device-1", bus.CreatedDeviceId);
        var officer = await db.Officers.AsNoTracking().SingleAsync(o => o.Id == officerId);
        Assert.Equal(name, officer.Name);
        Assert.Equal(Keys.NameKey(name), officer.NameKey);
        var entry = await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entryId);
        Assert.Equal((busId, officerId, regNo, name, 42, 12600.00m, Today, "device-1"),
            (entry.BusId, entry.OfficerId, entry.RegNoSnapshot, entry.OfficerNameSnapshot, entry.Tickets, entry.Amount,
                entry.BusinessDate, entry.DeviceId));
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.Entity == "Entry" && a.EntityId == entryId);
        Assert.Equal(("Create", "Officer", name, "device-1"), (audit.Action, audit.ActorRole, audit.OfficerName, audit.DeviceId));
    }

    [Fact]
    public async Task Same_payload_twice_returns_duplicate_for_all_and_adds_no_rows()
    {
        var (officerId, busId, entryId) = (NewId(), NewId(), NewId());
        var suffix = Suffix();
        var payload = Payload(
            officers: [Officer(officerId, $"Suresh {suffix}")],
            buses: [Bus(busId, $"JH05{suffix}")],
            entries: [Create(entryId, busId, officerId)]);
        var first = await PushAsync(payload);
        Assert.All(first, r => Assert.Equal("accepted", r.Status));
        var before = await CountsAsync();

        var second = await PushAsync(payload);

        Assert.Equal(
            [new Result(officerId, "duplicate", null, null), new Result(busId, "duplicate", null, null), new Result(entryId, "duplicate", null, null)],
            second);
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Bus_with_known_reg_in_other_format_returns_merged_with_canonicalId_and_alias()
    {
        var suffix = Suffix();
        var (canonicalId, otherId) = (NewId(), NewId());
        await PushAsync(Payload(buses: [Bus(canonicalId, $"JH01AB{suffix}")]));

        var results = await PushAsync(Payload(buses: [Bus(otherId, $"jh 01-ab {suffix.ToLowerInvariant()}")]));

        Assert.Equal([new Result(otherId, "merged", canonicalId, null)], results);
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Buses.AnyAsync(b => b.Id == otherId));
        var alias = await db.BusAliases.AsNoTracking().SingleAsync(a => a.AliasId == otherId);
        Assert.Equal(canonicalId, alias.BusId);
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.Entity == "Bus" && a.Action == "BusMerge" && a.EntityId == canonicalId);
        Assert.Equal(("Officer", "device-1"), (audit.ActorRole, audit.DeviceId));

        // Resending the merged id is a duplicate that still names the canonical bus.
        var again = await PushAsync(Payload(buses: [Bus(otherId, $"jh 01-ab {suffix.ToLowerInvariant()}")]));
        Assert.Equal([new Result(otherId, "duplicate", canonicalId, null)], again);
        Assert.Equal(1, await db.BusAliases.CountAsync(a => a.AliasId == otherId));
    }

    [Fact]
    public async Task Entry_pointing_at_merged_bus_id_is_stored_on_canonical_bus()
    {
        var suffix = Suffix();
        var (canonicalId, otherId, officerId, entryId) = (NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(officers: [Officer(officerId, $"Anil {suffix}")], buses: [Bus(canonicalId, $"JH01CD{suffix}")]));

        var results = await PushAsync(Payload(
            buses: [Bus(otherId, $"JH-01-CD-{suffix}")],
            entries: [Create(entryId, otherId, officerId, tickets: 7, amountPaise: 21_000)]));

        Assert.Equal([new Result(otherId, "merged", canonicalId, null), new Result(entryId, "accepted", null, null)], results);
        await using var db = _postgres.CreateDbContext();
        var entry = await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entryId);
        Assert.Equal(canonicalId, entry.BusId);
        Assert.Equal($"JH01CD{suffix}", entry.RegNoSnapshot);
        var summary = await db.DailyBusSummaries.AsNoTracking().SingleAsync(s => s.BusinessDate == Today && s.BusId == canonicalId);
        Assert.Equal((1, 7, 210.00m), (summary.EntryCount, summary.TicketsTotal, summary.AmountTotal));
    }

    [Fact]
    public async Task Officer_name_differing_in_case_and_spaces_is_merged()
    {
        var suffix = Suffix();
        var (canonicalId, otherId, busId, entryId) = (NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(officers: [Officer(canonicalId, $"Rakesh Kumar {suffix}")]));

        var results = await PushAsync(Payload(
            officers: [Officer(otherId, $"  rakesh   KUMAR {suffix.ToUpperInvariant()} ")],
            buses: [Bus(busId, $"JH09{suffix}")],
            entries: [Create(entryId, busId, otherId)]));

        Assert.Equal(
            [new Result(otherId, "merged", canonicalId, null), new Result(busId, "accepted", null, null), new Result(entryId, "accepted", null, null)],
            results);
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Officers.AnyAsync(o => o.Id == otherId));
        Assert.Equal(canonicalId, (await db.OfficerAliases.AsNoTracking().SingleAsync(a => a.AliasId == otherId)).OfficerId);
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Entity == "Officer" && a.Action == "OfficerMerge" && a.EntityId == canonicalId));
        var entry = await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entryId);
        Assert.Equal((canonicalId, $"Rakesh Kumar {suffix}"), (entry.OfficerId, entry.OfficerNameSnapshot));
    }

    [Fact]
    public async Task Invalid_entry_is_rejected_VALIDATION_while_the_rest_are_accepted()
    {
        var suffix = Suffix();
        var (officerId, busId, good1, bad, good2) = (NewId(), NewId(), NewId(), NewId(), NewId());

        var results = await PushAsync(Payload(
            officers: [Officer(officerId, $"Mohan {suffix}")],
            buses: [Bus(busId, $"JH02{suffix}")],
            entries:
            [
                Create(good1, busId, officerId, tickets: 10, amountPaise: 30_000),
                Create(bad, busId, officerId, tickets: -1, amountPaise: 30_000),
                Create(good2, busId, officerId, tickets: 5, amountPaise: 15_000),
            ]));

        Assert.Equal(
            [
                new Result(officerId, "accepted", null, null), new Result(busId, "accepted", null, null),
                new Result(good1, "accepted", null, null), new Result(bad, "rejected", null, "VALIDATION"),
                new Result(good2, "accepted", null, null),
            ],
            results);
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Entries.AnyAsync(e => e.Id == bad));
        var summary = await db.DailyBusSummaries.AsNoTracking().SingleAsync(s => s.BusinessDate == Today && s.BusId == busId);
        Assert.Equal((2, 15, 450.00m), (summary.EntryCount, summary.TicketsTotal, summary.AmountTotal));
    }

    [Fact]
    public async Task Update_for_yesterdays_entry_is_rejected_DAY_LOCKED()
    {
        var suffix = Suffix();
        var (officerId, busId, entryId) = (NewId(), NewId(), NewId());

        var results = await PushAsync(Payload(
            officers: [Officer(officerId, $"Vijay {suffix}")],
            buses: [Bus(busId, $"JH03{suffix}")],
            entries:
            [
                Create(entryId, busId, officerId, tickets: 42, amountPaise: 1_260_000, deviceCreatedAt: _factory.Clock.UtcNow.AddDays(-1)),
                Update(entryId, busId: null, tickets: 40, amountPaise: 1_200_000),
                Void(entryId, "Entered twice"),
            ]));

        Assert.Equal(
            [
                new Result(officerId, "accepted", null, null), new Result(busId, "accepted", null, null),
                new Result(entryId, "accepted", null, null), new Result(entryId, "rejected", null, "DAY_LOCKED"),
                new Result(entryId, "rejected", null, "DAY_LOCKED"),
            ],
            results);
        await using var db = _postgres.CreateDbContext();
        var entry = await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entryId);
        Assert.Equal((42, false), (entry.Tickets, entry.IsVoided));
    }

    [Fact]
    public async Task Entry_for_unknown_bus_is_rejected_VALIDATION()
    {
        var suffix = Suffix();
        var (officerId, entryId, unknownBus) = (NewId(), NewId(), NewId());

        var results = await PushAsync(Payload(
            officers: [Officer(officerId, $"Ramesh {suffix}")],
            entries: [Create(entryId, unknownBus, officerId)]));

        Assert.Equal([new Result(officerId, "accepted", null, null), new Result(entryId, "rejected", null, "VALIDATION")], results);
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Entries.AnyAsync(e => e.Id == entryId));
    }

    [Fact]
    public async Task Over_500_items_returns_400_VALIDATION()
    {
        var suffix = Suffix();
        var officerIds = Enumerable.Range(0, 200).Select(_ => NewId()).ToList();
        var busIds = Enumerable.Range(0, 200).Select(_ => NewId()).ToList();
        var entries = Enumerable.Range(0, 101).Select(_ => Create(NewId(), busIds[0], officerIds[0])).ToArray();

        var response = await PushRawAsync(Payload(
            officers: officerIds.Select((id, i) => Officer(id, $"Officer {suffix} {i}")).ToArray(),
            buses: busIds.Select((id, i) => Bus(id, $"JH04{suffix}{i}")).ToArray(),
            entries: entries));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", await CodeOf(response));
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Officers.AnyAsync(o => officerIds.Contains(o.Id)));
        Assert.False(await db.Buses.AnyAsync(b => busIds.Contains(b.Id)));

        // Exactly 500 is allowed.
        var ok = await PushRawAsync(Payload(
            officers: officerIds.Select((id, i) => Officer(id, $"Officer {suffix} {i}")).ToArray(),
            buses: busIds.Select((id, i) => Bus(id, $"JH04{suffix}{i}")).ToArray(),
            entries: entries[..100]));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task Admin_token_gets_403()
    {
        var token = await LoginAsync(TestAuth.AdminUsername, TestAuth.AdminPassword);

        var response = await PushRawAsync(Payload(), token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var anonymous = await _client.PostAsJsonAsync("/api/sync/push", Payload());
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    // ---- further coverage of the rulings ----

    [Fact]
    public async Task Update_and_void_of_todays_entry_resolve_aliases_and_are_audited_with_the_on_duty_officer()
    {
        var suffix = Suffix();
        var (creator, onDuty, onDutyAlias, busA, busB, busBAlias, entryId, voidId) =
            (NewId(), NewId(), NewId(), NewId(), NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(
            officers: [Officer(creator, $"Dinesh {suffix}"), Officer(onDuty, $"Mahesh {suffix}"), Officer(onDutyAlias, $"mahesh  {suffix}")],
            buses: [Bus(busA, $"JH06A{suffix}"), Bus(busB, $"JH06B{suffix}", busType: 1), Bus(busBAlias, $"jh06b-{suffix}")],
            entries: [Create(entryId, busA, creator, tickets: 42, amountPaise: 1_260_000), Create(voidId, busA, creator)]));

        var results = await PushAsync(Payload(entries:
        [
            Update(entryId, busId: busBAlias, tickets: 40, amountPaise: 1_200_000, officerId: onDutyAlias),
            Void(voidId, "Entered twice"),
            Update(NewId(), busId: null, tickets: 1, amountPaise: 1),
            new { op = "bogus", id = entryId },
        ]));

        Assert.Equal(["accepted", "accepted", "rejected", "rejected"], results.Select(r => r.Status));
        Assert.Equal([null, null, "NOT_FOUND", "VALIDATION"], results.Select(r => r.Code));
        await using var db = _postgres.CreateDbContext();
        var entry = await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entryId);
        Assert.Equal((busB, 40, 12000.00m, BusType.Intrastate), (entry.BusId, entry.Tickets, entry.Amount, entry.BusTypeSnapshot));
        Assert.Equal($"Dinesh {suffix}", entry.OfficerNameSnapshot);
        Assert.True((await db.Entries.AsNoTracking().SingleAsync(e => e.Id == voidId)).IsVoided);
        var update = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.EntityId == entryId && a.Action == "Update");
        Assert.Equal(($"Mahesh {suffix}", "device-1"), (update.OfficerName, update.DeviceId));
        var voided = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.EntityId == voidId && a.Action == "Void");
        Assert.Equal(("Entered twice", null), (voided.Reason, voided.OfficerName));
    }

    [Fact]
    public async Task Update_and_void_without_opId_are_rejected_VALIDATION_with_the_server_entry()
    {
        var suffix = Suffix();
        var (officerId, busId, entryId) = (NewId(), NewId(), NewId());
        await PushAsync(Payload(
            officers: [Officer(officerId, $"Rajesh {suffix}")],
            buses: [Bus(busId, $"JH15{suffix}")],
            entries: [Create(entryId, busId, officerId, tickets: 42, amountPaise: 1_260_000)]));

        var raw = await PushRawAsync(Payload(entries:
        [
            new { op = "update", id = entryId, tickets = 40 },
            new { op = "void", id = entryId, voidReason = "x", opId = Guid.Empty },
        ]));

        var results = await ResultsJsonAsync(raw);
        Assert.Equal(["rejected", "rejected"], results.Select(r => r.GetProperty("status").GetString()));
        Assert.Equal(["VALIDATION", "VALIDATION"], results.Select(r => r.GetProperty("code").GetString()));
        Assert.All(results, r => Assert.Equal(42, r.GetProperty("entry").GetProperty("tickets").GetInt32()));
        await using var db = _postgres.CreateDbContext();
        var entry = await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entryId);
        Assert.Equal((42, false), (entry.Tickets, entry.IsVoided));
    }

    [Fact]
    public async Task Resent_sequence_of_updates_is_duplicate_and_does_not_replay_the_older_value()
    {
        var suffix = Suffix();
        var (officerId, busId, entryId) = (NewId(), NewId(), NewId());
        await PushAsync(Payload(
            officers: [Officer(officerId, $"Sanjay {suffix}")],
            buses: [Bus(busId, $"JH16{suffix}")],
            entries: [Create(entryId, busId, officerId, tickets: 42, amountPaise: 1_260_000)]));
        var payload = Payload(entries: [Update(entryId, null, tickets: 40, amountPaise: null), Update(entryId, null, tickets: 41, amountPaise: null)]);
        Assert.Equal(["accepted", "accepted"], (await PushAsync(payload)).Select(r => r.Status));
        var before = await CountsAsync();

        var again = await PushAsync(payload);

        Assert.Equal([new Result(entryId, "duplicate", null, null), new Result(entryId, "duplicate", null, null)], again);
        Assert.Equal(before, await CountsAsync());
        await using var db = _postgres.CreateDbContext();
        Assert.Equal(41, (await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entryId)).Tickets);
        Assert.Equal(2, await db.AppliedOps.CountAsync(o => o.EntryId == entryId));

        // After midnight the same resend is still a duplicate, not DAY_LOCKED.
        _factory.Clock.UtcNow = new DateTimeOffset(2026, 12, 3, 19, 0, 0, TimeSpan.Zero);
        _officerToken = null;
        Assert.Equal([new Result(entryId, "duplicate", null, null), new Result(entryId, "duplicate", null, null)], await PushAsync(payload));
    }

    [Fact]
    public async Task Op_id_already_used_for_another_entry_is_rejected_VALIDATION()
    {
        var suffix = Suffix();
        var (officerId, busId, first, second, opId) = (NewId(), NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(
            officers: [Officer(officerId, $"Manoj {suffix}")],
            buses: [Bus(busId, $"JH17{suffix}")],
            entries: [Create(first, busId, officerId), Create(second, busId, officerId)]));
        Assert.Equal("accepted", Assert.Single(await PushAsync(Payload(entries: [Update(first, null, 1, null, opId: opId)]))).Status);

        var results = await PushAsync(Payload(entries: [Update(second, null, 2, null, opId: opId)]));

        Assert.Equal([new Result(second, "rejected", null, "VALIDATION")], results);
    }

    [Fact]
    public async Task DAY_LOCKED_update_and_void_carry_the_current_server_entry()
    {
        var suffix = Suffix();
        var (officerId, busId, entryId) = (NewId(), NewId(), NewId());
        var yesterday = _factory.Clock.UtcNow.AddDays(-1);
        await PushAsync(Payload(
            officers: [Officer(officerId, $"Sunil {suffix}")],
            buses: [Bus(busId, $"JH18{suffix}")],
            entries: [Create(entryId, busId, officerId, tickets: 42, amountPaise: 1_260_000, deviceCreatedAt: yesterday)]));

        var raw = await PushRawAsync(Payload(entries: [Update(entryId, null, 40, null), Void(entryId, "Entered twice")]));

        var results = await ResultsJsonAsync(raw);
        foreach (var r in results)
        {
            Assert.Equal(("rejected", "DAY_LOCKED"), (r.GetProperty("status").GetString(), r.GetProperty("code").GetString()));
            var entry = r.GetProperty("entry");
            Assert.Equal((entryId, busId, officerId, 42, 1_260_000L, "2026-12-02", false),
                (entry.GetProperty("id").GetGuid(), entry.GetProperty("busId").GetGuid(), entry.GetProperty("officerId").GetGuid(),
                    entry.GetProperty("tickets").GetInt32(), entry.GetProperty("amountPaise").GetInt64(),
                    entry.GetProperty("businessDate").GetString(), entry.GetProperty("isVoided").GetBoolean()));
        }
        // Results that are not rejections carry no entry.
        var ok = await PushRawAsync(Payload(entries: [Create(NewId(), busId, officerId)]));
        Assert.DoesNotContain("\"entry\"", await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Invalid_bus_and_officer_are_rejected_VALIDATION()
    {
        var suffix = Suffix();
        var (badType, blankReg, symbolsOnly, blankName, goodBus) = (NewId(), NewId(), NewId(), NewId(), NewId());

        var results = await PushAsync(Payload(
            officers: [Officer(blankName, "   ")],
            buses: [Bus(badType, $"JH07{suffix}", busType: 3), Bus(blankReg, " "), Bus(symbolsOnly, "--"), Bus(goodBus, $"JH07{suffix}")]));

        Assert.Equal(
            [
                new Result(blankName, "rejected", null, "VALIDATION"), new Result(badType, "rejected", null, "VALIDATION"),
                new Result(blankReg, "rejected", null, "VALIDATION"), new Result(symbolsOnly, "rejected", null, "VALIDATION"),
                new Result(goodBus, "accepted", null, null),
            ],
            results);
    }

    [Fact]
    public async Task Missing_deviceId_returns_400_VALIDATION()
    {
        var response = await PushRawAsync(new { officers = Array.Empty<object>(), buses = Array.Empty<object>(), entries = Array.Empty<object>() });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", await CodeOf(response));
    }

    [Fact]
    public async Task Concurrent_duplicate_create_of_same_entry_yields_one_accepted_and_one_duplicate()
    {
        var suffix = Suffix();
        var (officerId, busId, entryId) = (NewId(), NewId(), NewId());
        await PushAsync(Payload(officers: [Officer(officerId, $"Kamal {suffix}")], buses: [Bus(busId, $"JH08{suffix}")]));
        var payload = Payload(entries: [Create(entryId, busId, officerId, tickets: 42, amountPaise: 1_260_000)]);

        // Hold the bus row so both pushes pass the duplicate check and block inside their insert
        // (one on the FK check, the other on the first one's uncommitted primary key).
        var responses = await WhileHoldingBusRowsAsync([busId], waiters: 2,
            () => [PushRawAsync(payload), PushRawAsync(payload)]);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var statuses = new List<string>();
        foreach (var r in responses)
            statuses.Add(Assert.Single((await r.Content.ReadFromJsonAsync<Response>(Json))!.Results).Status);
        Assert.Equal(["accepted", "duplicate"], statuses.Order());
        await using var db = _postgres.CreateDbContext();
        Assert.Equal(1, await db.Entries.CountAsync(e => e.Id == entryId));
        var summary = await db.DailyBusSummaries.AsNoTracking().SingleAsync(s => s.BusinessDate == Today && s.BusId == busId);
        Assert.Equal((1, 42), (summary.EntryCount, summary.TicketsTotal));
    }

    [Fact]
    public async Task Concurrent_pushes_touching_buses_in_opposite_order_both_succeed()
    {
        var suffix = Suffix();
        var (officerId, bus1, bus2) = (NewId(), NewId(), NewId());
        await PushAsync(Payload(officers: [Officer(officerId, $"Prakash {suffix}")], buses: [Bus(bus1, $"JH10A{suffix}"), Bus(bus2, $"JH10B{suffix}")]));
        var forward = Payload(entries: [Create(NewId(), bus1, officerId, tickets: 1), Create(NewId(), bus2, officerId, tickets: 2)]);
        var backward = Payload(entries: [Create(NewId(), bus2, officerId, tickets: 3), Create(NewId(), bus1, officerId, tickets: 4)]);

        var responses = await WhileHoldingBusRowsAsync([bus1, bus2], waiters: 2,
            () => [PushRawAsync(forward), PushRawAsync(backward)]);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        foreach (var r in responses)
            Assert.All((await r.Content.ReadFromJsonAsync<Response>(Json))!.Results, x => Assert.Equal("accepted", x.Status));
        await using var db = _postgres.CreateDbContext();
        var s1 = await db.DailyBusSummaries.AsNoTracking().SingleAsync(s => s.BusinessDate == Today && s.BusId == bus1);
        var s2 = await db.DailyBusSummaries.AsNoTracking().SingleAsync(s => s.BusinessDate == Today && s.BusId == bus2);
        Assert.Equal((2, 5, 2, 5), (s1.EntryCount, s1.TicketsTotal, s2.EntryCount, s2.TicketsTotal));
    }

    [Fact]
    public async Task Same_update_and_void_pushed_twice_returns_duplicate_and_adds_no_audit()
    {
        var suffix = Suffix();
        var (officerId, busId, updated, voided) = (NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(
            officers: [Officer(officerId, $"Naresh {suffix}")],
            buses: [Bus(busId, $"JH11{suffix}")],
            entries: [Create(updated, busId, officerId, tickets: 42, amountPaise: 1_260_000), Create(voided, busId, officerId)]));
        var payload = Payload(entries: [Update(updated, busId: busId, tickets: 40, amountPaise: 1_200_000), Void(voided, "Entered twice")]);
        Assert.Equal(["accepted", "accepted"], (await PushAsync(payload)).Select(r => r.Status));
        var before = await CountsAsync();

        var again = await PushAsync(payload);

        Assert.Equal([new Result(updated, "duplicate", null, null), new Result(voided, "duplicate", null, null)], again);
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Resent_update_and_void_after_midnight_return_duplicate_not_DAY_LOCKED()
    {
        var suffix = Suffix();
        var (officerId, busId, updated, voided) = (NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(
            officers: [Officer(officerId, $"Lalit {suffix}")],
            buses: [Bus(busId, $"JH12{suffix}")],
            entries: [Create(updated, busId, officerId, tickets: 42, amountPaise: 1_260_000), Create(voided, busId, officerId)]));
        var payload = Payload(entries: [Update(updated, busId: null, tickets: 40, amountPaise: 1_200_000), Void(voided, "Entered twice")]);
        Assert.Equal(["accepted", "accepted"], (await PushAsync(payload)).Select(r => r.Status));

        // 2026-12-04 00:30 IST: the entries now belong to yesterday.
        _factory.Clock.UtcNow = new DateTimeOffset(2026, 12, 3, 19, 0, 0, TimeSpan.Zero);
        _officerToken = null;
        var again = await PushAsync(payload);

        Assert.Equal([new Result(updated, "duplicate", null, null), new Result(voided, "duplicate", null, null)], again);
        var changed = await PushAsync(Payload(entries: [Update(updated, busId: null, tickets: 39, amountPaise: null)]));
        Assert.Equal([new Result(updated, "rejected", null, "DAY_LOCKED")], changed);
    }

    [Fact]
    public async Task Unexpected_error_on_one_item_aborts_the_push_with_503_RETRY_and_persists_nothing()
    {
        var suffix = Suffix();
        var (officerId, busId, good, faulty) = (NewId(), NewId(), NewId(), NewId());
        var logger = new CapturingLogger<PushProcessor>();
        await using var faulted = _factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(new FaultOnParameter(faulty)));
            services.AddSingleton<ILogger<PushProcessor>>(logger);
        }));
        using var client = faulted.CreateClient();
        _officerToken = await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/sync/push")
        {
            Content = JsonContent.Create(Payload(
                officers: [Officer(officerId, $"Girish {suffix}")],
                buses: [Bus(busId, $"JH13{suffix}")],
                entries: [Create(good, busId, officerId), Create(faulty, busId, officerId)])),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _officerToken);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("RETRY", await CodeOf(response));
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Officers.AnyAsync(o => o.Id == officerId));
        Assert.False(await db.Buses.AnyAsync(b => b.Id == busId));
        Assert.False(await db.Entries.AnyAsync(e => e.Id == good || e.Id == faulty));
        Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == officerId || a.EntityId == busId || a.EntityId == good));
        // The error log names the item that broke the push, so a stuck phone can be diagnosed.
        var error = Assert.Single(logger.Lines, l => l.Level == LogLevel.Error);
        Assert.Equal((faulty, "device-1"), (error.Values.GetValueOrDefault("ItemId"), error.Values.GetValueOrDefault("DeviceId")));
    }

    [Fact]
    public async Task Data_exception_class_22_is_rejected_VALIDATION_and_the_rest_are_kept()
    {
        var suffix = Suffix();
        var (bad, good) = (NewId(), NewId());

        // PostgreSQL text cannot hold U+0000: the insert fails with SQLSTATE 22021.
        var results = await PushAsync(Payload(officers: [Officer(bad, $"Ram\u0000esh {suffix}"), Officer(good, $"Ramesh {suffix}")]));

        Assert.Equal([new Result(bad, "rejected", null, "VALIDATION"), new Result(good, "accepted", null, null)], results);
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Officers.AnyAsync(o => o.Id == bad));
        var stored = await db.RejectedItems.AsNoTracking().SingleAsync(r => r.ItemId == bad);
        using var payload = JsonDocument.Parse(stored.Payload);
        Assert.Equal($"Ram\uFFFDesh {suffix}", payload.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Constraint_violation_class_23_is_rejected_VALIDATION_and_the_rest_are_kept()
    {
        var suffix = Suffix();
        var (officerId, busId, good, faulty) = (NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(officers: [Officer(officerId, $"Ashok {suffix}")], buses: [Bus(busId, $"JH20{suffix}")]));
        await using var faulted = _factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(
                new FaultOnParameter(faulty, () => new PostgresException("injected", "ERROR", "ERROR", PostgresErrorCodes.CheckViolation))))));
        using var client = faulted.CreateClient();

        var response = await PushRawAsync(Payload(entries: [Create(faulty, busId, officerId), Create(good, busId, officerId)]), client: client);

        var results = await ResultsJsonAsync(response);
        Assert.Equal([("rejected", "VALIDATION"), ("accepted", (string?)null)],
            results.Select(r => (r.GetProperty("status").GetString(), r.TryGetProperty("code", out var c) ? c.GetString() : null)));
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Entries.AnyAsync(e => e.Id == faulty));
        Assert.True(await db.Entries.AnyAsync(e => e.Id == good));
        Assert.True(await db.RejectedItems.AnyAsync(r => r.ItemId == faulty && r.Code == "VALIDATION"));
    }

    [Fact]
    public async Task Second_unique_violation_on_the_same_item_aborts_the_push_with_503_RETRY()
    {
        var suffix = Suffix();
        var (officerId, busId, good, faulty) = (NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(officers: [Officer(officerId, $"Bharat {suffix}")], buses: [Bus(busId, $"JH21{suffix}")]));
        var attempts = 0;
        await using var faulted = _factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(new FaultOnParameter(faulty, () =>
            {
                Interlocked.Increment(ref attempts);
                return new PostgresException("injected", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation);
            })))));
        using var client = faulted.CreateClient();

        var response = await PushRawAsync(Payload(entries: [Create(good, busId, officerId), Create(faulty, busId, officerId)]), client: client);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("RETRY", await CodeOf(response));
        Assert.Equal(2, attempts);
        await using var db = _postgres.CreateDbContext();
        Assert.False(await db.Entries.AnyAsync(e => e.Id == good || e.Id == faulty));
        Assert.False(await db.RejectedItems.AnyAsync(r => r.ItemId == faulty));
    }

    [Fact]
    public async Task Rejected_items_are_stored_with_the_item_as_sent_and_logged_without_names_or_amounts()
    {
        var suffix = Suffix();
        var (blankOfficer, badBus, officerId, busId, badEntry, goodEntry, unknownEntry) =
            (NewId(), NewId(), NewId(), NewId(), NewId(), NewId(), NewId());
        var logger = new CapturingLogger<PushProcessor>();
        await using var logged = _factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddSingleton<ILogger<PushProcessor>>(logger)));
        using var client = logged.CreateClient();
        _officerToken = await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);
        var officerName = $"Harish {suffix}";
        var regNo = $"JH14{suffix}";

        var response = await PushRawAsync(Payload(
            officers: [Officer(blankOfficer, "   "), Officer(officerId, officerName)],
            buses: [Bus(badBus, regNo, busType: 7), Bus(busId, regNo)],
            entries:
            [
                Create(badEntry, busId, officerId, tickets: -3, amountPaise: 987_654),
                Create(goodEntry, busId, officerId),
                Void(unknownEntry, "gone"),
            ]), client: client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = _postgres.CreateDbContext();
        var rows = await db.RejectedItems.AsNoTracking()
            .Where(r => new[] { blankOfficer, badBus, badEntry, unknownEntry, officerId, busId, goodEntry }.Contains(r.ItemId))
            .OrderBy(r => r.Id).ToListAsync();
        Assert.Equal(
            [
                (blankOfficer, "officer", "create", "VALIDATION", "device-1"),
                (badBus, "bus", "create", "VALIDATION", "device-1"),
                (badEntry, "entry", "create", "VALIDATION", "device-1"),
                (unknownEntry, "entry", "void", "NOT_FOUND", "device-1"),
            ],
            rows.Select(r => (r.ItemId, r.Kind, r.Op, r.Code, r.DeviceId)));
        Assert.All(rows, r => Assert.Equal(_factory.Clock.UtcNow, r.At));
        using (var payload = JsonDocument.Parse(rows[2].Payload))
        {
            Assert.Equal(-3, payload.RootElement.GetProperty("tickets").GetInt32());
            Assert.Equal(987_654, payload.RootElement.GetProperty("amountPaise").GetInt64());
            Assert.Equal(busId, payload.RootElement.GetProperty("busId").GetGuid());
        }
        using (var payload = JsonDocument.Parse(rows[1].Payload))
            Assert.Equal(7, payload.RootElement.GetProperty("busType").GetInt32());

        var warnings = logger.Lines.Where(l => l.Level == LogLevel.Warning).ToList();
        foreach (var (id, op, code) in new[] { (blankOfficer, "create", "VALIDATION"), (badBus, "create", "VALIDATION"),
                     (badEntry, "create", "VALIDATION"), (unknownEntry, "void", "NOT_FOUND") })
            Assert.Contains(warnings, l => Equals(l.Values.GetValueOrDefault("ItemId"), id)
                && Equals(l.Values.GetValueOrDefault("Op"), op) && Equals(l.Values.GetValueOrDefault("Code"), code)
                && Equals(l.Values.GetValueOrDefault("DeviceId"), "device-1"));
        Assert.DoesNotContain(logger.Lines, l => l.Message.Contains(regNo) || l.Message.Contains(officerName) || l.Message.Contains("987654"));
    }

    [Fact]
    public async Task Merge_into_a_deactivated_officer_or_bus_reactivates_it_and_audits_MasterUpdate()
    {
        var suffix = Suffix();
        var (officerId, busId, officerAgain, busAgain) = (NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(officers: [Officer(officerId, $"Rakesh Kumar {suffix}")], buses: [Bus(busId, $"JH19{suffix}")]));
        await using (var db = _postgres.CreateDbContext())
        {
            await db.Officers.Where(o => o.Id == officerId).ExecuteUpdateAsync(u => u.SetProperty(o => o.IsActive, false));
            await db.Buses.Where(b => b.Id == busId).ExecuteUpdateAsync(u => u.SetProperty(b => b.IsActive, false));
        }
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMinutes(5);

        var results = await PushAsync(Payload(
            officers: [Officer(officerAgain, $"rakesh kumar {suffix.ToLowerInvariant()}")],
            buses: [Bus(busAgain, $"jh-19 {suffix.ToLowerInvariant()}")]));

        Assert.Equal([new Result(officerAgain, "merged", officerId, null), new Result(busAgain, "merged", busId, null)], results);
        await using (var db = _postgres.CreateDbContext())
        {
            var officer = await db.Officers.AsNoTracking().SingleAsync(o => o.Id == officerId);
            var bus = await db.Buses.AsNoTracking().SingleAsync(b => b.Id == busId);
            Assert.Equal((true, _factory.Clock.UtcNow), (officer.IsActive, officer.UpdatedAt));
            Assert.Equal((true, _factory.Clock.UtcNow), (bus.IsActive, bus.UpdatedAt));
            foreach (var (entity, id) in new[] { ("Officer", officerId), ("Bus", busId) })
            {
                var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.Entity == entity && a.EntityId == id && a.Action == "MasterUpdate");
                Assert.Equal(("""{"isActive":false}""", """{"isActive":true}""", "Officer", "device-1"),
                    (audit.OldValues.Replace(" ", ""), audit.NewValues.Replace(" ", ""), audit.ActorRole, audit.DeviceId));
            }
        }

        var pull = await PullAsync();
        Assert.Contains(pull.GetProperty("officers").EnumerateArray(), o => o.GetProperty("id").GetGuid() == officerId);
        Assert.Contains(pull.GetProperty("buses").EnumerateArray(),
            b => b.GetProperty("id").GetGuid() == busId && b.GetProperty("isActive").GetBoolean());

        // A merge into an active record adds no MasterUpdate.
        await PushAsync(Payload(officers: [Officer(NewId(), $"RAKESH KUMAR {suffix}")]));
        await using (var db = _postgres.CreateDbContext())
            Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EntityId == officerId && a.Action == "MasterUpdate"));
    }

    [Fact]
    public async Task Text_longer_than_its_cap_is_rejected_VALIDATION()
    {
        var suffix = Suffix();
        var (name80, name81, reg20, reg21, entryId, voidOk) = (NewId(), NewId(), NewId(), NewId(), NewId(), NewId());
        var regAt20 = ("JH" + suffix).PadRight(20, 'X');
        var regAt21 = ("JH" + suffix).PadRight(21, 'Y');

        var results = await PushAsync(Payload(
            officers: [Officer(name80, ("Officer " + suffix + " ").PadRight(80, 'a')), Officer(name81, ("Officer " + suffix + " ").PadRight(81, 'b'))],
            buses: [Bus(reg20, $"  {regAt20}  "), Bus(reg21, regAt21)],
            entries: [Create(entryId, reg20, name80), Create(voidOk, reg20, name80)]));

        Assert.Equal(["accepted", "rejected", "accepted", "rejected", "accepted", "accepted"], results.Select(r => r.Status));
        Assert.Equal(["VALIDATION", "VALIDATION"], results.Where(r => r.Code is not null).Select(r => r.Code));

        var voids = await PushAsync(Payload(entries: [Void(entryId, new string('r', 501)), Void(voidOk, new string('r', 500))]));
        Assert.Equal([new Result(entryId, "rejected", null, "VALIDATION"), new Result(voidOk, "accepted", null, null)], voids);
        await using var db = _postgres.CreateDbContext();
        Assert.False((await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entryId)).IsVoided);
    }

    [Fact]
    public async Task DeviceId_longer_than_64_returns_400_VALIDATION()
    {
        var tooLong = await PushRawAsync(new { deviceId = new string('d', 65), officers = Array.Empty<object>() });
        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION"), (tooLong.StatusCode, await CodeOf(tooLong)));

        var atCap = await PushRawAsync(new { deviceId = new string('d', 64), officers = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.OK, atCap.StatusCode);
    }

    [Fact]
    public async Task Entry_made_at_23_58_IST_and_pushed_at_00_01_IST_stays_on_the_earlier_day()
    {
        var suffix = Suffix();
        var (officerId, busId, entryId) = (NewId(), NewId(), NewId());
        var madeAt = new DateTimeOffset(2026, 12, 3, 18, 28, 0, TimeSpan.Zero); // 23:58 IST, 3 Dec
        _factory.Clock.UtcNow = madeAt;
        await PushAsync(Payload(officers: [Officer(officerId, $"Pankaj {suffix}")], buses: [Bus(busId, $"JH22{suffix}")]));

        _factory.Clock.UtcNow = new DateTimeOffset(2026, 12, 3, 18, 31, 0, TimeSpan.Zero); // 00:01 IST, 4 Dec
        _officerToken = null;
        var results = await PushAsync(Payload(entries: [Create(entryId, busId, officerId, tickets: 30, amountPaise: 90_000, deviceCreatedAt: madeAt)]));

        Assert.Equal([new Result(entryId, "accepted", null, null)], results);
        await using (var db = _postgres.CreateDbContext())
        {
            var entry = await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entryId);
            Assert.Equal((Today, false), (entry.BusinessDate, entry.ClockSuspect));
            var summaries = await db.DailyBusSummaries.AsNoTracking().Where(x => x.BusId == busId).ToListAsync();
            var summary = Assert.Single(summaries);
            Assert.Equal((Today, 1, 30, 900.00m), (summary.BusinessDate, summary.EntryCount, summary.TicketsTotal, summary.AmountTotal));
        }

        var pull = await PullAsync();
        Assert.Equal("2026-12-04", pull.GetProperty("businessDate").GetString());
        var pulled = Assert.Single(pull.GetProperty("entries").EnumerateArray(), e => e.GetProperty("id").GetGuid() == entryId);
        Assert.Equal(("2026-12-03", 30), (pulled.GetProperty("businessDate").GetString(), pulled.GetProperty("tickets").GetInt32()));

        // It now belongs to yesterday, so the counter can no longer change it.
        var edit = await PushAsync(Payload(entries: [Update(entryId, null, 31, null)]));
        Assert.Equal([new Result(entryId, "rejected", null, "DAY_LOCKED")], edit);
    }

    [Fact]
    public async Task Summary_matches_a_rebuild_from_entries_after_mixed_create_edit_move_and_void()
    {
        var suffix = Suffix();
        var (officerId, busA, busB, e1, e2, e3, e4, e5) = (NewId(), NewId(), NewId(), NewId(), NewId(), NewId(), NewId(), NewId());
        await PushAsync(Payload(
            officers: [Officer(officerId, $"Ravi {suffix}")],
            buses: [Bus(busA, $"JH23A{suffix}", busType: 2), Bus(busB, $"JH23B{suffix}", busType: 1)],
            entries:
            [
                Create(e1, busA, officerId, tickets: 10, amountPaise: 30_000),
                Create(e2, busA, officerId, tickets: 20, amountPaise: 60_000),
                Create(e3, busB, officerId, tickets: 5, amountPaise: 15_050),
                Create(e4, busA, officerId, tickets: 7, amountPaise: 21_000, deviceCreatedAt: _factory.Clock.UtcNow.AddDays(-1)),
            ]));
        var changes = await PushAsync(Payload(entries:
        [
            Update(e1, null, tickets: 12, amountPaise: 36_000),
            Update(e2, busB, tickets: null, amountPaise: null),
            Void(e3, "Entered twice"),
            Create(e5, busB, officerId, tickets: 3, amountPaise: 9_000),
            Update(e5, busA, tickets: 4, amountPaise: 12_000),
        ]));
        Assert.All(changes, r => Assert.Equal("accepted", r.Status));
        var buses = new[] { busA, busB };

        var expected = new[]
        {
            (Today.AddDays(-1), busA, (short)2, 1, 7, 210.00m),
            (Today, busA, (short)2, 2, 16, 480.00m),
            (Today, busB, (short)1, 1, 20, 600.00m),
        }.OrderBy(r => r.Item1).ThenBy(r => r.Item2).ToList();
        var summary = await SummaryRowsAsync(buses);
        Assert.Equal(expected, summary);
        Assert.Equal(await GroupedEntriesAsync(buses), summary);

        // The runbook script rebuilds the same rows from entries.
        await using (var connection = new NpgsqlConnection(_postgres.ConnectionString))
        {
            await connection.OpenAsync();
            await using var rebuild = new NpgsqlCommand(await File.ReadAllTextAsync(RepoFile("backend", "scripts", "rebuild-daily-summary.sql")), connection);
            await rebuild.ExecuteNonQueryAsync();
        }
        Assert.Equal(expected, await SummaryRowsAsync(buses));
    }

    // ---- helpers ----

    private async Task<List<(DateOnly, Guid, short, int, int, decimal)>> SummaryRowsAsync(Guid[] buses) =>
        await RowsAsync("""
            SELECT business_date, bus_id, bus_type, entry_count, tickets_total, amount_total
            FROM daily_bus_summary WHERE bus_id = ANY(@ids) ORDER BY business_date, bus_id
            """, buses);

    private async Task<List<(DateOnly, Guid, short, int, int, decimal)>> GroupedEntriesAsync(Guid[] buses) =>
        await RowsAsync("""
            SELECT business_date, bus_id,
                   (array_agg(bus_type_snapshot ORDER BY server_received_at DESC, id DESC))[1],
                   count(*)::int, sum(tickets)::int, sum(amount)
            FROM entries WHERE NOT is_voided AND bus_id = ANY(@ids)
            GROUP BY business_date, bus_id ORDER BY business_date, bus_id
            """, buses);

    private async Task<List<(DateOnly, Guid, short, int, int, decimal)>> RowsAsync(string sql, Guid[] buses)
    {
        await using var connection = new NpgsqlConnection(_postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("ids", buses);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(DateOnly, Guid, short, int, int, decimal)>();
        while (await reader.ReadAsync())
            rows.Add((reader.GetFieldValue<DateOnly>(0), reader.GetGuid(1), reader.GetInt16(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetDecimal(5)));
        return rows;
    }

    /// <summary>A file in the repository, found by walking up from the test assembly directory.</summary>
    private static string RepoFile(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine([dir.FullName, .. parts]);
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException(string.Join('/', parts) + " not found above " + AppContext.BaseDirectory);
    }

    private static Guid NewId() => Guid.CreateVersion7();

    private static string Suffix() => Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private object Officer(Guid id, string name) => new { id, name, createdAt = _factory.Clock.UtcNow };

    private object Bus(Guid id, string regNo, int busType = 2) => new { id, regNo, busType, createdAt = _factory.Clock.UtcNow };

    private object Create(Guid id, Guid busId, Guid officerId, int tickets = 42, long amountPaise = 1_260_000, DateTimeOffset? deviceCreatedAt = null) =>
        new { op = "create", id, busId, officerId, tickets, amountPaise, deviceCreatedAt = deviceCreatedAt ?? _factory.Clock.UtcNow };

    /// <summary>Each call is a new outbox op (new opId) unless one is given; resending the same object resends the op.</summary>
    private static object Update(Guid id, Guid? busId, int? tickets, long? amountPaise, Guid? opId = null, Guid? officerId = null) =>
        new { op = "update", id, opId = opId ?? NewId(), officerId, busId, tickets, amountPaise };

    private static object Void(Guid id, string voidReason, Guid? opId = null, Guid? officerId = null) =>
        new { op = "void", id, opId = opId ?? NewId(), officerId, voidReason };

    private static object Payload(object[]? officers = null, object[]? buses = null, object[]? entries = null) =>
        new { deviceId = "device-1", officers = officers ?? [], buses = buses ?? [], entries = entries ?? [] };

    private async Task<string> LoginAsync(string username, string password)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { username, password, deviceId = "device-1" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Tokens>(Json))!.AccessToken;
    }

    private async Task<HttpResponseMessage> PushRawAsync(object payload, string? token = null, HttpClient? client = null)
    {
        token ??= _officerToken ??= await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/sync/push") { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await (client ?? _client).SendAsync(request);
    }

    private async Task<JsonElement> PullAsync()
    {
        _officerToken ??= await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/sync/pull");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _officerToken);
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static async Task<List<JsonElement>> ResultsJsonAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("results").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private async Task<List<Result>> PushAsync(object payload)
    {
        var response = await PushRawAsync(payload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Response>(Json))!.Results;
    }

    /// <summary>
    /// Locks the bus rows in a separate transaction, starts the pushes, waits until the given
    /// number of other sessions are blocked on a lock, then releases and awaits the pushes.
    /// </summary>
    private async Task<HttpResponseMessage[]> WhileHoldingBusRowsAsync(
        Guid[] busIds, int waiters, Func<Task<HttpResponseMessage>[]> start)
    {
        // Log in first so the pushes themselves go straight to the database.
        _officerToken ??= await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);

        await using var connection = new NpgsqlConnection(_postgres.ConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var lockRows = new NpgsqlCommand("SELECT 1 FROM buses WHERE id = ANY(@ids) FOR UPDATE", connection, tx))
        {
            lockRows.Parameters.AddWithValue("ids", busIds);
            await lockRows.ExecuteNonQueryAsync();
        }

        var pushes = start();

        // pg_stat_activity is snapshotted per transaction, so poll from a separate connection.
        await using var monitor = new NpgsqlConnection(_postgres.ConnectionString);
        await monitor.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            await using var probe = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
                monitor);
            if ((long)(await probe.ExecuteScalarAsync())! >= waiters)
                break;
            Assert.DoesNotContain(pushes, p => p.IsCompleted);
            Assert.True(DateTime.UtcNow < deadline, "pushes never blocked on the held rows");
            await Task.Delay(20);
        }

        await tx.CommitAsync();
        return await Task.WhenAll(pushes);
    }

    private async Task<(int Buses, int Officers, int Entries, int BusAliases, int OfficerAliases, int Audit, int Summaries)> CountsAsync()
    {
        await using var db = _postgres.CreateDbContext();
        return (await db.Buses.CountAsync(), await db.Officers.CountAsync(), await db.Entries.CountAsync(),
            await db.BusAliases.CountAsync(), await db.OfficerAliases.CountAsync(), await db.AuditLogs.CountAsync(),
            await db.DailyBusSummaries.CountAsync());
    }

    /// <summary>
    /// Throws for any entry insert that carries the given id as a parameter: by default a
    /// non-Postgres exception (a server bug), or the given fault.
    /// </summary>
    private sealed class FaultOnParameter(Guid id, Func<Exception>? fault = null) : DbCommandInterceptor
    {
        private Exception Fault() => fault?.Invoke() ?? new InvalidOperationException("injected fault");

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default) =>
            Carries(command) ? throw Fault() : base.ReaderExecutingAsync(command, eventData, result, ct);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default) =>
            Carries(command) ? throw Fault() : base.NonQueryExecutingAsync(command, eventData, result, ct);

        private bool Carries(DbCommand command) =>
            command.CommandText.Contains("INSERT INTO entries", StringComparison.OrdinalIgnoreCase)
            && command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid g && g == id);
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString();
    }
}
