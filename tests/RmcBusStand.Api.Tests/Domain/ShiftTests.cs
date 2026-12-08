using RmcBusStand.Api.Domain;
using Xunit;

namespace RmcBusStand.Api.Tests.Domain;

public class ShiftTests
{
    // IST = UTC+05:30, so 12:59:59 IST = 07:29:59Z.
    [Theory]
    [InlineData("2026-12-03T07:29:59Z", Shift.Morning)] // 12:59:59 IST
    [InlineData("2026-12-03T07:30:00Z", Shift.Evening)] // 13:00:00 IST
    [InlineData("2026-12-02T21:30:00Z", Shift.Morning)] // 03:00 IST next day
    [InlineData("2026-12-03T18:00:00Z", Shift.Evening)] // 23:30 IST
    [InlineData("2026-12-02T18:30:00Z", Shift.Morning)] // 00:00:00 IST
    [InlineData("2026-12-03T18:29:59Z", Shift.Evening)] // 23:59:59 IST
    public void ShiftOf_splits_at_13_00_IST(string utc, Shift expected) =>
        Assert.Equal(expected, Shifts.ShiftOf(DateTimeOffset.Parse(utc)));

    [Fact]
    public void ShiftOf_uses_IST_whatever_the_input_offset()
    {
        // 13:00 IST written with a +00:00 and a +05:30 offset is the same instant.
        var asIst = new DateTimeOffset(2026, 12, 3, 13, 0, 0, TimeSpan.FromMinutes(330));
        Assert.Equal(Shift.Evening, Shifts.ShiftOf(asIst));
        Assert.Equal(Shift.Evening, Shifts.ShiftOf(asIst.ToUniversalTime()));
    }

    [Fact]
    public void Wire_values_are_lowercase_names()
    {
        Assert.Equal("morning", Shifts.Wire(Shift.Morning));
        Assert.Equal("evening", Shifts.Wire(Shift.Evening));
        Assert.Equal(1, (int)Shift.Morning);
        Assert.Equal(2, (int)Shift.Evening);
    }
}
