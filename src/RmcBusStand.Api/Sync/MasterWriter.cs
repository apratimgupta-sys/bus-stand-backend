using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;

namespace RmcBusStand.Api.Sync;

/// <summary>
/// Creates device-made buses and officers idempotently. A record whose key (reg_key / name_key)
/// already exists under another id is not inserted: its id becomes an alias of the existing one.
/// Runs inside the caller's transaction and saves, but never commits.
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
        if (id == Guid.Empty || regKey.Length == 0 || busType is not ((int)BusType.Intrastate or (int)BusType.Interstate))
            return ItemResult.Rejected(id, Validation);

        var existing = await _db.Buses.Where(b => b.RegKey == regKey).Select(b => (Guid?)b.Id).SingleOrDefaultAsync(ct);
        if (existing is { } canonicalId)
        {
            _db.BusAliases.Add(new BusAlias { AliasId = id, BusId = canonicalId });
            _audit.Add("Bus", canonicalId, "BusMerge", null, new { aliasId = id, regNo = trimmed, busType }, actor, null);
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
        if (id == Guid.Empty || nameKey.Length == 0)
            return ItemResult.Rejected(id, Validation);

        var existing = await _db.Officers.Where(o => o.NameKey == nameKey).Select(o => (Guid?)o.Id).SingleOrDefaultAsync(ct);
        if (existing is { } canonicalId)
        {
            _db.OfficerAliases.Add(new OfficerAlias { AliasId = id, OfficerId = canonicalId });
            _audit.Add("Officer", canonicalId, "OfficerMerge", null, new { aliasId = id, name = trimmed }, actor, null);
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

    /// <summary>The canonical bus id for a bus id or a merged alias id; null when unknown.</summary>
    public async Task<Guid?> ResolveBusIdAsync(Guid id, CancellationToken ct) =>
        await _db.Buses.AnyAsync(b => b.Id == id, ct) ? id : await BusAliasTargetAsync(id, ct);

    /// <summary>The canonical officer id for an officer id or a merged alias id; null when unknown.</summary>
    public async Task<Guid?> ResolveOfficerIdAsync(Guid id, CancellationToken ct) =>
        await _db.Officers.AnyAsync(o => o.Id == id, ct) ? id : await OfficerAliasTargetAsync(id, ct);

    private Task<Guid?> BusAliasTargetAsync(Guid aliasId, CancellationToken ct) =>
        _db.BusAliases.Where(a => a.AliasId == aliasId).Select(a => (Guid?)a.BusId).SingleOrDefaultAsync(ct);

    private Task<Guid?> OfficerAliasTargetAsync(Guid aliasId, CancellationToken ct) =>
        _db.OfficerAliases.Where(a => a.AliasId == aliasId).Select(a => (Guid?)a.OfficerId).SingleOrDefaultAsync(ct);
}
