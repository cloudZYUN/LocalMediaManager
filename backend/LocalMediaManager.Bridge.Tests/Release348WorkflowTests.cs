using System.Net;
using System.Text;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Release348WorkflowTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-r348-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");
    private string MediaRoot => Path.Combine(root, "media");

    public Release348WorkflowTests()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(MediaRoot);
        DatabaseUpgradeRunner.InitializeFreshAsync(root).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    [Fact]
    public async Task ReadMovieDetail_LastSyncFailureIncludesTaskId_AndClearsOnDismissalOrDelete()
    {
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt)
                VALUES(1, 'Main', 'Standard', '2026-12-08T01:00:00Z', '2026-12-08T01:00:00Z');
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'FC2-PPV-3258004', 'Test Movie', 0, 'failed', '2026-12-08T01:00:00Z', '2026-12-08T01:00:00Z', '2026-12-08T01:00:00Z');
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES(1, 1, 1, 'C:\lib\FC2-PPV-3258004.mp4', 'c:\lib\fc2-ppv-3258004.mp4', 'FC2-PPV-3258004.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, '2026-12-08T01:00:00Z', '2026-12-08T01:00:00Z', '2026-12-08T01:00:00Z');
                INSERT INTO Tasks(Id, TaskType, Status, Stage, Provider, Progress, TotalItems, CompletedItems, ErrorMessage, CreatedAt, UpdatedAt, CompletedAt, CurrentMovieId)
                VALUES(77, 'Sync', 'Failed', 'Failed', 'MetaTube', 100, 1, 0, 'HTTP 502 Bad Gateway', '2026-12-08T01:00:00Z', '2026-12-08T01:01:00Z', '2026-12-08T01:01:00Z', 1);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        MovieDetailDto? detail = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
        Assert.NotNull(detail?.LastSyncFailure);
        Assert.Equal(77L, detail!.LastSyncFailure!.TaskId);
        Assert.Equal("Http5xx", detail.LastSyncFailure.Category);
        Assert.Contains("设置 → 系统诊断", detail.LastSyncFailure.Advice);
        Assert.DoesNotContain("查看诊断卡片", detail.LastSyncFailure.Advice);

        // Dismissing from Tasks center hides the detail alert automatically.
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO TaskHistoryDismissals(TaskId, DismissedAt) VALUES(77, '2026-12-08T01:02:00Z')";
            await cmd.ExecuteNonQueryAsync();
        }
        detail = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
        Assert.Null(detail!.LastSyncFailure);

        // Un-dismiss shows it again, physical task cleanup removes it.
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM TaskHistoryDismissals WHERE TaskId=77";
            await cmd.ExecuteNonQueryAsync();
        }
        detail = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
        Assert.NotNull(detail!.LastSyncFailure);

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM Tasks WHERE Id=77";
            await cmd.ExecuteNonQueryAsync();
        }
        detail = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
        Assert.Null(detail!.LastSyncFailure);
    }

    [Fact]
    public async Task StandardLibrary_UnifiedAutoScreenshotQueuesAfterSyncTerminalOrDirectWhenNoSync()
    {
        string videoWithSync = Path.Combine(MediaRoot, "ABC-101.mp4");
        string videoNoSync = Path.Combine(MediaRoot, "随机标题视频.mp4");
        await File.WriteAllBytesAsync(videoWithSync, [1, 2, 3, 4]);
        await File.WriteAllBytesAsync(videoNoSync, [5, 6, 7, 8]);

        var settings = new MetadataProviderSettingsService(Database);
        await settings.SaveMetaTubeAsync(new MetaTubeSettingsDto(true, "http://127.0.0.1:18080/", 10, false, false, true, true));
        await settings.SaveJavBusAsync(SettingsDefaults.JavBus with { Enabled = false });
        var ffmpegSettings = new FfmpegPluginSettingsService(Database);
        await ffmpegSettings.SaveAsync(FfmpegPluginSettingsDto.Default with { Enabled = true, AutoScreenshotAfterLocalImport = true });

        var resolver = new MediaStoragePathResolver(Database, root);
        var imageTasks = new ImageGenerationTaskService(Database, resolver,
            new ImageWorkflowService(Database, Path.Combine(root, "images"), resolver), new TaskLogService(Database),
            new FfmpegLocator(Database, root), ffmpegSettings,
            new OnnxPersonDetectionService(Path.Combine(root, "missing.onnx")));
        var extractor = new MovieNumberExtractor(FindMovieNumberRules());
        var libraryService = new LibraryWorkflowService(Database, extractor, settings, ffmpegSettings, imageTasks);

        LibraryMutationResult standardLib = await libraryService.CreateLibraryAsync(new(
            "标准库", null, true, [new(MediaRoot)], nameof(LibraryType.Standard)));
        ScanLaunchResult scan = await libraryService.StartScanAsync(standardLib.Id, new(AutoSync: true));
        Assert.True(await libraryService.RunQueuedScanForTestsAsync(scan.TaskId));

        long syncTaskId;
        await using (var conn = await OpenAsync())
        {
            // ABC-101 scheduled Sync -> waits for Sync terminal state; non-sync movie queued Screenshot directly.
            Assert.Equal(1L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync'"));
            Assert.Equal(1L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Screenshot' AND PayloadJson LIKE '%\"Automatic\":true%'"));
            syncTaskId = await ScalarLongAsync(conn, "SELECT Id FROM Tasks WHERE TaskType='Sync' LIMIT 1");
        }

        var emptyFactory = new LocalStubHttpClientFactory(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json") });
        var diagnostics = new ProviderDiagnosticsService(settings, new MetaTubeProvider(emptyFactory), new JavBusProvider(emptyFactory), enableNetworkFiltering: false);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, diagnostics, new MetaTubeProvider(emptyFactory),
            new MetadataWriteService(Database), new ImageDownloadService(emptyFactory), new NfoService(Database, resolver),
            new TaskLogService(Database), imageTasks: imageTasks, ffmpegSettings: ffmpegSettings);

        await executor.StartAsync(CancellationToken.None);
        string status = await WaitForTaskTerminalAsync(syncTaskId);
        await executor.StopAsync(CancellationToken.None);
        Assert.Equal("NoResult", status);

        await using (var conn = await OpenAsync())
        {
            Assert.Equal(2L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Screenshot' AND Status='Pending' AND PayloadJson LIKE '%\"Automatic\":true%'"));
        }

        // Disabled auto screenshot setting must not queue any automatic screenshot for new imports.
        await ffmpegSettings.SaveAsync(FfmpegPluginSettingsDto.Default with { Enabled = true, AutoScreenshotAfterLocalImport = false });
        string videoDisabled = Path.Combine(MediaRoot, "无自动截图样本.mp4");
        await File.WriteAllBytesAsync(videoDisabled, [9, 10]);
        ScanLaunchResult secondScan = await libraryService.StartScanAsync(standardLib.Id, new(AutoSync: false));
        Assert.True(await libraryService.RunQueuedScanForTestsAsync(secondScan.TaskId));

        await using (var conn = await OpenAsync())
        {
            Assert.Equal(2L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Screenshot'"));
        }
    }

    [Fact]
    public async Task BulkImportPriority_SyncClaimsNewestFirst_AndAutoScreenshotYieldsToActiveSyncWhileManualRuns()
    {
        await using (var conn = await OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt)
                VALUES(1, 'Main', 'Standard', '2026-12-08T01:00:00Z', '2026-12-08T01:00:00Z');
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES
                  (1, 'OLD-001', 'Older', 0, 'pending', '2026-12-08T01:00:00Z', '2026-12-08T01:00:00Z', '2026-12-08T01:00:00Z'),
                  (2, 'NEW-002', 'Newer', 0, 'pending', '2026-12-08T01:00:01Z', '2026-12-08T01:00:01Z', '2026-12-08T01:00:01Z');
                INSERT INTO Tasks(Id, TaskType, Status, Stage, Progress, TotalItems, CompletedItems, PayloadJson, CreatedAt, UpdatedAt, CurrentMovieId)
                VALUES
                  (10, 'Sync', 'Pending', 'Pending', 0, 1, 0, '{"MovieId":1,"Trigger":"ScanImport"}', '2026-12-08T01:00:00Z', '2026-12-08T01:00:00Z', 1),
                  (11, 'Sync', 'Pending', 'Pending', 0, 1, 0, '{"MovieId":2,"Trigger":"ScanImport"}', '2026-12-08T01:00:01Z', '2026-12-08T01:00:01Z', 2),
                  (20, 'Screenshot', 'Pending', 'Pending', 0, 1, 0, '{"MovieId":1,"Type":"Screenshot","Force":false,"Automatic":true}', '2026-12-08T01:00:02Z', '2026-12-08T01:00:02Z', 1),
                  (21, 'Screenshot', 'Pending', 'Pending', 0, 1, 0, '{"MovieId":2,"Type":"Screenshot","Force":false,"Automatic":true}', '2026-12-08T01:00:03Z', '2026-12-08T01:00:03Z', 2),
                  (22, 'Screenshot', 'Pending', 'Pending', 0, 1, 0, '{"MovieId":1,"Type":"Screenshot","Force":true,"Automatic":false}', '2026-12-08T01:00:04Z', '2026-12-08T01:00:04Z', 1);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var settings = new MetadataProviderSettingsService(Database);
        var resolver = new MediaStoragePathResolver(Database, root);
        var emptyFactory = new LocalStubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var diagnostics = new ProviderDiagnosticsService(settings, new MetaTubeProvider(emptyFactory), new JavBusProvider(emptyFactory), enableNetworkFiltering: false);
        var syncExecutor = new MetadataSyncExecutor(Database, resolver, settings, diagnostics, new MetaTubeProvider(emptyFactory),
            new MetadataWriteService(Database), new ImageDownloadService(emptyFactory), new NfoService(Database, resolver), new TaskLogService(Database));
        var ffmpegSettings = new FfmpegPluginSettingsService(Database);
        var imageTasks = new ImageGenerationTaskService(Database, resolver,
            new ImageWorkflowService(Database, Path.Combine(root, "images"), resolver), new TaskLogService(Database),
            new FfmpegLocator(Database, root), ffmpegSettings,
            new OnnxPersonDetectionService(Path.Combine(root, "missing.onnx")));

        // Active Sync tasks exist -> Manual screenshot runs, automatic screenshots yield.
        Assert.Equal(22L, await imageTasks.ClaimAsync(CancellationToken.None));
        Assert.Null(await imageTasks.ClaimAsync(CancellationToken.None));

        // Sync claims newest Pending task first (11 before 10).
        Assert.Equal(11L, await syncExecutor.ClaimAsync(CancellationToken.None));
        Assert.Equal(10L, await syncExecutor.ClaimAsync(CancellationToken.None));

        // While Sync tasks are Preparing, automatic screenshots still yield.
        Assert.Null(await imageTasks.ClaimAsync(CancellationToken.None));

        // Paused Sync tasks must not deadlock automatic screenshots; and terminal Sync unblocks them in Id DESC order (21 then 20).
        await using (var conn = await OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Tasks SET Status='Paused' WHERE Id=10; UPDATE Tasks SET Status='Completed' WHERE Id=11;";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(21L, await imageTasks.ClaimAsync(CancellationToken.None));
        Assert.Equal(20L, await imageTasks.ClaimAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ScanDiscovery_ImportsOlderFileBeforeNewerFileSoNewestGetsHigherId()
    {
        string olderFile = Path.Combine(MediaRoot, "older-clip.mp4");
        string newerFile = Path.Combine(MediaRoot, "a-newer-clip.mp4");
        await File.WriteAllBytesAsync(olderFile, [1, 2, 3]);
        await File.WriteAllBytesAsync(newerFile, [4, 5, 6]);
        File.SetLastWriteTimeUtc(olderFile, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(newerFile, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        var libraryService = new LibraryWorkflowService(Database);
        LibraryMutationResult lib = await libraryService.CreateLibraryAsync(new(
            "Local", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));
        ScanLaunchResult scan = await libraryService.StartScanAsync(lib.Id, new(AutoSync: false));
        Assert.True(await libraryService.RunQueuedScanForTestsAsync(scan.TaskId));

        await using var conn = await OpenAsync();
        long olderId = await ScalarLongAsync(conn, "SELECT Id FROM Movies WHERE Title='older-clip'");
        long newerId = await ScalarLongAsync(conn, "SELECT Id FROM Movies WHERE Title='a-newer-clip'");
        Assert.True(olderId > 0 && newerId > olderId, $"Expected newer file Id ({newerId}) > older file Id ({olderId}).");
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var conn = new SqliteConnection($"Data Source={Database}");
        await conn.OpenAsync();
        return conn;
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task<string> WaitForTaskTerminalAsync(long taskId)
    {
        for (int i = 0; i < 60; i++)
        {
            await using var conn = await OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Status FROM Tasks WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", taskId);
            string? status = Convert.ToString(await cmd.ExecuteScalarAsync());
            if (status is "Completed" or "CompletedWithWarnings" or "CompletedWithErrors" or "Failed" or "NoResult" or "Blocked" or "Cancelled")
                return status;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Task {taskId} did not reach terminal status in time.");
    }

    private static string FindMovieNumberRules()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent) {
            string file = Path.Combine(current.FullName, "backend", "LocalMediaManager.Bridge", "movie-number-rules.json");
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException("Could not find backend/LocalMediaManager.Bridge/movie-number-rules.json");
    }

    private sealed class LocalStubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new LocalStubHandler(responder), disposeHandler: true);
    }

    private sealed class LocalStubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
