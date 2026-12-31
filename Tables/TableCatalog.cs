using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;

namespace CsiMcp;

public sealed class TableCatalog
{
    private readonly ConcurrentDictionary<string, Dictionary<string, XElement>> _catalogs =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, FrozenSet<string>> _names = new(StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, XElement> Tables(string installationId) =>
        _catalogs.GetOrAdd(installationId, id =>
        {
            var xml = XDocument.Load(Installation.Resolve(id).CatalogPath);
            var root = xml.Root ?? throw new McpException("csi_error: The CSI catalog is empty.");
            XNamespace ns = root.Name.Namespace;
            return root.Elements(ns + "table").ToDictionary(
                t => (string)t.Element(ns + "tkey")!, StringComparer.OrdinalIgnoreCase);
        });

    /// <summary>
    /// The given keys that CSI's own catalog lists, in the catalog's spelling. Anything else is left out,
    /// because a client can write any text there. Empty when the installation has no readable catalog.
    /// </summary>
    internal string[] KnownKeys(Installation installation, IEnumerable<string> keys)
    {
        try
        {
            var names = _names.GetOrAdd(installation.CatalogPath, path => XDocument.Load(path).Root!.Elements()
                .Where(t => t.Name.LocalName == "table").Select(t => t.Elements().FirstOrDefault(e => e.Name.LocalName == "tkey")?.Value)
                .OfType<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase));
            return keys.Select(key => key is not null && names.TryGetValue(key, out var name) ? name : null).OfType<string>().ToArray();
        }
        catch (Exception) { return []; }
    }

    public TableInfo[] ListTables(string installationId) => Tables(installationId)
        .Select(pair => new TableInfo(pair.Key,
            (string?)pair.Value.Element(pair.Value.Name.Namespace + "tname") ?? pair.Key)).ToArray();

    public TableInfo[] SearchTableNames(string installationId, string query, bool regex)
    {
        Regex? pattern = null;
        if (regex)
        {
            try { pattern = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
            catch (ArgumentException ex) { throw new McpException($"invalid_input: Invalid search regex: {ex.Message}"); }
        }
        bool Matches(string text) => pattern?.IsMatch(text) ?? text.Contains(query, StringComparison.OrdinalIgnoreCase);
        try { return ListTables(installationId).Where(t => Matches(t.TableKey) || Matches(t.DisplayName)).ToArray(); }
        catch (RegexMatchTimeoutException) { throw new McpException("invalid_input: The table search regex exceeded its time limit."); }
    }

    public TableField[] GetFields(string installationId, string tableKey)
    {
        if (!Tables(installationId).TryGetValue(tableKey, out var table))
            throw new McpException($"unknown_table: Unknown table '{tableKey}' in {installationId}.");
        XNamespace ns = table.Name.Namespace;
        return table.Elements(ns + "field").Select(f => new TableField((string)f.Element(ns + "fkey")!,
            (string?)f.Element(ns + "fname") ?? (string)f.Element(ns + "fkey")!, null, null)).ToArray();
    }

    internal static TableField[] GetLiveFields(CsiSession session, string tableKey) => GetLiveFields(session, tableKey, out _);

    internal static TableField[] GetLiveFields(CsiSession session, string tableKey, out int version)
    {
        ToolCall.WorksOn(tableKey);
        version = 0;
        int count = 0;
        string[] keys = [], names = [], descriptions = [], units = [];
        bool[] importable = [];
        CsiSession.Check(session.SapModel.DatabaseTables.GetAllFieldsInTable(tableKey, ref version, ref count,
            ref keys, ref names, ref descriptions, ref units, ref importable), $"Get fields for {tableKey}");
        return Enumerable.Range(0, count).Select(i => new TableField(keys[i], names[i], units[i], importable[i],
            i < descriptions.Length && !string.IsNullOrWhiteSpace(descriptions[i]) ? descriptions[i] : null)).ToArray();
    }
}
