using Xunit;

namespace CsiMcp.Tests;

public class StaDispatcherTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task QueuedCancellationDoesNotRunActionOrReleaseActiveCall()
    {
        using var dispatcher = new StaDispatcher();
        using var activeCancellation = new CancellationTokenSource();
        using var queuedCancellation = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = dispatcher.InvokeAsync(() =>
        {
            Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
            started.SetResult(Environment.CurrentManagedThreadId);
            Assert.True(release.Wait(Deadline));
            return Environment.CurrentManagedThreadId;
        }, activeCancellation.Token);

        try
        {
            int thread = await started.Task.WaitAsync(Deadline);
            var canceled = dispatcher.InvokeAsync<int>(() => throw new InvalidOperationException("Canceled operation ran"), queuedCancellation.Token);
            var following = dispatcher.InvokeAsync(() => Environment.CurrentManagedThreadId);
            activeCancellation.Cancel();
            queuedCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(Deadline));
            Assert.False(active.IsCompleted);
            Assert.False(following.IsCompleted);
            release.Set();
            Assert.Equal(thread, await active.WaitAsync(Deadline));
            Assert.Equal(thread, await following.WaitAsync(Deadline));
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task ShutdownCancelsQueuedWorkAndWaitsForActiveCallBeforeCleanup()
    {
        using var dispatcher = new StaDispatcher();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = dispatcher.InvokeAsync(() =>
        {
            started.SetResult(Environment.CurrentManagedThreadId);
            Assert.True(release.Wait(Deadline));
            return true;
        });
        try
        {
            int thread = await started.Task.WaitAsync(Deadline);
            var queued = dispatcher.InvokeAsync(() => 1);
            Assert.False(dispatcher.Shutdown(() => cleaned.SetResult(Environment.CurrentManagedThreadId),
                TimeSpan.FromMilliseconds(50)));
            Assert.False(cleaned.Task.IsCompleted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Deadline));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => dispatcher.InvokeAsync(() => 1));
            release.Set();
            Assert.True(await active.WaitAsync(Deadline));
            Assert.Equal(thread, await cleaned.Task.WaitAsync(Deadline));
            Assert.True(dispatcher.Shutdown(null, Deadline));
        }
        finally { release.Set(); }
    }

    [Fact]
    public void ImmediateShutdownIsSafeAndIdempotent()
    {
        using var dispatcher = new StaDispatcher();
        Assert.True(dispatcher.Shutdown(null, Deadline));
        Assert.True(dispatcher.Shutdown(null, Deadline));
    }
}
