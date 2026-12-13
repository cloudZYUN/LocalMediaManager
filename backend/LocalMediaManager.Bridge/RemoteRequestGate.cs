using System.Collections.Concurrent;

namespace LocalMediaManager.Bridge;

/// <summary>Per-connection low-concurrency gate plus a 300ms directory throttle.
/// It is intentionally process-local: remote credentials and cookies never
/// leave the Bridge, and a restart cannot amplify upstream requests.</summary>
/// <summary>One scan at a time per remote connection, even when several
/// libraries share it and the user clicks "scan all".</summary>
public static class RemoteConnectionScanLock
{
    private static readonly ConcurrentDictionary<long, SemaphoreSlim> Locks = new();

    public static async Task<IDisposable> EnterAsync(long connectionId, CancellationToken token)
    {
        SemaphoreSlim gate = Locks.GetOrAdd(connectionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int disposed;
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) gate.Release(); }
    }
}

public static class RemoteRequestGate
{
    private sealed class State
    {
        public readonly SemaphoreSlim Gate = new(CloudLibraryPolicy.CloudScanConcurrency, CloudLibraryPolicy.CloudScanConcurrency);
        public long LastRequestTicks;
        public int ForceRefreshRequests;
    }

    private static readonly ConcurrentDictionary<long, State> States = new();

    public static async Task<IDisposable> EnterAsync(long connectionId, CancellationToken token, int throttleMs = CloudLibraryPolicy.CloudScanThrottleMilliseconds)
    {
        State state = States.GetOrAdd(connectionId, _ => new State());
        await state.Gate.WaitAsync(token);
        try {
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref state.LastRequestTicks);
            long wait = throttleMs - (now - last);
            if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), token);
            if (throttleMs >= 500 && Interlocked.Increment(ref state.ForceRefreshRequests) % 45 == 0)
                await Task.Delay(TimeSpan.FromSeconds(2), token);
            Interlocked.Exchange(ref state.LastRequestTicks, Environment.TickCount64);
            return new Releaser(state.Gate);
        } catch {
            state.Gate.Release();
            throw;
        }
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) gate.Release();
        }
    }
}
