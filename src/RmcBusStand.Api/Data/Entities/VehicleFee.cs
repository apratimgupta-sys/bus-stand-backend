namespace RmcBusStand.Api.Data.Entities;

/// <summary>Append-only fee history: the fee on a date is the latest row effective on or before it.</summary>
public class VehicleFee
{
    public Guid Id { get; set; }
    public Guid VehicleTypeId { get; set; }
    public VehicleType VehicleType { get; set; } = null!;
    public decimal Fee { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public string ChangedByRole { get; set; } = string.Empty;
    public Guid? ChangedByUserId { get; set; }
    public Guid? OfficerId { get; set; }
    public string? OfficerNameSnapshot { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
