using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace CsiMcp;

public sealed record SolverDiagnostic(int Line, string Severity, string Message);
public sealed record AnalysisMessage(string Type, string Message, string? LoadCase, string? Operation, string? ElementType,
    string? ElementName, string? RunSerial, string? RunTag, string? Timestamp);
public sealed record AnalysisRunResult(int? ReturnCode, string Outcome, bool SolverCompleted, bool LogFresh,
    string LogPath, AnalysisCaseStatus[] Cases, SolverDiagnostic[] Diagnostics, string? Detail,
    AnalysisMessage[] Messages, string[]? RequestedCases, string[]? UnfinishedCases = null);

internal sealed record LogStamp(long Length, DateTime LastWriteUtc, string Hash);
internal sealed record ParsedAnalysisLog(bool Complete, SolverDiagnostic[] Diagnostics);

internal static partial class AnalysisLog
{
    [GeneratedRegex(@"\b(?:W\s*A\s*R\s*N(?:\s*I\s*N\s*G\s*S?)?|E\s*R\s*R\s*O\s*R\s*S?|F\s*A\s*T\s*A\s*L)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeverityPattern();
    [GeneratedRegex(@"^\s*A\s*N\s*A\s*L\s*Y\s*S\s*I\s*S\s+C\s*O\s*M\s*P\s*L\s*E\s*T\s*E\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CompletionPattern();
    [GeneratedRegex(@"^\s*B\s*E\s*G\s*I\s*N\s+A\s*N\s*A\s*L\s*Y\s*S\s*I\s*S\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BeginPattern();
    [GeneratedRegex(@"\b(?:0|NO)\s+(?:FATAL\s+)?(?:WARN(?:INGS?)?|ERRORS?)\b|\b(?:FATAL\s+)?(?:WARN(?:INGS?)?|ERRORS?)\s*[:=]\s*0\b(?![.Ee])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ZeroCountPattern();
    [GeneratedRegex(@"\b(?:RELATIVE|ABSOLUTE|EQUILIBRIUM|CONVERGENCE|ROUNDOFF)\b.*\bERROR\s*[:=]\s*[+\-\d.]|\bERROR\s+TOLERANCE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetricPattern();

    internal static LogStamp? Stamp(string path)
    {
        if (!File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new(file.Length, File.GetLastWriteTimeUtc(path), Convert.ToHexString(SHA256.HashData(file)));
    }

    internal static ParsedAnalysisLog Parse(TextReader input, int lineOffset = 0)
    {
        bool complete = false;
        bool began = false;
        var diagnostics = new List<SolverDiagnostic>();
        int lineNumber = lineOffset;
        SolverDiagnostic? current = null;
        int continuation = 0;
        void Flush() { if (current != null) diagnostics.Add(current); current = null; }
        while (input.ReadLine() is { } line)
        {
            lineNumber++;
            if (BeginPattern().IsMatch(line))
            {
                if (began) { current = null; diagnostics.Clear(); }
                else Flush();
                began = true; complete = false; continue;
            }
            if (CompletionPattern().IsMatch(line)) { complete = true; Flush(); continue; }
            var match = SeverityPattern().Match(ZeroCountPattern().Replace(line, ""));
            if (match.Success)
            {
                Flush();
                string word = Regex.Replace(match.Value, @"\s+", "").ToUpperInvariant();
                string severity = word.StartsWith("WARN", StringComparison.Ordinal) ? "Warning" :
                    word.StartsWith("ERROR", StringComparison.Ordinal) && MetricPattern().IsMatch(line) ? "Diagnostic" : "Error";
                current = new(lineNumber, severity, line.Trim());
                continuation = 0;
            }
            else if (current != null)
            {
                if (string.IsNullOrWhiteSpace(line) || continuation >= 8) Flush();
                else { current = current with { Message = current.Message + "\n" + line.Trim() }; continuation++; }
            }
        }
        Flush();
        return new(complete, diagnostics.ToArray());
    }

    internal static ParsedAnalysisLog ReadFresh(string path, LogStamp? before)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int lineOffset = 0;
        // Some solver logs append to the previous run. If the old file is an
        // exact prefix, only parse bytes appended after our pre-run snapshot.
        if (before != null && stream.Length > before.Length && before.Length > 0)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[8192];
            long remaining = before.Length;
            while (remaining > 0)
            {
                int n = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (n == 0) break;
                for (int i = 0; i < n; i++) if (buffer[i] == (byte)'\n') lineOffset++;
                hash.AppendData(buffer, 0, n); remaining -= n;
            }
            if (remaining != 0 || Convert.ToHexString(hash.GetHashAndReset()) != before.Hash) { stream.Position = 0; lineOffset = 0; }
        }
        using var reader = new StreamReader(stream);
        return Parse(reader, lineOffset);
    }
}
