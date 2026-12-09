using System.Text.RegularExpressions;

namespace RmcBusStand.Api.Domain;

/// <summary>A registration number read by <see cref="RegSpellings.Check"/>.</summary>
public sealed record RegCheck(string Key, string Canonical, string? Format);

/// <summary>
/// Vehicle registration spellings: the same rules as the web's <c>core/regNo.ts</c> (<c>checkReg</c>,
/// <c>keySpellings</c>); shared/test-vectors.json (section <c>regSpellings</c>) checks both. Used for vehicles
/// only: a number typed with or without the padding zeros finds the same vehicle. Bus keys do not use it.
/// </summary>
public static class RegSpellings
{
    /// <summary>Current state/UT codes plus old ones still on plates (OR, UA, DN).</summary>
    public static readonly IReadOnlySet<string> StateCodes = new HashSet<string>(
        "AN AP AR AS BR CG CH DD DL DN GA GJ HP HR JH JK KA KL LA LD MH ML MN MP MZ NL OD OR PB PY RJ SK TN TR TS UA UK UP WB"
            .Split(' '));

    private const int MaxLen = 20;
    private const RegexOptions Opts = RegexOptions.CultureInvariant;

    private static readonly Regex TradeNew = new("^([A-Z]{2}[0-9]{2}[A-J][0-9]{4}TC)([0-9]{1,4})$", Opts);
    private static readonly Regex TradeOld = new("^([A-Z]{2}[0-9]{1,2}TC)([0-9]{1,4})$", Opts);
    private static readonly Regex Bh = new("^([0-9]{2}BH)([0-9]{1,4})([A-Z]{1,2})$", Opts);
    private static readonly Regex Vintage = new("^([A-Z]{2}VA[A-Z]{2})([0-9]{1,4})$", Opts);
    private static readonly Regex Temporary = new("^T[0-9]{4}[A-Z]{2}[0-9]{4}[A-Z]{1,2}$", Opts);
    private static readonly Regex State = new("^([A-Z]{2}[0-9]{1,2}[A-Z]{1,3})([0-9]{1,4})$", Opts);
    private static readonly Regex SeriesLess = new("^([A-Z]{2}[0-9]{2})([0-9]{1,4})$", Opts);
    private static readonly Regex DistrictOnly = new("^[A-Z]{2}[0-9]{1,2}$", Opts);
    private static readonly Regex Armed = new("^[0-9]{2}[A-Z][0-9]{6}[A-Z]$", Opts);
    private static readonly Regex Diplomatic = new("^[0-9]{1,3}[A-Z]?(CD|CC|UN|IOD)[0-9]{1,4}$", Opts);
    private static readonly Regex Old = new("^[A-Z]{1,3}[0-9]{1,4}$", Opts);

    /// <summary>The key, the canonical (padded) form and the format; format is null when not recognised.</summary>
    public static RegCheck Check(string input)
    {
        var a = Analyse(input);
        return new RegCheck(a.Key, a.Canonical, a.Format);
    }

    /// <summary>
    /// Every spelling a number may have been saved under, most likely first: the canonical (padded) one,
    /// the typed key, and every padding of the serial in between for the padded formats. Empty for a blank input.
    /// </summary>
    public static IReadOnlyList<string> Of(string input)
    {
        var a = Analyse(input);
        if (a.Key.Length == 0)
            return [];
        var output = new List<string> { a.Canonical, a.Key };
        if (a.Parts is var (prefix, serial, suffix))
        {
            var n = serial.TrimStart('0');
            if (n.Length == 0)
                n = "0";
            for (var len = n.Length; len <= 4; len++)
                output.Add(prefix + n.PadLeft(len, '0') + suffix);
        }
        return output.Distinct(StringComparer.Ordinal).ToList();
    }

    private sealed record Analysis(string Key, string Canonical, string? Format, (string Prefix, string Serial, string Suffix)? Parts = null);

    private static Analysis Analyse(string input)
    {
        var key = Keys.RegKey(input);
        var none = new Analysis(key, key, null);
        if (key.Length == 0 || key.Length > MaxLen)
            return none;
        var known = key.Length >= 2 && StateCodes.Contains(key[..2]);

        Analysis Ok(string format, string? canonical = null, (string, string, string)? parts = null)
        {
            var c = canonical ?? key;
            return c.Length > MaxLen ? none : new Analysis(key, c, format, parts);
        }
        Analysis Padded(string format, string prefix, string serial, string suffix = "") =>
            Ok(format, prefix + serial.PadLeft(4, '0') + suffix, (prefix, serial, suffix));

        Match m;
        if (known && (m = TradeNew.Match(key)).Success) return Padded("trade", m.Groups[1].Value, m.Groups[2].Value);
        if (known && (m = TradeOld.Match(key)).Success) return Padded("trade", m.Groups[1].Value, m.Groups[2].Value);
        if ((m = Bh.Match(key)).Success) return Padded("bh", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value);
        if (known && (m = Vintage.Match(key)).Success) return Padded("vintage", m.Groups[1].Value, m.Groups[2].Value);
        if (Temporary.IsMatch(key) && StateCodes.Contains(key.Substring(5, 2))) return Ok("temporary");
        if (known && (m = State.Match(key)).Success) return Padded("state", m.Groups[1].Value, m.Groups[2].Value);
        // Series-less: SS + 2-digit district + 1-4 digit number (padded). One-digit district: not recognised.
        if (known && (m = SeriesLess.Match(key)).Success) return Padded("state", m.Groups[1].Value, m.Groups[2].Value);
        // A state code with only a district (JH01, JH1) has no number: not an 'old' plate either.
        if (known && DistrictOnly.IsMatch(key)) return none;
        if (Armed.IsMatch(key)) return Ok("armed");
        if (Diplomatic.IsMatch(key)) return Ok("diplomatic");
        if (Old.IsMatch(key)) return Ok("old");
        return none;
    }
}
