using System.Globalization;
using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Admin;

/// <summary>A bad dashboard range or filter; the API answers 400 VALIDATION with the message.</summary>
public sealed class DashboardValidationException(string message) : Exception(message);

public enum DashboardBucket
{
    Day,
    Week,
    Month,
}

/// <summary>
/// A validated dashboard range (business dates, both inclusive), its comparison period and its chart bucket.
/// The previous period has the same length and ends the day before <see cref="From"/>; it is clamped to
/// <see cref="MinDate"/>, and is null when the range starts on <see cref="MinDate"/>.
/// </summary>
public sealed record DashboardRange(DateOnly From, DateOnly To, DateOnly? PreviousFrom, DateOnly? PreviousTo, DashboardBucket Bucket)
{
    public static readonly DateOnly MinDate = new(2020, 1, 1);
    public const int MaxDays = 366;
    public const int MaxDayBucketDays = 31;
    public const int MaxWeekBucketDays = 182;

    /// <summary>Days in the range, both ends included.</summary>
    public int Days => To.DayNumber - From.DayNumber + 1;

    /// <summary>
    /// Validates <c>MinDate ≤ from ≤ to ≤ todayIst</c> and a span of at most 366 days (else
    /// <see cref="DashboardValidationException"/>), and picks the bucket: day up to 31 days, week (Monday start) up
    /// to 182, else month.
    /// </summary>
    public static DashboardRange Resolve(DateOnly from, DateOnly to, DateOnly todayIst)
    {
        if (from > to)
            throw new DashboardValidationException("from must not be after to.");
        if (to > todayIst)
            throw new DashboardValidationException("to must not be after today (IST).");
        if (from < MinDate)
            throw new DashboardValidationException("from must not be before 2020-01-01.");
        var days = to.DayNumber - from.DayNumber + 1;
        if (days > MaxDays)
            throw new DashboardValidationException("Pick at most 366 days.");

        var bucket = days <= MaxDayBucketDays ? DashboardBucket.Day
            : days <= MaxWeekBucketDays ? DashboardBucket.Week
            : DashboardBucket.Month;
        DateOnly? prevTo = from.AddDays(-1);
        DateOnly? prevFrom = from.AddDays(-days);
        if (prevTo < MinDate)
            (prevFrom, prevTo) = (null, null);
        else if (prevFrom < MinDate)
            prevFrom = MinDate;
        return new DashboardRange(from, to, prevFrom, prevTo, bucket);
    }

    /// <summary>The start of the bucket holding <paramref name="date"/>: the date, its Monday, or the 1st of its month.</summary>
    public static DateOnly BucketStart(DateOnly date, DashboardBucket bucket) => bucket switch
    {
        DashboardBucket.Day => date,
        DashboardBucket.Week => date.AddDays(-(((int)date.DayOfWeek + 6) % 7)),
        DashboardBucket.Month => new DateOnly(date.Year, date.Month, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(bucket), bucket, null),
    };

    /// <summary>Every bucket start from the one holding <see cref="From"/> to the one holding <see cref="To"/>, oldest first.</summary>
    public IReadOnlyList<DateOnly> BucketStarts()
    {
        var starts = new List<DateOnly>();
        for (var s = BucketStart(From, Bucket); s <= To; s = Next(s))
            starts.Add(s);
        return starts;
    }

    public static string Wire(DashboardBucket bucket) => bucket switch
    {
        DashboardBucket.Day => "day",
        DashboardBucket.Week => "week",
        DashboardBucket.Month => "month",
        _ => throw new ArgumentOutOfRangeException(nameof(bucket), bucket, null),
    };

    private DateOnly Next(DateOnly start) => Bucket switch
    {
        DashboardBucket.Day => start.AddDays(1),
        DashboardBucket.Week => start.AddDays(7),
        _ => start.AddMonths(1),
    };
}

/// <summary>
/// The dashboard / pass-export filter: a business-date range (both inclusive) and optional vehicle types, shift
/// and officers. Empty lists mean "all".
/// </summary>
public sealed record DashboardFilter(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<Guid> VehicleTypeIds,
    Shift? Shift,
    IReadOnlyList<Guid> OfficerIds);

public sealed record DashboardBinding(DashboardFilter? Filter, DashboardRange? Range, string? Error);

/// <summary>
/// Reads <c>from</c>, <c>to</c> (YYYY-MM-DD), repeated <c>vehicleTypeId</c>, <c>shift</c> (morning|evening) and repeated
/// <c>officerId</c> from a query string, validates the range with <see cref="DashboardRange.Resolve"/>, and checks
/// that every id exists (inactive types and officers included).
/// </summary>
public static class DashboardFilterBinder
{
    public static async Task<DashboardBinding> BindAsync(IQueryCollection query, DateOnly todayIst, AppDbContext db, CancellationToken ct)
    {
        var parsed = Parse(query, todayIst);
        if (parsed.Error is not null)
            return parsed;
        var filter = parsed.Filter!;
        if (filter.VehicleTypeIds.Count > 0)
        {
            var known = await db.VehicleTypes.AsNoTracking().CountAsync(t => filter.VehicleTypeIds.Contains(t.Id), ct);
            if (known != filter.VehicleTypeIds.Count)
                return Fail("Unknown vehicleTypeId.");
        }
        if (filter.OfficerIds.Count > 0)
        {
            var known = await db.Officers.AsNoTracking().CountAsync(o => filter.OfficerIds.Contains(o.Id), ct);
            if (known != filter.OfficerIds.Count)
                return Fail("Unknown officerId.");
        }
        return parsed;
    }

    /// <summary>Syntax and range checks only (no database).</summary>
    public static DashboardBinding Parse(IQueryCollection query, DateOnly todayIst)
    {
        if (!TryDate(query["from"], out var from) || !TryDate(query["to"], out var to))
            return Fail("from and to must be YYYY-MM-DD.");
        DashboardRange range;
        try
        {
            range = DashboardRange.Resolve(from, to, todayIst);
        }
        catch (DashboardValidationException e)
        {
            return Fail(e.Message);
        }

        if (!TryIds(query["vehicleTypeId"], out var types))
            return Fail("vehicleTypeId must be a UUID.");
        if (!TryIds(query["officerId"], out var officers))
            return Fail("officerId must be a UUID.");
        Shift? shift = null;
        var shiftValue = query["shift"].ToString();
        if (shiftValue.Length > 0)
        {
            shift = shiftValue switch
            {
                "morning" => Shift.Morning,
                "evening" => Shift.Evening,
                _ => null,
            };
            if (shift is null)
                return Fail("shift must be morning or evening.");
        }
        return new DashboardBinding(new DashboardFilter(range.From, range.To, types, shift, officers), range, null);
    }

    private static DashboardBinding Fail(string error) => new(null, null, error);

    private static bool TryDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool TryIds(Microsoft.Extensions.Primitives.StringValues values, out IReadOnlyList<Guid> ids)
    {
        var list = new List<Guid>();
        ids = list;
        foreach (var value in values)
        {
            if (!Guid.TryParse(value, out var id))
                return false;
            if (!list.Contains(id))
                list.Add(id);
        }
        return true;
    }
}
