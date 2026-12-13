using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

/// <summary>
/// Covers the slow-paced cloud cover / screenshot pipeline: single-batch admission,
/// the AllowCloud filter for wall batches, the rate-limit circuit-breaker classifier,
/// and the guarantee that scheduled background automation never touches cloud libraries.
/// </summary>
public sealed class CloudSlowScreenshotBatchTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-cloud-slow-batch-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");
    private string MediaStorage => Path.Combine(root, "MediaStorage");

    public CloudSlowScreenshotBatchTests()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(MediaStorage);
        DatabaseUpgradeRunner.InitializeFreshAsync(root).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    [Fact]
    public async Task EnqueueCloudLibraryScreenshotsAsync_CreatesCoverModeTasksRespectingLimitAndSkippingExisting()
    {
        string existingShot = Path.Combine(MediaStorage, "CLOUD-001", "CLOUD-001-screenshot-01.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(existingShot)!);
        await File.WriteAllBytesAsync(existingShot, [1, 2, 3, 4]);
        string at = DateTimeOffset.UtcNow.ToString("O");

        await SeedAsync("""
            INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
            VALUES(1,'Cloud Slow','Standard','cloud_mount',1,0,$at,$at);
            INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
            VALUES(1,'CLOUD-001','Has screenshot',1,'done',$at,$at,$at),
                  (2,'CLOUD-002','Has active task',1,'done',$at,$at,$at),
                  (3,'CLOUD-003','Needs shot 1',1,'done',$at,$at,$at),
                  (4,'CLOUD-004','Needs shot 2',1,'done',$at,$at,$at),
                  (5,'CLOUD-005','Needs shot 3',1,'done',$at,$at,$at);
            INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
            VALUES(1,1,'/cloud/CLOUD-001.mp4','/cloud/cloud-001.mp4','CLOUD-001.mp4','.mp4',100,'Video','CloudMount',1,'Present',$at,$at),
                  (2,1,'/cloud/CLOUD-002.mp4','/cloud/cloud-002.mp4','CLOUD-002.mp4','.mp4',100,'Video','CloudMount',1,'Present',$at,$at),
                  (3,1,'/cloud/CLOUD-003.mp4','/cloud/cloud-003.mp4','CLOUD-003.mp4','.mp4',100,'Video','CloudMount',1,'Present',$at,$at),
                  (4,1,'/cloud/CLOUD-004.mp4','/cloud/cloud-004.mp4','CLOUD-004.mp4','.mp4',100,'Video','CloudMount',1,'Present',$at,$at),
                  (5,1,'/cloud/CLOUD-005.mp4','/cloud/cloud-005.mp4','CLOUD-005.mp4','.mp4',100,'Video','CloudMount',1,'Present',$at,$at);
            INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt)
            VALUES(1,'Screenshot',$shot,1,$at,$at);
            INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId)
            VALUES('Screenshot','Pending','Pending',0,1,0,'{}',$at,$at,2);
            """, ("$at", at), ("$shot", existingShot));

        await EnableFfmpegAsync();
        await using var logs = new TaskLogService(Database);
        ImageGenerationTaskService service = CreateService(logs);

        CloudLibraryScreenshotBatchResult result = await service.EnqueueCloudLibraryScreenshotsAsync(
            1, new CloudLibraryScreenshotBatchCommand("cover", 2), CancellationToken.None);

        Assert.Equal(2, result.Created);
        Assert.Equal(1, result.Reused);
        Assert.Equal(1, result.SkippedExisting);
        Assert.Equal(1, result.RemainingUnqueued);
        Assert.Equal("cover", result.Mode);
        Assert.Equal(3, result.TaskIds.Count);

        await using (var reusedLookup = await OpenAsync()) {
            await using var reusedCommand = reusedLookup.CreateCommand();
            reusedCommand.CommandText = "SELECT MIN(Id) FROM Tasks WHERE CurrentMovieId=2 AND TaskType='Screenshot'";
            long reusedTaskId = Convert.ToInt64(await reusedCommand.ExecuteScalarAsync() ?? 0L);
            Assert.True(reusedTaskId > 0);
            Assert.Contains(reusedTaskId, result.TaskIds);
        }

        await using var verify = await OpenAsync();
        Assert.Equal(2L, await ScalarLongAsync(verify,
            "SELECT COUNT(*) FROM Tasks WHERE TaskType='Screenshot' AND Status='Pending' AND CurrentMovieId IN (4,5)"));
        Assert.Equal(1L, await ScalarLongAsync(verify,
            "SELECT COUNT(*) FROM Tasks WHERE TaskType='Screenshot' AND Status='Pending' AND CurrentMovieId=2"));

        await using (var payloads = verify.CreateCommand()) {
            payloads.CommandText = """
                SELECT PayloadJson FROM Tasks
                 WHERE TaskType='Screenshot' AND Status='Pending' AND CurrentMovieId IN (4,5)
                """;
            await using SqliteDataReader reader = await payloads.ExecuteReaderAsync();
            int inspected = 0;
            while (await reader.ReadAsync()) {
                inspected++;
                Assert.Contains("\"CloudMode\":\"cover\"", reader.GetString(0));
            }
            Assert.Equal(2, inspected);
        }
    }

    [Fact]
    public async Task EnqueueFilteredScreenshotsAsync_RespectsAllowCloudFlagAndCapsCloudBatch()
    {
        string at = DateTimeOffset.UtcNow.ToString("O");
        await SeedAsync("""
            INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
            VALUES(1,'Remote Cloud','Standard','remote_cloud',1,0,$at,$at);
            INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
            VALUES(1,'REMOTE-001','Remote one',1,'done',$at,$at,$at),
                  (2,'REMOTE-002','Remote two',1,'done',$at,$at,$at);
            INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
            VALUES(1,1,'/remote/REMOTE-001.mp4','/remote/remote-001.mp4','REMOTE-001.mp4','.mp4',100,'Video','RemoteCloud',1,'Present',$at,$at),
                  (2,1,'/remote/REMOTE-002.mp4','/remote/remote-002.mp4','REMOTE-002.mp4','.mp4',100,'Video','RemoteCloud',1,'Present',$at,$at);
            """, ("$at", at));

        await using var logs = new TaskLogService(Database);
        ImageGenerationTaskService service = CreateService(logs);

        FilteredMovieSyncResult withoutCloud = await service.EnqueueFilteredScreenshotsAsync(
            new FilteredMovieSyncCommand(LibraryId: 1), CancellationToken.None);
        Assert.Equal(0L, withoutCloud.Count);

        FilteredMovieSyncResult withCloud = await service.EnqueueFilteredScreenshotsAsync(
            new FilteredMovieSyncCommand(LibraryId: 1, AllowCloud: true), CancellationToken.None);
        Assert.Equal(2L, withCloud.Count);

        await using var verify = await OpenAsync();
        Assert.Equal(2L, await ScalarLongAsync(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Screenshot'"));
        await using var payloads = verify.CreateCommand();
        payloads.CommandText = "SELECT PayloadJson FROM Tasks WHERE TaskType='Screenshot'";
        await using SqliteDataReader reader = await payloads.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            Assert.Contains("\"CloudMode\":\"normal\"", reader.GetString(0));
    }

    [Fact]
    public void IsCloudRateLimitOrIoError_ClassifiesRateLimitAndIoFailures()
    {
        Assert.True(ImageGenerationTaskService.IsCloudRateLimitOrIoError(new RemoteRateLimitException(429, "too many requests")));
        Assert.True(ImageGenerationTaskService.IsCloudRateLimitOrIoError(new TimeoutException("request timed out")));
        Assert.True(ImageGenerationTaskService.IsCloudRateLimitOrIoError(new InvalidOperationException("Server returned 403 Forbidden")));
        Assert.True(ImageGenerationTaskService.IsCloudRateLimitOrIoError(new IOException("Input/output error")));
        Assert.False(ImageGenerationTaskService.IsCloudRateLimitOrIoError(new FileNotFoundException("影片文件不存在")));
    }

    [Fact]
    public async Task EnqueueMissingScreenshotsBatchAsync_SkipsBothRemoteCloudAndCloudMount()
    {
        string at = DateTimeOffset.UtcNow.ToString("O");
        await SeedAsync("""
            INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
            VALUES(1,'Remote Cloud','Standard','remote_cloud',1,0,$at,$at),
                  (2,'Cloud Mount','Standard','cloud_mount',1,1,$at,$at);
            INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
            VALUES(1,'REMOTE-001','Remote no shot',1,'done',$at,$at,$at),
                  (2,'MOUNT-001','Mounted no shot',1,'done',$at,$at,$at);
            INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
            VALUES(1,1,'/remote/REMOTE-001.mp4','/remote/remote-001.mp4','REMOTE-001.mp4','.mp4',100,'Video','RemoteCloud',1,'Present',$at,$at),
                  (2,2,'/mount/MOUNT-001.mp4','/mount/mount-001.mp4','MOUNT-001.mp4','.mp4',100,'Video','CloudMount',1,'Present',$at,$at);
            """, ("$at", at));

        await EnableFfmpegAsync();
        await using var logs = new TaskLogService(Database);
        ImageGenerationTaskService service = CreateService(logs);

        IReadOnlyList<long> created = await service.EnqueueMissingScreenshotsBatchAsync(50);
        Assert.Empty(created);

        await using var verify = await OpenAsync();
        Assert.Equal(0L, await ScalarLongAsync(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Screenshot'"));
    }

    private ImageGenerationTaskService CreateService(TaskLogService logs)
    {
        var resolver = new MediaStoragePathResolver(Database, root, MediaStorage);
        var images = new ImageWorkflowService(Database, MediaStorage, resolver);
        var settings = new FfmpegPluginSettingsService(Database);
        return new ImageGenerationTaskService(Database, resolver, images, logs, new FfmpegLocator(Database, root),
            settings, new OnnxPersonDetectionService(Path.Combine(root, "models", "missing-person.onnx")));
    }

    private async Task EnableFfmpegAsync()
    {
        var settings = new FfmpegPluginSettingsService(Database);
        await settings.SaveAsync(FfmpegPluginSettingsService.Normalize((await settings.ReadAsync()) with { Enabled = true }));
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        return connection;
    }

    private async Task SeedAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }
}
