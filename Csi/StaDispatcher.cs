namespace CsiMcp;

internal sealed class StaDispatcher : IDisposable
{
    private readonly TaskCompletionSource<Control> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _gate = new(1);
    private readonly Thread _thread;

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
            catch (Exception ex) { _ready.TrySetException(ex); }
        }) { IsBackground = true, Name = "CSI API" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public async Task<T> InvokeAsync<T>(Func<T> action)
    {
        // COM or a CSI dialog can pump messages during an API call. Post only one operation
        // at a time so a nested message loop cannot start a second edit or close the model.
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var control = await _ready.Task.ConfigureAwait(false);
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            control.BeginInvoke((Action)(() =>
            {
                try { result.SetResult(action()); }
                catch (Exception ex) { result.SetException(ex); }
            }));
            return await result.Task.ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        if (_ready.Task.IsCompletedSuccessfully)
            _ready.Task.Result.BeginInvoke((Action)Application.ExitThread);
        _thread.Join();
        _gate.Dispose();
    }
}
