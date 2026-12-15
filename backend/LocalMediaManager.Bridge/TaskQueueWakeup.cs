using System.Collections.Concurrent;

namespace LocalMediaManager.Bridge;

/// <summary>
/// Lightweight in-process wakeup signal for background task workers so idle loops
/// avoid polling SQLite every 500–750ms while API enqueues, resumes, and retries
/// wake their target worker immediately.
/// </summary>
internal static class TaskQueueWakeup
{
    internal const string MetadataSync = "MetadataSync";
    internal const string LibraryScan = "LibraryScan";
    internal const string ImageGeneration = "ImageGeneration";
    internal const string ImageCache = "ImageCache";
    internal const string MetadataRepair = "MetadataRepair";
    internal const string MetadataCompletion = "MetadataCompletion";
    internal const string SafeDelete = "SafeDelete";
    internal const string ActorProfile = "ActorProfile";
    internal const string FileOrganizer = "FileOrganizer";
    internal const string SidecarImport = "SidecarImport";
    internal const string AiActorDuplicate = "AiActorDuplicate";
    internal const string AiActorRecommendFilter = "AiActorRecommendFilter";
    internal const string AiBatchTranslate = "AiBatchTranslate";
    internal const string ActorMovieRecalibration = "ActorMovieRecalibration";

    private sealed class SignalChannel
    {
        private readonly object gate = new();
        private long version;
        private TaskCompletionSource<bool> waiter = CreateWaiter();

        private static TaskCompletionSource<bool> CreateWaiter() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long CaptureVersion()
        {
            lock (gate) return version;
        }

        public void Pulse()
        {
            TaskCompletionSource<bool> previous;
            lock (gate)
            {
                version++;
                previous = waiter;
                waiter = CreateWaiter();
            }
            previous.TrySetResult(true);
        }

        public async Task WaitAsync(long observedVersion, TimeSpan fallback, CancellationToken token)
        {
            Task<bool> waitTask;
            lock (gate)
            {
                if (version != observedVersion) return;
                waitTask = waiter.Task;
            }
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task delayTask = Task.Delay(fallback, delayCts.Token);
            Task finished = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);
            if (finished == waitTask)
            {
                delayCts.Cancel();
                return;
            }
            token.ThrowIfCancellationRequested();
        }
    }

    private static readonly ConcurrentDictionary<string, SignalChannel> Channels = new(StringComparer.Ordinal);

    internal static long Capture(string queue) =>
        Channels.GetOrAdd(queue, static _ => new SignalChannel()).CaptureVersion();

    internal static void Signal(string queue) =>
        Channels.GetOrAdd(queue, static _ => new SignalChannel()).Pulse();

    internal static Task WaitAsync(string queue, long observedVersion, TimeSpan fallback, CancellationToken token) =>
        Channels.GetOrAdd(queue, static _ => new SignalChannel()).WaitAsync(observedVersion, fallback, token);
}
