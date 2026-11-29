using System.Runtime.ExceptionServices;
using ModelContextProtocol;

namespace CsiMcp;

internal static class Cleanup
{
    // Restore state even if the primary operation fails, preserving both exceptions.
    internal static T After<T>(Func<T> operation, Action cleanup, string description)
    {
        T result = default!;
        ExceptionDispatchInfo? failure = null;
        try { result = operation(); }
        catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        try { cleanup(); }
        catch (Exception ex)
        {
            if (failure is not null)
                throw new McpException($"{failure.SourceException.Message}; {description}: {ex.Message}",
                    new AggregateException(failure.SourceException, ex));
            throw new McpException($"{description}: {ex.Message}", ex);
        }
        failure?.Throw();
        return result;
    }

    internal static void TryReport(Action cleanup, string description)
    {
        try { cleanup(); }
        catch (Exception ex) { Console.Error.WriteLine($"{description}: {ex}"); }
    }

    internal static void DeleteTemporaryFile(string path) =>
        TryReport(() => File.Delete(path), $"Could not remove temporary file '{path}'");
}
