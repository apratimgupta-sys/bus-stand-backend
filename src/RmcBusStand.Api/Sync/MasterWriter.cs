using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;

namespace RmcBusStand.Api.Sync;

/// <summary>
/// Creates device-made buses, officers and vehicles idempotently. A record whose key (reg_key /
/// name_key) already exists under another id is not inserted: its id becomes an alias of the
/// existing one, and an existing record that admin had deactivated is reactivated (the counter is
/// using it again). A merge never changes the existing record's other fields (a vehicle keeps the
/// type it reached the server with). Runs inside the caller's transaction and saves, but never commits.
/// </summary>
public sealed class MasterWriter
{
    private const string Validation = "VALIDATION";

    private readonly AppDbContext _db;
    private readonly IClock _clock;
    private readonly AuditWriter _audit;

    public MasterWriter(AppDbContext db, IClock clock, AuditWriter audit)
    {
        _db = db;
        _clock = clock;
        _audit = audit;
    }

    private DateTimeOffset Now => _clock.UtcNow.ToUniversalTime();

    public async Task<ItemResult> CreateBusAsync(
        Guid id, string? regNo, int? busType, DateTimeOffset? createdAt, Actor actor, CancellationToken ct)
    {
        if (await _db.Buses.AnyAsync(b => b.Id == id, ct))
            return ItemResult.Duplicate(id);
        if (await BusAliasTargetAsync(id, ct) is { } aliasOf)
            return ItemResult.Duplicate(id, aliasOf);

        var trimmed = regNo?.Trim() ?? string.Empty;
        var regKey = Keys.RegKey(trimmed);
        if (id == Guid.Empty || regKey.Length == 0 || trimmed.Length > Limits.RegNo
            || busType is not ((int)BusType.Intrastate or (int)BusType.Interstate))
            return ItemResult.Rejected(id, Validation);

        var existing = await _db.Buses.SingleOrDefaultAsync(b => b.RegKey == regKey, ct);
        if (existing is not null)
        {
            var canonicalId = existing.Id;
            _db.BusAliases.Add(new BusAlias { AliasId = id, BusId = canonicalId });
            _audit.Add("Bus", canonicalId, "BusMerge", null, new { aliasId = id, regNo = trimmed, busType }, actor, null);
            if (!existing.IsActive)
            {
                existing.IsActive = true;
                existing.UpdatedAt = Now;
                _audit.Add("Bus", canonicalId, "MasterUpdate", new { isActive = false }, new { isActive = true }, actor, null);
            }
            await _db.SaveChangesAsync(ct);
            return ItemResult.Merged(id, canonicalId);
        }

        var now = Now;
        _db.Buses.Add(new Bus
        {
            Id = id,
            RegNo = trimmed,
            RegKey = regKey,
            BusType = (BusType)busType.Value,
            IsActive = true,
            CreatedDeviceId = actor.DeviceId ?? string.Empty,
            CreatedAt = createdAt?.ToUniversalTime() ?? now,
            UpdatedAt = now,
        });
        _audit.Add("Bus", id, "Create", null, new { regNo = trimmed, regKey, busType }, actor, null);
        await _db.SaveChangesAsync(ct);
        return ItemResult.Accepted(id);
    }

    public async Task<ItemResult> CreateOfficerAsync(
        Guid id, string? name, DateTimeOffset? createdAt, Actor actor, CancellationToken ct)
    {
        if (await _db.Officers.AnyAsync(o => o.Id == id, ct))
            return ItemResult.Duplicate(id);
        if (await OfficerAliasTargetAsync(id, ct) is { } aliasOf)
            return ItemResult.Duplicate(id, aliasOf);

        var trimmed = name?.Trim() ?? string.Empty;
        var nameKey = Keys.NameKey(trimmed);
        if (id == Guid.Empty || nameKey.Length == 0 || trimmed.Length > Limits.OfficerName)
            return ItemResult.Rejected(id, Validation);

        var existing = await _db.Officers.SingleOrDefaultAsync(o => o.NameKey == nameKey, ct);
        if (existing is not null)
        {
            var canonicalId = existing.Id;
            _db.OfficerAliases.Add(new OfficerAlias { AliasId = id, OfficerId = canonicalId });
            _audit.Add("Officer", canonicalId, "OfficerMerge", null, new { aliasId = id, name = trimmed }, actor, null);
            if (!existing.IsActive)
            {
                existing.IsActive = true;
                existing.UpdatedAt = Now;
                _audit.Add("Officer", canonicalId, "MasterUpdate", new { isActive = false }, new { isActive = true }, actor, null);
            }
            await _db.SaveChangesAsync(ct);
            return ItemResult.Merged(id, canonicalId);
        }

        var now = Now;
        _db.Officers.Add(new Officer
        {
            Id = id,
            Name = trimmed,
            NameKey = nameKey,
            IsActive = true,
            CreatedDeviceId = actor.DeviceId ?? string.Empty,
            CreatedAt = createdAt?.ToUniversalTime() ?? now,
            UpdatedAt = now,
        });
        _audit.Add("Officer", id, "Create", null, new { name = trimmed, nameKey }, actor, null);
        await _db.SaveChangesAsync(ct);
        return ItemResult.Accepted(id);
    }

