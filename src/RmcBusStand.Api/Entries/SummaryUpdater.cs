using System.Buffers.Binary;
using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Entries;

/// <summary>
/// Rebuilds daily_bus_summary rows from non-voided entries. Must run inside the transaction
/// that wrote the entries, after they are saved.
/// </summary>
public sealed class SummaryUpdater
{
    private readonly AppDbContext _db;
    private readonly IClock _clock;

    public SummaryUpdater(AppDbContext db, IClock clock)
    {
        _db = db;
        _clock = clock;
    }

    /// <summary>
    /// Takes a transaction-scoped advisory lock per (business_date, bus_id), in a fixed order so
    /// two writers touching the same pair of rows cannot deadlock, then recomputes each row:
    /// upserted while it has entries, deleted when its count reaches 0. Under READ COMMITTED the
    /// recompute runs after any concurrent writer holding the lock has committed, so it sees
    /// that writer's entries and the totals stay exact.
    /// </summary>
    public async Task RecomputeAsync(IEnumerable<(DateOnly BusinessDate, Guid BusId)> keys, CancellationToken ct)
    {
        var ordered = keys.Distinct()
            .Select(k => (Row: k, Lock: LockKey(k.BusinessDate, k.BusId)))
            .OrderBy(x => x.Lock.Date).ThenBy(x => x.Lock.Bus)
            .ToList();

        foreach (var (_, (lockDate, lockBus)) in ordered)
            await _db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({lockDate}, {lockBus})", ct);

        var now = _clock.UtcNow.ToUniversalTime();
        foreach (var ((date, busId), _) in ordered)
        {
            await _db.Database.ExecuteSqlAsync($"""
                DELETE FROM daily_bus_summary s
                WHERE s.business_date = {date} AND s.bus_id = {busId}
                  AND NOT EXISTS (
                      SELECT 1 FROM entries e
                      WHERE e.business_date = {date} AND e.bus_id = {busId} AND NOT e.is_voided)
                """, ct);

            await _db.Database.ExecuteSqlAsync($"""
                INSERT INTO daily_bus_summary
                    (business_date, bus_id, bus_type, entry_count, tickets_total, amount_total, updated_at)
                SELECT {date}, {busId},
                       (array_agg(e.bus_type_snapshot ORDER BY e.server_received_at DESC, e.id DESC))[1],
                       count(*)::int, sum(e.tickets)::int, sum(e.amount), {now}
                FROM entries e
                WHERE e.business_date = {date} AND e.bus_id = {busId} AND NOT e.is_voided
                HAVING count(*) > 0
                ON CONFLICT (business_date, bus_id) DO UPDATE SET
                    bus_type = excluded.bus_type,
                    entry_count = excluded.entry_count,
                    tickets_total = excluded.tickets_total,
                    amount_total = excluded.amount_total,
                    updated_at = excluded.updated_at
                """, ct);
        }
    }

    /// <summary>Two-int advisory lock key: (day number, bus id folded to 32 bits). Collisions only over-serialise.</summary>
    private static (int Date, int Bus) LockKey(DateOnly date, Guid busId)
    {
        Span<byte> bytes = stackalloc byte[16];
        busId.TryWriteBytes(bytes);
        var folded = BinaryPrimitives.ReadInt32LittleEndian(bytes)
            ^ BinaryPrimitives.ReadInt32LittleEndian(bytes[4..])
            ^ BinaryPrimitives.ReadInt32LittleEndian(bytes[8..])
            ^ BinaryPrimitives.ReadInt32LittleEndian(bytes[12..]);
        return (date.DayNumber, folded);
    }
}
