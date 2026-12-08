using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Data.Entities;

public class Entry
{
    public Guid Id { get; set; }
    public Guid BusId { get; set; }
    public Bus Bus { get; set; } = null!;
    public Guid OfficerId { get; set; }
    public Officer Officer { get; set; } = null!;
    public string RegNoSnapshot { get; set; } = string.Empty;
    public BusType BusTypeSnapshot { get; set; }
    public string OfficerNameSnapshot { get; set; } = string.Empty;
    public int Tickets { get; set; }
    public decimal Amount { get; set; }
    public DateOnly BusinessDate { get; set; }
    /// <summary>Set by EntryWriter from the same instant as BusinessDate. The initializer only keeps hand-built rows valid.</summary>
    public Shift Shift { get; set; } = Shift.Morning;
    public DateTimeOffset DeviceCreatedAt { get; set; }
    public DateTimeOffset ServerReceivedAt { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public bool ClockSuspect { get; set; }
    public bool IsVoided { get; set; }
    public string? VoidReason { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
