using Xunit;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Tests.Domain;

/// <summary>The web's core/regNo.ts reads the same vectors (test/core/vectors.test.ts), so the two cannot drift.</summary>
public class RegSpellingsTests
{
    public static IEnumerable<object?[]> SpellingVectors() => Vectors.Spellings();

    [Theory, MemberData(nameof(SpellingVectors))]
    public void Matches_vectors(string input, string canonical, string? format, string[] spellings)
    {
        var check = RegSpellings.Check(input);
        Assert.Equal(canonical, check.Canonical);
        Assert.Equal(format, check.Format);
        Assert.Equal(spellings, RegSpellings.Of(input));
    }
}
