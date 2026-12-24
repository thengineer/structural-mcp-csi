namespace CsiMcp;

internal sealed class StaDispatcher : IDisposable
{
    private readonly TaskCompletionSource<Control> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _gate = new(1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lifecycle = new();
    private readonly Thread _thread;
    private Task? _shutdownTask;
    private Exception? _threadFailure;

    public StaDispatcher()
    {
        _thread = new Thread(() =>
        {
            try
            {
                using var control = new Control();
                _ = control.Handle;
                _ready.SetResult(control);
                Application.Run();
            }
            catch (Exception ex)
            {
                _threadFailure = ex;
                _ready.TrySetException(ex);
            }
            finally { _stopped.TrySetResult(); }
        }) { IsBackground = true, Name = "CSI API" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public async Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        // The CSI thread has its own context; carry the caller's so ToolCall.Current is this call's.
        var context = ExecutionContext.Capture();
        // Keep the gate for the entire active call, even if a client cancels. CSI may
        // pump messages while inside COM; never post another mutation during that call.
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _gate.WaitAsync(waiting.Token).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            var control = await _ready.Task.WaitAsync(waiting.Token).ConfigureAwait(false);
            return await PostAsync(control, () =>
            {
                ThrowIfUnavailable();
                cancellationToken.ThrowIfCancellationRequested();
                return RunWith(context, action);
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private static T RunWith<T>(ExecutionContext? context, Func<T> action)
    {
        if (context is null) return action();
        T result = default!;
        ExecutionContext.Run(context, _ => result = action(), null);
        return result;
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_shutdown.IsCancellationRequested, this);
        if (_stopped.Task.IsCompleted)
            throw new CsiWorkerStoppedException("The CSI dispatcher thread has stopped.", _threadFailure);
    }

    private async Task<T> PostAsync<T>(Control control, Func<T> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        control.BeginInvoke((Action)(() =>
        {
            try { result.TrySetResult(action()); }
            catch (OperationCanceledException ex) { result.TrySetCanceled(ex.CancellationToken); }
            catch (Exception ex) { result.TrySetException(ex); }
        }));
        await Task.WhenAny(result.Task, _stopped.Task).ConfigureAwait(false);
        if (result.Task.IsCompleted) return await result.Task.ConfigureAwait(false);
        throw new CsiWorkerStoppedException("The CSI dispatcher stopped before the operation completed.", _threadFailure);
    }

    // Stop accepting work immediately, cancel queued requests, then clean up on the
    // owning STA after the active operation returns. Never interrupt a running COM call.
    internal bool Shutdown(Action? cleanup, TimeSpan timeout)
    {
        Task shutdownTask;
        lock (_lifecycle)
        {
            if (_shutdownTask is null)
            {
                _shutdown.Cancel();
                _shutdownTask = StopAsync(cleanup);
            }
            shutdownTask = _shutdownTask;
        }
        try
        {
            shutdownTask.WaitAsync(timeout).GetAwaiter().GetResult();
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    private async Task StopAsync(Action? cleanup)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stopped.Task.IsCompleted)
                throw new CsiWorkerStoppedException("The CSI dispatcher stopped before shutdown cleanup could run.", _threadFailure);
            var control = await _ready.Task.ConfigureAwait(false);
            await PostAsync(control, () =>
            {
                try { cleanup?.Invoke(); }
                finally { Application.ExitThread(); }
                return true;
            }).ConfigureAwait(false);
            await _stopped.Task.ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        if (!Shutdown(null, TimeSpan.FromSeconds(10)))
            Console.Error.WriteLine("CSI dispatcher did not stop within 10 seconds; an active call may still be running.");
        // Do not dispose the managed gate or CTS while a timed-out call or queued
        // continuation can still access them. Neither allocates a native wait handle here.
    }
}
