using System.Globalization;
using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Admin;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;

namespace RmcBusStand.Api.Fees;

/// <summary>Who is calling: role and user id from the token.</summary>
public sealed record FeeCaller(Role Role, Guid? UserId);

/// <summary>
/// Fee history and vehicle types. Fee rows are append-only. Each change and its audit row are saved together.
/// <c>Code</c> on a failed <see cref="Outcome{T}"/> is VALIDATION, NOT_FOUND or CONFLICT.
/// </summary>
public sealed class FeeService
{
    public const long MaxFeePaise = 10_000_000_000;
    public const int MaxTypeName = 60;

    private readonly AppDbContext _db;
    private readonly IClock _clock;
    private readonly AuditWriter _audit;

    public FeeService(AppDbContext db, IClock clock, AuditWriter audit)
    {
        _db = db;
        _clock = clock;
        _audit = audit;
    }

    public static long ToPaise(decimal rupees) => (long)decimal.Round(rupees * 100m, 0, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The fee row in force for a type on a business date: the latest EffectiveFrom that is on or before
    /// <paramref name="date"/>; ties on EffectiveFrom go to the latest CreatedAt (then the newest id).
    /// Null when the type has no fee that early (or does not exist).
    /// </summary>
    public Task<VehicleFee?> FeeForAsync(Guid vehicleTypeId, DateOnly date, CancellationToken ct) =>
        _db.VehicleFees.AsNoTracking()
            .Where(f => f.VehicleTypeId == vehicleTypeId && f.EffectiveFrom <= date)
            .OrderByDescending(f => f.EffectiveFrom).ThenByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id)
            .FirstOrDefaultAsync(ct);

