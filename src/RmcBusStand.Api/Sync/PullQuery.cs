using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Fees;

namespace RmcBusStand.Api.Sync;

/// <summary>
/// Builds the pull snapshot: all buses, active officers, and entries for today and yesterday (IST)
/// (v1, unchanged). With <c>v2</c> (the client sent <c>?v=2</c>) it adds each entry's shift, every
/// vehicle type, the whole fee history, active vehicles and passes for today and yesterday; without
/// it none of that is read or sent.
/// </summary>
public sealed class PullQuery
{
    private readonly AppDbContext _db;
    private readonly IClock _clock;
    private readonly FeeService _fees;

    public PullQuery(AppDbContext db, IClock clock, FeeService fees)
    {
        _db = db;
        _clock = clock;
        _fees = fees;
    }

    public async Task<PullResponse> RunAsync(bool v2, CancellationToken ct)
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
                e.ClockSuspect, e.ServerReceivedAt, e.UpdatedAt, e.Shift,
            })
            .ToListAsync(ct);

        var entryDtos = entries.Select(e => new EntryDto(
            e.Id, e.BusId, e.OfficerId, e.RegNoSnapshot, (int)e.BusTypeSnapshot, e.OfficerNameSnapshot,
            e.Tickets, (long)(e.Amount * 100m), e.BusinessDate, e.DeviceCreatedAt, e.IsVoided, e.VoidReason,
            e.ClockSuspect, e.ServerReceivedAt, e.UpdatedAt, v2 ? Shifts.Wire(e.Shift) : null)).ToList();
        if (!v2)
            return new PullResponse(now, today, buses, officers, entryDtos);

        // v2: the same type and fee-history shapes as GET /api/fees.
        var fees = await _fees.ListAsync(ct);

        var vehicles = await _db.Vehicles.AsNoTracking()
            .Where(v => v.IsActive)
            .OrderBy(v => v.RegNo)
            .Select(v => new VehicleDto(v.Id, v.RegNo, v.VehicleTypeId, v.IsActive))
            .ToListAsync(ct);

        var passes = await _db.VehiclePasses.AsNoTracking()
            .Where(p => p.BusinessDate == today || p.BusinessDate == yesterday)
            .OrderByDescending(p => p.DeviceCreatedAt).ThenBy(p => p.Id)
            .ToListAsync(ct);

        return new PullResponse(
            now, today, buses, officers, entryDtos,
            fees.Types, fees.History, vehicles,
            passes.Select(p => p.ToDto()).ToList());
    }
}
