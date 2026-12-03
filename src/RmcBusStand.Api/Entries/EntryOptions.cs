using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Entries;

/// <summary>Settings for entry writes (config section <c>Entries</c>).</summary>
public sealed class EntryOptions
{
    public const string Section = "Entries";

    /// <summary>
    /// Device times before this are treated as a reset clock: the server's date is used and the
    /// entry is flagged clock_suspect. Env <c>Entries__MinDeviceTime</c>.
    /// </summary>
    public DateTimeOffset MinDeviceTime { get; set; } = BusinessDate.DefaultMinDeviceTime;
}
