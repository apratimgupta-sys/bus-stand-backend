namespace RmcBusStand.Api.Domain;

/// <summary>Maximum lengths (in characters, after trimming where the value is trimmed) of free-text fields.</summary>
public static class Limits
{
    public const int RegNo = 20;
    public const int OfficerName = 80;

    /// <summary>Void reasons and admin edit/void reasons.</summary>
    public const int Reason = 500;

    public const int DeviceId = 64;
}
