using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;

namespace RmcBusStand.Api.Sync;

/// <summary>
/// Applies one push in a single transaction: officers, then buses, then entries, each in its own
/// savepoint so an item with bad data is rolled back alone and reported as rejected. Any other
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
    private readonly IClock _clock;
    private readonly ILogger<PushProcessor> _logger;

    public PushProcessor(AppDbContext db, MasterWriter masters, EntryWriter entries, IClock clock, ILogger<PushProcessor> logger)
    {
        _db = db;
        _masters = masters;
        _entries = entries;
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
                    results.Add(await RunItemAsync(new PushItem(e.Id, "entry", OpName(e.Op), e), deviceId,
                        () => ApplyEntryAsync(e, deviceId, ct), ct));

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
                _logger.LogError(ex, "Push from {DeviceId} aborted and rolled back; the device must resend", deviceId);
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

    private static string OpName(string? op) => op is "create" or "update" or "void" ? op : "invalid";

    private async Task<ItemResult> ApplyEntryAsync(PushEntry e, string deviceId, CancellationToken ct)
    {
        var result = e.Op switch
        {
            "create" => await CreateEntryAsync(e, deviceId, ct),
            "update" => await UpdateEntryAsync(e, deviceId, ct),
            "void" => await _entries.VoidAsync(e.Id, e.VoidReason ?? string.Empty,
                new Actor(Role.Officer, deviceId, await EntryOfficerNameAsync(e.Id, ct)), ct),
            _ => WriteResult.Rejected(Validation),
        };
        return result.Status switch
        {
            WriteStatus.Accepted => ItemResult.Accepted(e.Id),
            WriteStatus.Duplicate => ItemResult.Duplicate(e.Id),
            _ => ItemResult.Rejected(e.Id, result.Code ?? Validation),
        };
    }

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

    private async Task<WriteResult> UpdateEntryAsync(PushEntry e, string deviceId, CancellationToken ct)
    {
        Guid? busId = null;
        if (e.BusId is { } requestedBus)
        {
            busId = await _masters.ResolveBusIdAsync(requestedBus, ct);
            if (busId is null)
                return WriteResult.Rejected(Validation);
        }

        var actor = new Actor(Role.Officer, deviceId, await EntryOfficerNameAsync(e.Id, ct));
        return await _entries.UpdateAsync(e.Id, new EntryChange(busId, e.Tickets, e.AmountPaise), actor, null, ct);
    }

    private Task<string?> EntryOfficerNameAsync(Guid entryId, CancellationToken ct) =>
        _db.Entries.Where(x => x.Id == entryId).Select(x => (string?)x.OfficerNameSnapshot).SingleOrDefaultAsync(ct);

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
