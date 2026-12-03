namespace RmcBusStand.Api.Data.Entities;

public class Officer
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NameKey { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public string CreatedDeviceId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
