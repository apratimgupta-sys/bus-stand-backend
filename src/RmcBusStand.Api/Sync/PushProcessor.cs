using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;
using RmcBusStand.Api.Passes;

namespace RmcBusStand.Api.Sync;

/// <summary>
/// Applies one push in a single transaction: officers, then buses, then entries, then vehicles,
/// then passes (v2), each in its own savepoint so an item with bad data is rolled back alone and
/// reported as rejected. A push without vehicles and passes is handled exactly as in v1. Any other
/// failure rolls back the whole push for the device to resend. Resends are safe: every item is
/// keyed by its device-made id. Every rejected item is logged and stored in rejected_items
/// (with the item as sent) inside the same transaction, as the server-side recovery trail.
/// </summary>
public sealed partial class PushProcessor
{
    public const int MaxItems = 500;

    /// <summary>Retries of the whole transaction after a deadlock or serialization failure.</summary>
    private const int MaxRetries = 3;

    private const string Savepoint = "push_item";
    private const string RejectSavepoint = "push_rejected";
    private const string Validation = "VALIDATION";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _db;
    private readonly MasterWriter _masters;
    private readonly EntryWriter _entries;
    private readonly PassWriter _passes;
    private readonly IClock _clock;
    private readonly ILogger<PushProcessor> _logger;

    /// <summary>The item being applied, for the abort log.</summary>
    private Guid? _currentItemId;

