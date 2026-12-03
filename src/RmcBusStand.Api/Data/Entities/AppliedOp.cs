namespace RmcBusStand.Api.Data.Entities;

/// <summary>
/// An entry update or void from the counter that has been applied, keyed by the phone's outbox
/// row id. A resent op whose id is here is a duplicate and is not applied again.
/// </summary>
public class AppliedOp
{
    public Guid OpId { get; set; }
    public Guid EntryId { get; set; }

    /// <summary><c>update</c> or <c>void</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    public DateTimeOffset At { get; set; }
}
