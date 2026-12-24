using ModelContextProtocol;

namespace CsiMcp;

/// <summary>Collects what is wrong with each row, so one error can report all of it without flooding the agent.</summary>
internal sealed class RowProblems
{
    internal const int Listed = 10;
    private readonly List<McpException> _shown = [];

    public int Count { get; private set; }

    /// <summary>Whether the next problem will be listed. Finding a likely reason is only worth it then.</summary>
    public bool WillList => Count < Listed;

    public void Add(string where, McpException problem)
    {
        if (WillList) _shown.Add(ToolErrors.Wrap(where, problem));
        Count++;
    }

    /// <summary>One error with the summary, then a line per problem. The first problem's code is the error's code.</summary>
    public McpException ToException(string summary) => ToolErrors.Wrap(summary, _shown[0],
        string.Concat(_shown.Skip(1).Select(problem => "\n" + ToolErrors.Text(problem))) + (Count > Listed ? $"\nand {Count - Listed} more." : ""));

    public void ThrowForFile()
    {
        if (Count > 0) throw ToException(Count == 1 ? "" : $"{Count} problems in the geometry file. Nothing was added.\n");
    }
}
