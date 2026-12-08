using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Data.Entities;

public class VehiclePass
{
    public Guid Id { get; set; }
    public Guid VehicleId { get; set; }
    public Vehicle Vehicle { get; set; } = null!;
    public string RegNoSnapshot { get; set; } = string.Empty;
    public Guid VehicleTypeId { get; set; }
    public VehicleType VehicleType { get; set; } = null!;
    public string VehicleTypeNameSnapshot { get; set; } = string.Empty;
    public decimal Fee { get; set; }
    public bool FeeDiffers { get; set; }
    public Guid OfficerId { get; set; }
    public Officer Officer { get; set; } = null!;
    public string OfficerNameSnapshot { get; set; } = string.Empty;
    public DateOnly BusinessDate { get; set; }
    public Shift Shift { get; set; } = Shift.Morning;
    public DateTimeOffset DeviceCreatedAt { get; set; }
    public DateTimeOffset ServerReceivedAt { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public bool ClockSuspect { get; set; }
    public bool IsVoided { get; set; }
    public string? VoidReason { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
