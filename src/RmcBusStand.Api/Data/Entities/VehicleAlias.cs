namespace RmcBusStand.Api.Data.Entities;

/// <summary>A device-made vehicle id that was merged into an existing vehicle.</summary>
public class VehicleAlias
{
    public Guid AliasId { get; set; }
    public Guid CanonicalId { get; set; }
    public Vehicle Canonical { get; set; } = null!;
}
