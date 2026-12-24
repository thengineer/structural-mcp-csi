using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace CsiMcp;

internal static class NameSelection
{
    /// <summary>
    /// Text that helps correct a wrong name: up to five similar names, otherwise the first available ones.
    /// </summary>
    internal static string Hint(string wanted, IEnumerable<string> available)
    {
        const int limit = 5;
        string[] names = available.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length == 0) return " The model has none.";
        static string Plain(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        string target = Plain(wanted);
        string[] similar = target.Length == 0 ? [] : names
            .Select(name => (Name: name, Plain: Plain(name)))
            .Where(item => item.Plain.Length > 0)
            .Select(item => (item.Name, Distance: item.Plain.Contains(target, StringComparison.Ordinal) || target.Contains(item.Plain, StringComparison.Ordinal)
                ? Math.Abs(item.Plain.Length - target.Length) / 100.0 : Distance(item.Plain, target)))
            .Where(item => item.Distance <= Math.Max(1, target.Length / 4))
            .OrderBy(item => item.Distance).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Name).Take(limit).ToArray();
        static string Quoted(IEnumerable<string> items) => string.Join(", ", items.Select(name => $"'{name}'"));
        return similar.Length > 0 ? $" Similar: {Quoted(similar)}."
            : $" Available: {Quoted(names.Take(limit))}{(names.Length > limit ? $" and {names.Length - limit} more" : "")}.";
    }

    // Levenshtein distance.
    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[b.Length];
    }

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
            if (string.IsNullOrWhiteSpace(entry)) throw new McpException($"invalid_input: Blank {kind} name.");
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
            if (matches.Length == 0) throw new McpException($"unknown_case: Unknown {kind} '{entry}'. Use an exact name or * wildcard.{Hint(entry, available)}");
            chosen.UnionWith(matches);
        }
        return available.Where(chosen.Contains).Distinct().ToArray();
    }
}
