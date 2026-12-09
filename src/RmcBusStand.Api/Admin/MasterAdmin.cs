using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Auth;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;
using RmcBusStand.Api.Sync;

namespace RmcBusStand.Api.Admin;

/// <summary><c>Code</c> is set (NOT_FOUND, VALIDATION, CONFLICT) when the change was not made.</summary>
public sealed record Outcome<T>(T? Value, string? Code)
{
    public static Outcome<T> Ok(T value) => new(value, null);

    public static Outcome<T> Fail(string code) => new(default, code);
}

/// <summary>
/// Admin edits to buses, officers and the shared officer password. Existing entry snapshots are
/// never touched. Each change and its audit row are saved together; only changed fields are audited.
/// </summary>
public sealed class MasterAdmin
{
    public const int MinPasswordLength = 8;

    private static readonly Actor Admin = new(Role.Admin, null, null);

    private readonly AppDbContext _db;
    private readonly IClock _clock;
    private readonly AuditWriter _audit;
    private readonly TokenService _tokens;

    public MasterAdmin(AppDbContext db, IClock clock, AuditWriter audit, TokenService tokens)
    {
        _db = db;
        _clock = clock;
        _audit = audit;
        _tokens = tokens;
    }

    public async Task<Outcome<BusDto>> UpdateBusAsync(Guid id, UpdateBusRequest request, CancellationToken ct)
    {
        var bus = await _db.Buses.SingleOrDefaultAsync(b => b.Id == id, ct);
        if (bus is null)
            return Outcome<BusDto>.Fail("NOT_FOUND");
        if (request.BusType is { } type && type is not ((int)BusType.Intrastate or (int)BusType.Interstate))
            return Outcome<BusDto>.Fail("VALIDATION");

        var oldValues = new Dictionary<string, object?>();
        var newValues = new Dictionary<string, object?>();

        if (request.RegNo is not null)
        {
            var regNo = request.RegNo.Trim();
            var regKey = Keys.RegKey(regNo);
            if (regKey.Length == 0 || regNo.Length > Limits.RegNo)
                return Outcome<BusDto>.Fail("VALIDATION");
            if (await _db.Buses.AnyAsync(b => b.RegKey == regKey && b.Id != id, ct))
                return Outcome<BusDto>.Fail("CONFLICT");
            if (regNo != bus.RegNo)
            {
                oldValues["regNo"] = bus.RegNo;
                newValues["regNo"] = regNo;
                bus.RegNo = regNo;
            }
            bus.RegKey = regKey;
        }
        if (request.BusType is { } busType && (BusType)busType != bus.BusType)
        {
            oldValues["busType"] = (int)bus.BusType;
            newValues["busType"] = busType;
            bus.BusType = (BusType)busType;
        }
        if (request.IsActive is { } active && active != bus.IsActive)
        {
            oldValues["isActive"] = bus.IsActive;
            newValues["isActive"] = active;
            bus.IsActive = active;
        }

        return await SaveAsync(bus, "Bus", id, oldValues, newValues, b => b.UpdatedAt = _clock.UtcNow.ToUniversalTime(), b => b.ToDto(), ct);
    }

