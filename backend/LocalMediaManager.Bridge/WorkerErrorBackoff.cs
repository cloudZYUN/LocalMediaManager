using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

/// <summary>
/// Exponential backoff (1s -> 2s -> 5s -> 30s -> 60s) and per-minute error log
/// throttling for background workers so persistent storage / SQLite failures
/// (e.g. unplugged USB drive or read-only disk) cannot flood bridge.log.
/// </summary>
internal sealed class WorkerErrorBackoff
{
    internal static readonly TimeSpan[] DefaultSteps =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
    ];

    internal static readonly TimeSpan DefaultLogThrottleInterval = TimeSpan.FromMinutes(1);

    private readonly object gate = new();
    private readonly string workerName;
    private readonly Action<string> logWriter;
    private readonly Func<DateTimeOffset> clock;
    private readonly TimeSpan[] steps;
    private readonly TimeSpan logThrottleInterval;

    private int consecutiveErrors;
    private string? lastSignature;
    private DateTimeOffset lastLoggedAt = DateTimeOffset.MinValue;
    private int suppressedCount;

    public WorkerErrorBackoff(
        string workerName,
        Action<string>? logWriter = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan[]? backoffSteps = null,
        TimeSpan? logThrottleInterval = null)
    {
        this.workerName = string.IsNullOrWhiteSpace(workerName) ? "BackgroundWorker" : workerName.Trim();
        this.logWriter = logWriter ?? (line => {
            Console.Error.WriteLine(line);
            RuntimeLogHub.WriteApp("WARN", "WorkerBackoff", line);
        });
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.steps = backoffSteps is { Length: > 0 } ? backoffSteps : DefaultSteps;
        this.logThrottleInterval = logThrottleInterval ?? DefaultLogThrottleInterval;
    }

    public int ConsecutiveErrors
    {
        get
        {
            lock (gate) return consecutiveErrors;
        }
    }

    public void Reset()
    {
        lock (gate)
        {
            if (consecutiveErrors == 0 && lastSignature is null && suppressedCount == 0)
                return;

            consecutiveErrors = 0;
            lastSignature = null;
            lastLoggedAt = DateTimeOffset.MinValue;
            suppressedCount = 0;
        }
    }

    public TimeSpan RecordFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        string signature = BuildSignature(error);
        string? lineToWrite = null;
        TimeSpan delay;

        lock (gate)
        {
            consecutiveErrors++;
            delay = steps[Math.Min(consecutiveErrors - 1, steps.Length - 1)];
            DateTimeOffset now = clock();
            bool signatureChanged = !string.Equals(signature, lastSignature, StringComparison.Ordinal);
            bool windowElapsed = lastLoggedAt == DateTimeOffset.MinValue || (now - lastLoggedAt) >= logThrottleInterval;

            if (signatureChanged || windowElapsed)
            {
                if (signatureChanged || lastLoggedAt == DateTimeOffset.MinValue)
                {
                    string priorNote = suppressedCount > 0
                        ? $" (suppressed {suppressedCount} prior repeated errors)"
                        : string.Empty;
                    lineToWrite = $"{workerName}: {error}{priorNote} [backoff={delay.TotalSeconds:0.#}s]";
                }
                else
                {
                    lineToWrite = $"{workerName}: {error.GetType().Name}: {error.Message} "
                        + $"(suppressed {suppressedCount} identical errors since last log, consecutive={consecutiveErrors}, backoff={delay.TotalSeconds:0.#}s)";
                }

                lastSignature = signature;
                lastLoggedAt = now;
                suppressedCount = 0;
            }
            else
            {
                suppressedCount++;
            }
        }

        if (lineToWrite is not null)
        {
            try { logWriter(lineToWrite); }
            catch { }
        }

        return delay;
    }

    public Task DelayAfterFailureAsync(Exception error, CancellationToken stoppingToken)
    {
        TimeSpan delay = RecordFailure(error);
        return Task.Delay(delay, stoppingToken);
    }

    internal static string BuildSignature(Exception error)
    {
        if (error is SqliteException sqlite)
            return $"{error.GetType().FullName}:{sqlite.SqliteErrorCode}:{sqlite.SqliteExtendedErrorCode}:{error.Message}";
        return $"{error.GetType().FullName}:{error.Message}";
    }
}
