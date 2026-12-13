using System.Collections.Concurrent;
using System.Diagnostics;

namespace LocalMediaManager.Bridge;

public enum MetadataConcurrencyLane
{
    AmanePolling,
    LocalMetadataParse,
    ImageDownload,
    MetaTubeSupplement,
    JavBusSupplement,
    JavinizerSupplement,
}

/// <summary>
/// Independent adaptive gates for the network/result, local parsing, and
/// image-download stages. Each lane grows through the agreed tiers and backs
/// off immediately on throttling, timeout, or resource pressure.
/// </summary>
public sealed class AdaptiveMetadataConcurrency
{
    private static readonly int[] Tiers = [1, 2, 4, 6, 8, 10, 12, 15, 20, 25];
    private readonly ConcurrentDictionary<MetadataConcurrencyLane, LaneState> lanes = new();
    private readonly TimeSpan stableWindow;

    public AdaptiveMetadataConcurrency(TimeSpan? stableWindow = null)
    {
        this.stableWindow = stableWindow ?? TimeSpan.FromSeconds(20);
        lanes[MetadataConcurrencyLane.AmanePolling] = new(2, 4);
        lanes[MetadataConcurrencyLane.LocalMetadataParse] = new(4, 20);
        lanes[MetadataConcurrencyLane.ImageDownload] = new(12, 25);
        lanes[MetadataConcurrencyLane.MetaTubeSupplement] = new(6, 12);
        lanes[MetadataConcurrencyLane.JavBusSupplement] = new(2, 4);
        lanes[MetadataConcurrencyLane.JavinizerSupplement] = new(4, 8);
    }

    public int Capacity(MetadataConcurrencyLane lane) => lanes[lane].Gate.Capacity;

    /// <summary>
    /// Applies a hard user-configured ceiling to a lane. The lane keeps its
    /// adaptive back-off/ramp behavior, but it can never climb above this
    /// maximum (and an already wider gate shrinks immediately).
    /// </summary>
    public void SetMaxCapacity(MetadataConcurrencyLane lane, int maximum)
    {
        LaneState state = lanes[lane];
        int clamped = Math.Clamp(maximum, 1, 64);
        state.SetMaximum(clamped);
        if (state.Gate.Capacity > clamped)
            state.Gate.SetCapacity(clamped);
    }

    /// <summary>
    /// True only when a core pipeline lane has accumulated repeated pressure failures within
    /// the hysteresis window (secondary supplement providers back off independently
    /// without collapsing overall sync concurrency to 1).
    /// </summary>
    public bool HasRecentPressure =>
        lanes[MetadataConcurrencyLane.AmanePolling].HasSustainedPressure(stableWindow)
        || lanes[MetadataConcurrencyLane.ImageDownload].HasSustainedPressure(stableWindow)
        || lanes[MetadataConcurrencyLane.LocalMetadataParse].HasSustainedPressure(stableWindow);

    public async ValueTask<IDisposable> EnterAsync(MetadataConcurrencyLane lane, CancellationToken token)
    {
        LaneState state = lanes[lane];
        IDisposable lease = await state.Gate.EnterAsync(token).ConfigureAwait(false);
        state.MarkStarted();
        return new Lease(lease);
    }

    public void ReportSuccess(MetadataConcurrencyLane lane)
    {
        LaneState state = lanes[lane];
        state.MarkSuccess();
        if (state.ShouldScaleUp(stableWindow))
        {
            int next = NextTier(state.Gate.Capacity, state.Maximum);
            if (next > state.Gate.Capacity)
            {
                state.Gate.SetCapacity(next);
                state.MarkScaledUp();
            }
        }
    }

    public void ReportFailure(MetadataConcurrencyLane lane, bool pressure = true)
    {
        LaneState state = lanes[lane];
        state.MarkFailure(pressure);
        if (pressure)
            state.Gate.SetCapacity(PreviousTier(state.Gate.Capacity));
    }

    private static int NextTier(int current, int maximum) => Tiers.FirstOrDefault(value => value > current && value <= maximum) is int next && next > 0 ? next : current;
    private static int PreviousTier(int current) => Tiers.LastOrDefault(value => value < current) is int previous && previous > 0 ? previous : current;

