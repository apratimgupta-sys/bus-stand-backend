namespace RmcBusStand.Api.Data.Entities;

/// <summary>A device-made bus id that was merged into an existing bus.</summary>
public class BusAlias
{
    public Guid AliasId { get; set; }
    public Guid BusId { get; set; }
    public Bus Bus { get; set; } = null!;
}
