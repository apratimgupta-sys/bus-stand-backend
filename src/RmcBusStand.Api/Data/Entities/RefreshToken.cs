namespace RmcBusStand.Api.Data.Entities;

public class RefreshToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public string TokenHash { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>The token issued when this one was rotated; null if it was revoked any other way.</summary>
    public Guid? ReplacedById { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
