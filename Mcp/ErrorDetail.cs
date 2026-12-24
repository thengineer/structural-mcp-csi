using System.Collections.Frozen;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace CsiMcp;

/// <summary>
/// Facts about an exception the server did not raise itself, safe to send: a type from a fixed list,
/// a number, and a place in this server's own code. Never the message, a path or a third-party name.
/// </summary>
internal sealed record ErrorDetail(string Type, int? HResult, string? Location)
{
    private static readonly FrozenSet<string> Types = new[]
    {
        "NullReferenceException", "InvalidOperationException", "ObjectDisposedException", "InvalidCastException", "ArgumentException",
        "ArgumentNullException", "ArgumentOutOfRangeException", "IndexOutOfRangeException", "KeyNotFoundException", "FormatException",
        "OverflowException", "DivideByZeroException", "NotSupportedException", "NotImplementedException", "TimeoutException",
        "COMException", "InvalidComObjectException", "ExternalException", "SEHException", "SafeArrayTypeMismatchException",
        "SafeArrayRankMismatchException", "InvalidOleVariantTypeException", "MarshalDirectiveException", "AccessViolationException",
        "Win32Exception", "IOException", "FileNotFoundException", "DirectoryNotFoundException", "PathTooLongException", "FileLoadException",
        "UnauthorizedAccessException", "SecurityException", "BadImageFormatException", "TypeLoadException", "TypeInitializationException",
        "MissingMethodException", "MissingMemberException", "EntryPointNotFoundException", "DllNotFoundException", "TargetInvocationException",
        "TargetParameterCountException", "JsonException", "XmlException", "OutOfMemoryException", "InsufficientExecutionStackException",
        "RankException", "ArrayTypeMismatchException", "ThreadStateException", "AbandonedMutexException", "RegexMatchTimeoutException"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Null when the server raised the error itself, because its code already says what happened.</summary>
    internal static ErrorDetail? Of(Exception error)
    {
        var root = error;
        while ((root is AggregateException { InnerExceptions: [var first, ..] } ? first : root.InnerException) is { } inner) root = inner;
        if (root is McpException or OperationCanceledException) return null;
        string name = root.GetType().Name;
        // Only framework types: another library could give a type any name.
        bool listed = root.GetType().Namespace?.Split('.')[0] == "System" && Types.TryGetValue(name, out _);
        return new(listed ? name : "unlisted", root is ExternalException ? root.HResult : null, LocationOf(root));
    }

    private static string? LocationOf(Exception error)
    {
        try
        {
            foreach (var frame in new StackTrace(error, fNeedFileInfo: true).GetFrames())
            {
                if (frame.GetMethod() is not { DeclaringType: { } type } method || type.Assembly != typeof(ErrorDetail).Assembly) continue;
                int line = frame.GetFileLineNumber();
                string place = $"{Named(type, method)}{(line > 0 ? $":{line}" : "")}";
                return Regex.IsMatch(place, @"\A[A-Za-z0-9_.]{1,120}(:[0-9]{1,6})?\z", RegexOptions.CultureInvariant) ? place : null;
            }
        }
        catch (Exception) { /* A missing location must not hide the error. */ }
        return null;
    }

    // Lambdas, local functions and async methods live in compiler-made types such as
    // CsiSessions+<OpenAsync>d__5.MoveNext; report the method they were written in.
    private static string Named(Type type, MethodBase method)
    {
        static string? Written(string name) => Regex.Match(name, @"<([A-Za-z0-9_]+)>", RegexOptions.CultureInvariant) is { Success: true } m ? m.Groups[1].Value : null;
        string name = Written(method.Name) ?? (method.Name.TrimStart('.') is var plain && plain != "MoveNext" ? plain : null) ?? Written(type.Name) ?? "MoveNext";
        var owner = type;
        while (owner.Name.StartsWith('<') && owner.DeclaringType is { } outer) owner = outer;
        return $"{owner.Name.Split('`')[0]}.{name}";
    }
}
