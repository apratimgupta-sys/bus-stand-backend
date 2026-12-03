namespace RmcBusStand.Api.Domain;

public static class BusinessDate
{
    // India Standard Time: fixed UTC+05:30, no DST, independent of the machine's zone.
    private static readonly TimeSpan IstOffset = new(5, 30, 0);
    private static readonly TimeSpan MaxDeviceLead = TimeSpan.FromMinutes(5);

    public static DateOnly FromUtc(DateTimeOffset utc) =>
        DateOnly.FromDateTime(utc.ToOffset(IstOffset).DateTime);

    /// <summary>
    /// Device time wins unless it is more than 5 minutes ahead of the server
    /// (exactly 5 minutes is accepted), in which case the server's IST date is used.
    /// </summary>
    public static (DateOnly Date, bool ClockSuspect) Resolve(DateTimeOffset deviceCreatedAt, DateTimeOffset serverNow) =>
        deviceCreatedAt - serverNow > MaxDeviceLead
            ? (FromUtc(serverNow), true)
            : (FromUtc(deviceCreatedAt), false);
}
