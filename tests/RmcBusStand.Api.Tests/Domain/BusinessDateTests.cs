using Xunit;
using System.Globalization;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Tests.Domain;

public class BusinessDateTests
{
    public static IEnumerable<object[]> FromUtcVectors() => Vectors.Pairs("fromUtc");
    public static IEnumerable<object[]> ResolveVectors() => Vectors.Resolves();

    private static DateTimeOffset Ts(string s) =>
        DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    [Theory, MemberData(nameof(FromUtcVectors))]
    public void FromUtc_matches_vectors(string utc, string expected) =>
        Assert.Equal(DateOnly.ParseExact(expected, "yyyy-MM-dd", CultureInfo.InvariantCulture), BusinessDate.FromUtc(Ts(utc)));

    [Theory, MemberData(nameof(ResolveVectors))]
    public void Resolve_matches_vectors(string device, string server, string expectedDate, bool expectedSuspect)
    {
        var (date, suspect) = BusinessDate.Resolve(Ts(device), Ts(server), Ts(Vectors.MinDeviceTime()));
        Assert.Equal(DateOnly.ParseExact(expectedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture), date);
        Assert.Equal(expectedSuspect, suspect);
    }

    [Fact]
    public void Default_floor_matches_the_shared_vectors() =>
        Assert.Equal(Ts(Vectors.MinDeviceTime()), BusinessDate.DefaultMinDeviceTime);
}
