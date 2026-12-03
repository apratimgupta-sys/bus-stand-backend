using System.Text;

namespace RmcBusStand.Api.Domain;

public static class Keys
{
    /// <summary>Uppercase, with every non-alphanumeric character removed.</summary>
    public static string RegKey(string regNo)
    {
        var sb = new StringBuilder(regNo.Length);
        foreach (var c in regNo)
            if (char.IsAsciiLetterOrDigit(c))
                sb.Append(char.ToUpperInvariant(c));
        return sb.ToString();
    }

    /// <summary>
    /// Lowercase, trimmed, inner whitespace runs collapsed to one space. Whitespace is
    /// char.IsWhiteSpace plus U+FEFF; the phone uses JS \s plus U+0085, which is the same set.
    /// </summary>
    public static string NameKey(string name)
    {
        var sb = new StringBuilder(name.Length);
        var pendingSpace = false;
        foreach (var c in name)
        {
            if (char.IsWhiteSpace(c) || c == '\uFEFF')
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}
