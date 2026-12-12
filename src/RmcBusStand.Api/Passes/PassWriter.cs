using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;
using RmcBusStand.Api.Fees;

namespace RmcBusStand.Api.Passes;

/// <summary>
/// <c>VehicleId</c> and <c>OfficerId</c> are canonical ids (aliases already resolved by the caller).
/// A null <c>VehicleId</c> is a pass saved without a registration.
/// </summary>
public record PassCreate(
    Guid Id, Guid? VehicleId, Guid OfficerId, Guid VehicleTypeId, long FeePaise, DateTimeOffset DeviceCreatedAt, string DeviceId);

/// <summary>
/// Fields left null are not changed. A new <c>VehicleId</c> (canonical) without a
/// <c>VehicleTypeId</c> takes that vehicle's type.
/// </summary>
public record PassChange(Guid? VehicleId, Guid? VehicleTypeId, long? FeePaise);

/// <summary>
/// The only code path that creates, edits or voids vehicle passes; the rules mirror
/// <see cref="EntryWriter"/>. Each call writes the pass and its audit row in the caller's
/// transaction when one is open (never committed here), otherwise in its own. Rejections are
/// decided before anything is changed. Resends are Duplicate with no write: a create whose id
/// exists, a void of a voided pass, an update whose requested values are already current
/// (checked before the day lock).
/// <para>
/// A pass keeps what was charged: snapshots of the registration, the type and its name, and the
/// fee the device sent. <c>FeeDiffers</c> records whether that fee differs from the fee list for
/// the pass's type on its business date (true when the type has no fee then). The business date
/// and the shift come from the same instant (<see cref="BusinessDate.ResolveInstant"/>).
/// </para>
/// </summary>
public sealed class PassWriter
{
    private const string EntityName = "VehiclePass";

    /// <summary>Fee bounds in paise (inclusive), as for fee-list changes.</summary>
    public const long MinFeePaise = 1;
    public const long MaxFeePaise = FeeService.MaxFeePaise;

    private static readonly WriteResult Validation = WriteResult.Rejected("VALIDATION");
    private static readonly WriteResult NotFound = WriteResult.Rejected("NOT_FOUND");
    private static readonly WriteResult DayLocked = WriteResult.Rejected("DAY_LOCKED");

    private readonly AppDbContext _db;
    private readonly IClock _clock;
    private readonly AuditWriter _audit;
    private readonly FeeService _fees;
    private readonly EntryOptions _options;

    public PassWriter(AppDbContext db, IClock clock, AuditWriter audit, FeeService fees, IOptions<EntryOptions> options)
    {
        _db = db;
        _clock = clock;
        _audit = audit;
        _fees = fees;
        _options = options.Value;
    }

    private DateTimeOffset Now => _clock.UtcNow.ToUniversalTime();

