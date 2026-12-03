using Xunit;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Tests.Domain;

public class KeysTests
{
    public static IEnumerable<object[]> RegKeyVectors() => Vectors.Pairs("regKey");
    public static IEnumerable<object[]> NameKeyVectors() => Vectors.Pairs("nameKey");

    [Theory, MemberData(nameof(RegKeyVectors))]
    public void RegKey_matches_vectors(string input, string expected) =>
        Assert.Equal(expected, Keys.RegKey(input));

    [Theory, MemberData(nameof(NameKeyVectors))]
    public void NameKey_matches_vectors(string input, string expected) =>
        Assert.Equal(expected, Keys.NameKey(input));
}
