namespace RmcBusStand.Api.Data.Entities;

public class Bus
{
    public Guid Id { get; set; }
    public string RegNo { get; set; } = string.Empty;
    public string RegKey { get; set; } = string.Empty;
    public BusType BusType { get; set; }
    public bool IsActive { get; set; } = true;
    public string CreatedDeviceId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
