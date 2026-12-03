using System.Text.Json;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;

namespace RmcBusStand.Api.Audit;

/// <summary>
/// Stages an audit_log row on the shared DbContext; it is saved with the change it describes.
/// </summary>
public sealed class AuditWriter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _db;
    private readonly IClock _clock;

    public AuditWriter(AppDbContext db, IClock clock)
    {
        _db = db;
        _clock = clock;
    }

    /// <param name="oldValues">Changed fields before the change; null is stored as <c>{}</c>.</param>
    /// <param name="newValues">Changed fields after the change; null is stored as <c>{}</c>.</param>
    public void Add(string entity, Guid entityId, string action, object? oldValues, object? newValues, Actor actor, string? reason)
    {
        _db.AuditLogs.Add(new AuditLog
        {
            Entity = entity,
            EntityId = entityId,
            Action = action,
            OldValues = ToJson(oldValues),
            NewValues = ToJson(newValues),
            Reason = reason,
            ActorRole = actor.Role.ToString(),
            OfficerName = actor.OfficerName,
            DeviceId = actor.DeviceId,
            At = _clock.UtcNow.ToUniversalTime(),
        });
    }

    private static string ToJson(object? values) => values is null ? "{}" : JsonSerializer.Serialize(values, Json);
}
