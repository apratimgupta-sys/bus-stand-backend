namespace RmcBusStand.Api.Data.Entities;

/// <summary>Dashboard read model: totals of non-voided entries per (business date, bus).</summary>
public class DailyBusSummary
{
    public DateOnly BusinessDate { get; set; }
    public Guid BusId { get; set; }
    public BusType BusType { get; set; }
    public int EntryCount { get; set; }
    public int TicketsTotal { get; set; }
    public decimal AmountTotal { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
