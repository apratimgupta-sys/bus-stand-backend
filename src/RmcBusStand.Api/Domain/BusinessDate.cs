namespace RmcBusStand.Api.Domain;

public static class BusinessDate
{
    // India Standard Time: fixed UTC+05:30, no DST, independent of the machine's zone.
    private static readonly TimeSpan IstOffset = new(5, 30, 0);
    private static readonly TimeSpan MaxDeviceLead = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxDeviceLag = TimeSpan.FromHours(72);

    /// <summary>Default device-time floor (go-live): 2026-01-01 00:00 IST. Configurable as Entries__MinDeviceTime.</summary>
    public static readonly DateTimeOffset DefaultMinDeviceTime = new(2026, 1, 1, 0, 0, 0, IstOffset);

    public static DateOnly FromUtc(DateTimeOffset utc) =>
        DateOnly.FromDateTime(utc.ToOffset(IstOffset).DateTime);

    /// <summary>
    /// Picks an entry's business date from the device time, checked against the server clock:
    /// <list type="bullet">
    /// <item>before <paramref name="minDeviceTime"/> (a reset clock): the server's IST date, clock_suspect;</item>
    /// <item>more than 5 minutes ahead of the server (exactly 5 is fine): the server's IST date, clock_suspect;</item>
    /// <item>more than 72 hours behind the server (exactly 72 is fine): the device's IST date, clock_suspect;</item>
    /// <item>otherwise the device's IST date.</item>
    /// </list>
    /// Old device times are kept, never rejected: a phone may sync a genuine offline backlog late.
    /// </summary>
    public static (DateOnly Date, bool ClockSuspect) Resolve(
        DateTimeOffset deviceCreatedAt, DateTimeOffset serverNow, DateTimeOffset minDeviceTime)
    {
        if (UsesServerTime(deviceCreatedAt, serverNow, minDeviceTime))
            return (FromUtc(serverNow), true);
        return (FromUtc(deviceCreatedAt), serverNow - deviceCreatedAt > MaxDeviceLag);
    }

    /// <summary>
    /// The instant <see cref="Resolve"/> takes the business date from: the server time when the
    /// device clock is reset or ahead, otherwise the device time. The shift must come from this
    /// same instant.
    /// </summary>
    public static DateTimeOffset ResolveInstant(
        DateTimeOffset deviceCreatedAt, DateTimeOffset serverNow, DateTimeOffset minDeviceTime) =>
        UsesServerTime(deviceCreatedAt, serverNow, minDeviceTime) ? serverNow : deviceCreatedAt;

    private static bool UsesServerTime(DateTimeOffset deviceCreatedAt, DateTimeOffset serverNow, DateTimeOffset minDeviceTime) =>
        deviceCreatedAt < minDeviceTime || deviceCreatedAt - serverNow > MaxDeviceLead;
}
