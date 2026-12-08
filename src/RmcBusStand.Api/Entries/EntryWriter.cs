using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Entries;

/// <summary>
/// The only code path that creates, edits or voids entries. Each call writes the entry, its
/// audit row and the affected daily_bus_summary rows in one transaction: the caller's when one
/// is open (never committed here), otherwise its own. Rejections are decided before anything is
/// changed, so a rejected call leaves no pending changes on the DbContext. Resends are
/// Duplicate with no write: a create whose id exists, a void of a voided entry, and an update
/// whose requested values are already current (checked before the day lock).
/// </summary>
public sealed class EntryWriter
{
    private const string EntityName = "Entry";

    /// <summary>Per-entry input bounds (inclusive).</summary>
    public const int MaxTickets = 10_000;
    public const long MaxAmountPaise = 10_000_000_000;

    private static readonly WriteResult Validation = WriteResult.Rejected("VALIDATION");
    private static readonly WriteResult NotFound = WriteResult.Rejected("NOT_FOUND");
    private static readonly WriteResult DayLocked = WriteResult.Rejected("DAY_LOCKED");

    private readonly AppDbContext _db;
    private readonly IClock _clock;
    private readonly AuditWriter _audit;
    private readonly SummaryUpdater _summary;
    private readonly EntryOptions _options;

    public EntryWriter(AppDbContext db, IClock clock, AuditWriter audit, SummaryUpdater summary, IOptions<EntryOptions> options)
    {
        _db = db;
        _clock = clock;
        _audit = audit;
        _summary = summary;
        _options = options.Value;
    }

    private DateTimeOffset Now => _clock.UtcNow.ToUniversalTime();

