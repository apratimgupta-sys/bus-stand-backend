namespace RmcBusStand.Api.Auth;

public sealed class AuthOptions
{
    public const string Section = "Auth";
    public const int MinKeyBytes = 32;

    public string JwtKey { get; set; } = string.Empty;
    public string OfficerUsername { get; set; } = string.Empty;
    public string OfficerPassword { get; set; } = string.Empty;
    public string AdminUsername { get; set; } = string.Empty;
    public string AdminPassword { get; set; } = string.Empty;
}
