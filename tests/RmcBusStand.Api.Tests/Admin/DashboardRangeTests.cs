using RmcBusStand.Api.Admin;
using Xunit;

namespace RmcBusStand.Api.Tests.Admin;

/// <summary>Pure range, comparison-period and bucket maths of the admin dashboard.</summary>
public class DashboardRangeTests
{
    private static readonly DateOnly Today = new(2026, 12, 11);

    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    [Fact]
    public void Seven_days_compare_with_the_seven_days_ending_the_day_before_from()
    {
        var r = DashboardRange.Resolve(D(2026, 12, 5), D(2026, 12, 11), Today);

        Assert.Equal((D(2026, 12, 5), D(2026, 12, 11)), (r.From, r.To));
        Assert.Equal((D(2026, 11, 28), D(2026, 12, 4)), (r.PreviousFrom!.Value, r.PreviousTo!.Value));
        Assert.Equal(DashboardBucket.Day, r.Bucket);
        Assert.Equal(7, r.Days);
    }

    [Fact]
    public void A_single_day_compares_with_the_day_before()
    {
        var r = DashboardRange.Resolve(Today, Today, Today);

        Assert.Equal((D(2026, 12, 10), D(2026, 12, 10)), (r.PreviousFrom!.Value, r.PreviousTo!.Value));
        Assert.Equal([Today], r.BucketStarts());
    }

    [Theory]
    [InlineData(1, DashboardBucket.Day)]
    [InlineData(31, DashboardBucket.Day)]
    [InlineData(32, DashboardBucket.Week)]
    [InlineData(182, DashboardBucket.Week)]
    [InlineData(183, DashboardBucket.Month)]
    [InlineData(366, DashboardBucket.Month)]
    public void Bucket_follows_the_span(int days, DashboardBucket bucket)
    {
        var r = DashboardRange.Resolve(Today.AddDays(1 - days), Today, Today);

        Assert.Equal(bucket, r.Bucket);
        Assert.Equal(days, r.Days);
    }

    [Fact]
    public void Week_buckets_start_on_monday_and_cover_the_range_without_gaps()
    {
        // Wed 2026-10-07 .. Fri 2026-11-20 (45 days).
        var r = DashboardRange.Resolve(D(2026, 10, 7), D(2026, 11, 20), Today);

        var starts = r.BucketStarts();
        Assert.Equal(DashboardBucket.Week, r.Bucket);
        Assert.Equal(D(2026, 10, 5), starts[0]); // the Monday on or before from
        Assert.All(starts, s => Assert.Equal(DayOfWeek.Monday, s.DayOfWeek));
        Assert.All(starts.Zip(starts.Skip(1)), p => Assert.Equal(7, p.Second.DayNumber - p.First.DayNumber));
        Assert.Equal(D(2026, 11, 16), starts[^1]);
        Assert.Equal(7, starts.Count);
    }

    [Theory]
    [InlineData(2026, 12, 7, 2026, 12, 7)] // Monday
    [InlineData(2026, 12, 9, 2026, 12, 7)] // Wednesday
    [InlineData(2026, 12, 13, 2026, 12, 7)] // Sunday
    [InlineData(2027, 1, 2, 2026, 12, 28)] // across a year
    public void Week_bucket_of_a_date_is_its_monday(int y, int m, int d, int ey, int em, int ed) =>
        Assert.Equal(D(ey, em, ed), DashboardRange.BucketStart(D(y, m, d), DashboardBucket.Week));

    [Fact]
    public void Month_buckets_start_on_the_first()
    {
        var r = DashboardRange.Resolve(D(2024, 1, 15), D(2024, 12, 31), Today);

        var starts = r.BucketStarts();
        Assert.Equal(DashboardBucket.Month, r.Bucket);
        Assert.Equal(12, starts.Count);
        Assert.Equal(D(2024, 1, 1), starts[0]);
        Assert.Equal(D(2024, 12, 1), starts[^1]);
        Assert.Equal(D(2024, 2, 1), DashboardRange.BucketStart(D(2024, 2, 29), DashboardBucket.Month));
    }

    [Fact]
    public void A_leap_year_is_366_days_and_allowed()
    {
        var r = DashboardRange.Resolve(D(2024, 1, 1), D(2024, 12, 31), Today);

        Assert.Equal(366, r.Days);
        Assert.Equal((D(2022, 12, 31), D(2023, 12, 31)), (r.PreviousFrom!.Value, r.PreviousTo!.Value)); // also 366 days
    }

    [Fact]
    public void Day_buckets_cross_month_and_year_boundaries()
    {
        var r = DashboardRange.Resolve(D(2025, 12, 30), D(2026, 1, 2), Today);

        Assert.Equal([D(2025, 12, 30), D(2025, 12, 31), D(2026, 1, 1), D(2026, 1, 2)], r.BucketStarts());
    }

    [Fact]
    public void To_after_today_is_refused() =>
        Assert.Throws<DashboardValidationException>(() => DashboardRange.Resolve(Today, Today.AddDays(1), Today));

    [Fact]
    public void A_span_of_367_days_is_refused() =>
        Assert.Throws<DashboardValidationException>(() => DashboardRange.Resolve(Today.AddDays(-366), Today, Today));

    [Fact]
    public void From_before_2020_is_refused() =>
        Assert.Throws<DashboardValidationException>(() => DashboardRange.Resolve(D(2019, 12, 31), D(2020, 1, 5), Today));

    [Fact]
    public void From_after_to_is_refused() =>
        Assert.Throws<DashboardValidationException>(() => DashboardRange.Resolve(D(2026, 12, 5), D(2026, 12, 4), Today));

    [Fact]
    public void A_previous_period_starting_before_2020_is_clamped()
    {
        var r = DashboardRange.Resolve(D(2020, 1, 5), D(2020, 1, 14), Today);

        Assert.Equal((D(2020, 1, 1), D(2020, 1, 4)), (r.PreviousFrom!.Value, r.PreviousTo!.Value));
    }

    [Fact]
    public void A_range_starting_on_the_first_allowed_day_has_no_previous_period()
    {
        var r = DashboardRange.Resolve(D(2020, 1, 1), D(2020, 1, 7), Today);

        Assert.Null(r.PreviousFrom);
        Assert.Null(r.PreviousTo);
    }
}
