namespace RmcBusStand.Api.Domain;

/// <summary>Morning: IST time before 13:00; Evening: 13:00 and later. Stored as 1 / 2.</summary>
public enum Shift
{
    Morning = 1,
    Evening = 2,
}

public static class Shifts
{
    private static readonly TimeSpan IstOffset = new(5, 30, 0);
    private static readonly TimeSpan EveningStart = TimeSpan.FromHours(13);

    /// <summary>
    /// The shift of an instant, by its IST time of day. Pass the same instant the business date
    /// came from (device time, or server receive time for a clock_suspect record).
    /// </summary>
    public static Shift ShiftOf(DateTimeOffset utc) =>
        utc.ToOffset(IstOffset).TimeOfDay < EveningStart ? Shift.Morning : Shift.Evening;

    /// <summary>Wire value: "morning" / "evening".</summary>
    public static string Wire(Shift shift) => shift switch
    {
        Shift.Morning => "morning",
        Shift.Evening => "evening",
        _ => throw new ArgumentOutOfRangeException(nameof(shift), shift, null),
    };
}