    public Task<WriteResult> CreateAsync(EntryCreate command, Actor actor, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            if (await _db.Entries.AnyAsync(e => e.Id == command.Id, ct))
                return WriteResult.Duplicate;
            if (!InBounds(command.Tickets, command.AmountPaise))
                return Validation;

            var bus = await _db.Buses.AsNoTracking().SingleOrDefaultAsync(b => b.Id == command.BusId, ct);
            var officer = await _db.Officers.AsNoTracking().SingleOrDefaultAsync(o => o.Id == command.OfficerId, ct);
            if (bus is null || officer is null)
                return Validation;

            var now = Now;
            var (businessDate, clockSuspect) = BusinessDate.Resolve(command.DeviceCreatedAt, now, _options.MinDeviceTime);
            // The shift comes from the same instant the business date came from.
            var shift = Shifts.ShiftOf(BusinessDate.ResolveInstant(command.DeviceCreatedAt, now, _options.MinDeviceTime));
            var entry = new Entry
            {
                Id = command.Id,
                BusId = bus.Id,
                OfficerId = officer.Id,
                RegNoSnapshot = bus.RegNo,
                BusTypeSnapshot = bus.BusType,
                OfficerNameSnapshot = officer.Name,
                Tickets = command.Tickets,
                Amount = command.AmountPaise / 100m,
                BusinessDate = businessDate,
                Shift = shift,
                DeviceCreatedAt = command.DeviceCreatedAt.ToUniversalTime(),
                ServerReceivedAt = now,
                DeviceId = command.DeviceId,
                ClockSuspect = clockSuspect,
                UpdatedAt = now,
            };
            _db.Entries.Add(entry);
            _audit.Add(EntityName, entry.Id, "Create", null, new
            {
                busId = entry.BusId,
                officerId = entry.OfficerId,
                regNoSnapshot = entry.RegNoSnapshot,
                busTypeSnapshot = entry.BusTypeSnapshot,
                officerNameSnapshot = entry.OfficerNameSnapshot,
                tickets = entry.Tickets,
                amountPaise = command.AmountPaise,
                businessDate = entry.BusinessDate,
                shift = Shifts.Wire(entry.Shift),
                deviceCreatedAt = entry.DeviceCreatedAt,
                deviceId = entry.DeviceId,
                clockSuspect = entry.ClockSuspect,
            }, actor, null);

            await _db.SaveChangesAsync(ct);
            await _summary.RecomputeAsync([(entry.BusinessDate, entry.BusId)], ct);
            return WriteResult.Accepted;
        }, ct);

    /// <param name="reason">Required (non-blank) for Admin; optional for Officer.</param>
    public Task<WriteResult> UpdateAsync(Guid id, EntryChange change, Actor actor, string? reason, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var entry = await LoadForUpdateAsync(id, ct);
            if (entry is null)
                return NotFound;
            if (!InBounds(change.Tickets, change.AmountPaise))
                return Validation;
            if ((actor.Role == Role.Admin && string.IsNullOrWhiteSpace(reason)) || reason?.Length > Limits.Reason)
                return Validation;
            // A resend of an applied update: same values, nothing to do, whatever the day or state.
            if (IsNoOp(entry, change))
                return WriteResult.Duplicate;
            if (entry.IsVoided)
                return Validation;
            if (IsDayLocked(entry, actor))
                return DayLocked;

            Bus? newBus = null;
            if (change.BusId is { } busId && busId != entry.BusId)
            {
                newBus = await _db.Buses.AsNoTracking().SingleOrDefaultAsync(b => b.Id == busId, ct);
                if (newBus is null)
                    return Validation;
            }

            var oldValues = new Dictionary<string, object?>();
            var newValues = new Dictionary<string, object?>();
            void Changed(string field, object? before, object? after)
            {
                if (Equals(before, after))
                    return;
                oldValues[field] = before;
                newValues[field] = after;
            }

            if (newBus is not null)
            {
                Changed("busId", entry.BusId, newBus.Id);
                Changed("regNoSnapshot", entry.RegNoSnapshot, newBus.RegNo);
                Changed("busTypeSnapshot", entry.BusTypeSnapshot, newBus.BusType);
            }
            if (change.Tickets is { } tickets)
                Changed("tickets", entry.Tickets, tickets);
            if (change.AmountPaise is { } amountPaise)
                Changed("amountPaise", ToPaise(entry.Amount), amountPaise);


            var oldRow = (entry.BusinessDate, entry.BusId);
            if (newBus is not null)
            {
                entry.BusId = newBus.Id;
                entry.RegNoSnapshot = newBus.RegNo;
                entry.BusTypeSnapshot = newBus.BusType;
            }
            if (change.Tickets is { } t)
                entry.Tickets = t;
            if (change.AmountPaise is { } p)
                entry.Amount = p / 100m;
            entry.UpdatedAt = Now;

            var action = actor.Role == Role.Admin ? "AdminUpdate" : "Update";
            _audit.Add(EntityName, entry.Id, action, oldValues, newValues, actor, NullIfBlank(reason));

            await _db.SaveChangesAsync(ct);
            await _summary.RecomputeAsync([oldRow, (entry.BusinessDate, entry.BusId)], ct);
            return WriteResult.Accepted;
        }, ct);

    public Task<WriteResult> VoidAsync(Guid id, string reason, Actor actor, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var entry = await LoadForUpdateAsync(id, ct);
            if (entry is null)
                return NotFound;
            if (string.IsNullOrWhiteSpace(reason) || reason.Length > Limits.Reason)
                return Validation;
            // A resend of an applied void: nothing to do, whatever the day.
            if (entry.IsVoided)
                return WriteResult.Duplicate;
            if (IsDayLocked(entry, actor))
                return DayLocked;

            entry.IsVoided = true;
            entry.VoidReason = reason;
            entry.UpdatedAt = Now;

            var action = actor.Role == Role.Admin ? "AdminVoid" : "Void";
            _audit.Add(EntityName, entry.Id, action, new { isVoided = false }, new { isVoided = true }, actor, reason);

            await _db.SaveChangesAsync(ct);
            await _summary.RecomputeAsync([(entry.BusinessDate, entry.BusId)], ct);
            return WriteResult.Accepted;
        }, ct);

    /// <summary>Row lock so concurrent edits/voids of one entry run one after the other.</summary>
    private Task<Entry?> LoadForUpdateAsync(Guid id, CancellationToken ct) =>
        _db.Entries.FromSql($"SELECT * FROM entries WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(ct);

    /// <summary>The counter may change only today's entries (IST, server clock); Admin may change any day.</summary>
    private bool IsDayLocked(Entry entry, Actor actor) =>
        actor.Role != Role.Admin && entry.BusinessDate != BusinessDate.FromUtc(Now);

    private async Task<WriteResult> InTransactionAsync(Func<Task<WriteResult>> work, CancellationToken ct)
    {
        if (_db.Database.CurrentTransaction is not null)
            return await work();

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var result = await work();
        if (result.Status == WriteStatus.Accepted)
            await tx.CommitAsync(ct);
        else
            await tx.RollbackAsync(ct);
        return result;
    }

    /// <summary>True when every requested field already has the requested value.</summary>
    private static bool IsNoOp(Entry entry, EntryChange change) =>
        (change.BusId is null || change.BusId == entry.BusId)
        && (change.Tickets is null || change.Tickets == entry.Tickets)
        && (change.AmountPaise is null || change.AmountPaise == ToPaise(entry.Amount));

    private static bool InBounds(int? tickets, long? amountPaise) =>
        (tickets is null or (>= 0 and <= MaxTickets)) && (amountPaise is null or (>= 0 and <= MaxAmountPaise));

    private static long ToPaise(decimal amount) => (long)(amount * 100m);

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
