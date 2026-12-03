using System.Text.Json;

namespace RmcBusStand.Api.Tests.Domain;

/// <summary>Loads shared/test-vectors.json by walking up from the test assembly directory.</summary>
internal static class Vectors
{
    private static readonly Lazy<JsonDocument> Doc = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "shared", "test-vectors.json");
            if (File.Exists(candidate))
                return JsonDocument.Parse(File.ReadAllText(candidate));
            dir = dir.Parent;
        }
        throw new FileNotFoundException("shared/test-vectors.json not found above " + AppContext.BaseDirectory);
    });

    public static IEnumerable<object[]> Pairs(string section) =>
        Doc.Value.RootElement.GetProperty(section).EnumerateArray()
            .Select(e => new object[] { e.GetProperty("input").GetString()!, e.GetProperty("expected").GetString()! })
            .ToList();

    public static IEnumerable<object[]> Resolves() =>
        Doc.Value.RootElement.GetProperty("resolve").EnumerateArray()
            .Select(e => new object[]
            {
                e.GetProperty("deviceCreatedAt").GetString()!,
                e.GetProperty("serverNow").GetString()!,
                e.GetProperty("expectedDate").GetString()!,
                e.GetProperty("expectedClockSuspect").GetBoolean(),
            })
            .ToList();

    /// <summary>The device-time floor the resolve vectors assume (resolveConfig.minDeviceTime).</summary>
    public static string MinDeviceTime() =>
        Doc.Value.RootElement.GetProperty("resolveConfig").GetProperty("minDeviceTime").GetString()!;
}
