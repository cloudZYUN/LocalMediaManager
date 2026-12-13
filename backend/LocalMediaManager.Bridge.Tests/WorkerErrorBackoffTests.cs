using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class WorkerErrorBackoffTests
{
    [Fact]
    public void RecordFailure_BacksOffExponentiallyAndCapsAtSixtySeconds()
    {
        var now = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        var logs = new List<string>();
        var backoff = new WorkerErrorBackoff("TestWorker", logs.Add, () => now);
        var error = new IOException("The device is not ready.");

        Assert.Equal(TimeSpan.FromSeconds(1), backoff.RecordFailure(error));
        Assert.Equal(TimeSpan.FromSeconds(2), backoff.RecordFailure(error));
        Assert.Equal(TimeSpan.FromSeconds(5), backoff.RecordFailure(error));
        Assert.Equal(TimeSpan.FromSeconds(30), backoff.RecordFailure(error));
        Assert.Equal(TimeSpan.FromSeconds(60), backoff.RecordFailure(error));
        Assert.Equal(TimeSpan.FromSeconds(60), backoff.RecordFailure(error));
        Assert.Equal(6, backoff.ConsecutiveErrors);

        backoff.Reset();
        Assert.Equal(0, backoff.ConsecutiveErrors);
        Assert.Equal(TimeSpan.FromSeconds(1), backoff.RecordFailure(error));
    }

    [Fact]
    public void RecordFailure_ThrottlesIdenticalErrorsToOncePerMinute_AndLogsImmediatelyOnNewSignature()
    {
        var now = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        var logs = new List<string>();
        var backoff = new WorkerErrorBackoff("TestWorker", logs.Add, () => now);

        var diskError = new SqliteException("unable to open database file", 14);

        backoff.RecordFailure(diskError);
        Assert.Single(logs);

        now = now.AddSeconds(15);
        backoff.RecordFailure(diskError);
        now = now.AddSeconds(30);
        backoff.RecordFailure(diskError);
        Assert.Single(logs);

        // After 1 minute passes, emit one concise summary log including suppressed count.
        now = now.AddSeconds(20);
        backoff.RecordFailure(diskError);
        Assert.Equal(2, logs.Count);
        Assert.Contains("suppressed 2", logs[1], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("consecutive=4", logs[1], StringComparison.OrdinalIgnoreCase);

        // A distinct exception signature logs immediately without waiting a full minute.
        now = now.AddSeconds(5);
        backoff.RecordFailure(new InvalidOperationException("different failure"));
        Assert.Equal(3, logs.Count);
        Assert.Contains("different failure", logs[2], StringComparison.Ordinal);
    }
}
