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
public sealed record ShiftTotals(DateOnly Date, Shift Shift, long TicketsPaise, long PassesPaise, long ExpectedPaise);

/// <summary>A <see cref="ShiftSummaryRow"/> with its business date (range queries).</summary>
public sealed record DatedShiftSummaryRow(DateOnly Date, ShiftSummaryRow Row);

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

    /// <summary>Whether ticket amounts count towards the expected cash (<c>Features:TicketEntries</c>).</summary>
    public bool TicketsIncluded => _ticketsCount;

    public Task<IReadOnlyList<ShiftTotals>> TotalsAsync(DateOnly date, CancellationToken ct) =>
        TotalsForRangeAsync(date, date, null, ct);

    /// <summary>
    /// One row per (business date, shift) from <paramref name="from"/> to <paramref name="to"/> (both inclusive),
    /// oldest date first and morning before evening, days without records included (zeros). A
    /// <paramref name="shift"/> keeps only that shift.
    /// </summary>
    public Task<IReadOnlyList<ShiftTotals>> TotalsForRangeAsync(DateOnly from, DateOnly to, Shift? shift, CancellationToken ct) =>
        TotalsForRangeAsync(from, to, shift, null, ct);

    /// <summary>
    /// As <see cref="TotalsForRangeAsync(DateOnly, DateOnly, Shift?, CancellationToken)"/>, with the non-voided pass
    /// fees per (date, shift) already summed by the caller over the same range and shift, all types and officers
    /// (the dashboard reads them in its own scan); missing keys are 0. Null reads them here.
    /// </summary>
    public async Task<IReadOnlyList<ShiftTotals>> TotalsForRangeAsync(
        DateOnly from, DateOnly to, Shift? shift, IReadOnlyDictionary<(DateOnly, Shift), decimal>? passFees, CancellationToken ct)
    {
        var entryQuery = _db.Entries.AsNoTracking().Where(e => e.BusinessDate >= from && e.BusinessDate <= to && !e.IsVoided);
        if (shift is { } only)
            entryQuery = entryQuery.Where(e => e.Shift == only);
        var tickets = await entryQuery
            .GroupBy(e => new { e.BusinessDate, e.Shift }).Select(g => new { g.Key.BusinessDate, g.Key.Shift, Sum = g.Sum(e => e.Amount) })
            .ToDictionaryAsync(x => (x.BusinessDate, x.Shift), x => x.Sum, ct);
        var passes = passFees ?? await PassFeesAsync(from, to, shift, ct);
        Shift[] shifts = shift is { } s ? [s] : AllShifts;
        var rows = new List<ShiftTotals>();
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            foreach (var sh in shifts)
            {
                var ticketsPaise = FeeService.ToPaise(tickets.GetValueOrDefault((date, sh)));
                var passesPaise = FeeService.ToPaise(passes.GetValueOrDefault((date, sh)));
                rows.Add(new ShiftTotals(date, sh, ticketsPaise, passesPaise, _ticketsCount ? ticketsPaise + passesPaise : passesPaise));
            }
        }
        return rows;
    }

    private async Task<IReadOnlyDictionary<(DateOnly, Shift), decimal>> PassFeesAsync(DateOnly from, DateOnly to, Shift? shift, CancellationToken ct)
    {
        var passQuery = _db.VehiclePasses.AsNoTracking().Where(p => p.BusinessDate >= from && p.BusinessDate <= to && !p.IsVoided);
        if (shift is { } only)
            passQuery = passQuery.Where(p => p.Shift == only);
        return await passQuery
            .GroupBy(p => new { p.BusinessDate, p.Shift }).Select(g => new { g.Key.BusinessDate, g.Key.Shift, Sum = g.Sum(p => p.Fee) })
            .ToDictionaryAsync(x => (x.BusinessDate, x.Shift), x => x.Sum, ct);
    }

    public async Task<long> ExpectedPaiseAsync(DateOnly date, Shift shift, CancellationToken ct) =>
        (await TotalsAsync(date, ct)).Single(t => t.Shift == shift).ExpectedPaise;

    public async Task<ShiftSummaryResponse> GetAsync(DateOnly date, CancellationToken ct) =>
        new(date, (await SummaryForRangeAsync(date, date, null, ct)).Select(r => r.Row).ToList());

    /// <summary>
    /// The shift-summary rows of every (date, shift) in the range, in <see cref="TotalsForRangeAsync"/> order, each
    /// with its deposit, difference and change since the deposit. <paramref name="passFees"/> as for
    /// <see cref="TotalsForRangeAsync(DateOnly, DateOnly, Shift?, IReadOnlyDictionary{ValueTuple{DateOnly, Shift}, decimal}?, CancellationToken)"/>.
    /// </summary>
    public async Task<IReadOnlyList<DatedShiftSummaryRow>> SummaryForRangeAsync(
        DateOnly from, DateOnly to, Shift? shift, CancellationToken ct,
        IReadOnlyDictionary<(DateOnly, Shift), decimal>? passFees = null)
    {
        var totals = await TotalsForRangeAsync(from, to, shift, passFees, ct);
        var depositQuery = _db.ShiftDeposits.AsNoTracking().Where(d => d.BusinessDate >= from && d.BusinessDate <= to);
        if (shift is { } only)
            depositQuery = depositQuery.Where(d => d.Shift == only);
        var deposits = await depositQuery.ToDictionaryAsync(d => (d.BusinessDate, d.Shift), ct);
        return totals.Select(t =>
        {
            var dto = deposits.GetValueOrDefault((t.Date, t.Shift))?.ToDto();
            return new DatedShiftSummaryRow(t.Date, new ShiftSummaryRow(
                Shifts.Wire(t.Shift), t.TicketsPaise, t.PassesPaise, t.ExpectedPaise, dto,
                dto is null ? null : dto.AmountPaise - t.ExpectedPaise,
                dto is null ? null : t.ExpectedPaise - dto.ExpectedAtRecordingPaise));
        }).ToList();
    }
}