    public PushProcessor(
        AppDbContext db, MasterWriter masters, EntryWriter entries, PassWriter passes, IClock clock, ILogger<PushProcessor> logger)
    {
        _db = db;
        _masters = masters;
        _entries = entries;
        _passes = passes;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>One pushed item: what it is (for the rejection trail and logs) and the item as sent.</summary>
    private sealed record PushItem(Guid Id, string Kind, string Op, object Payload);

    /// <summary>
    /// Returns one result per item in request order, or null when the push was rolled back and
    /// must be resent: a deadlock or serialization failure persisted after
    /// <see cref="MaxRetries"/> retries, or an item failed in a way that is not a property of its
    /// data (timeout, lost connection, server bug). The phone keeps its outbox on null (503).
    /// </summary>
    public async Task<PushResponse?> ProcessAsync(PushRequest request, string deviceId, CancellationToken ct)
    {
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            _db.ChangeTracker.Clear();
            _currentItemId = null;
            try
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                var results = new List<ItemResult>();
                var masterActor = new Actor(Role.Officer, deviceId, null);

                foreach (var o in request.Officers ?? [])
                    results.Add(await RunItemAsync(new PushItem(o.Id, "officer", "create", o), deviceId,
                        () => _masters.CreateOfficerAsync(o.Id, o.Name, o.CreatedAt, masterActor, ct), ct));
                foreach (var b in request.Buses ?? [])
                    results.Add(await RunItemAsync(new PushItem(b.Id, "bus", "create", b), deviceId,
                        () => _masters.CreateBusAsync(b.Id, b.RegNo, b.BusType, b.CreatedAt, masterActor, ct), ct));
                foreach (var e in request.Entries ?? [])
                {
                    var result = await RunItemAsync(new PushItem(e.Id, "entry", OpName(e.Op), e), deviceId,
                        () => ApplyEntryAsync(e, deviceId, ct), ct);
                    // A rejected change carries the server's current entry so the phone can show it.
                    if (result.Status == ItemResult.RejectedStatus && e.Op is ("update" or "void"))
                        result = result with { Entry = await CurrentEntryAsync(e.Id, ct) };
                    results.Add(result);
                }

                // v2: after every v1 item, so the v1 results keep their positions. Vehicles come
                // before passes, so a pass on a vehicle merged in this push resolves to the canonical one.
                foreach (var v in request.Vehicles ?? [])
                    results.Add(await RunItemAsync(new PushItem(v.Id, "vehicle", VehicleOpName(v.Op), v), deviceId,
                        () => ApplyVehicleAsync(v, deviceId, masterActor, ct), ct));
                foreach (var p in request.Passes ?? [])
                {
                    var result = await RunItemAsync(new PushItem(p.Id, "pass", OpName(p.Op), p), deviceId,
                        () => ApplyPassAsync(p, deviceId, ct), ct);
                    // A rejected change carries the server's current pass so the counter can show it.
                    if (result.Status == ItemResult.RejectedStatus && p.Op is ("update" or "void"))
                        result = result with { Pass = await CurrentPassAsync(p.Id, ct) };
                    results.Add(result);
                }

                await tx.CommitAsync(ct);
                return new PushResponse(results);
            }
            catch (Exception ex) when (IsRetryable(ex))
            {
                _logger.LogWarning(ex, "Push from {DeviceId} hit {SqlState} (attempt {Attempt}); retrying the transaction",
                    deviceId, FindPostgres(ex)?.SqlState, attempt + 1);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Push from {DeviceId} aborted at item {ItemId} and rolled back; the device must resend",
                    deviceId, _currentItemId);
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// Runs one item in a savepoint. Only deterministic failures become <c>rejected</c>: the
    /// writers' own rejections, and Postgres data exceptions (class 22) or constraint violations
    /// (class 23). A unique violation (a concurrent resend got there first) re-runs the item
    /// once so its lookup reports duplicate/merged; a second one aborts. Anything else propagates
    /// and aborts the whole push, so the phone never drops a record the server did not store.
    /// </summary>
    private async Task<ItemResult> RunItemAsync(PushItem item, string deviceId, Func<Task<ItemResult>> work, CancellationToken ct)
    {
        _currentItemId = item.Id;
        var result = await RunInSavepointAsync(item, deviceId, work, ct);
        if (result.Status == ItemResult.RejectedStatus)
            await RecordRejectedAsync(item, result.Code ?? Validation, deviceId, ct);
        return result;
    }

    private async Task<ItemResult> RunInSavepointAsync(PushItem item, string deviceId, Func<Task<ItemResult>> work, CancellationToken ct)
    {
        var tx = _db.Database.CurrentTransaction!;
        for (var attempt = 0; ; attempt++)
        {
            await tx.CreateSavepointAsync(Savepoint, ct);
            try
            {
                var result = await work();
                await tx.ReleaseSavepointAsync(Savepoint, ct);
                return result;
            }
            catch (Exception ex) when (FindPostgres(ex) is { } pg && IsItemLevel(pg.SqlState, attempt))
            {
                // ROLLBACK TO keeps the savepoint; release it so failed items don't nest subtransactions.
                await tx.RollbackToSavepointAsync(Savepoint, ct);
                await tx.ReleaseSavepointAsync(Savepoint, ct);
                if (pg.SqlState == PostgresErrorCodes.UniqueViolation)
                    continue;

                // No exception or values in the log: the item's data stays out of it.
                _logger.LogWarning("Push item {ItemId} from {DeviceId} failed in the database with {SqlState}",
                    item.Id, deviceId, pg.SqlState);
                return ItemResult.Rejected(item.Id, Validation);
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>
    /// Logs the rejection (ids and code only, never names or amounts) and stores the item as sent
    /// in rejected_items, in its own savepoint so a failure to store it never sinks the push.
    /// </summary>
    private async Task RecordRejectedAsync(PushItem item, string code, string deviceId, CancellationToken ct)
    {
        _logger.LogWarning("Push item rejected: device {DeviceId}, {Kind} {Op} {ItemId}, code {Code}",
            deviceId, item.Kind, item.Op, item.Id, code);

        var tx = _db.Database.CurrentTransaction!;
        await tx.CreateSavepointAsync(RejectSavepoint, ct);
        try
        {
            _db.RejectedItems.Add(new RejectedItem
            {
                ItemId = item.Id,
                Kind = item.Kind,
                Op = item.Op,
                Code = code,
                DeviceId = deviceId,
                Payload = PayloadJson(item.Payload),
                At = _clock.UtcNow.ToUniversalTime(),
            });
            await _db.SaveChangesAsync(ct);
            await tx.ReleaseSavepointAsync(RejectSavepoint, ct);
        }
        catch (Exception ex) when (FindPostgres(ex) is { } pg && IsItemLevel(pg.SqlState, attempt: 1))
        {
            await tx.RollbackToSavepointAsync(RejectSavepoint, ct);
            await tx.ReleaseSavepointAsync(RejectSavepoint, ct);
            _logger.LogError("Could not store rejected push item {ItemId} from {DeviceId} ({SqlState})", item.Id, deviceId, pg.SqlState);
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>jsonb cannot hold U+0000, so an escaped NUL in a string becomes U+FFFD.</summary>
    private static string PayloadJson(object payload) =>
        EscapedNul().Replace(JsonSerializer.Serialize(payload, payload.GetType(), Json), "$1\\uFFFD");

    [GeneratedRegex(@"(?<!\\)((?:\\\\)*)\\u0000")]
    private static partial Regex EscapedNul();

    private static string VehicleOpName(string? op) => op is null or "create" ? "create" : op == "setType" ? "setType" : "invalid";

    private async Task<ItemResult> ApplyVehicleAsync(PushVehicle v, string deviceId, Actor masterActor, CancellationToken ct)
    {
        switch (v.Op)
        {
            case null or "create":
                return await _masters.CreateVehicleAsync(v.Id, v.RegNo, v.VehicleTypeId, v.CreatedAt, masterActor, ct);
            case "setType":
                var actor = new Actor(Role.Officer, deviceId, await OnDutyOfficerNameAsync(v.OfficerId, ct));
                return await _masters.SetVehicleTypeAsync(v.Id, v.VehicleTypeId, actor, ct);
            default:
                return ItemResult.Rejected(v.Id, Validation);
        }
    }

    private static string OpName(string? op) => op is "create" or "update" or "void" ? op : "invalid";

    private async Task<ItemResult> ApplyEntryAsync(PushEntry e, string deviceId, CancellationToken ct) =>
        e.Op switch
        {
            "create" => ToItemResult(e.Id, await CreateEntryAsync(e, deviceId, ct)),
            "update" or "void" => await ApplyChangeAsync(e, deviceId, ct),
            _ => ItemResult.Rejected(e.Id, Validation),
        };

    private static ItemResult ToItemResult(Guid id, WriteResult result) => result.Status switch
    {
        WriteStatus.Accepted => ItemResult.Accepted(id),
        WriteStatus.Duplicate => ItemResult.Duplicate(id),
        _ => ItemResult.Rejected(id, result.Code ?? Validation),
    };

    private async Task<WriteResult> CreateEntryAsync(PushEntry e, string deviceId, CancellationToken ct)
    {
        if (e.Id == Guid.Empty || e.BusId is not { } requestedBus || e.OfficerId is not { } requestedOfficer
            || e.Tickets is not { } tickets || e.AmountPaise is not { } amountPaise || e.DeviceCreatedAt is not { } createdAt)
            return WriteResult.Rejected(Validation);

        var busId = await _masters.ResolveBusIdAsync(requestedBus, ct);
        var officerId = await _masters.ResolveOfficerIdAsync(requestedOfficer, ct);
        if (busId is null || officerId is null)
            return WriteResult.Rejected(Validation);

        var officerName = await _db.Officers.Where(o => o.Id == officerId).Select(o => o.Name).SingleAsync(ct);
        return await _entries.CreateAsync(
            new EntryCreate(e.Id, busId.Value, officerId.Value, tickets, amountPaise, createdAt, deviceId),
            new Actor(Role.Officer, deviceId, officerName), ct);
    }

    /// <summary>
    /// An update or void from the counter. Each op is applied at most once: its <c>opId</c> is
    /// recorded in applied_ops with the change (or with a no-op resend), and a later op with that
    /// id is a duplicate. The audit names the on-duty officer the op carries, or none.
    /// </summary>
    private async Task<ItemResult> ApplyChangeAsync(PushEntry e, string deviceId, CancellationToken ct)
    {
        if (e.OpId is not { } opId || opId == Guid.Empty)
            return ItemResult.Rejected(e.Id, Validation);

        // An op id recorded for a pass has no EntryId: it is another record's op, as in v1.
        var applied = await _db.AppliedOps.Where(o => o.OpId == opId).Select(o => new { o.EntryId }).SingleOrDefaultAsync(ct);
        if (applied is not null)
            return applied.EntryId == e.Id ? ItemResult.Duplicate(e.Id) : ItemResult.Rejected(e.Id, Validation);

        var actor = new Actor(Role.Officer, deviceId, await OnDutyOfficerNameAsync(e.OfficerId, ct));
        var result = e.Op == "update"
            ? await UpdateEntryAsync(e, actor, ct)
            : await _entries.VoidAsync(e.Id, e.VoidReason ?? string.Empty, actor, ct);

        if (result.Status != WriteStatus.Rejected)
        {
            _db.AppliedOps.Add(new AppliedOp { OpId = opId, EntryId = e.Id, Kind = e.Op!, At = _clock.UtcNow.ToUniversalTime() });
            await _db.SaveChangesAsync(ct);
        }
        return ToItemResult(e.Id, result);
    }

    private async Task<WriteResult> UpdateEntryAsync(PushEntry e, Actor actor, CancellationToken ct)
    {
        Guid? busId = null;
        if (e.BusId is { } requestedBus)
        {
            busId = await _masters.ResolveBusIdAsync(requestedBus, ct);
            if (busId is null)
                return WriteResult.Rejected(Validation);
        }
        return await _entries.UpdateAsync(e.Id, new EntryChange(busId, e.Tickets, e.AmountPaise), actor, null, ct);
    }

    /// <summary>The on-duty officer's name (aliases resolved); null when none was sent or the id is unknown.</summary>
    private async Task<string?> OnDutyOfficerNameAsync(Guid? officerId, CancellationToken ct)
    {
        if (officerId is not { } requested || await _masters.ResolveOfficerIdAsync(requested, ct) is not { } resolved)
            return null;
        return await _db.Officers.Where(o => o.Id == resolved).Select(o => o.Name).SingleAsync(ct);
    }

    private async Task<EntryDto?> CurrentEntryAsync(Guid entryId, CancellationToken ct) =>
        (await _db.Entries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == entryId, ct))?.ToDto();

    // ---- v2: vehicle passes (same rules and codes as entries) ----

    private async Task<ItemResult> ApplyPassAsync(PushPass p, string deviceId, CancellationToken ct) =>
        p.Op switch
        {
            "create" => ToItemResult(p.Id, await CreatePassAsync(p, deviceId, ct)),
            "update" or "void" => await ApplyPassChangeAsync(p, deviceId, ct),
            _ => ItemResult.Rejected(p.Id, Validation),
        };

    private async Task<WriteResult> CreatePassAsync(PushPass p, string deviceId, CancellationToken ct)
    {
        if (p.Id == Guid.Empty || p.OfficerId is not { } requestedOfficer
            || p.VehicleTypeId is not { } typeId || p.FeePaise is not { } feePaise || p.DeviceCreatedAt is not { } createdAt)
            return WriteResult.Rejected(Validation);

        // Aliases resolve to the canonical record, including a vehicle merged earlier in this push.
        // No vehicle id is a pass saved without a registration.
        Guid? vehicleId = null;
        if (p.VehicleId is { } requestedVehicle)
        {
            vehicleId = await _masters.ResolveVehicleIdAsync(requestedVehicle, ct);
            if (vehicleId is null)
                return WriteResult.Rejected(Validation);
        }
        var officerId = await _masters.ResolveOfficerIdAsync(requestedOfficer, ct);
        if (officerId is null)
            return WriteResult.Rejected(Validation);

        var officerName = await _db.Officers.Where(o => o.Id == officerId).Select(o => o.Name).SingleAsync(ct);
        return await _passes.CreateAsync(
            new PassCreate(p.Id, vehicleId, officerId.Value, typeId, feePaise, createdAt, deviceId),
            new Actor(Role.Officer, deviceId, officerName), ct);
    }

    /// <summary>
    /// A pass update or void from the counter, applied at most once by <c>opId</c> exactly as for
    /// entries. Op ids are shared with entries in applied_ops: an op id already recorded for an
    /// entry or another pass is rejected.
    /// </summary>
    private async Task<ItemResult> ApplyPassChangeAsync(PushPass p, string deviceId, CancellationToken ct)
    {
        if (p.OpId is not { } opId || opId == Guid.Empty)
            return ItemResult.Rejected(p.Id, Validation);

        var applied = await _db.AppliedOps.Where(o => o.OpId == opId).Select(o => new { o.PassId }).SingleOrDefaultAsync(ct);
        if (applied is not null)
            return applied.PassId == p.Id ? ItemResult.Duplicate(p.Id) : ItemResult.Rejected(p.Id, Validation);

        var actor = new Actor(Role.Officer, deviceId, await OnDutyOfficerNameAsync(p.OfficerId, ct));
        var result = p.Op == "update"
            ? await UpdatePassAsync(p, actor, ct)
            : await _passes.VoidAsync(p.Id, p.VoidReason ?? string.Empty, actor, ct);

        if (result.Status != WriteStatus.Rejected)
        {
            _db.AppliedOps.Add(new AppliedOp { OpId = opId, PassId = p.Id, Kind = p.Op!, At = _clock.UtcNow.ToUniversalTime() });
            await _db.SaveChangesAsync(ct);
        }
        return ToItemResult(p.Id, result);
    }

    private async Task<WriteResult> UpdatePassAsync(PushPass p, Actor actor, CancellationToken ct)
    {
        Guid? vehicleId = null;
        if (p.VehicleId is { } requestedVehicle)
        {
            vehicleId = await _masters.ResolveVehicleIdAsync(requestedVehicle, ct);
            if (vehicleId is null)
                return WriteResult.Rejected(Validation);
        }
        return await _passes.UpdateAsync(p.Id, new PassChange(vehicleId, p.VehicleTypeId, p.FeePaise), actor, null, ct);
    }

    private async Task<PassDto?> CurrentPassAsync(Guid passId, CancellationToken ct) =>
        (await _db.VehiclePasses.AsNoTracking().SingleOrDefaultAsync(x => x.Id == passId, ct))?.ToDto();

    /// <summary>
    /// Failures that belong to the item's data and would recur on resend: class 22 (data
    /// exception) and class 23 (constraint violation). A unique violation counts only on the
    /// first run; the re-run then sees the committed row.
    /// </summary>
    private static bool IsItemLevel(string sqlState, int attempt) =>
        sqlState == PostgresErrorCodes.UniqueViolation
            ? attempt == 0
            : sqlState.StartsWith("22", StringComparison.Ordinal) || sqlState.StartsWith("23", StringComparison.Ordinal);

    private static bool IsRetryable(Exception ex) =>
        FindPostgres(ex)?.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure;

    private static PostgresException? FindPostgres(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is PostgresException pg)
                return pg;
        return null;
    }
}
