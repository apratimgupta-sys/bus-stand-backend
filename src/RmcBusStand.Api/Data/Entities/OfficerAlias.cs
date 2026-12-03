namespace RmcBusStand.Api.Data.Entities;

/// <summary>A device-made officer id that was merged into an existing officer.</summary>
public class OfficerAlias
{
    public Guid AliasId { get; set; }
    public Guid OfficerId { get; set; }
    public Officer Officer { get; set; } = null!;
}
