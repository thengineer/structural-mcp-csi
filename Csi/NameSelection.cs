using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace CsiMcp;

internal static class NameSelection
{
    /// <summary>
    /// Resolves requested names against the model's, ignoring case. An entry is a name, or a
    /// pattern in which * stands for any run of characters. No regex: case and combination names
    /// such as 1.2D+1.6L are full of regex metacharacters. Returns the model's names in model order.
    /// </summary>
    internal static string[] Resolve(string[] requested, string[] available, string kind)
    {
        var chosen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string entry in requested)
        {
            if (string.IsNullOrWhiteSpace(entry)) throw new McpException($"Blank {kind} name.");
            // A name that itself contains * is still selectable exactly.
            if (available.Contains(entry)) { chosen.Add(entry); continue; }
            // CSI names are unique regardless of case.
            string[] matches = available.Where(name => name.Equals(entry, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0 && entry.Contains('*'))
            {
                var pattern = new Regex("^" + string.Join(".*", entry.Split('*').Select(Regex.Escape)) + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
                matches = available.Where(name => pattern.IsMatch(name)).ToArray();
            }
            if (matches.Length == 0) throw new McpException($"Unknown {kind} '{entry}'. Use an exact name or * wildcard.");
            chosen.UnionWith(matches);
        }
        return available.Where(chosen.Contains).Distinct().ToArray();
    }
}
