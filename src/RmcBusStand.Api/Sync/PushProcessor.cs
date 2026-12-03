using Microsoft.EntityFrameworkCore;
using Npgsql;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Entries;

namespace RmcBusStand.Api.Sync;

/// <summary>
/// Applies one push in a single transaction: officers, then buses, then entries, each in its own
/// savepoint so a failing item is rolled back alone and reported as rejected. Resends are safe:
/// every item is keyed by its device-made id.
/// </summary>
public sealed class PushProcessor
{
    public const int MaxItems = 500;

    /// <summary>Retries of the whole transaction after a deadlock or serialization failure.</summary>
    private const int MaxRetries = 3;

    private const string Savepoint = "push_item";
    private const string Validation = "VALIDATION";

    private readonly AppDbContext _db;
    private readonly MasterWriter _masters;
    private readonly EntryWriter _entries;
    private readonly ILogger<PushProcessor> _logger;

    public PushProcessor(AppDbContext db, MasterWriter masters, EntryWriter entries, ILogger<PushProcessor> logger)
    {
        _db = db;
        _masters = masters;
        _entries = entries;
        _logger = logger;
    }

    /// <summary>
    /// Returns one result per item in request order, or null when the transaction still hit a
    /// deadlock or serialization failure after <see cref="MaxRetries"/> retries.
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
                    results.Add(await RunItemAsync(o.Id,
                        () => _masters.CreateOfficerAsync(o.Id, o.Name, o.CreatedAt, masterActor, ct), ct));
                foreach (var b in request.Buses ?? [])
                    results.Add(await RunItemAsync(b.Id,
                        () => _masters.CreateBusAsync(b.Id, b.RegNo, b.BusType, b.CreatedAt, masterActor, ct), ct));
                foreach (var e in request.Entries ?? [])
                    results.Add(await RunItemAsync(e.Id, () => ApplyEntryAsync(e, deviceId, ct), ct));

                await tx.CommitAsync(ct);
                return new PushResponse(results);
            }
            catch (Exception ex) when (IsRetryable(ex))
            {
                _logger.LogWarning(ex, "Push from {DeviceId} hit {SqlState} (attempt {Attempt}); retrying the transaction",
                    deviceId, FindPostgres(ex)?.SqlState, attempt + 1);
            }
        }
        return null;
    }

    /// <summary>
    /// Runs one item in a savepoint. On failure the savepoint is rolled back and the tracker
    /// cleared; a unique violation (a concurrent resend got there first) re-runs the item once so
    /// its lookup reports duplicate/merged. Deadlocks and serialization failures propagate so the
    /// whole transaction is retried.
    /// </summary>
    private async Task<ItemResult> RunItemAsync(Guid id, Func<Task<ItemResult>> work, CancellationToken ct)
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
            catch (Exception ex) when (ex is not OperationCanceledException && !IsRetryable(ex))
            {
                // ROLLBACK TO keeps the savepoint; release it so failed items don't nest subtransactions.
                await tx.RollbackToSavepointAsync(Savepoint, ct);
                await tx.ReleaseSavepointAsync(Savepoint, ct);
                if (attempt == 0 && FindPostgres(ex)?.SqlState == PostgresErrorCodes.UniqueViolation)
                    continue;

                _logger.LogError(ex, "Push item {ItemId} failed; rejected", id);
                return ItemResult.Rejected(id, Validation);
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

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
