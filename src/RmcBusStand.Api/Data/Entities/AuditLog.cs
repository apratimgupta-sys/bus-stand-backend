namespace RmcBusStand.Api.Data.Entities;

public class AuditLog
{
    public long Id { get; set; }
    public string Entity { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public string Action { get; set; } = string.Empty;

    /// <summary>JSON object (jsonb) holding only the changed fields.</summary>
    public string OldValues { get; set; } = "{}";

    /// <summary>JSON object (jsonb) holding only the changed fields.</summary>
    public string NewValues { get; set; } = "{}";

    public string? Reason { get; set; }
    public string ActorRole { get; set; } = string.Empty;
    public string? OfficerName { get; set; }
    public string? DeviceId { get; set; }
    public DateTimeOffset At { get; set; }
}