    /// <summary>
    /// Same rules as <see cref="UpdateBusAsync"/>: a registration change re-keys and must stay unique (CONFLICT), here under
    /// any spelling of the number (<see cref="VehicleLookup"/>); a type change must name an existing type.
    /// </summary>
    public async Task<Outcome<VehicleDto>> UpdateVehicleAsync(Guid id, UpdateVehicleRequest request, CancellationToken ct)
    {
        var vehicle = await _db.Vehicles.SingleOrDefaultAsync(v => v.Id == id, ct);
        if (vehicle is null)
            return Outcome<VehicleDto>.Fail("NOT_FOUND");
        if (request.VehicleTypeId is { } typeId && !await _db.VehicleTypes.AnyAsync(t => t.Id == typeId, ct))
            return Outcome<VehicleDto>.Fail("VALIDATION");

        var oldValues = new Dictionary<string, object?>();
        var newValues = new Dictionary<string, object?>();

        if (request.RegNo is not null)
        {
            var regNo = request.RegNo.Trim();
            var regKey = Keys.RegKey(regNo);
            if (regKey.Length == 0 || regNo.Length > Limits.RegNo)
                return Outcome<VehicleDto>.Fail("VALIDATION");
            // Another vehicle under any spelling of the number is the same plate.
            if (await _db.Vehicles.Where(v => v.Id != id).FindBySpellingAsync(regNo, ct) is not null)
                return Outcome<VehicleDto>.Fail("CONFLICT");
            if (regNo != vehicle.RegNo)
            {
                oldValues["regNo"] = vehicle.RegNo;
                newValues["regNo"] = regNo;
                vehicle.RegNo = regNo;
            }
            vehicle.RegKey = regKey;
        }
        if (request.VehicleTypeId is { } newType && newType != vehicle.VehicleTypeId)
        {
            oldValues["vehicleTypeId"] = vehicle.VehicleTypeId;
            newValues["vehicleTypeId"] = newType;
            vehicle.VehicleTypeId = newType;
        }

        return await SaveAsync(vehicle, "Vehicle", id, oldValues, newValues, v => v.UpdatedAt = _clock.UtcNow.ToUniversalTime(),
            v => new VehicleDto(v.Id, v.RegNo, v.VehicleTypeId, v.IsActive), ct);
    }

    public async Task<Outcome<AdminOfficerDto>> UpdateOfficerAsync(Guid id, UpdateOfficerRequest request, CancellationToken ct)
    {
        var officer = await _db.Officers.SingleOrDefaultAsync(o => o.Id == id, ct);
        if (officer is null)
            return Outcome<AdminOfficerDto>.Fail("NOT_FOUND");

        var oldValues = new Dictionary<string, object?>();
        var newValues = new Dictionary<string, object?>();

        if (request.Name is not null)
        {
            var name = request.Name.Trim();
            var nameKey = Keys.NameKey(name);
            if (nameKey.Length == 0 || name.Length > Limits.OfficerName)
                return Outcome<AdminOfficerDto>.Fail("VALIDATION");
            if (await _db.Officers.AnyAsync(o => o.NameKey == nameKey && o.Id != id, ct))
                return Outcome<AdminOfficerDto>.Fail("CONFLICT");
            if (name != officer.Name)
            {
                oldValues["name"] = officer.Name;
                newValues["name"] = name;
                officer.Name = name;
            }
            officer.NameKey = nameKey;
        }
        if (request.IsActive is { } active && active != officer.IsActive)
        {
            oldValues["isActive"] = officer.IsActive;
            newValues["isActive"] = active;
            officer.IsActive = active;
        }

        return await SaveAsync(officer, "Officer", id, oldValues, newValues, o => o.UpdatedAt = _clock.UtcNow.ToUniversalTime(), o => o.ToAdminDto(), ct);
    }

    /// <summary>Sets the officer account's password and revokes every officer refresh token. Null on success.</summary>
    public async Task<string?> ChangeOfficerPasswordAsync(string? newPassword, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < MinPasswordLength)
            return "VALIDATION";

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var user = await _db.Users.SingleOrDefaultAsync(u => u.Role == Role.Officer, ct);
        if (user is null)
            return "NOT_FOUND";

        user.PasswordHash = new PasswordHasher<User>().HashPassword(user, newPassword);
        // No password material in the audit row.
        _audit.Add("User", user.Id, "PasswordChange", null, null, Admin, null);
        await _db.SaveChangesAsync(ct);
        await _tokens.RevokeAllForRoleAsync(Role.Officer);
        await tx.CommitAsync(ct);
        return null;
    }

    private async Task<Outcome<TDto>> SaveAsync<TEntity, TDto>(
        TEntity entity, string auditEntity, Guid id,
        Dictionary<string, object?> oldValues, Dictionary<string, object?> newValues,
        Action<TEntity> touch, Func<TEntity, TDto> toDto, CancellationToken ct)
    {
        // The key may have changed even when no audited field did (e.g. "JH 01" -> "JH01").
        if (newValues.Count > 0)
        {
            touch(entity);
            _audit.Add(auditEntity, id, "MasterUpdate", oldValues, newValues, Admin, null);
        }
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Outcome<TDto>.Fail("CONFLICT");
        }
        return Outcome<TDto>.Ok(toDto(entity));
    }
}
