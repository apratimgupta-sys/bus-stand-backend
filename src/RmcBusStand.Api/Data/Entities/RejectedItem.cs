namespace RmcBusStand.Api.Data.Entities;

/// <summary>
/// A push item the server rejected. The phone drops a rejected item from its outbox, so this row
/// (with the item as sent) is the server-side trail an admin uses to recover it.
/// </summary>
public class RejectedItem
{
    public long Id { get; set; }

    /// <summary>The id of the rejected bus, officer, entry, vehicle or pass.</summary>
    public Guid ItemId { get; set; }

    /// <summary><c>officer</c>, <c>bus</c>, <c>entry</c>, <c>vehicle</c> or <c>pass</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary><c>create</c>, <c>update</c>, <c>void</c>, or <c>invalid</c> for an unknown op.</summary>
    public string Op { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>The item as sent (jsonb).</summary>
    public string Payload { get; set; } = "{}";

    public DateTimeOffset At { get; set; }
}
