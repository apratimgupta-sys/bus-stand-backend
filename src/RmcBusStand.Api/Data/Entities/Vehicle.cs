namespace RmcBusStand.Api.Data.Entities;

public class Vehicle
{
    public Guid Id { get; set; }
    public string RegNo { get; set; } = string.Empty;
    public string RegKey { get; set; } = string.Empty;
    public Guid VehicleTypeId { get; set; }
    public VehicleType VehicleType { get; set; } = null!;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
