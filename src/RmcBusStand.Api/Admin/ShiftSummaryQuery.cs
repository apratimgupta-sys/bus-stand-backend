using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Fees;

namespace RmcBusStand.Api.Admin;

/// <summary>
/// Live totals per shift: non-voided ticket amounts and non-voided pass fees. <c>TicketsPaise</c> is always the real
/// ticket total; <c>ExpectedPaise</c> is the cash the shift is expected to bring in: passes only while
/// <c>Features:TicketEntries</c> is off, tickets plus passes when it is on.
/// </summary>
public sealed record ShiftTotals(Shift Shift, long TicketsPaise, long PassesPaise, long ExpectedPaise);

/// <summary>
/// Expected cash is always computed from the records, never stored. A deposit keeps the expected
/// amount at the time it was recorded; <c>ChangedSinceDeposit</c> = current expected − that amount and
/// <c>Difference</c> = deposited − current expected (negative = shortfall).
/// </summary>
public sealed class ShiftSummaryQuery
{
    public static readonly Shift[] AllShifts = [Shift.Morning, Shift.Evening];

    private readonly AppDbContext _db;

    private readonly bool _ticketsCount;

    public ShiftSummaryQuery(AppDbContext db, IConfiguration config)
    {
        _db = db;
        _ticketsCount = config.GetValue<bool>("Features:TicketEntries");
    }

    public async Task<IReadOnlyList<ShiftTotals>> TotalsAsync(DateOnly date, CancellationToken ct)
    {
        var tickets = await _db.Entries.AsNoTracking()
            .Where(e => e.BusinessDate == date && !e.IsVoided)
            .GroupBy(e => e.Shift).Select(g => new { Shift = g.Key, Sum = g.Sum(e => e.Amount) })
            .ToDictionaryAsync(x => x.Shift, x => x.Sum, ct);
        var passes = await _db.VehiclePasses.AsNoTracking()
            .Where(p => p.BusinessDate == date && !p.IsVoided)
            .GroupBy(p => p.Shift).Select(g => new { Shift = g.Key, Sum = g.Sum(p => p.Fee) })
            .ToDictionaryAsync(x => x.Shift, x => x.Sum, ct);
        return AllShifts.Select(s =>
        {
            var ticketsPaise = FeeService.ToPaise(tickets.GetValueOrDefault(s));
            var passesPaise = FeeService.ToPaise(passes.GetValueOrDefault(s));
            return new ShiftTotals(s, ticketsPaise, passesPaise, _ticketsCount ? ticketsPaise + passesPaise : passesPaise);
        }).ToList();
    }

    public async Task<long> ExpectedPaiseAsync(DateOnly date, Shift shift, CancellationToken ct) =>
        (await TotalsAsync(date, ct)).Single(t => t.Shift == shift).ExpectedPaise;

    public async Task<ShiftSummaryResponse> GetAsync(DateOnly date, CancellationToken ct)
    {
        var totals = await TotalsAsync(date, ct);
        var deposits = await _db.ShiftDeposits.AsNoTracking().Where(d => d.BusinessDate == date).ToListAsync(ct);
        var rows = totals.Select(t =>
        {
            var deposit = deposits.SingleOrDefault(d => d.Shift == t.Shift);
            var dto = deposit?.ToDto();
            return new ShiftSummaryRow(
                Shifts.Wire(t.Shift), t.TicketsPaise, t.PassesPaise, t.ExpectedPaise, dto,
                dto is null ? null : dto.AmountPaise - t.ExpectedPaise,
                dto is null ? null : t.ExpectedPaise - dto.ExpectedAtRecordingPaise);
        }).ToList();
        return new ShiftSummaryResponse(date, rows);
    }
}