    public async Task<FeesResponse> ListAsync(CancellationToken ct)
    {
        var types = await _db.VehicleTypes.AsNoTracking().OrderBy(t => t.SortOrder).ThenBy(t => t.Name).ToListAsync(ct);
        var history = await _db.VehicleFees.AsNoTracking()
            .OrderByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id).ToListAsync(ct);
        return new FeesResponse(types.Select(t => t.ToDto()).ToList(), history.Select(f => f.ToDto()).ToList());
    }

    public async Task<Outcome<FeeRowDto>> ChangeFeeAsync(ChangeFeeRequest request, FeeCaller caller, CancellationToken ct)
    {
        if (request.VehicleTypeId is not { } typeId || !ValidPaise(request.FeePaise) || !ValidReason(request.Reason))
            return Outcome<FeeRowDto>.Fail("VALIDATION");
        if (!DateOnly.TryParseExact(request.EffectiveFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
            || from < BusinessDate.FromUtc(_clock.UtcNow))
            return Outcome<FeeRowDto>.Fail("VALIDATION");

        var type = await _db.VehicleTypes.AsNoTracking().SingleOrDefaultAsync(t => t.Id == typeId, ct);
        if (type is null)
            return Outcome<FeeRowDto>.Fail("NOT_FOUND");
        if (!type.IsActive)
            return Outcome<FeeRowDto>.Fail("VALIDATION");

        var (officerOk, officerId, officerName) = await ResolveOfficerAsync(request.OfficerId, caller, ct);
        if (!officerOk)
            return Outcome<FeeRowDto>.Fail("VALIDATION");

        var row = NewRow(typeId, request.FeePaise!.Value, from, request.Reason, caller, officerId, officerName);
        _db.VehicleFees.Add(row);
        _audit.Add("VehicleFee", row.Id, "FeeChange", null,
            new { vehicleTypeId = typeId, feePaise = request.FeePaise, effectiveFrom = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), officerId, changedByUserId = caller.UserId },
            new Actor(caller.Role, null, officerName), row.Reason);
        await _db.SaveChangesAsync(ct);
        return Outcome<FeeRowDto>.Ok(row.ToDto());
    }

    public async Task<Outcome<CreatedVehicleTypeDto>> CreateTypeAsync(CreateVehicleTypeRequest request, FeeCaller caller, CancellationToken ct)
    {
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > MaxTypeName || !ValidPaise(request.FeePaise))
            return Outcome<CreatedVehicleTypeDto>.Fail("VALIDATION");

        var (officerOk, officerId, officerName) = await ResolveOfficerAsync(request.OfficerId, caller, ct);
        if (!officerOk)
            return Outcome<CreatedVehicleTypeDto>.Fail("VALIDATION");

        var lower = name.ToLowerInvariant();
        if (await _db.VehicleTypes.AnyAsync(t => t.Name.ToLower() == lower, ct))
            return Outcome<CreatedVehicleTypeDto>.Fail("CONFLICT");

        var now = _clock.UtcNow.ToUniversalTime();
        var max = await _db.VehicleTypes.MaxAsync(t => (int?)t.SortOrder, ct) ?? 0;
        var type = new VehicleType { Id = Guid.CreateVersion7(), Name = name, SortOrder = max + 1, IsActive = true, CreatedAt = now };
        var fee = NewRow(type.Id, request.FeePaise!.Value, BusinessDate.FromUtc(now), "Initial fee", caller, officerId, officerName);
        _db.VehicleTypes.Add(type);
        _db.VehicleFees.Add(fee);
        var actor = new Actor(caller.Role, null, officerName);
        _audit.Add("VehicleType", type.Id, "Create", null, new { name, sortOrder = type.SortOrder, feePaise = request.FeePaise, officerId, changedByUserId = caller.UserId }, actor, null);
        _audit.Add("VehicleFee", fee.Id, "FeeChange", null,
            new { vehicleTypeId = type.Id, feePaise = request.FeePaise, effectiveFrom = fee.EffectiveFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), officerId, changedByUserId = caller.UserId },
            actor, fee.Reason);
        await _db.SaveChangesAsync(ct);
        return Outcome<CreatedVehicleTypeDto>.Ok(new CreatedVehicleTypeDto(type.Id, type.Name, type.SortOrder, type.IsActive, fee.ToDto()));
    }

    public async Task<Outcome<VehicleTypeDto>> SetActiveAsync(Guid id, bool? isActive, Guid? officerId, FeeCaller caller, CancellationToken ct)
    {
        if (isActive is not { } active)
            return Outcome<VehicleTypeDto>.Fail("VALIDATION");
        var type = await _db.VehicleTypes.SingleOrDefaultAsync(t => t.Id == id, ct);
        if (type is null)
            return Outcome<VehicleTypeDto>.Fail("NOT_FOUND");
        var (officerOk, resolvedId, officerName) = await ResolveOfficerAsync(officerId, caller, ct);
        if (!officerOk)
            return Outcome<VehicleTypeDto>.Fail("VALIDATION");
        if (type.IsActive != active)
        {
            _audit.Add("VehicleType", id, "SetActive", new { isActive = type.IsActive },
                new { isActive = active, officerId = resolvedId, changedByUserId = caller.UserId },
                new Actor(caller.Role, null, officerName), null);
            type.IsActive = active;
            await _db.SaveChangesAsync(ct);
        }
        return Outcome<VehicleTypeDto>.Ok(type.ToDto());
    }

    private static bool ValidPaise(long? paise) => paise is >= 1 and <= MaxFeePaise;

    private static bool ValidReason(string? reason) => reason is null || reason.Trim().Length <= Limits.Reason;

    private VehicleFee NewRow(Guid typeId, long paise, DateOnly from, string? reason, FeeCaller caller, Guid? officerId, string? officerName) => new()
    {
        Id = Guid.CreateVersion7(),
        VehicleTypeId = typeId,
        Fee = paise / 100m,
        EffectiveFrom = from,
        ChangedByRole = caller.Role.ToString(),
        ChangedByUserId = caller.UserId,
        OfficerId = officerId,
        OfficerNameSnapshot = officerName,
        Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
        CreatedAt = _clock.UtcNow.ToUniversalTime(),
    };

    /// <summary>An Officer must name an active officer; an Admin may, and if so it must be active too.</summary>
    private async Task<(bool Ok, Guid? Id, string? Name)> ResolveOfficerAsync(Guid? officerId, FeeCaller caller, CancellationToken ct)
    {
        if (officerId is not { } id)
            return (caller.Role != Role.Officer, null, null);
        var officer = await _db.Officers.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id && o.IsActive, ct);
        return officer is null ? (false, null, null) : (true, officer.Id, officer.Name);
    }
}