    /// <summary>
    /// A device-made vehicle (v2), matched by registration under any spelling (<see cref="VehicleLookup"/>). Its type must exist; a
    /// type deactivated meanwhile is accepted (the counter already charged passes for it).
    /// </summary>
    public async Task<ItemResult> CreateVehicleAsync(
        Guid id, string? regNo, Guid? vehicleTypeId, DateTimeOffset? createdAt, Actor actor, CancellationToken ct)
    {
        if (await _db.Vehicles.AnyAsync(v => v.Id == id, ct))
            return ItemResult.Duplicate(id);
        if (await VehicleAliasTargetAsync(id, ct) is { } aliasOf)
            return ItemResult.Duplicate(id, aliasOf);

        var trimmed = regNo?.Trim() ?? string.Empty;
        var regKey = Keys.RegKey(trimmed);
        if (id == Guid.Empty || regKey.Length == 0 || trimmed.Length > Limits.RegNo
            || vehicleTypeId is not { } typeId || !await _db.VehicleTypes.AnyAsync(t => t.Id == typeId, ct))
            return ItemResult.Rejected(id, Validation);

        // Any spelling matches (JH01AB123 = JH01AB0123), the canonical one first; the new row keeps the key as sent.
        var existing = await _db.Vehicles.FindBySpellingAsync(trimmed, ct);
        if (existing is not null)
        {
            // The vehicle that reached the server first keeps its type.
            var canonicalId = existing.Id;
            _db.VehicleAliases.Add(new VehicleAlias { AliasId = id, CanonicalId = canonicalId });
            _audit.Add("Vehicle", canonicalId, "VehicleMerge", null, new { aliasId = id, regNo = trimmed, vehicleTypeId = typeId }, actor, null);
            if (!existing.IsActive)
            {
                existing.IsActive = true;
                existing.UpdatedAt = Now;
                _audit.Add("Vehicle", canonicalId, "MasterUpdate", new { isActive = false }, new { isActive = true }, actor, null);
            }
            await _db.SaveChangesAsync(ct);
            return ItemResult.Merged(id, canonicalId);
        }

        var now = Now;
        _db.Vehicles.Add(new Vehicle
        {
            Id = id,
            RegNo = trimmed,
            RegKey = regKey,
            VehicleTypeId = typeId,
            IsActive = true,
            CreatedAt = createdAt?.ToUniversalTime() ?? now,
            UpdatedAt = now,
        });
        _audit.Add("Vehicle", id, "Create", null, new { regNo = trimmed, regKey, vehicleTypeId = typeId }, actor, null);
        await _db.SaveChangesAsync(ct);
        return ItemResult.Accepted(id);
    }

    /// <summary>
    /// The counter relists a vehicle under another type (v2 <c>setType</c>). The id may be a merged
    /// alias. Naturally idempotent: the same type again is accepted and writes nothing; otherwise the
    /// last write wins and is audited. The type must exist (active or deactivated).
    /// </summary>
    public async Task<ItemResult> SetVehicleTypeAsync(Guid id, Guid? vehicleTypeId, Actor actor, CancellationToken ct)
    {
        if (id == Guid.Empty || vehicleTypeId is not { } typeId || !await _db.VehicleTypes.AnyAsync(t => t.Id == typeId, ct))
            return ItemResult.Rejected(id, Validation);
        if (await ResolveVehicleIdAsync(id, ct) is not { } canonicalId)
            return ItemResult.Rejected(id, Validation);

        var vehicle = await _db.Vehicles.SingleAsync(v => v.Id == canonicalId, ct);
        if (vehicle.VehicleTypeId == typeId)
            return ItemResult.Accepted(id);

        var oldTypeId = vehicle.VehicleTypeId;
        vehicle.VehicleTypeId = typeId;
        vehicle.UpdatedAt = Now;
        _audit.Add("Vehicle", canonicalId, "CounterUpdate", new { vehicleTypeId = oldTypeId }, new { vehicleTypeId = typeId }, actor, null);
        await _db.SaveChangesAsync(ct);
        return ItemResult.Accepted(id);
    }

    /// <summary>The canonical vehicle id for a vehicle id or a merged alias id; null when unknown.</summary>
    public async Task<Guid?> ResolveVehicleIdAsync(Guid id, CancellationToken ct) =>
        await _db.Vehicles.AnyAsync(v => v.Id == id, ct) ? id : await VehicleAliasTargetAsync(id, ct);

    /// <summary>The canonical bus id for a bus id or a merged alias id; null when unknown.</summary>
    public async Task<Guid?> ResolveBusIdAsync(Guid id, CancellationToken ct) =>
        await _db.Buses.AnyAsync(b => b.Id == id, ct) ? id : await BusAliasTargetAsync(id, ct);

    /// <summary>The canonical officer id for an officer id or a merged alias id; null when unknown.</summary>
    public async Task<Guid?> ResolveOfficerIdAsync(Guid id, CancellationToken ct) =>
        await _db.Officers.AnyAsync(o => o.Id == id, ct) ? id : await OfficerAliasTargetAsync(id, ct);

    private Task<Guid?> BusAliasTargetAsync(Guid aliasId, CancellationToken ct) =>
        _db.BusAliases.Where(a => a.AliasId == aliasId).Select(a => (Guid?)a.BusId).SingleOrDefaultAsync(ct);

    private Task<Guid?> VehicleAliasTargetAsync(Guid aliasId, CancellationToken ct) =>
        _db.VehicleAliases.Where(a => a.AliasId == aliasId).Select(a => (Guid?)a.CanonicalId).SingleOrDefaultAsync(ct);

    private Task<Guid?> OfficerAliasTargetAsync(Guid aliasId, CancellationToken ct) =>
        _db.OfficerAliases.Where(a => a.AliasId == aliasId).Select(a => (Guid?)a.OfficerId).SingleOrDefaultAsync(ct);
}