    private sealed class LaneState( int initial, int maximum)
    {
        public AdaptiveLaneGate Gate { get; } = new(initial);
        private int maximumCapacity = maximum;
        public int Maximum => Volatile.Read(ref maximumCapacity);
        public void SetMaximum(int value) => Volatile.Write(ref maximumCapacity, Math.Clamp(value, 1, 64));
        private long started;
        private long failures;
        private long lastFailureTicks;
        private long pressureWindowStartTicks;
        private int pressureCountInWindow;
        private long lastScaleUpTicks = Stopwatch.GetTimestamp();

        public void MarkStarted() => Interlocked.Increment(ref started);
        public void MarkSuccess()
        {
            Interlocked.Increment(ref successes);
            if (Volatile.Read(ref pressureCountInWindow) > 0)
            {
                long start = Volatile.Read(ref pressureWindowStartTicks);
                if (start != 0 && Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(15))
                    Interlocked.Exchange(ref pressureCountInWindow, 0);
            }
        }
        public void MarkFailure(bool pressure = true)
        {
            Interlocked.Increment(ref failures);
            if (!pressure) return;
            long now = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref lastFailureTicks, now);
            long windowStart = Volatile.Read(ref pressureWindowStartTicks);
            if (windowStart == 0 || Stopwatch.GetElapsedTime(windowStart, now) >= TimeSpan.FromSeconds(15))
            {
                Interlocked.Exchange(ref pressureWindowStartTicks, now);
                Interlocked.Exchange(ref pressureCountInWindow, 1);
            }
            else
            {
                Interlocked.Increment(ref pressureCountInWindow);
            }
        }
        private long successes;
        public bool ShouldScaleUp(TimeSpan window)
        {
            return Stopwatch.GetElapsedTime(Volatile.Read(ref lastFailureTicks)) >= window
                && Stopwatch.GetElapsedTime(Volatile.Read(ref lastScaleUpTicks)) >= window
                && Volatile.Read(ref successes) > 0
                && Interlocked.Exchange(ref successes, 0) > 0;
        }

        public void MarkScaledUp() => Interlocked.Exchange(ref lastScaleUpTicks, Stopwatch.GetTimestamp());
        public bool HasSustainedPressure(TimeSpan window)
        {
            long failure = Volatile.Read(ref lastFailureTicks);
            if (failure == 0 || Stopwatch.GetElapsedTime(failure) >= window) return false;
            return Volatile.Read(ref pressureCountInWindow) >= 5;
        }
    }

    private sealed class Lease(IDisposable inner) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) { inner.Dispose(); }
        }
    }
}

public sealed class AdaptiveLaneGate
{
    private readonly object sync = new();
    private readonly Queue<TaskCompletionSource<IDisposable>> waiters = new();
    private int capacity;
    private int active;
    public int Capacity { get { lock (sync) return capacity; } }

    public AdaptiveLaneGate(int initial) => capacity = Math.Clamp(initial, 1, 64);

    public async ValueTask<IDisposable> EnterAsync(CancellationToken token)
    {
        Task<IDisposable>? pending = null;
        TaskCompletionSource<IDisposable>? completion = null;
        lock (sync)
        {
            if (active < capacity) { active++; return new Lease(this); }
            completion = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Enqueue(completion);
            pending = completion.Task;
        }
        using CancellationTokenRegistration registration = token.Register(() => completion.TrySetCanceled());
        return await pending.ConfigureAwait(false);
    }

    public void SetCapacity(int value)
    {
        lock (sync) { capacity = Math.Clamp(value, 1, 64); Pump(); }
    }

    private void Release()
    {
        lock (sync) { active--; Pump(); }
    }

    private void Pump()
    {
        while (active < capacity && waiters.Count > 0)
        {
            TaskCompletionSource<IDisposable> waiter = waiters.Dequeue();
            if (waiter.Task.IsCanceled || waiter.Task.IsCompleted) continue;
            active++;
            if (!waiter.TrySetResult(new Lease(this))) active--;
        }
    }

    private sealed class Lease(AdaptiveLaneGate owner) : IDisposable { public void Dispose() => owner.Release(); }
}
