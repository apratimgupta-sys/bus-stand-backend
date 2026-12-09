using Microsoft.EntityFrameworkCore;
using Npgsql;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;
using RmcBusStand.Api.Passes;
using RmcBusStand.Api.Sync;

namespace RmcBusStand.Api.Admin;

/// <summary>
/// Admin corrections of vehicle passes on any day, through <see cref="PassWriter"/>. The pass row is locked for
/// the whole call so the <c>updatedAt</c> check and the write cannot interleave with another edit.
/// <c>Code</c> on a failed outcome is VALIDATION, NOT_FOUND, DAY_LOCKED or CONFLICT.
/// </summary>
public sealed class PassAdmin
{
    private static readonly Actor AdminActor = new(Role.Admin, null, null);

    private readonly AppDbContext _db;
    private readonly IClock _clock;
    private readonly AuditWriter _audit;
    private readonly PassWriter _passes;

    public PassAdmin(AppDbContext db, IClock clock, AuditWriter audit, PassWriter passes)
    {
        _db = db;
        _clock = clock;
        _audit = audit;
        _passes = passes;
    }

    public Task<Outcome<PassDto>> EditAsync(Guid id, EditPassRequest request, CancellationToken ct) =>
        InLockedPassAsync(id, request.UpdatedAt, async pass =>
        {
            if (request.RegNo is not null && (Keys.RegKey(request.RegNo.Trim()).Length == 0 || request.RegNo.Trim().Length > Limits.RegNo))
                return WriteResult.Rejected("VALIDATION");
            if (request.VehicleTypeId is { } typeId && !await _db.VehicleTypes.AnyAsync(t => t.Id == typeId, ct))
                return WriteResult.Rejected("VALIDATION");
            var reason = request.Reason?.Trim();
            if (string.IsNullOrEmpty(reason) || reason.Length > Limits.Reason)
                return WriteResult.Rejected("VALIDATION");

            Guid? vehicleId = null;
            if (request.RegNo is not null)
            {
                var regNo = request.RegNo.Trim();
                var regKey = Keys.RegKey(regNo);
                // Any spelling of the number reuses that vehicle (a legacy JH01AB123 for JH01AB0123).
                var existing = await _db.Vehicles.FindBySpellingAsync(regNo, ct);
                if (existing is null)
                {
                    // An unknown registration becomes a vehicle of the pass's (new) type, as when the counter adds one.
                    var now = _clock.UtcNow.ToUniversalTime();
                    var vehicle = new Vehicle
                    {
                        Id = Guid.CreateVersion7(), RegNo = regNo, RegKey = regKey,
                        VehicleTypeId = request.VehicleTypeId ?? pass.VehicleTypeId, IsActive = true, CreatedAt = now, UpdatedAt = now,
                    };
                    _db.Vehicles.Add(vehicle);
                    _audit.Add("Vehicle", vehicle.Id, "Create", null,
                        new { regNo, vehicleTypeId = vehicle.VehicleTypeId, createdForPassId = pass.Id }, AdminActor, reason);
                    await _db.SaveChangesAsync(ct); // the writer reads the vehicle back
                    existing = vehicle;
                }
                else if (!existing.IsActive)
                {
                    // As the sync merge does: a vehicle that reappears is active again.
                    existing.IsActive = true;
                    existing.UpdatedAt = _clock.UtcNow.ToUniversalTime();
                    _audit.Add("Vehicle", existing.Id, "MasterUpdate", new { isActive = false }, new { isActive = true }, AdminActor, reason);
                    await _db.SaveChangesAsync(ct);
                }
                if (existing.Id != pass.VehicleId)
                    vehicleId = existing.Id;
            }
            return await _passes.UpdateAsync(id, new PassChange(vehicleId, request.VehicleTypeId, request.FeePaise), AdminActor, reason, ct);
        }, ct);

    public Task<Outcome<PassDto>> VoidAsync(Guid id, VoidPassRequest request, CancellationToken ct) =>
        InLockedPassAsync(id, request.UpdatedAt, _ =>
            _passes.VoidAsync(id, request.Reason ?? string.Empty, AdminActor, ct), ct);

    private async Task<Outcome<PassDto>> InLockedPassAsync(
        Guid id, DateTimeOffset? expectedUpdatedAt, Func<VehiclePass, Task<WriteResult>> work, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var pass = await _db.VehiclePasses.FromSql($"SELECT * FROM vehicle_passes WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (pass is null)
            return Outcome<PassDto>.Fail("NOT_FOUND");
        // The database keeps microseconds; the client echoes what we sent (maybe with more digits).
        if (expectedUpdatedAt is { } expected && Micros(expected) != Micros(pass.UpdatedAt))
            return Outcome<PassDto>.Fail("CONFLICT");

        WriteResult result;
        try
        {
            result = await work(pass);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Outcome<PassDto>.Fail("CONFLICT");
        }
        if (result.Status == WriteStatus.Rejected)
            return Outcome<PassDto>.Fail(result.Code ?? "VALIDATION"); // disposing the transaction rolls back
        await tx.CommitAsync(ct);
        return Outcome<PassDto>.Ok(pass.ToDto());
    }

    private static long Micros(DateTimeOffset at) => at.UtcTicks / TimeSpan.TicksPerMicrosecond;
}
