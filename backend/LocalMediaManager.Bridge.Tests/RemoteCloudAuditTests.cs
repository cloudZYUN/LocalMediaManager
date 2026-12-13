using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class RemoteCloudAuditTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-remote-audit-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");
    private string MediaStorage => Path.Combine(root, "MediaStorage");

    public RemoteCloudAuditTests()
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
    public async Task RemoteCloudMissingStateIsNotReportedAsLocalSourceMissing()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'Remote','Standard','remote_cloud',1,0,$at,$at);
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(1,'REM-001','Remote Movie',0,'pending',$at,$at,$at);
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,1,'Z:\not-real\REM-001.mp4','z:\not-real\rem-001.mp4','REM-001.mp4','.mp4',123,'Video','Cloud',1,'Missing',$at,$at);
                """;
            command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        MaintenanceReportDto report = await MaintenanceReader.ReadAsync(Database, MediaStorage, "", 100, 0);
        Assert.DoesNotContain(report.Issues, issue => issue.MovieId == 1 && issue.Category == "视频文件不存在");
    }

    [Fact]
    public async Task OrphanCleanupRemovesMediaFilesWhoseLibraryWasDeletedButKeepsMovieWithValidFile()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}"))
        {
            await connection.OpenAsync();
            await using (var pragma = connection.CreateCommand()) {
                pragma.CommandText = "PRAGMA foreign_keys=OFF";
                await pragma.ExecuteNonQueryAsync();
            }
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'Valid','Standard','local',1,0,$at,$at);
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(1,'ORPHAN-001','Orphan file',0,'pending',$at,$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,1,999,'Z:\deleted\ORPHAN-001.mp4','z:\deleted\orphan-001.mp4','ORPHAN-001.mp4','.mp4',10,'Video','Local',0,'Present',$at,$at),
                      (2,1,1,'Z:\valid\ORPHAN-001.mp4','z:\valid\orphan-001.mp4','ORPHAN-001.mp4','.mp4',10,'Video','Local',1,'Present',$at,$at);
                """;
            command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        var cleanup = new OrphanMovieCleanupService(Database);
        Assert.Equal(1L, await cleanup.CountOrphanRecordsAsync());
        OrphanMovieCleanupPreviewDto preview = await cleanup.PreviewAsync();
        Assert.Equal(1L, preview.OrphanFileCount);
        Assert.Equal(0L, preview.OrphanMovieCount);
        OrphanMovieCleanupExecuteResultDto executed = await cleanup.ExecuteConfirmedAsync(preview.ConfirmationToken);
        Assert.Equal(1L, executed.Removed);
        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using var check = verify.CreateCommand();
        check.CommandText = "SELECT (SELECT COUNT(*) FROM MediaFiles WHERE Id=1),(SELECT COUNT(*) FROM MediaFiles WHERE Id=2),(SELECT COUNT(*) FROM Movies WHERE Id=1)";
        await using var row = await check.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(0, row.GetInt64(0));
        Assert.Equal(1, row.GetInt64(1));
        Assert.Equal(1, row.GetInt64(2));
    }

    [Fact]
    public async Task RemoteCloudPlaybackTargetDoesNotRequireLocalFile()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,StorageType,RemoteConnectionId,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'Remote','Standard','remote_cloud',77,1,0,$at,$at);
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(1,'REMOTE-PLAY','Remote Play',0,'pending',$at,$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,1,1,'Z:\definitely-not-local\REMOTE-PLAY.mp4','z:\definitely-not-local\remote-play.mp4','REMOTE-PLAY.mp4','.mp4',123,'Video','RemoteCloud',1,'Present',$at,$at);
                """;
            command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        var service = new RemoteMediaStreamService(Database,
            new RemoteConnectionService(Database, new MetadataProviderSettingsService(Database)),
            new MetadataProviderSettingsService(Database), new ResourceAccessTicketService());
        RemoteMediaTarget target = await service.ResolveAsync(1, CancellationToken.None);
        Assert.Equal(MediaLibraryStorageType.RemoteCloud, target.StorageType);
        Assert.Equal("Z:\\definitely-not-local\\REMOTE-PLAY.mp4", target.FilePath);
        Assert.False(File.Exists(target.FilePath));
    }

    [Fact]
    public async Task RemoteCloudMissingCleanupUsesDatabaseStateWithoutLocalFileCheck()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'Remote Cleanup','Standard','remote_cloud',1,0,$at,$at);
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(1,'CLOUD-GONE','Cloud gone',0,'pending',$at,$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,1,1,'/115/gone.mp4','/115/gone.mp4','gone.mp4','.mp4',1,'Video','RemoteCloud',1,'Missing',$at,$at);
                """;
            command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        var service = new LibraryWorkflowService(Database);
        LibraryMissingCleanupPreview preview = await service.PreviewMissingCleanupAsync(1);
        Assert.Equal(1, preview.MissingFileCount);
        Assert.Equal(1, preview.AffectedMovies);
        Assert.Equal(1, preview.OrphanMovies);
        LibraryMissingCleanupResult result = await service.CleanupMissingAsync(1, new(preview.ConfirmationToken));
        Assert.Equal(1, result.RemovedFiles);
        Assert.Equal(1, result.RemovedMovies);
        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using var check = verify.CreateCommand();
        check.CommandText = "SELECT (SELECT COUNT(*) FROM MediaFiles WHERE Id=1),(SELECT COUNT(*) FROM Movies WHERE Id=1)";
        await using var row = await check.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(0, row.GetInt64(0));
        Assert.Equal(0, row.GetInt64(1));
    }

    [Fact]
    public async Task BatchProbeSkipsRemoteCloudAndCloudMountFiles()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'Remote','Standard','remote_cloud',1,0,$at,$at),
                      (2,'Mounted','Standard','cloud_mount',1,0,$at,$at);
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(1,'REMOTE-001','Remote',1,'done',$at,$at,$at),
                      (2,'MOUNT-001','Mounted',1,'done',$at,$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt)
                VALUES(1,1,1,'Z:\remote\REMOTE-001.mp4','z:\remote\remote-001.mp4','REMOTE-001.mp4','.mp4',10,'Video','Cloud',1,'Present',0,$at,$at),
                      (2,2,2,'Z:\mount\MOUNT-001.mp4','z:\mount\mount-001.mp4','MOUNT-001.mp4','.mp4',10,'Video','CloudMount',1,'Present',0,$at,$at);
                """;
            command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        var resolver = new MediaStoragePathResolver(Database, root, MediaStorage);
        var images = new ImageWorkflowService(Database, MediaStorage, resolver);
        var service = new ImageGenerationTaskService(Database, resolver, images,
            new TaskLogService(Database), new FfmpegLocator(Database, root));
        MovieMediaFileProbeResult result = await service.ProbeMovieMediaFilesAsync(1, CancellationToken.None);
        Assert.Equal(0, result.Updated);
        Assert.Empty(result.Files);
    }

    [Fact]
    public async Task RemoteCloudScreenshotEnqueueIsRejectedBeforeCreatingATask()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'Remote','Standard','remote_cloud',1,0,$at,$at);
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(1,'REMOTE-SHOT','Remote Shot',1,'done',$at,$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,1,1,'/115/REMOTE-SHOT.mp4','/115/remote-shot.mp4','REMOTE-SHOT.mp4','.mp4',123,'Video','RemoteCloud',1,'Present',$at,$at);
                """;
            command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        var resolver = new MediaStoragePathResolver(Database, root, MediaStorage);
        var images = new ImageWorkflowService(Database, MediaStorage, resolver);
        var service = new ImageGenerationTaskService(Database, resolver, images,
            new TaskLogService(Database), new FfmpegLocator(Database, root));
        ImageTaskLaunchResult automatic = await service.EnqueueAsync(1, "Screenshot", CancellationToken.None, automatic: true);
        Assert.Equal(0, automatic.TaskId);
        Assert.Equal("Skipped", automatic.Status);
        Assert.Contains("网盘影片不执行自动截图", automatic.Message);

        var batch = await service.EnqueueScreenshotBatchAsync([1], automatic: false, cancellationToken: CancellationToken.None);
        Assert.True(batch.TryGetValue(1, out ImageTaskLaunchResult? batchResult));
        Assert.NotNull(batchResult);
        Assert.Equal(0, batchResult!.TaskId);
        Assert.Equal("Failed", batchResult.Status);
        Assert.Contains("远程云影片不支持本地截图", batchResult.Message);

        ImageTaskLaunchResult manual = await service.EnqueueAsync(1, "Screenshot", CancellationToken.None, automatic: false);
        Assert.True(manual.TaskId > 0);
        Assert.Equal("Pending", manual.Status);
        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using var check = verify.CreateCommand();
        check.CommandText = "SELECT COUNT(*),COALESCE(MIN(Status),'') FROM Tasks WHERE TaskType='Screenshot'";
        await using var row = await check.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(1L, row.GetInt64(0));
        Assert.Equal("Pending", row.GetString(1));
    }

    [Fact]
    public async Task DeletingCloudLibraryRemovesCloudScanMoviesWithNoMediaFiles()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'Cloud Delete','Standard','remote_cloud',1,0,$at,$at);
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(1,'CLOUD-ORPHAN','Cloud orphan',0,'pending','LMM.CloudScan',$at,$at,$at);
                """;
            command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        var service = new LibraryWorkflowService(Database);
        LibraryDeletePreview preview = await service.PreviewDeleteLibraryAsync(1);
        LibraryMutationResult result = await service.DeleteLibraryAsync(1,
            new LibraryDeleteCommand(preview.ConfirmationToken));
        Assert.Contains("云端孤儿记录", result.Message);
        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using var check = verify.CreateCommand();
        check.CommandText = "SELECT (SELECT COUNT(*) FROM MediaFiles),(SELECT COUNT(*) FROM Movies),(SELECT COUNT(*) FROM Libraries)";
        await using var row = await check.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(0L, row.GetInt64(0));
        Assert.Equal(0L, row.GetInt64(1));
        Assert.Equal(0L, row.GetInt64(2));
    }

    [Fact]
    public async Task SingleProbeAcceptsCloudMountTargetForLocalMountedFile()
    {
        string video = Path.Combine(root, "cloud-mounted.mp4");
        FfmpegLocator locator = new(Database, root);
        FfmpegLookupResult ffmpeg = locator.Locate();
        if (!ffmpeg.Found || string.IsNullOrWhiteSpace(ffmpeg.Path)) return;
        var startInfo = new ProcessStartInfo(ffmpeg.Path) {
            UseShellExecute = false, RedirectStandardOutput = false, RedirectStandardError = false, CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("lavfi");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add("testsrc=duration=1:size=64x64:rate=5");
        startInfo.ArgumentList.Add("-pix_fmt");
        startInfo.ArgumentList.Add("yuv420p");
        startInfo.ArgumentList.Add(video);
        using (var process = Process.Start(startInfo)!) await process.WaitForExitAsync();
        Assert.True(File.Exists(video));
        await using (var connection = new SqliteConnection($"Data Source={Database}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'CloudMount','Standard','cloud_mount',1,0,$at,$at);
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(1,'CLOUD-001','Cloud Mounted',1,'done',$at,$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt)
                VALUES(1,1,1,$path,lower($path),'cloud-mounted.mp4','.mp4',100,'Video','CloudMount',1,'Present',0,$at,$at);
                """;
            command.Parameters.AddWithValue("$path", video);
            command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        var settings = new MetadataProviderSettingsService(Database);
        var connections = new RemoteConnectionService(Database, settings);
        var streams = new RemoteMediaStreamService(Database, connections, settings, new ResourceAccessTicketService());
        var probe = new MediaProbeService(Database, locator, new FfmpegPluginSettingsService(Database), streams);
        MediaProbeResult result = await probe.ProbeAsync(1, CancellationToken.None);
        Assert.True(result.DurationSeconds > 0);
        Assert.Equal(64, result.Width);
        Assert.Equal(64, result.Height);
        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using var read = verify.CreateCommand();
        read.CommandText = "SELECT DurationSeconds,ResolutionWidth,ResolutionHeight FROM MediaFiles WHERE Id=1";
        await using var row = await read.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.True(row.GetInt64(0) > 0);
        Assert.Equal(64, row.GetInt64(1));
        Assert.Equal(64, row.GetInt64(2));
    }

    [Fact]
    public async Task StorageLayoutMigrationRejectsRemoteCloudLibrary()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'Remote','Standard','remote_cloud',1,0,$at,$at);
                """;
            command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        var resolver = new MediaStoragePathResolver(Database, root, MediaStorage);
        var migration = new StorageLayoutMigrationService(Database, resolver, new TaskLogService(Database));
        await Assert.ThrowsAsync<ArgumentException>(() => migration.PreviewAsync(new(1, "per_movie_folder", true)));
    }
}
