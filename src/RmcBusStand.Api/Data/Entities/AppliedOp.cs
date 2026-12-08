namespace RmcBusStand.Api.Data.Entities;

/// <summary>
/// An update or void from the counter that has been applied, keyed by the phone's outbox row id.
/// A resent op whose id is here is a duplicate and is not applied again. Exactly one of
/// <see cref="EntryId"/> and <see cref="PassId"/> is set, so an op id is never reused across
/// entries and passes.
/// </summary>
public class AppliedOp
{
    public Guid OpId { get; set; }

    /// <summary>The entry the op changed (null for a pass op).</summary>
    public Guid? EntryId { get; set; }

    /// <summary>The vehicle pass the op changed (null for an entry op).</summary>
    public Guid? PassId { get; set; }

    /// <summary><c>update</c> or <c>void</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    public DateTimeOffset At { get; set; }
}