    public Task<WriteResult> CreateAsync(PassCreate command, Actor actor, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            if (await _db.VehiclePasses.AnyAsync(p => p.Id == command.Id, ct))
                return WriteResult.Duplicate;
            if (!InBounds(command.FeePaise))
                return Validation;

            var vehicle = command.VehicleId is { } vehicleId
                ? await _db.Vehicles.AsNoTracking().SingleOrDefaultAsync(v => v.Id == vehicleId, ct)
                : null;
            var officer = await _db.Officers.AsNoTracking().SingleOrDefaultAsync(o => o.Id == command.OfficerId, ct);
            // A type deactivated since the device charged the pass is still accepted: the money was collected.
            var type = await _db.VehicleTypes.AsNoTracking().SingleOrDefaultAsync(t => t.Id == command.VehicleTypeId, ct);
            if ((command.VehicleId is not null && vehicle is null) || officer is null || type is null)
                return Validation;

            var now = Now;
            var (businessDate, clockSuspect) = BusinessDate.Resolve(command.DeviceCreatedAt, now, _options.MinDeviceTime);
            // The shift comes from the same instant the business date came from; always set explicitly.
            var shift = Shifts.ShiftOf(BusinessDate.ResolveInstant(command.DeviceCreatedAt, now, _options.MinDeviceTime));
            var pass = new VehiclePass
            {
                Id = command.Id,
                VehicleId = vehicle?.Id,
                RegNoSnapshot = vehicle?.RegNo,
                VehicleTypeId = type.Id,
                VehicleTypeNameSnapshot = type.Name,
                Fee = command.FeePaise / 100m,
                FeeDiffers = await FeeDiffersAsync(type.Id, businessDate, command.FeePaise, ct),
                OfficerId = officer.Id,
                OfficerNameSnapshot = officer.Name,
                BusinessDate = businessDate,
                Shift = shift,
                DeviceCreatedAt = command.DeviceCreatedAt.ToUniversalTime(),
                ServerReceivedAt = now,
                DeviceId = command.DeviceId,
                ClockSuspect = clockSuspect,
                UpdatedAt = now,
            };
            _db.VehiclePasses.Add(pass);
            _audit.Add(EntityName, pass.Id, "Create", null, new
            {
                vehicleId = pass.VehicleId,
                regNoSnapshot = pass.RegNoSnapshot,
                vehicleTypeId = pass.VehicleTypeId,
                vehicleTypeNameSnapshot = pass.VehicleTypeNameSnapshot,
                feePaise = command.FeePaise,
                feeDiffers = pass.FeeDiffers,
                officerId = pass.OfficerId,
                officerNameSnapshot = pass.OfficerNameSnapshot,
                businessDate = pass.BusinessDate,
                shift = Shifts.Wire(pass.Shift),
                deviceCreatedAt = pass.DeviceCreatedAt,
                deviceId = pass.DeviceId,
                clockSuspect = pass.ClockSuspect,
            }, actor, null);

            await _db.SaveChangesAsync(ct);
            return WriteResult.Accepted;
        }, ct);

    /// <param name="reason">Required (non-blank) for Admin; optional for Officer.</param>
    public Task<WriteResult> UpdateAsync(Guid id, PassChange change, Actor actor, string? reason, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var pass = await LoadForUpdateAsync(id, ct);
            if (pass is null)
                return NotFound;
            if (change.FeePaise is { } requestedFee && !InBounds(requestedFee))
                return Validation;
            if ((actor.Role == Role.Admin && string.IsNullOrWhiteSpace(reason)) || reason?.Length > Limits.Reason)
                return Validation;
            // A resend of an applied update: same values, nothing to do, whatever the day or state.
            if (IsNoOp(pass, change))
                return WriteResult.Duplicate;
            if (pass.IsVoided)
                return Validation;
            if (IsDayLocked(pass, actor))
                return DayLocked;

            Vehicle? newVehicle = null;
            if (change.VehicleId is { } vehicleId && vehicleId != pass.VehicleId)
            {
                newVehicle = await _db.Vehicles.AsNoTracking().SingleOrDefaultAsync(v => v.Id == vehicleId, ct);
                if (newVehicle is null)
                    return Validation;
            }
            var typeId = change.VehicleTypeId ?? newVehicle?.VehicleTypeId ?? pass.VehicleTypeId;
            VehicleType? newType = null;
            if (typeId != pass.VehicleTypeId)
            {
                newType = await _db.VehicleTypes.AsNoTracking().SingleOrDefaultAsync(t => t.Id == typeId, ct);
                if (newType is null)
                    return Validation;
            }
            var feePaise = change.FeePaise ?? ToPaise(pass.Fee);
            var feeDiffers = await FeeDiffersAsync(typeId, pass.BusinessDate, feePaise, ct);

            var oldValues = new Dictionary<string, object?>();
            var newValues = new Dictionary<string, object?>();
            void Changed(string field, object? before, object? after)
            {
                if (Equals(before, after))
                    return;
                oldValues[field] = before;
                newValues[field] = after;
            }

            if (newVehicle is not null)
            {
                Changed("vehicleId", pass.VehicleId, newVehicle.Id);
                Changed("regNoSnapshot", pass.RegNoSnapshot, newVehicle.RegNo);
            }
            if (newType is not null)
            {
                Changed("vehicleTypeId", pass.VehicleTypeId, newType.Id);
                Changed("vehicleTypeNameSnapshot", pass.VehicleTypeNameSnapshot, newType.Name);
            }
            Changed("feePaise", ToPaise(pass.Fee), feePaise);
            Changed("feeDiffers", pass.FeeDiffers, feeDiffers);

            if (newVehicle is not null)
            {
                pass.VehicleId = newVehicle.Id;
                pass.RegNoSnapshot = newVehicle.RegNo;
            }
            if (newType is not null)
            {
                pass.VehicleTypeId = newType.Id;
                pass.VehicleTypeNameSnapshot = newType.Name;
            }
            pass.Fee = feePaise / 100m;
            pass.FeeDiffers = feeDiffers;
            pass.UpdatedAt = Now;

            var action = actor.Role == Role.Admin ? "AdminUpdate" : "Update";
            _audit.Add(EntityName, pass.Id, action, oldValues, newValues, actor, NullIfBlank(reason));

            await _db.SaveChangesAsync(ct);
            return WriteResult.Accepted;
        }, ct);

    public Task<WriteResult> VoidAsync(Guid id, string reason, Actor actor, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var pass = await LoadForUpdateAsync(id, ct);
            if (pass is null)
                return NotFound;
            if (string.IsNullOrWhiteSpace(reason) || reason.Length > Limits.Reason)
                return Validation;
            // A resend of an applied void: nothing to do, whatever the day.
            if (pass.IsVoided)
                return WriteResult.Duplicate;
            if (IsDayLocked(pass, actor))
                return DayLocked;

            pass.IsVoided = true;
            pass.VoidReason = reason;
            pass.UpdatedAt = Now;

            var action = actor.Role == Role.Admin ? "AdminVoid" : "Void";
            _audit.Add(EntityName, pass.Id, action, new { isVoided = false }, new { isVoided = true }, actor, reason);

            await _db.SaveChangesAsync(ct);
            return WriteResult.Accepted;
        }, ct);

    /// <summary>True when the fee charged is not the fee list's fee for the type on the date (or there is none).</summary>
    private async Task<bool> FeeDiffersAsync(Guid typeId, DateOnly businessDate, long feePaise, CancellationToken ct) =>
        await _fees.FeeForAsync(typeId, businessDate, ct) is not { } listed || FeeService.ToPaise(listed.Fee) != feePaise;

    /// <summary>Row lock so concurrent edits/voids of one pass run one after the other.</summary>
    private Task<VehiclePass?> LoadForUpdateAsync(Guid id, CancellationToken ct) =>
        _db.VehiclePasses.FromSql($"SELECT * FROM vehicle_passes WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(ct);

    /// <summary>The counter may change only today's passes (IST, server clock); Admin may change any day.</summary>
    private bool IsDayLocked(VehiclePass pass, Actor actor) =>
        actor.Role != Role.Admin && pass.BusinessDate != BusinessDate.FromUtc(Now);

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
    private static bool IsNoOp(VehiclePass pass, PassChange change) =>
        (change.VehicleId is null || change.VehicleId == pass.VehicleId)
        && (change.VehicleTypeId is null || change.VehicleTypeId == pass.VehicleTypeId)
        && (change.FeePaise is null || change.FeePaise == ToPaise(pass.Fee));

    private static bool InBounds(long feePaise) => feePaise is >= MinFeePaise and <= MaxFeePaise;

    private static long ToPaise(decimal amount) => FeeService.ToPaise(amount);

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
