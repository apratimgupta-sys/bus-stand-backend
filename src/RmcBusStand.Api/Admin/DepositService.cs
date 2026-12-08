using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;
using RmcBusStand.Api.Fees;

namespace RmcBusStand.Api.Admin;

/// <summary>
/// Admin-only cash deposits, one per (business date, shift). Recording stores the expected cash at that
/// moment; a correction changes amount and note (reason required, audited) and re-snapshots that stored
/// figure to the expected cash at the moment of the correction.
/// <c>Code</c> on a failed outcome is VALIDATION, NOT_FOUND or CONFLICT.
/// </summary>
public sealed class DepositService
{
    private static readonly Actor Admin = new(Role.Admin, null, null);

    private readonly AppDbContext _db;
    private readonly IClock _clock;
    private readonly AuditWriter _audit;
    private readonly ShiftSummaryQuery _summary;

    public DepositService(AppDbContext db, IClock clock, AuditWriter audit, ShiftSummaryQuery summary)
    {
        _db = db;
        _clock = clock;
        _audit = audit;
        _summary = summary;
    }

    public async Task<Outcome<DepositDto>> RecordAsync(RecordDepositRequest request, Guid? userId, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || !TryParseShift(request.Shift, out var shift)
            || !ValidAmount(request.AmountPaise)
            || !ValidNote(request.Note))
            return Outcome<DepositDto>.Fail("VALIDATION");
        // No delete exists, so a typo date would hold its slot forever: refuse dates after today (IST).
        if (date > BusinessDate.FromUtc(_clock.UtcNow))
            return Outcome<DepositDto>.Fail("VALIDATION");

        // One snapshot for the expected-cash sums and the insert, so a record syncing in between cannot be missed.
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (await _db.ShiftDeposits.AnyAsync(d => d.BusinessDate == date && d.Shift == shift, ct))
            return Outcome<DepositDto>.Fail("CONFLICT");

        var now = _clock.UtcNow.ToUniversalTime();
        var expected = await _summary.ExpectedPaiseAsync(date, shift, ct);
        var deposit = new ShiftDeposit
        {
            Id = Guid.CreateVersion7(),
            BusinessDate = date,
            Shift = shift,
            Amount = request.AmountPaise!.Value / 100m,
            ExpectedAtRecording = expected / 100m,
            Note = NullIfBlank(request.Note),
            RecordedByUserId = userId ?? Guid.Empty,
            RecordedAt = now,
            UpdatedAt = now,
        };
        _db.ShiftDeposits.Add(deposit);
        _audit.Add("ShiftDeposit", deposit.Id, "Create", null, new
        {
            businessDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            shift = Shifts.Wire(shift),
            amountPaise = request.AmountPaise,
            expectedAtRecordingPaise = expected,
            note = deposit.Note,
        }, Admin, null);
        try
        {
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Outcome<DepositDto>.Fail("CONFLICT");
        }
        return Outcome<DepositDto>.Ok(deposit.ToDto());
    }

    /// <summary>
    /// Replaces amount and note, and re-snapshots <c>ExpectedAtRecording</c> to the current expected cash
    /// (the admin has looked at today's figure), so "changed since deposit" is 0 right after a correction.
    /// The read of the expected cash and the update share one RepeatableRead snapshot, as in recording.
    /// No audit row and no write when nothing (amount, note, expected) changes.
    /// </summary>
    public async Task<Outcome<DepositDto>> CorrectAsync(Guid id, CorrectDepositRequest request, CancellationToken ct)
    {
        // Two corrections of one deposit at once: the later one hits a serialization failure under
        // RepeatableRead; run it again on a fresh snapshot, so the last write wins (R-V6), both audited.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CorrectOnceAsync(id, request, ct);
            }
            catch (Exception ex) when (attempt < 5 && IsSerializationFailure(ex))
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

    private static bool IsSerializationFailure(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure })
                return true;
        return false;
    }

    private async Task<Outcome<DepositDto>> CorrectOnceAsync(Guid id, CorrectDepositRequest request, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var deposit = await _db.ShiftDeposits.SingleOrDefaultAsync(d => d.Id == id, ct);
        if (deposit is null)
            return Outcome<DepositDto>.Fail("NOT_FOUND");
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > Limits.Reason
            || !ValidAmount(request.AmountPaise) || !ValidNote(request.Note))
            return Outcome<DepositDto>.Fail("VALIDATION");

        var amount = request.AmountPaise!.Value / 100m;
        var note = NullIfBlank(request.Note);
        var expected = await _summary.ExpectedPaiseAsync(deposit.BusinessDate, deposit.Shift, ct);
        var expectedAmount = expected / 100m;
        if (amount != deposit.Amount || note != deposit.Note || expectedAmount != deposit.ExpectedAtRecording)
        {
            _audit.Add("ShiftDeposit", id, "AdminUpdate",
                new
                {
                    amountPaise = FeeService.ToPaise(deposit.Amount),
                    note = deposit.Note,
                    expectedAtRecordingPaise = FeeService.ToPaise(deposit.ExpectedAtRecording),
                },
                new { amountPaise = request.AmountPaise, note, expectedAtRecordingPaise = expected },
                Admin, request.Reason.Trim());
            deposit.Amount = amount;
            deposit.Note = note;
            deposit.ExpectedAtRecording = expectedAmount;
            deposit.UpdatedAt = _clock.UtcNow.ToUniversalTime();
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return Outcome<DepositDto>.Ok(deposit.ToDto());
    }

    private static bool TryParseShift(string? wire, out Shift shift)
    {
        shift = wire switch { "morning" => Shift.Morning, "evening" => Shift.Evening, _ => 0 };
        return shift != 0;
    }

    private static bool ValidAmount(long? paise) => paise is >= 0 and <= FeeService.MaxFeePaise;

    private static bool ValidNote(string? note) => note is null || note.Trim().Length <= Limits.Reason;

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
