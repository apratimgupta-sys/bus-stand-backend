using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Sync;

/// <summary>Builds the pull snapshot: all buses, active officers, and entries for today and yesterday (IST).</summary>
public sealed class PullQuery
{
    private readonly AppDbContext _db;
    private readonly IClock _clock;

    public PullQuery(AppDbContext db, IClock clock)
    {
        _db = db;
        _clock = clock;
    }

    public async Task<PullResponse> RunAsync(CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var today = BusinessDate.FromUtc(now);
        var yesterday = today.AddDays(-1);

        var buses = await _db.Buses.AsNoTracking()
            .OrderBy(b => b.RegNo)
            .Select(b => new BusDto(b.Id, b.RegNo, (int)b.BusType, b.IsActive))
            .ToListAsync(ct);

        var officers = await _db.Officers.AsNoTracking()
            .Where(o => o.IsActive)
            .OrderBy(o => o.Name)
            .Select(o => new OfficerDto(o.Id, o.Name))
            .ToListAsync(ct);

        // Amount is numeric(12,2): multiplying by 100 in decimal is exact, then narrowed to long.
        var entries = await _db.Entries.AsNoTracking()
            .Where(e => e.BusinessDate == today || e.BusinessDate == yesterday)
            .OrderByDescending(e => e.DeviceCreatedAt).ThenBy(e => e.Id)
            .Select(e => new
            {
                e.Id, e.BusId, e.OfficerId, e.RegNoSnapshot, e.BusTypeSnapshot, e.OfficerNameSnapshot,
                e.Tickets, e.Amount, e.BusinessDate, e.DeviceCreatedAt, e.IsVoided, e.VoidReason,
                e.ClockSuspect, e.ServerReceivedAt, e.UpdatedAt,
            })
            .ToListAsync(ct);

        return new PullResponse(
            now, today, buses, officers,
            entries.Select(e => new EntryDto(
                e.Id, e.BusId, e.OfficerId, e.RegNoSnapshot, (int)e.BusTypeSnapshot, e.OfficerNameSnapshot,
                e.Tickets, (long)(e.Amount * 100m), e.BusinessDate, e.DeviceCreatedAt, e.IsVoided, e.VoidReason,
                e.ClockSuspect, e.ServerReceivedAt, e.UpdatedAt)).ToList());
    }
}
