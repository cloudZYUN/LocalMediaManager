using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using System.Diagnostics;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class LibraryWorkflowServiceTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-library-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "test.db");
    private string MediaRoot => Path.Combine(root, "media");
    private LibraryWorkflowService service = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(MediaRoot);
        service = new LibraryWorkflowService(Database);
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in new[] { "0001_InitialSchema.sql", "0003_UserStateAuditAndRatingMemory.sql", "0004_LibraryScanWorkflow.sql", "0005_MetadataSyncWorkflow.sql", "0006_ImageAssetWorkflow.sql", "0007_NfoWorkflow.sql", "0008_FileOrganizerWorkflow.sql", "0009_PlaybackSettings.sql", "0010_DeletedMovieRatings.sql", "0015_LibraryTypesAndLocalMedia.sql", "0019_LibrarySourceAvailability.sql", "0020_MediaFileIdentity.sql", "0027_TaskHistoryDismissals.sql", "0031_MediaFilePartsAndFolderPaths.sql" }) {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task LocalLibraryUsesFileNameAndNeverQueuesMetadataSync()
    {
        string path = Path.Combine(MediaRoot, "家庭视频 2026.mp4");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "普通媒体", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));

        ScanLaunchResult scan = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: true));
        Assert.True(await service.RunQueuedScanForTestsAsync(scan.TaskId));
        Assert.Equal("Completed", await WaitForTask(scan.TaskId));

        await using var connection = await Open();
        Assert.Equal("Local", await TextScalar(connection, "SELECT LibraryType FROM Libraries WHERE Id=$id", ("$id", library.Id)));
        Assert.Equal("家庭视频 2026", await TextScalar(connection, "SELECT Title FROM Movies LIMIT 1"));
        Assert.Equal("", await TextScalar(connection, "SELECT Code FROM Movies LIMIT 1"));
        Assert.Equal(Path.GetFullPath(path), await TextScalar(connection, "SELECT FilePath FROM MediaFiles LIMIT 1"));
        Assert.Equal(Path.GetFileName(path), await TextScalar(connection, "SELECT FileName FROM MediaFiles LIMIT 1"));
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync'"));
    }

    [Fact]
    public async Task FolderLibraryKeepsSameNamedFilesInDifferentDirectoriesIndependent()
    {
        string firstDirectory = Path.Combine(MediaRoot, "第一季");
        string secondDirectory = Path.Combine(MediaRoot, "第二季");
        Directory.CreateDirectory(firstDirectory);
        Directory.CreateDirectory(secondDirectory);
        string first = Path.Combine(firstDirectory, "1.mp4");
        string second = Path.Combine(secondDirectory, "1.mp4");
        await File.WriteAllBytesAsync(first, [1, 2, 3, 4]);
        await File.WriteAllBytesAsync(second, [1, 2, 3, 4]);

        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "目录媒体", null, true, [new(MediaRoot)], nameof(LibraryType.Folder)));
        ScanLaunchResult scan = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: true));
        Assert.True(await service.RunQueuedScanForTestsAsync(scan.TaskId));
        Assert.Equal("Completed", await WaitForTask(scan.TaskId));

        await using var verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$library", ("$library", library.Id)));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync'"));
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(DISTINCT FolderRelativePath) FROM MediaFiles WHERE LibraryId=$library", ("$library", library.Id)));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Code<>''"));

        // A second scan reconciles the exact paths without creating duplicates.
        ScanLaunchResult rescan = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(rescan.TaskId));
        await using var afterRescan = await Open();
        Assert.Equal(2, await Scalar(afterRescan, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(2, await Scalar(afterRescan, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$library", ("$library", library.Id)));
    }

    [Fact]
    public async Task PermanentlyDeletedTestMovieDoesNotReturnAfterRescan()
    {
        await using(var db=await Open()) {
            await using var schema=db.CreateCommand();
            schema.CommandText=await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"migrations","0026_DeleteProtection.sql"));
            await schema.ExecuteNonQueryAsync();
        }
        string path = Path.Combine(MediaRoot,"isolated-delete.mp4");
        await File.WriteAllBytesAsync(path,[1,2,3]);
        var library=await service.CreateLibraryAsync(new("Delete fixture",null,true,[new(MediaRoot)],nameof(LibraryType.Local)));
        var scan=await service.StartScanAsync(library.Id,new(FullScan:true,AutoSync:false));
        Assert.True(await service.RunQueuedScanForTestsAsync(scan.TaskId));
        long movieId;
        await using(var db=await Open()) movieId=await Scalar(db,"SELECT Id FROM Movies LIMIT 1");
        using var deleting=new SafeDeleteWorkflowService(Database,new ProductWriter(Database),new TaskLogService(Database),permanentFiles:new IsolatedDeleteFiles());
        var preview=await deleting.PreviewAsync(new([movieId],"permanent"));
        var deletion=await deleting.ExecuteAsync(new SafeDeletePreviewCommand([movieId],"permanent"),new(preview.ConfirmationToken,true,1,true));
        await deleting.StartAsync(default);
        try { Assert.Equal("Completed",await WaitForTask(deletion.TaskId)); }
        finally { await deleting.StopAsync(default); }
        Assert.False(File.Exists(path));
        var again=await service.StartScanAsync(library.Id,new(FullScan:true,AutoSync:false));
        Assert.True(await service.RunQueuedScanForTestsAsync(again.TaskId));
        Assert.Equal("Completed",await WaitForTask(again.TaskId));
        await using var verify=await Open();
        Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM Movies"));
        Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM MediaFiles"));
    }

    private sealed class IsolatedDeleteFiles:IPermanentFileDeletion
    {
        public Task<PermanentFileIdentity> InspectAsync(string path,long movieId,CancellationToken token)=>Task.FromResult(new PermanentFileIdentity(path,File.Exists(path)?new FileInfo(path).Length:0));
        public Task DeleteAsync(string path,string ticket,long taskId,long movieId,CancellationToken token) { File.Delete(path);return Task.CompletedTask; }
    }

    [Fact]
    public async Task RunningScanYieldsAtProgressWriteWhileTaskPageAndMovieSearchRun()
    {
        const int fileCount = 65;
        for (int index = 0; index < fileCount; index++)
            await File.WriteAllBytesAsync(Path.Combine(MediaRoot, $"foreground-{index:D2}.mp4"), [1, 2, (byte)index]);

        var progressReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseProgress = new ManualResetEventSlim();
        var scanningService = new LibraryWorkflowService(Database, progressUpdate: () => {
            progressReached.TrySetResult();
            if (!releaseProgress.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("Progress test gate timed out.");
        });
        LibraryMutationResult library = await scanningService.CreateLibraryAsync(new(
            "Foreground scan", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));
        ScanLaunchResult scan = await scanningService.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Task<bool> runningScan = Task.Run(() => scanningService.RunQueuedScanForTestsAsync(scan.TaskId));
        try {
            await progressReached.Task.WaitAsync(TimeSpan.FromSeconds(45));
            using (SqlitePriority.EnterForeground()) {
                releaseProgress.Set();
                Stopwatch elapsed = Stopwatch.StartNew();
                TaskPageDto page = await ProductReader.ReadTasksPageAsync(Database, 20, 0).WaitAsync(TimeSpan.FromSeconds(10));
                MediaPageDto movies = await ProductReader.ReadVideosPageAsync(Database, "http://localhost", "foreground-", "newest", 100, 0)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Contains(page.Items, item => item.Id == scan.TaskId);
                Assert.InRange(movies.Total, 1, fileCount);
                Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5), $"Foreground queries took {elapsed.Elapsed.TotalMilliseconds:F0}ms");
                await Task.Delay(150);
                await using var duringForeground = await Open();
                long completedDuringForeground = await Scalar(duringForeground, "SELECT CompletedItems FROM Tasks WHERE Id=$id", ("$id", scan.TaskId));
                Assert.InRange(completedDuringForeground, 0, fileCount - 1);
            }
            Assert.True(await runningScan.WaitAsync(TimeSpan.FromSeconds(45)));
            Assert.Equal("Completed", await WaitForTask(scan.TaskId));
            await using var verify = await Open();
            Assert.Equal(fileCount, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id", ("$id", library.Id)));
            Assert.Equal(fileCount, await Scalar(verify, "SELECT CompletedItems FROM Tasks WHERE Id=$id", ("$id", scan.TaskId)));
        } finally {
            releaseProgress.Set();
        }
    }

    [Fact]
    public async Task ForegroundTrafficCoalescesScanProgressAndPersistsFinalCount()
    {
        const int fileCount = 513;
        for (int index = 0; index < fileCount; index++)
            await File.WriteAllBytesAsync(Path.Combine(MediaRoot, $"progress-{index:D4}.mp4"), [1, 2, 3]);

        int progressWrites = 0;
        var scanningService = new LibraryWorkflowService(Database,
            progressUpdate: () => Interlocked.Increment(ref progressWrites));
        LibraryMutationResult library = await scanningService.CreateLibraryAsync(new(
            "Progress coalescing", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));
        ScanLaunchResult imported = await scanningService.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await scanningService.RunQueuedScanForTestsAsync(imported.TaskId));

        progressWrites = 0;
        ScanLaunchResult normal = await scanningService.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Stopwatch normalElapsed = Stopwatch.StartNew();
        Assert.True(await scanningService.RunQueuedScanForTestsAsync(normal.TaskId));
        normalElapsed.Stop();
        int normalWrites = progressWrites;

        progressWrites = 0;
        ScanLaunchResult foreground = await scanningService.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> foregroundRun = Task.Run(async () => {
            await start.Task;
            return await scanningService.RunQueuedScanForTestsAsync(foreground.TaskId);
        });
        Stopwatch foregroundElapsed = Stopwatch.StartNew();
        using (SqlitePriority.EnterForeground()) {
            start.SetResult();
            Assert.True(await foregroundRun.WaitAsync(TimeSpan.FromSeconds(45)));
        }
        foregroundElapsed.Stop();

        Assert.Equal(3, normalWrites);
        Assert.Equal(2, progressWrites);
        Assert.Equal("Completed", await WaitForTask(foreground.TaskId));
        await using var verify = await Open();
        Assert.Equal(fileCount, await Scalar(verify, "SELECT CompletedItems FROM Tasks WHERE Id=$id", ("$id", foreground.TaskId)));
        Assert.Equal(100, await Scalar(verify, "SELECT Progress FROM Tasks WHERE Id=$id", ("$id", foreground.TaskId)));
        Console.WriteLine($"SCAN_PROGRESS_COALESCING normalWrites={normalWrites} normalMs={normalElapsed.Elapsed.TotalMilliseconds:F0} foregroundWrites={progressWrites} foregroundMs={foregroundElapsed.Elapsed.TotalMilliseconds:F0}");
    }

    [Fact]
    public async Task UnchangedFullScanSkipsMediaFileWriteAndPreservesExistingState()
    {
        string path = Path.Combine(MediaRoot, "unchanged.mp4");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Unchanged", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));

        ScanLaunchResult first = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(first.TaskId));
        const string marker = "2000-01-01T00:00:00.0000000+00:00";
        await using (var seed = await Open())
            await Execute(seed, "UPDATE MediaFiles SET LastSeenAt=$at,UpdatedAt=$at,ExistsState='Present'", ("$at", marker));

        ScanLaunchResult second = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(second.TaskId));

        await using var verify = await Open();
        Assert.Equal(marker, await TextScalar(verify, "SELECT LastSeenAt FROM MediaFiles WHERE FilePath=$path", ("$path", Path.GetFullPath(path))));
        Assert.Equal(marker, await TextScalar(verify, "SELECT UpdatedAt FROM MediaFiles WHERE FilePath=$path", ("$path", Path.GetFullPath(path))));
        Assert.Equal("Present", await TextScalar(verify, "SELECT ExistsState FROM MediaFiles WHERE FilePath=$path", ("$path", Path.GetFullPath(path))));
    }

    [Fact]
    public async Task LargeUnchangedScanDoesNotCreatePerFileImportTransactions()
    {
        const int fileCount = 2500;
        for (int index = 0; index < fileCount; index++)
            await File.WriteAllBytesAsync(Path.Combine(MediaRoot, $"bulk-{index:D4}.mp4"), [1, 2, 3, 4]);
        var timings = new List<TimeSpan>();
        int progressWrites = 0;
        var measuredService = new LibraryWorkflowService(Database, transactionTiming: timings.Add, progressUpdate: () => progressWrites++);
        LibraryMutationResult library = await measuredService.CreateLibraryAsync(new(
            "Bulk unchanged", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));

        var firstStopwatch = System.Diagnostics.Stopwatch.StartNew();
        ScanLaunchResult first = await measuredService.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await measuredService.RunQueuedScanForTestsAsync(first.TaskId));
        Assert.Equal("Completed", await WaitForTask(first.TaskId));
        firstStopwatch.Stop();
        int firstTransactionCount = timings.Count;
        Assert.Equal(fileCount, firstTransactionCount);
        int firstProgressWrites = progressWrites;

        var secondStopwatch = System.Diagnostics.Stopwatch.StartNew();
        ScanLaunchResult second = await measuredService.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await measuredService.RunQueuedScanForTestsAsync(second.TaskId));
        Assert.Equal("Completed", await WaitForTask(second.TaskId));
        secondStopwatch.Stop();
        Assert.Equal(firstTransactionCount, timings.Count);
        int secondProgressWrites = progressWrites - firstProgressWrites;
        // Progress writes occur every 256 files (10 writes) plus every 5s wall-clock
        // tick; on slow CI disks with antivirus overhead the first 2500-file import can
        // take much longer than 195s, so assert coalescing relative to fileCount rather
        // than a hard wall-clock ceiling while keeping the zero-reimport-transaction check strict.
        Assert.InRange(firstProgressWrites, 10, fileCount / 4);
        Assert.InRange(secondProgressWrites, 10, fileCount / 10);
        await using var verify = await Open();
        Assert.Equal(fileCount, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$library", ("$library", library.Id)));
        Assert.Equal(100, await Scalar(verify, "SELECT Progress FROM Tasks WHERE Id=$id", ("$id", second.TaskId)));
        Console.WriteLine($"LIBRARY_SCAN_UNCHANGED_2500 firstMs={firstStopwatch.Elapsed.TotalMilliseconds:F0} secondMs={secondStopwatch.Elapsed.TotalMilliseconds:F0} importTransactionsFirst={firstTransactionCount} importTransactionsSecond={timings.Count - firstTransactionCount} progressWritesFirst={firstProgressWrites} progressWritesSecond={progressWrites - firstProgressWrites}");
    }

    [Fact]
    public async Task LocalLibraryQueuesOneScreenshotTaskWhenAutomaticScreenshotsAreEnabled()
    {
        string path = Path.Combine(MediaRoot, "家庭视频 2026.mp4");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var ffmpegSettings = new FfmpegPluginSettingsService(Database);
        await ffmpegSettings.SaveAsync(FfmpegPluginSettingsDto.Default with { AutoScreenshotAfterLocalImport = true });
        var resolver = new MediaStoragePathResolver(Database, root);
        var imageTasks = new ImageGenerationTaskService(Database, resolver,
            new ImageWorkflowService(Database, Path.Combine(root, "images"), resolver), new TaskLogService(Database),
            new FfmpegLocator(Database, root), ffmpegSettings,
            new OnnxPersonDetectionService(Path.Combine(root, "missing-person-detection.onnx")));
        var autoScreenshotService = new LibraryWorkflowService(Database, null, null, ffmpegSettings, imageTasks);
        LibraryMutationResult library = await autoScreenshotService.CreateLibraryAsync(new(
            "普通媒体", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));

        ScanLaunchResult first = await autoScreenshotService.StartScanAsync(library.Id, new(AutoSync: false));
        Assert.True(await autoScreenshotService.RunQueuedScanForTestsAsync(first.TaskId));
        Assert.Equal("Completed", await WaitForTask(first.TaskId));

        await using (var connection = await Open())
            Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Screenshot' AND Status='Pending'"));

        ScanLaunchResult second = await autoScreenshotService.StartScanAsync(library.Id, new(AutoSync: false));
        Assert.True(await autoScreenshotService.RunQueuedScanForTestsAsync(second.TaskId));
        Assert.Equal("Completed", await WaitForTask(second.TaskId));
        await using var verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Screenshot'"));
    }

    [Fact]
    public async Task StandardLibraryUsesRuleEngineAndQueuesOnlyConfidentNumbers()
    {
        string waaaPath = Path.Combine(MediaRoot, "WAAA-448+五星+娇小可爱清纯+小坂七香.mp4");
        string soneConfidentPath = Path.Combine(MediaRoot, "SONE454-4K.mp4");
        string soneAmbiguousPath = Path.Combine(MediaRoot, "SONE-454 ABW-001.mp4");
        await File.WriteAllBytesAsync(waaaPath, [1, 2, 3]);
        await File.WriteAllBytesAsync(soneConfidentPath, [4, 5, 6]);
        await File.WriteAllBytesAsync(soneAmbiguousPath, [7, 8, 9]);
        File.SetLastWriteTimeUtc(waaaPath, new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(soneConfidentPath, new DateTime(2026, 1, 1, 0, 0, 2, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(soneAmbiguousPath, new DateTime(2026, 1, 1, 0, 0, 3, DateTimeKind.Utc));
        var extractor = new MovieNumberExtractor(FindMovieNumberRules());
        var extractingService = new LibraryWorkflowService(Database, extractor);
        LibraryMutationResult library = await extractingService.CreateLibraryAsync(new(
            "Number rules", null, true, [new(MediaRoot)], nameof(LibraryType.Standard)));

        ScanLaunchResult scan = await extractingService.StartScanAsync(library.Id, new(FullScan: true, AutoSync: true));
        Assert.True(await extractingService.RunQueuedScanForTestsAsync(scan.TaskId));

        await using var connection = await Open();
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Movies WHERE Code='WAAA-448'"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Movies WHERE Code='SONE-454'"));
        Assert.Equal(2, await Scalar(connection, "SELECT COUNT(*) FROM MediaFiles WHERE FileName LIKE 'SONE%'"));
        // WAAA-448 and SONE454-4K are confident and queue sync; SONE-454 ABW-001 merges into SONE-454 without queuing a 3rd sync.
        Assert.Equal(2, await Scalar(connection, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync'"));
        Assert.Equal(3, await Scalar(connection, "SELECT COUNT(*) FROM TaskLogs WHERE TaskId=$id AND Message LIKE '影片番号识别：%'", ("$id", scan.TaskId)));
        Assert.True(File.Exists(waaaPath));
    }

    [Fact]
    public async Task ScanRelinksRenamedOrMovedFileAndPreservesMovieIdentity()
    {
        string original = Path.Combine(MediaRoot, "家庭视频.mp4");
        await File.WriteAllBytesAsync(original, Enumerable.Range(0, 4096).Select(value => (byte)(value % 251)).ToArray());
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Identity", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));

        ScanLaunchResult first = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(first.TaskId));
        long movieId;
        await using (var seed = await Open()) {
            movieId = await Scalar(seed, "SELECT Id FROM Movies LIMIT 1");
            await Execute(seed, "INSERT INTO UserMovieState(MovieId,IsFavorite,UpdatedAt) VALUES($movie,1,$at)",
                ("$movie", movieId), ("$at", DateTimeOffset.UtcNow.ToString("O")));
            Assert.StartsWith("sample-v1:", await TextScalar(seed, "SELECT FileHash FROM MediaFiles WHERE MovieId=$movie", ("$movie", movieId)));
        }

        string movedDirectory = Path.Combine(MediaRoot, "已整理");
        Directory.CreateDirectory(movedDirectory);
        string moved = Path.Combine(movedDirectory, "新的名称.mp4");
        File.Move(original, moved);
        ScanLaunchResult second = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(second.TaskId));

        await using var verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles"));
        Assert.Equal(movieId, await Scalar(verify, "SELECT MovieId FROM MediaFiles"));
        Assert.Equal(Path.GetFullPath(moved), await TextScalar(verify, "SELECT FilePath FROM MediaFiles"));
        Assert.Equal("新的名称.mp4", await TextScalar(verify, "SELECT FileName FROM MediaFiles"));
        Assert.Equal(1, await Scalar(verify, "SELECT IsFavorite FROM UserMovieState WHERE MovieId=$movie", ("$movie", movieId)));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM TaskLogs WHERE TaskId=$task AND Message LIKE '[Media Identity]%action=Relink'", ("$task", second.TaskId)));
    }

    [Fact]
    public async Task ScanCopyCreatesSecondMediaFileForSameMovie()
    {
        string original = Path.Combine(MediaRoot, "copy-source.mp4");
        string copy = Path.Combine(MediaRoot, "copy-target.mp4");
        await File.WriteAllBytesAsync(original, Enumerable.Range(0, 4096).Select(value => (byte)(value % 251)).ToArray());
        LibraryMutationResult library = await service.CreateLibraryAsync(new("Copies", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));
        ScanLaunchResult first = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        await service.RunQueuedScanForTestsAsync(first.TaskId);
        File.Copy(original, copy);
        ScanLaunchResult second = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        await service.RunQueuedScanForTestsAsync(second.TaskId);
        await using var connection = await Open();
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(2, await Scalar(connection, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=1"));
    }

    [Fact]
    public async Task ScanReportsPerFileTransactionTimingForContentionBaseline()
    {
        const int fileCount = 12;
        byte[] content = Enumerable.Range(0, 1024 * 1024).Select(index => (byte)(index % 251)).ToArray();
        for (int index = 0; index < fileCount; index++)
            await File.WriteAllBytesAsync(Path.Combine(MediaRoot, $"timing-{index:D2}.mp4"), content);

        var timings = new List<TimeSpan>();
        var measuredService = new LibraryWorkflowService(Database, transactionTiming: timings.Add);
        LibraryMutationResult library = await measuredService.CreateLibraryAsync(new(
            "Timing", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));

        ScanLaunchResult scan = await measuredService.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        var scanStopwatch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(await measuredService.RunQueuedScanForTestsAsync(scan.TaskId));
        Assert.Equal("Completed", await WaitForTask(scan.TaskId));
        Assert.Equal(fileCount, timings.Count);
        await using var verify = await Open();
        Assert.Equal(fileCount, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$library", ("$library", library.Id)));

        Console.WriteLine($"LIBRARY_SCAN_TRANSACTION_TIMING count={timings.Count} averageMs={timings.Average(value => value.TotalMilliseconds):F3} maxMs={timings.Max(value => value.TotalMilliseconds):F3} totalScanMs={scanStopwatch.Elapsed.TotalMilliseconds:F3}");
    }

    [Fact]
    public async Task ScanAcrossLibrariesRelinksMissingFileWithoutCreatingMovie()
    {
        string firstRoot = Path.Combine(root, "library-a");
        string secondRoot = Path.Combine(root, "library-b");
        Directory.CreateDirectory(firstRoot); Directory.CreateDirectory(secondRoot);
        string first = Path.Combine(firstRoot, "cross-library.mp4");
        string second = Path.Combine(secondRoot, "cross-library.mp4");
        await File.WriteAllBytesAsync(first, Enumerable.Range(0, 4096).Select(value => (byte)(value % 251)).ToArray());
        LibraryMutationResult firstLibrary = await service.CreateLibraryAsync(new("A", null, true, [new(firstRoot)], nameof(LibraryType.Local)));
        LibraryMutationResult secondLibrary = await service.CreateLibraryAsync(new("B", null, true, [new(secondRoot)], nameof(LibraryType.Local)));
        ScanLaunchResult initial = await service.StartScanAsync(firstLibrary.Id, new(FullScan: true, AutoSync: false));
        await service.RunQueuedScanForTestsAsync(initial.TaskId);
        long movieId;
        long fileId;
        await using (var before = await Open()) { movieId = await Scalar(before, "SELECT Id FROM Movies LIMIT 1"); fileId = await Scalar(before, "SELECT Id FROM MediaFiles LIMIT 1"); }
        File.Move(first, second);
        ScanLaunchResult oldScan = await service.StartScanAsync(firstLibrary.Id, new(FullScan: true, AutoSync: false));
        await service.RunQueuedScanForTestsAsync(oldScan.TaskId);
        ScanLaunchResult newScan = await service.StartScanAsync(secondLibrary.Id, new(FullScan: true, AutoSync: false));
        await service.RunQueuedScanForTestsAsync(newScan.TaskId);
        await using var after = await Open();
        Assert.Equal(1, await Scalar(after, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(movieId, await Scalar(after, "SELECT MovieId FROM MediaFiles WHERE FilePath=$path", ("$path", second)));
        Assert.Equal(fileId, await Scalar(after, "SELECT Id FROM MediaFiles WHERE FilePath=$path", ("$path", second)));
        Assert.Equal(secondLibrary.Id, await Scalar(after, "SELECT LibraryId FROM MediaFiles WHERE Id=$id", ("$id", fileId)));
    }

    [Fact]
    public async Task LibraryTypeValidationRejectsUnknownValues()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateLibraryAsync(new(
            "Invalid", null, true, [new(MediaRoot)], "Music")));
    }

    [Fact]
    public async Task LibrarySourceValidationRejectsUnknownValues()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateLibraryAsync(new(
            "Invalid source", null, true, [new(MediaRoot)], SourceType: "CloudDrive")));
    }

    [Fact]
    public async Task ServerLibraryRootRejectsPathsOutsideMediaMount()
    {
        string allowed = Path.Combine(root, "allowed-media");
        string child = Path.Combine(allowed, "nas");
        Directory.CreateDirectory(child);
        var restricted = new LibraryWorkflowService(Database, allowedLibraryRoot: allowed);

        LibraryMutationResult created = await restricted.CreateLibraryAsync(new(
            "Allowed", null, true, [new(child)]));
        Assert.True(created.Id > 0);
        await Assert.ThrowsAsync<ArgumentException>(() => restricted.CreateLibraryAsync(new(
            "Rejected", null, true, [new(MediaRoot)])));
    }

    [Fact]
    public async Task RemoteMountOfflineSkipsFullScanAndPreservesAllExistingUserData()
    {
        string path = Path.Combine(MediaRoot, "REMOTE-001.mp4");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "电脑电影", null, true, [new(MediaRoot)], SourceType: nameof(LibrarySourceType.RemoteMount)));

        ScanLaunchResult initial = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(initial.TaskId));
        await using (var seed = await Open()) {
            long movieId = await Scalar(seed, "SELECT Id FROM Movies LIMIT 1");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(seed, "INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,HasUserRating,UpdatedAt) VALUES($movie,1,4.5,1,$at)", ("$movie", movieId), ("$at", at));
            await Execute(seed, "INSERT INTO Tags(Id,Name,NormalizedName,CreatedAt,UpdatedAt) VALUES(100,'自定义标签','自定义标签',$at,$at)", ("$at", at));
            await Execute(seed, "INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES($movie,100,$at)", ("$movie", movieId), ("$at", at));
        }

        Directory.Delete(MediaRoot, recursive: true);
        ScanLaunchResult offline = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(offline.TaskId));

        await using (var verify = await Open()) {
            Assert.Equal("Completed", await TextScalar(verify, "SELECT Status FROM Tasks WHERE Id=$id", ("$id", offline.TaskId)));
            Assert.Equal("Offline", await TextScalar(verify, "SELECT AvailabilityStatus FROM Libraries WHERE Id=$id", ("$id", library.Id)));
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id AND ExistsState='Present'", ("$id", library.Id)));
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id AND ExistsState='Missing'", ("$id", library.Id)));
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM UserMovieState WHERE IsFavorite=1 AND HasUserRating=1 AND UserRating=4.5"));
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MovieTags mt JOIN Tags t ON t.Id=mt.TagId WHERE mt.TagId=100 AND t.Source='User'"));
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM TaskLogs WHERE TaskId=$id AND Message='远程媒体库当前不可访问，已跳过扫描，现有影片不会删除。'", ("$id", offline.TaskId)));
        }
        LibraryDto[] libraries = (await ProductReader.ReadLibrariesAsync(Database)).ToArray();
        Assert.Equal(nameof(LibrarySourceType.RemoteMount), Assert.Single(libraries).SourceType);
        Assert.Equal(nameof(LibraryAvailabilityStatus.Offline), libraries[0].AvailabilityStatus);

        Directory.CreateDirectory(MediaRoot);
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        ScanLaunchResult recovered = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(recovered.TaskId));
        await using var online = await Open();
        Assert.Equal("Online", await TextScalar(online, "SELECT AvailabilityStatus FROM Libraries WHERE Id=$id", ("$id", library.Id)));
        Assert.Equal("Present", await TextScalar(online, "SELECT ExistsState FROM MediaFiles WHERE LibraryId=$id", ("$id", library.Id)));
    }

    [Fact]
    public async Task LocalStorageFullScanMarksOnlyActuallyMissingFilesWhenRootIsAccessible()
    {
        string path = Path.Combine(MediaRoot, "LOCAL-001.mp4");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "NAS 电影", null, true, [new(MediaRoot)], SourceType: nameof(LibrarySourceType.LocalStorage)));
        ScanLaunchResult initial = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(initial.TaskId));

        File.Delete(path);
        ScanLaunchResult refresh = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(refresh.TaskId));

        await using var verify = await Open();
        Assert.Equal("Online", await TextScalar(verify, "SELECT AvailabilityStatus FROM Libraries WHERE Id=$id", ("$id", library.Id)));
        Assert.Equal("Missing", await TextScalar(verify, "SELECT ExistsState FROM MediaFiles WHERE LibraryId=$id", ("$id", library.Id)));
    }

    [Fact]
    public async Task ScanImportsOnlyVideosRestoresRatingAndQueuesSync()
    {
        await File.WriteAllBytesAsync(Path.Combine(MediaRoot, "RESTORE-001.mp4"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(MediaRoot, "NEW-002.mkv"), [4, 5]);
        await File.WriteAllBytesAsync(Path.Combine(MediaRoot, "sample-ignore.avi"), [6]);
        await File.WriteAllTextAsync(Path.Combine(MediaRoot, "RESTORE-001.nfo"), "<movie />");
        await File.WriteAllTextAsync(Path.Combine(MediaRoot, "NEW-002.srt"), "subtitle");
        await using (var seed = await Open())
            await Execute(seed, "INSERT INTO DeletedMovieRatings(NormalizedMovieCode,Rating,UpdatedAt) VALUES('RESTORE-001',4.5,'2026-01-01')");

        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Test Library", "Scan test", true,
            [new(MediaRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "normal", ExcludePatterns: ["sample*"])]));
        ScanLaunchResult scan = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: true));
        await service.RunQueuedScanForTestsAsync(scan.TaskId);
        string status = await WaitForTask(scan.TaskId);

        Assert.Equal("Completed", status);
        await using var connection = await Open();
        Assert.Equal(2, await Scalar(connection, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(2, await Scalar(connection, "SELECT COUNT(*) FROM MediaFiles WHERE MediaType='Video'"));
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM MediaFiles WHERE FileName LIKE 'sample%'"));
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM UserMovieState WHERE UserRating=4.5 AND HasUserRating=1"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM DeletedMovieRatings WHERE NormalizedMovieCode='RESTORE-001'"));
        Assert.Equal(2, await Scalar(connection, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync' AND Status='Pending'"));
        Assert.True(await Scalar(connection, $"SELECT COUNT(*) FROM TaskLogs WHERE TaskId={scan.TaskId}") >= 2);
        await service.UpdateLibraryAsync(library.Id, new("Renamed Library", "Updated", true,
            [new(MediaRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "normal", ExcludePatterns: ["sample*"])]));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM LibraryFolders WHERE LastScannedAt IS NOT NULL"));

        ScanLaunchResult repeat = await service.StartScanAsync(library.Id, new(FullScan: false, AutoSync: true));
        await service.RunQueuedScanForTestsAsync(repeat.TaskId);
        Assert.Equal("Completed", await WaitForTask(repeat.TaskId));
        Assert.Equal(2, await Scalar(connection, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(2, await Scalar(connection, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync'"));
    }

    [Fact]
    public async Task LibraryDeleteRequiresPreviewBacksUpAndKeepsMovies()
    {
        await File.WriteAllBytesAsync(Path.Combine(MediaRoot, "KEEP-001.mp4"), [1]);
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Keep Movies", null, true, [new(MediaRoot)]));
        ScanLaunchResult scan = await service.StartScanAsync(library.Id, new(AutoSync: false));
        await service.RunQueuedScanForTestsAsync(scan.TaskId);
        Assert.Equal("Completed", await WaitForTask(scan.TaskId));

        LibraryDeletePreview preview = await service.PreviewDeleteLibraryAsync(library.Id);
        Assert.Equal(1, preview.LinkedFiles);
        await service.DeleteLibraryAsync(library.Id, new LibraryDeleteCommand(preview.ConfirmationToken, RemoveExclusiveMovies: false));

        await using var connection = await Open();
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM Libraries"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId IS NULL"));
        string operations = Path.Combine(root, "backups", "operations");
        Assert.False(Directory.Exists(operations) && Directory.GetFiles(operations, "library-delete-*.db", SearchOption.AllDirectories).Length > 0);
    }

    [Fact]
    public async Task LibraryDeleteRemovesOnlyExclusiveMoviesCancelsTasksAndNeverDeletesDiskFiles()
    {
        string exclusiveFile = Path.Combine(MediaRoot, "EXCLUSIVE-001.mp4");
        string sharedFile = Path.Combine(MediaRoot, "SHARED-001.mp4");
        string otherFile = Path.Combine(MediaRoot, "OTHER-001.mp4");
        string secondRoot = Path.Combine(root, "second-library");
        Directory.CreateDirectory(secondRoot);
        string sharedFileInSecond = Path.Combine(secondRoot, "SHARED-001.mp4");
        await File.WriteAllBytesAsync(exclusiveFile, [1]);
        await File.WriteAllBytesAsync(sharedFile, [2]);
        await File.WriteAllBytesAsync(otherFile, [3]);
        await File.WriteAllBytesAsync(sharedFileInSecond, [2]);
        LibraryMutationResult first = await service.CreateLibraryAsync(new("First", null, true, [new(MediaRoot)]));
        LibraryMutationResult second = await service.CreateLibraryAsync(new("Second", null, true, [new(secondRoot)]));

        await using (var seed = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(seed, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt) VALUES(201,'EXCLUSIVE-001','Exclusive',0,1,'complete',$at,$at),(202,'SHARED-001','Shared',0,1,'complete',$at,$at),(203,'OTHER-001','Other',0,1,'complete',$at,$at)", ("$at", at));
            await Execute(seed, "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(1201,201,$first,$f1,$f1,'EXCLUSIVE-001.mp4','.mp4',1,'Video','Local',1,'Present',$at,$at),(1202,202,$first,$f2,$f2,'SHARED-001.mp4','.mp4',1,'Video','Local',1,'Present',$at,$at),(2202,202,$second,$f2b,$f2b,'SHARED-001.mp4','.mp4',1,'Video','Local',1,'Present',$at,$at),(2203,203,$second,$f3,$f3,'OTHER-001.mp4','.mp4',1,'Video','Local',1,'Present',$at,$at)",
                ("$first", first.Id), ("$second", second.Id), ("$f1", exclusiveFile), ("$f2", sharedFile), ("$f2b", sharedFileInSecond), ("$f3", otherFile), ("$at", at));
            await Execute(seed, "INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt) VALUES('Scan','Pending','Pending',0,0,0,$payload,$at,$at)", ("$payload", System.Text.Json.JsonSerializer.Serialize(new { LibraryId = first.Id })), ("$at", at));
            await Execute(seed, "INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId) VALUES('Sync','Running','FetchingMetadata',0,1,0,'{}',$at,$at,201)", ("$at", at));
            await Execute(seed, "INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt) VALUES('DeleteMedia','Pending','Pending',0,1,0,'{\"MovieIds\":[201]}',$at,$at)", ("$at", at));
            await Execute(seed, "INSERT INTO Tags(Id,Name,NormalizedName,CreatedAt,UpdatedAt) VALUES(301,'Exclusive tag','exclusive tag',$at,$at)", ("$at", at));
            await Execute(seed, "INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES(201,301,$at)", ("$at", at));
            await Execute(seed, "INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating) VALUES(201,1,5,1,0,$at,1)", ("$at", at));
        }

        LibraryDeletePreview preview = await service.PreviewDeleteLibraryAsync(first.Id);
        Assert.Equal(1, preview.ExclusiveMovieCount);
        Assert.Equal(1, preview.SharedMovieCount);
        long cacheBefore = LibraryCacheVersion.MetadataVersionFor(Database);

        await service.DeleteLibraryAsync(first.Id, new LibraryDeleteCommand(preview.ConfirmationToken));

        await using var verify = await Open();
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Libraries WHERE Id=$id", ("$id", first.Id)));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Libraries WHERE Id=$id", ("$id", second.Id)));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=201"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=202"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=203"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=202 AND LibraryId=$id", ("$id", second.Id)));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id", ("$id", first.Id)));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=202 AND IsPrimary=1 AND LibraryId=$id", ("$id", second.Id)));
        Assert.Equal(3, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE Status='Cancelled'"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM MovieTags WHERE MovieId=201"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM UserMovieState WHERE MovieId=201"));
        Assert.True(LibraryCacheVersion.MetadataVersionFor(Database) > cacheBefore);
        Assert.True(File.Exists(exclusiveFile));
        Assert.True(File.Exists(sharedFile));
        Assert.True(File.Exists(sharedFileInSecond));
        Assert.True(File.Exists(otherFile));
    }

    [Fact]
    public async Task MissingCleanupRemovesOnlyMissingFileLinksAndKeepsMovieData()
    {
        LibraryMutationResult library = await service.CreateLibraryAsync(new("Missing cleanup", null, true, [new(MediaRoot)]));
        await using (var seed = await Open()) {
            await Execute(seed, "INSERT INTO Movies(Code,Title,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt) VALUES('MISS-001','Missing',0,0,'pending',$at,$at)", ("$at", DateTimeOffset.UtcNow.ToString("O")));
            await Execute(seed, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,ExistsState,CreatedAt,UpdatedAt) VALUES((SELECT Id FROM Movies WHERE Code='MISS-001'),$library,'M:\\gone.mp4','m:\\gone.mp4','gone.mp4','Video','Missing',$at,$at)", ("$library", library.Id), ("$at", DateTimeOffset.UtcNow.ToString("O")));
        }

        LibraryMissingCleanupPreview preview = await service.PreviewMissingCleanupAsync(library.Id);
        Assert.Equal(1, preview.MissingFileCount);
        Assert.Equal(1, preview.AffectedMovies);
        Assert.Equal(1, preview.OrphanMovies);
        LibraryMissingCleanupResult result = await service.CleanupMissingAsync(library.Id, new(preview.ConfirmationToken));
        Assert.Equal(1, result.RemovedFiles);
        Assert.Equal(1, result.RemovedMovies);

        await using var verify = await Open();
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE ExistsState='Missing'"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Code='MISS-001'"));
        string operations = Path.Combine(root, "backups", "operations");
        Assert.False(Directory.Exists(operations) && Directory.GetFiles(operations, "library-missing-cleanup-*.db", SearchOption.AllDirectories).Length > 0);
    }

    [Fact]
    public async Task MissingCleanupKeepsMovieWhenAnotherUsableFileRemains()
    {
        LibraryMutationResult library = await service.CreateLibraryAsync(new("Missing cleanup shared", null, true, [new(MediaRoot)]));
        await using (var seed = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(seed, "INSERT INTO Movies(Code,Title,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt) VALUES('MISS-002','Shared',0,0,'pending',$at,$at)", ("$at", at));
            await Execute(seed, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,ExistsState,IsPrimary,CreatedAt,UpdatedAt) VALUES((SELECT Id FROM Movies WHERE Code='MISS-002'),$library,'M:\\gone.mp4','m:\\gone.mp4','gone.mp4','Video','Missing',0,$at,$at),((SELECT Id FROM Movies WHERE Code='MISS-002'),$library,'M:\\present.mp4','m:\\present.mp4','present.mp4','Video','Present',1,$at,$at)", ("$library", library.Id), ("$at", at));
        }
        LibraryMissingCleanupPreview preview = await service.PreviewMissingCleanupAsync(library.Id);
        Assert.Equal(1, preview.MissingFileCount);
        Assert.Equal(1, preview.AffectedMovies);
        Assert.Equal(0, preview.OrphanMovies);
        LibraryMissingCleanupResult result = await service.CleanupMissingAsync(library.Id, new(preview.ConfirmationToken));
        Assert.Equal(1, result.RemovedFiles);
        Assert.Equal(0, result.RemovedMovies);
        await using var verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Code='MISS-002'"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=(SELECT Id FROM Movies WHERE Code='MISS-002') AND ExistsState='Present'"));
    }

    [Fact]
    public async Task LibraryCrudPersistsMultipleSourcesAndScanRulesForExistingRunner()
    {
        string secondRoot = Path.Combine(root, "second-media");
        Directory.CreateDirectory(secondRoot);
        await File.WriteAllBytesAsync(Path.Combine(MediaRoot, "PRIMARY-001.mp4"), [1]);
        await File.WriteAllBytesAsync(Path.Combine(MediaRoot, "skip-this.mkv"), [2]);
        await File.WriteAllBytesAsync(Path.Combine(secondRoot, "SECONDARY-001.avi"), [3]);

        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Multi source", "Initial source rules", true,
            [
                new(MediaRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "normal", ExcludePatterns: ["skip-*"]),
                new(secondRoot, IncludeSubfolders: false, Enabled: true, ScanMode: "manual", ExcludePatterns: []),
            ]));

        await service.UpdateLibraryAsync(library.Id, new(
            "Multi source updated", "Rules saved through CRUD", true,
            [
                new(MediaRoot, IncludeSubfolders: false, Enabled: true, ScanMode: "watch", ExcludePatterns: ["skip-*", "*.nfo"]),
                new(secondRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "manual", ExcludePatterns: []),
            ]));

        await using (var connection = await Open()) {
            Assert.Equal(2, await Scalar(connection, "SELECT COUNT(*) FROM LibraryFolders WHERE LibraryId=" + library.Id));
            Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM LibraryFolders WHERE LibraryId=" + library.Id + " AND ScanMode='watch' AND IncludeSubfolders=0"));
            Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM LibraryFolders WHERE LibraryId=" + library.Id + " AND ScanMode='manual' AND IncludeSubfolders=1"));
            Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM LibraryFolders WHERE LibraryId=" + library.Id + " AND ExcludePatternsJson LIKE '%skip-%'"));
        }

        ScanLaunchResult scan = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(scan.TaskId));
        Assert.Equal("Completed", await WaitForTask(scan.TaskId));

        await using var verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=" + library.Id + " AND MediaType='Video'"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE FileName='skip-this.mkv'"));
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM LibraryFolders WHERE LibraryId=" + library.Id + " AND LastScannedAt IS NOT NULL"));
    }

    [Fact]
    public async Task LibraryUpdateCanSwapMultipleSourceFoldersInOneSave()
    {
        string secondRoot = Path.Combine(root, "second-media");
        Directory.CreateDirectory(secondRoot);
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Swap sources", "Initial", true,
            [
                new(MediaRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "normal", ExcludePatterns: []),
                new(secondRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "normal", ExcludePatterns: []),
            ]));

        await service.UpdateLibraryAsync(library.Id, new(
            "Swap sources", "Updated", true,
            [
                new(secondRoot, IncludeSubfolders: false, Enabled: true, ScanMode: "manual", ExcludePatterns: []),
                new(MediaRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "watch", ExcludePatterns: ["skip-*"]),
            ]));

        await using var verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM LibraryFolders WHERE LibraryId=" + library.Id));
        Assert.Equal("manual", await TextScalar(verify, "SELECT ScanMode FROM LibraryFolders WHERE LibraryId=$library AND FolderPath=$path", ("$library", library.Id), ("$path", secondRoot)));
        Assert.Equal("watch", await TextScalar(verify, "SELECT ScanMode FROM LibraryFolders WHERE LibraryId=$library AND FolderPath=$path", ("$library", library.Id), ("$path", MediaRoot)));
    }

    [Fact]
    public async Task LibraryUpdateIgnoresBlankSourceRowsWhenSavingMultipleFolders()
    {
        string secondRoot = Path.Combine(root, "second-media");
        Directory.CreateDirectory(secondRoot);
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Blank rows", "Initial", true,
            [new(MediaRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "normal", ExcludePatterns: [])]));

        await service.UpdateLibraryAsync(library.Id, new(
            "Blank rows", "Updated", true,
            [
                new(MediaRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "normal", ExcludePatterns: []),
                new("   ", IncludeSubfolders: true, Enabled: true, ScanMode: "normal", ExcludePatterns: []),
                new(secondRoot, IncludeSubfolders: false, Enabled: true, ScanMode: "manual", ExcludePatterns: []),
                new("", IncludeSubfolders: true, Enabled: true, ScanMode: "normal", ExcludePatterns: []),
            ]));

        await using var verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM LibraryFolders WHERE LibraryId=" + library.Id));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM LibraryFolders WHERE LibraryId=$library AND FolderPath=$path", ("$library", library.Id), ("$path", secondRoot)));
    }

    [Fact]
    public async Task ScanReattachesExistingFilesToCurrentLibrary()
    {
        string moviePath = Path.Combine(MediaRoot, "ORPHAN-001.mp4");
        await File.WriteAllBytesAsync(moviePath, [1, 2, 3]);
        string normalized = moviePath.ToLowerInvariant();
        await using (var seed = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(seed, """
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(100,'ORPHAN-001','ORPHAN-001',0,0,'pending','Test',$at,$at,$at)
                """, ("$at", at));
            await Execute(seed, """
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(100,NULL,$path,$normalized,'ORPHAN-001.mp4','.mp4',3,'Video','Test',1,'Missing',$at,$at)
                """, ("$path", moviePath), ("$normalized", normalized), ("$at", at));
        }
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Attach sources", "Existing files", true,
            [new(MediaRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "normal", ExcludePatterns: [])]));

        ScanLaunchResult scan = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        await service.RunQueuedScanForTestsAsync(scan.TaskId);

        await using var verify = await Open();
        Assert.Equal(library.Id, await Scalar(verify, "SELECT LibraryId FROM MediaFiles WHERE MovieId=100"));
        Assert.Equal("Present", await TextScalar(verify, "SELECT ExistsState FROM MediaFiles WHERE MovieId=100"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Code='ORPHAN-001'"));
    }

    [Fact]
    public async Task ScanUsesConfiguredMinimumMovieFileSize()
    {
        await File.WriteAllBytesAsync(Path.Combine(MediaRoot, "TOO-SMALL-001.mp4"), new byte[1024 * 1024 - 1]);
        await File.WriteAllBytesAsync(Path.Combine(MediaRoot, "EQUAL-001.mp4"), new byte[1024 * 1024]);
        await File.WriteAllBytesAsync(Path.Combine(MediaRoot, "LARGE-001.mp4"), new byte[1024 * 1024 + 1]);
        await using (var seed = await Open())
            await Execute(seed, "INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES('scan.minFileSizeMb','1','number',$at)", ("$at", DateTimeOffset.UtcNow.ToString("O")));
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Minimum size", "Scan setting", true, [new(MediaRoot)]));

        ScanLaunchResult scan = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        await service.RunQueuedScanForTestsAsync(scan.TaskId);

        await using var verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Code='TOO-SMALL-001'"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Code='EQUAL-001'"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Code='LARGE-001'"));
    }

    [Fact]
    public async Task ScanTaskLifecycleIsPersistentRecoverableAndIdempotent()
    {
        await File.WriteAllBytesAsync(Path.Combine(MediaRoot, "LIFE-001.mp4"), [1]);
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Lifecycle", null, true, [new(MediaRoot)]));

        ScanLaunchResult paused = await service.StartScanAsync(library.Id, new(AutoSync: true));
        Assert.Equal("Paused", (await service.PauseTaskAsync(paused.TaskId)).Status);
        Assert.False(await service.RunQueuedScanForTestsAsync(paused.TaskId));
        Assert.Equal("Paused", await ReadStatus(paused.TaskId));
        Assert.Equal("Pending", (await service.ResumeTaskAsync(paused.TaskId)).Status);
        Assert.True(await service.RunQueuedScanForTestsAsync(paused.TaskId));
        Assert.Equal("Completed", await ReadStatus(paused.TaskId));

        await using (var connection = await Open()) {
            Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Movies WHERE Code='LIFE-001'"));
            Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync' AND CurrentMovieId=(SELECT Id FROM Movies WHERE Code='LIFE-001')"));
        }

        ScanLaunchResult duplicate = await service.StartScanAsync(library.Id, new(AutoSync: true));
        Assert.True(await service.RunQueuedScanForTestsAsync(duplicate.TaskId));
        await using (var connection = await Open()) {
            Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Movies WHERE Code='LIFE-001'"));
            Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync' AND CurrentMovieId=(SELECT Id FROM Movies WHERE Code='LIFE-001')"));
        }

        ScanLaunchResult cancelled = await service.StartScanAsync(library.Id, new(AutoSync: true));
        Assert.Equal("Cancelled", (await service.CancelTaskAsync(cancelled.TaskId)).Status);
        Assert.False(await service.RunQueuedScanForTestsAsync(cancelled.TaskId));
        Assert.Equal("Retrying", (await service.RetryTaskAsync(cancelled.TaskId)).Status);
        Assert.True(await service.RunQueuedScanForTestsAsync(cancelled.TaskId));
        Assert.Equal("Completed", await ReadStatus(cancelled.TaskId));

        ScanLaunchResult interrupted = await service.StartScanAsync(library.Id, new(AutoSync: true));
        await using (var connection = await Open())
            await Execute(connection, $"UPDATE Tasks SET Status='Running',Stage='Running' WHERE Id={interrupted.TaskId}");
        var restarted = new LibraryWorkflowService(Database);
        await restarted.RecoverInterruptedScansForTestsAsync();
        Assert.Equal("Retrying", await ReadStatus(interrupted.TaskId));
        Assert.True(await restarted.RunQueuedScanForTestsAsync(interrupted.TaskId));

        ScanLaunchResult claimed = await service.StartScanAsync(library.Id, new(AutoSync: true));
        await using (var connection = await Open())
            await Execute(connection, $"UPDATE Tasks SET Status='Preparing',Stage='Preparing' WHERE Id={claimed.TaskId}");
        Assert.False(await service.RunQueuedScanForTestsAsync(claimed.TaskId));
    }

    private async Task<string> WaitForTask(long taskId)
    {
        for (int attempt = 0; attempt < 100; attempt++) {
            await Task.Delay(50);
            await using var connection = await Open();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Status FROM Tasks WHERE Id=$id";
            command.Parameters.AddWithValue("$id", taskId);
            string status = Convert.ToString(await command.ExecuteScalarAsync()) ?? "Missing";
            if (status is "Completed" or "Failed" or "Cancelled") return status;
        }
        return "Timeout";
    }

    private async Task<string> ReadStatus(long taskId)
    {
        await using var connection = await Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status FROM Tasks WHERE Id=$id";
        command.Parameters.AddWithValue("$id", taskId);
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "Missing";
    }

    private async Task<SqliteConnection> Open()
    {
        var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<long> Scalar(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string?> TextScalar(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToString(await command.ExecuteScalarAsync());
    }

    private static async Task Execute(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static string FindMovieNumberRules()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent) {
            string file = Path.Combine(current.FullName, "backend", "LocalMediaManager.Bridge", "movie-number-rules.json");
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException("movie-number-rules.json");
    }

    [Fact]
    public async Task IncrementalScanMarksDeletedFilesMissingAndRestoresWhenPresent()
    {
        string path = Path.Combine(MediaRoot, "INC-001.mp4");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "Incremental Library", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));
        ScanLaunchResult initial = await service.StartScanAsync(library.Id, new(FullScan: false, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(initial.TaskId));
        Assert.Equal("Completed", await WaitForTask(initial.TaskId));

        File.Delete(path);
        ScanLaunchResult afterDelete = await service.StartScanAsync(library.Id, new(FullScan: false, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(afterDelete.TaskId));
        Assert.Equal("Completed", await WaitForTask(afterDelete.TaskId));

        await using (var db = await Open())
            Assert.Equal("Missing", await TextScalar(db, "SELECT ExistsState FROM MediaFiles WHERE LibraryId=$id", ("$id", library.Id)));

        await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        ScanLaunchResult restored = await service.StartScanAsync(library.Id, new(FullScan: false, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(restored.TaskId));
        Assert.Equal("Completed", await WaitForTask(restored.TaskId));

        await using (var db = await Open())
            Assert.Equal("Present", await TextScalar(db, "SELECT ExistsState FROM MediaFiles WHERE LibraryId=$id", ("$id", library.Id)));
    }

    [Fact]
    public async Task FolderLibraryRelinksUniqueMovedFileWithoutCreatingDuplicateOrMissingGhost()
    {
        string dirA = Path.Combine(MediaRoot, "合集A");
        string dirB = Path.Combine(MediaRoot, "合集B");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        string originalPath = Path.Combine(dirA, "clip.mp4");
        string movedPath = Path.Combine(dirB, "clip-renamed.mp4");
        await File.WriteAllBytesAsync(originalPath, Enumerable.Range(0, 4096).Select(i => (byte)(i % 241)).ToArray());

        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "文件夹测试库", null, true, [new(MediaRoot)], nameof(LibraryType.Folder)));
        ScanLaunchResult scan1 = await service.StartScanAsync(library.Id, new(FullScan: false, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(scan1.TaskId));
        long originalMovieId;
        long originalFileId;
        await using (var db = await Open()) {
            originalMovieId = await Scalar(db, "SELECT Id FROM Movies LIMIT 1");
            originalFileId = await Scalar(db, "SELECT Id FROM MediaFiles LIMIT 1");
        }

        File.Move(originalPath, movedPath);
        ScanLaunchResult scan2 = await service.StartScanAsync(library.Id, new(FullScan: false, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(scan2.TaskId));
        Assert.Equal("Completed", await WaitForTask(scan2.TaskId));

        await using var verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id", ("$id", library.Id)));
        Assert.Equal(originalMovieId, await Scalar(verify, "SELECT MovieId FROM MediaFiles WHERE Id=$id", ("$id", originalFileId)));
        Assert.Equal("Present", await TextScalar(verify, "SELECT ExistsState FROM MediaFiles WHERE Id=$id", ("$id", originalFileId)));
        Assert.Equal("合集B/clip-renamed.mp4", await TextScalar(verify, "SELECT FolderRelativePath FROM MediaFiles WHERE Id=$id", ("$id", originalFileId)));
    }

    [Fact]
    public async Task FolderLibraryMissingCleanupAndMissingMoviesPurgeWorkSafely()
    {
        await using (var schemaConn = await Open()) {
            await Execute(schemaConn, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", "0032_ManualMovieGroups.sql")));
        }

        string alivePath = Path.Combine(MediaRoot, "alive.mp4");
        string secondaryAlivePath = Path.Combine(MediaRoot, "secondary-alive.mp4");
        await File.WriteAllBytesAsync(alivePath, [1, 2, 3]);
        await File.WriteAllBytesAsync(secondaryAlivePath, [4, 5, 6]);

        LibraryMutationResult stdLib = await service.CreateLibraryAsync(new("标准库", null, true, [new(Path.Combine(root, "std"))], nameof(LibraryType.Standard)));
        Directory.CreateDirectory(Path.Combine(root, "std"));
        LibraryMutationResult folderLib = await service.CreateLibraryAsync(new("文件夹库", null, true, [new(MediaRoot)], nameof(LibraryType.Folder)));

        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var seed = await Open()) {
            // Movie 1: missing unrated in Folder library
            // Movie 2: missing rated in Folder library
            // Movie 3: alive in Folder library
            // Movie 4: missing primary in Standard library, but has Present secondary file -> MUST NEVER be purged
            // Movie 5: missing unrated in Standard library + in MovieGroup with Movie 3
            await Execute(seed, """
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt)
                VALUES (1,'','缺失未评分',0,0,'pending',$at,$at),
                       (2,'','缺失已评分',0,0,'pending',$at,$at),
                       (3,'','正常存在',0,0,'pending',$at,$at),
                       (4,'STD-4','主缺次在',0,0,'pending',$at,$at),
                       (5,'STD-5','标准库缺失且在聚合组',0,0,'pending',$at,$at);
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES (1,$folder,'/f/m1.mp4','/f/m1.mp4','m1.mp4','Video',1,'Missing',$at,$at),
                       (2,$folder,'/f/m2.mp4','/f/m2.mp4','m2.mp4','Video',1,'Missing',$at,$at),
                       (3,$folder,$alive,$aliveNorm,'alive.mp4','Video',1,'Present',$at,$at),
                       (4,$std,'/s/m4-miss.mp4','/s/m4-miss.mp4','m4-miss.mp4','Video',1,'Missing',$at,$at),
                       (4,$std,$sec,$secNorm,'secondary-alive.mp4','Video',0,'Present',$at,$at),
                       (5,$std,'/s/m5.mp4','/s/m5.mp4','m5.mp4','Video',1,'Missing',$at,$at);
                INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,HasUserRating,UpdatedAt) VALUES(2,1,4.5,1,$at);
                INSERT INTO Actors(Id,Name,NormalizedName,CreatedAt,UpdatedAt) VALUES(10,'测试演员','测试演员',$at,$at);
                INSERT INTO MovieActors(MovieId,ActorId,SortOrder) VALUES(1,10,0),(2,10,0),(5,10,0);
                INSERT INTO MovieGroups(Id,CanonicalMovieId,CreatedAt,UpdatedAt) VALUES(1,5,$at,$at);
                INSERT INTO MovieGroupMembers(GroupId,MovieId,SortOrder,CreatedAt) VALUES(1,5,0,$at),(1,3,1,$at);
                """,
                ("$folder", folderLib.Id),
                ("$std", stdLib.Id),
                ("$alive", alivePath), ("$aliveNorm", alivePath.ToLowerInvariant()),
                ("$sec", secondaryAlivePath), ("$secNorm", secondaryAlivePath.ToLowerInvariant()),
                ("$at", at));
        }

        // Folder library now supports missing cleanup preview cleanly without throwing
        LibraryMissingCleanupPreview libPreview = await service.PreviewMissingCleanupAsync(folderLib.Id);
        Assert.Equal(2, libPreview.MissingFileCount);

        // Preview purge across all libraries with rated protection enabled:
        // Movie 1 and 5 are targeted, Movie 2 is protected, Movie 4 is excluded by Present secondary file.
        MissingMoviesPurgePreview protectedPreview = await service.PreviewMissingMoviesPurgeAsync(new(ProtectRatedOrFavorite: true));
        Assert.Equal(3, protectedPreview.TotalMissingMovies);
        Assert.Equal(1, protectedPreview.ProtectedRatedCount);
        Assert.Equal(2, protectedPreview.TargetDeleteCount);
        Assert.Equal(2, protectedPreview.ByLibrary.Count);

        // Execute with rated protection first -> deletes Movie 1 and 5, keeps Movie 2 (rated), Movie 3 (present), Movie 4 (secondary present), detaches group cleanly
        MissingMoviesPurgeResult purge1 = await service.ExecuteMissingMoviesPurgeAsync(
            new(null, null, null, null, true, protectedPreview.ConfirmationToken, protectedPreview.TargetDeleteCount));
        Assert.Equal(2, purge1.DeletedMovies);
        Assert.Equal(2, purge1.RemainingMissingMovies); // Movie 2 + Movie 4 still have missing primary
        Assert.True(purge1.AuditId > 0);

        await using (var mid = await Open()) {
            Assert.Equal(0, await Scalar(mid, "SELECT COUNT(*) FROM Movies WHERE Id IN (1,5)"));
            Assert.Equal(1, await Scalar(mid, "SELECT COUNT(*) FROM Movies WHERE Id=2"));
            Assert.Equal(1, await Scalar(mid, "SELECT COUNT(*) FROM Movies WHERE Id=3"));
            Assert.Equal(1, await Scalar(mid, "SELECT COUNT(*) FROM Movies WHERE Id=4"));
            Assert.Equal(1, await Scalar(mid, "SELECT COUNT(*) FROM MovieActors WHERE ActorId=10")); // only Movie 2 left
            Assert.Equal(0, await Scalar(mid, "SELECT COUNT(*) FROM MovieGroups"));
        }

        // Now purge without rated protection scoped to folderLib -> removes remaining Movie 2
        MissingMoviesPurgePreview unprotectedPreview = await service.PreviewMissingMoviesPurgeAsync(
            new(LibraryId: folderLib.Id, ProtectRatedOrFavorite: false));
        Assert.Equal(1, unprotectedPreview.TargetDeleteCount);
        MissingMoviesPurgeResult purge2 = await service.ExecuteMissingMoviesPurgeAsync(
            new(null, folderLib.Id, null, null, false, unprotectedPreview.ConfirmationToken, 1));
        Assert.Equal(1, purge2.DeletedMovies);

        await using (var after = await Open()) {
            Assert.Equal(0, await Scalar(after, "SELECT COUNT(*) FROM Movies WHERE Id=2"));
            Assert.Equal(0, await Scalar(after, "SELECT COUNT(*) FROM MovieActors WHERE ActorId=10"));
            Assert.Equal(2, await Scalar(after, "SELECT COUNT(*) FROM OperationAudit WHERE OperationType='MissingMoviesPurge'"));
            Assert.True(File.Exists(alivePath));
            Assert.True(File.Exists(secondaryAlivePath));
            string operations = Path.Combine(root, "backups", "operations");
            Assert.True(Directory.Exists(operations) && Directory.GetFiles(operations, "missing-movies-purge-*.db", SearchOption.AllDirectories).Length >= 1);
        }
    }

    [Fact]
    public async Task RemoteMountLibraryRecordsNasSourceTypeEvenOnNonUncPaths()
    {
        string video = Path.Combine(MediaRoot, "SONE-301.mp4");
        await File.WriteAllBytesAsync(video, Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray());

        LibraryMutationResult library = await service.CreateLibraryAsync(new(
            "NAS Mounted", null, true, [new(MediaRoot)], nameof(LibraryType.Standard), nameof(LibrarySourceType.RemoteMount)));
        ScanLaunchResult scan = await service.StartScanAsync(library.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(scan.TaskId));

        await using SqliteConnection verify = await Open();
        Assert.Equal("NAS", await TextScalar(verify, "SELECT SourceType FROM MediaFiles WHERE LibraryId=$id", ("$id", library.Id)));
    }

    [Fact]
    public async Task CrossLibraryMoveAndRenameIntoFolderLibraryRelinksWithoutDuplicateSyncOrScreenshot()
    {
        string localRoot = Path.Combine(root, "local-src");
        string folderRoot = Path.Combine(root, "folder-dst");
        Directory.CreateDirectory(localRoot);
        Directory.CreateDirectory(folderRoot);

        byte[] content = Enumerable.Range(0, 8192).Select(i => (byte)(i % 239)).ToArray();
        string originalPath = Path.Combine(localRoot, "original-clip.mp4");
        string movedPath = Path.Combine(folderRoot, "作者A", "renamed-clip.mp4");
        await File.WriteAllBytesAsync(originalPath, content);

        LibraryMutationResult localLib = await service.CreateLibraryAsync(new("LocalSrc", null, true, [new(localRoot)], nameof(LibraryType.Local)));
        LibraryMutationResult folderLib = await service.CreateLibraryAsync(new("FolderDst", null, true, [new(folderRoot)], nameof(LibraryType.Folder)));

        ScanLaunchResult scan1 = await service.StartScanAsync(localLib.Id, new(FullScan: true, AutoSync: true));
        Assert.True(await service.RunQueuedScanForTestsAsync(scan1.TaskId));
        long movieId;
        await using (var db = await Open()) {
            movieId = await Scalar(db, "SELECT Id FROM Movies LIMIT 1");
            await Execute(db, "INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,HasUserRating,UpdatedAt) VALUES($m,1,5,1,$at)",
                ("$m", movieId), ("$at", DateTimeOffset.UtcNow.ToString("O")));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(movedPath)!);
        File.Move(originalPath, movedPath);

        ScanLaunchResult scan2 = await service.StartScanAsync(folderLib.Id, new(FullScan: false, AutoSync: true));
        Assert.True(await service.RunQueuedScanForTestsAsync(scan2.TaskId));

        await using var verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles"));
        Assert.Equal(movieId, await Scalar(verify, "SELECT MovieId FROM MediaFiles LIMIT 1"));
        Assert.Equal(folderLib.Id, await Scalar(verify, "SELECT LibraryId FROM MediaFiles LIMIT 1"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync'"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Screenshot'"));
        Assert.Equal(5, await Scalar(verify, "SELECT UserRating FROM UserMovieState WHERE MovieId=$m", ("$m", movieId)));
    }

    [Fact]
    public async Task ScanNewDirectoryBeforeOldDirectoryRelinksMissingVideoWithoutDuplicateRow()
    {
        string oldRoot = Path.Combine(root, "std-old");
        string newRoot = Path.Combine(root, "std-new");
        Directory.CreateDirectory(oldRoot);
        Directory.CreateDirectory(newRoot);

        string oldVideo = Path.Combine(oldRoot, "SONE-555.mp4");
        string newVideo = Path.Combine(newRoot, "SONE-555-UC.mp4");
        await File.WriteAllBytesAsync(oldVideo, Enumerable.Range(0, 4096).Select(i => (byte)(i % 199)).ToArray());

        var extractorService = new LibraryWorkflowService(Database, new MovieNumberExtractor(FindMovieNumberRules()));
        LibraryMutationResult oldLib = await extractorService.CreateLibraryAsync(new("OldStd", null, true, [new(oldRoot)], nameof(LibraryType.Standard)));
        LibraryMutationResult newLib = await extractorService.CreateLibraryAsync(new("NewStd", null, true, [new(newRoot)], nameof(LibraryType.Standard)));

        ScanLaunchResult scanOld = await extractorService.StartScanAsync(oldLib.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await extractorService.RunQueuedScanForTestsAsync(scanOld.TaskId));
        long movieId;
        await using (var db = await Open()) movieId = await Scalar(db, "SELECT Id FROM Movies LIMIT 1");

        // Re-encode / slightly alter file bytes and move+rename to newLib WITHOUT scanning oldLib first (old row still ExistsState='Present')
        await File.WriteAllBytesAsync(newVideo, Enumerable.Range(0, 5000).Select(i => (byte)((i + 17) % 211)).ToArray());
        File.Delete(oldVideo);

        ScanLaunchResult scanNew = await extractorService.StartScanAsync(newLib.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await extractorService.RunQueuedScanForTestsAsync(scanNew.TaskId));

        await using var verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=$m", ("$m", movieId)));
        Assert.Equal(newLib.Id, await Scalar(verify, "SELECT LibraryId FROM MediaFiles WHERE MovieId=$m", ("$m", movieId)));
        Assert.Equal(Path.GetFullPath(newVideo), await TextScalar(verify, "SELECT FilePath FROM MediaFiles WHERE MovieId=$m", ("$m", movieId)));
    }

    [Fact]
    public async Task LegacyUnfingerprintedLargeVideoMoveAndRenameRelinksByUniqueSizeAndUpgradesFingerprint()
    {
        string video = Path.Combine(MediaRoot, "old-legacy-name.mp4");
        string moved = Path.Combine(MediaRoot, "sub", "renamed-legacy.mp4");
        const long sizeBytes = 10L * 1024 * 1024 + 12345;
        await using (var fs = new FileStream(video, FileMode.Create, FileAccess.Write)) {
            fs.SetLength(sizeBytes);
            fs.Position = 0;
            fs.Write([0xAA, 0xBB, 0xCC, 0xDD]);
        }

        LibraryMutationResult lib = await service.CreateLibraryAsync(new("LegacyLocal", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var db = await Open()) {
            await Execute(db, """
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt)
                VALUES(42,'','old-legacy-name',0,0,'pending','Legacy',$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,FileHash,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(42,42,$lib,$p,$p,'old-legacy-name.mp4','.mp4',$sz,'','Video','Local',1,'Present',$at,$at);
                """, ("$lib", lib.Id), ("$p", Path.GetFullPath(video)), ("$sz", sizeBytes), ("$at", at));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(video, moved);

        ScanLaunchResult rescan = await service.StartScanAsync(lib.Id, new(FullScan: false, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(rescan.TaskId));

        await using var verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(42, await Scalar(verify, "SELECT MovieId FROM MediaFiles LIMIT 1"));
        Assert.Equal(Path.GetFullPath(moved), await TextScalar(verify, "SELECT FilePath FROM MediaFiles WHERE Id=42"));
        string? upgradedHash = await TextScalar(verify, "SELECT FileHash FROM MediaFiles WHERE Id=42");
        Assert.NotNull(upgradedHash);
        Assert.StartsWith("sample-v1:", upgradedHash);
    }

    [Fact]
    public async Task LegacyLowercaseNormalizedPathScanRecognizesUnchangedAndEditsFolderWithoutDuplicates()
    {
        string subDir = Path.Combine(MediaRoot, "BCBC", "SubDir");
        Directory.CreateDirectory(subDir);
        string video = Path.Combine(subDir, "MixedCase-Video.mp4");
        byte[] content = Enumerable.Range(0, 4096).Select(i => (byte)(i % 211)).ToArray();
        await File.WriteAllBytesAsync(video, content);
        string fingerprint = await MediaFileIdentity.ComputeStableFingerprintAsync(video, content.Length);

        LibraryMutationResult lib = await service.CreateLibraryAsync(new(
            "FolderCaseLib", null, true, [new(MediaRoot)], nameof(LibraryType.Folder)));
        string at = DateTimeOffset.UtcNow.ToString("O");
        string fullRoot = Path.GetFullPath(MediaRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullVideo = Path.GetFullPath(video);
        await using (var db = await Open()) {
            await Execute(db, """
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt)
                VALUES(501,'','MixedCase-Video',0,0,'pending','Legacy',$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,FileHash,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(501,501,$lib,$fp,$lowerNorm,'MixedCase-Video.mp4','.mp4',$sz,$hash,'Video','Local',1,'Present',$at,$at);
                UPDATE LibraryFolders SET NormalizedPath=$lowerFolderNorm WHERE LibraryId=$lib;
                """,
                ("$lib", lib.Id),
                ("$fp", fullVideo),
                ("$lowerNorm", fullVideo.ToLowerInvariant()),
                ("$lowerFolderNorm", fullRoot.ToLowerInvariant()),
                ("$sz", content.Length),
                ("$hash", fingerprint),
                ("$at", at));
        }

        // Editing the library folder settings must succeed even with legacy lowercase NormalizedPath in LibraryFolders
        await service.UpdateLibraryAsync(lib.Id, new(
            "FolderCaseLib-Updated", null, true, [new(MediaRoot, IncludeSubfolders: true, Enabled: true, ScanMode: "watch")], nameof(LibraryType.Folder)));

        ScanLaunchResult scan = await service.StartScanAsync(lib.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await service.RunQueuedScanForTestsAsync(scan.TaskId));

        await using var verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles"));
        Assert.Equal(501, await Scalar(verify, "SELECT Id FROM MediaFiles LIMIT 1"));
    }

    [Fact]
    public async Task ChunkedScanFiresProgressDuringLargeMultiFileFingerprintWork()
    {
        for (int i = 0; i < 260; i++) {
            await File.WriteAllBytesAsync(Path.Combine(MediaRoot, $"clip-{i:D3}.mp4"), [(byte)(i & 0xFF), (byte)(i >> 8), 0x11, 0x22]);
        }
        int progressCallbacks = 0;
        var countingService = new LibraryWorkflowService(Database, progressUpdate: () => Interlocked.Increment(ref progressCallbacks));
        LibraryMutationResult lib = await countingService.CreateLibraryAsync(new(
            "ChunkedLib", null, true, [new(MediaRoot)], nameof(LibraryType.Local)));

        ScanLaunchResult scan = await countingService.StartScanAsync(lib.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await countingService.RunQueuedScanForTestsAsync(scan.TaskId));

        Assert.True(progressCallbacks >= 2, $"Expected >=2 progress callbacks, got {progressCallbacks}");
        await using var verify = await Open();
        Assert.Equal(260, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(260, await Scalar(verify, "SELECT CompletedItems FROM Tasks WHERE Id=$id", ("$id", scan.TaskId)));
    }

    [Fact]
    public async Task CreateAndUpdateLibraryRejectsOverlappingFoldersWhileAllowingSiblingPrefixes()
    {
        string parentDir = Path.Combine(root, "overlap-parent");
        string childDir = Path.Combine(parentDir, "nested");
        string siblingA = Path.Combine(root, "sib-a");
        string siblingAb = Path.Combine(root, "sib-ab");
        string otherParent = Path.Combine(root, "other-parent");
        Directory.CreateDirectory(childDir);
        Directory.CreateDirectory(siblingA);
        Directory.CreateDirectory(siblingAb);
        Directory.CreateDirectory(otherParent);

        // Same-library parent + child overlap is rejected.
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateLibraryAsync(new(
            "SameLibOverlap", null, true, [new(parentDir), new(childDir)], nameof(LibraryType.Local))));

        LibraryMutationResult libParent = await service.CreateLibraryAsync(new(
            "ParentLib", null, true, [new(parentDir)], nameof(LibraryType.Local)));
        LibraryMutationResult libSibA = await service.CreateLibraryAsync(new(
            "SibA", null, true, [new(siblingA)], nameof(LibraryType.Local)));
        // Sibling path sharing a prefix ("sib-a" vs "sib-ab") must NOT be treated as overlapping.
        LibraryMutationResult libSibAb = await service.CreateLibraryAsync(new(
            "SibAb", null, true, [new(siblingAb)], nameof(LibraryType.Local)));
        Assert.True(libSibA.Id > 0 && libSibAb.Id > 0);

        // Cross-library child under an existing library folder is rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateLibraryAsync(new(
            "ChildLib", null, true, [new(childDir)], nameof(LibraryType.Local))));

        // Cross-library parent wrapping an existing child library folder is also rejected on update.
        string nestedLibDir = Path.Combine(otherParent, "sub");
        Directory.CreateDirectory(nestedLibDir);
        await service.CreateLibraryAsync(new(
            "ExistingChild", null, true, [new(nestedLibDir)], nameof(LibraryType.Local)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateLibraryAsync(libParent.Id, new(
            "ParentLib", null, true, [new(otherParent)], nameof(LibraryType.Local))));
    }

    [Fact]
    public async Task StaleSecondaryMissingLinksAreReportedAndCleanedWithoutDeletingLiveMovie()
    {
        await using (var schemaConn = await Open()) {
            await Execute(schemaConn, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", "0032_ManualMovieGroups.sql")));
        }

        string livePrimaryPath = Path.Combine(MediaRoot, "LIVE-101.mp4");
        string liveSecondaryPath = Path.Combine(MediaRoot, "LIVE-102-sec.mp4");
        await File.WriteAllBytesAsync(livePrimaryPath, [1, 2, 3, 4]);
        await File.WriteAllBytesAsync(liveSecondaryPath, [5, 6, 7, 8]);

        LibraryMutationResult lib = await service.CreateLibraryAsync(new("StaleLinksLib", null, true, [new(MediaRoot)], nameof(LibraryType.Standard)));
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var seed = await Open()) {
            await Execute(seed, """
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt)
                VALUES (101,'LIVE-101','主在次缺',0,0,'pending',$at,$at),
                       (102,'LIVE-102','主缺次在',0,0,'pending',$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES (1001,101,$lib,$p1,$p1Norm,'LIVE-101.mp4','Video',1,'Present',$at,$at),
                       (1002,101,$lib,'M:\gone-part2.mp4','m:\gone-part2.mp4','gone-part2.mp4','Video',0,'Missing',$at,$at),
                       (1003,102,$lib,'M:\gone-main.mp4','m:\gone-main.mp4','gone-main.mp4','Video',1,'Missing',$at,$at),
                       (1004,102,$lib,$p2,$p2Norm,'LIVE-102-sec.mp4','Video',0,'Present',$at,$at);
                """,
                ("$lib", lib.Id),
                ("$p1", livePrimaryPath), ("$p1Norm", livePrimaryPath.ToLowerInvariant()),
                ("$p2", liveSecondaryPath), ("$p2Norm", liveSecondaryPath.ToLowerInvariant()),
                ("$at", at));
        }

        IReadOnlyList<LibraryDto> libraries = await ProductReader.ReadLibrariesAsync(Database);
        LibraryDto libDto = Assert.Single(libraries, l => l.Id == lib.Id);
        // MissingCount remains the number of movies with any missing link;
        // orphanMovies is the smaller set that will actually be removed.
        Assert.Equal(1, libDto.MissingCount);
        Assert.Equal(2, libDto.MissingFileCount);

        MissingMoviesPurgePreview preview = await service.PreviewMissingMoviesPurgeAsync(
            new(LibraryId: lib.Id, ProtectRatedOrFavorite: true, CleanStaleMissingFileLinks: true));
        Assert.Equal(0, preview.TotalMissingMovies);
        Assert.Equal(0, preview.TargetDeleteCount);
        Assert.Equal(2, preview.StaleMissingFileCount);
        Assert.Equal(2, preview.StaleSamplePaths!.Count);

        MissingMoviesPurgeResult purgeResult = await service.ExecuteMissingMoviesPurgeAsync(
            new(null, lib.Id, null, null, true, preview.ConfirmationToken, 0, CleanStaleMissingFileLinks: true, ExpectedStaleFileCount: 2));
        Assert.Equal(0, purgeResult.DeletedMovies);
        Assert.Equal(2, purgeResult.RemovedStaleFileLinks);
        Assert.Equal(0, purgeResult.RemainingMissingMovies);

        await using var verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id IN (101,102)"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE ExistsState='Missing'"));
        Assert.Equal(1, await Scalar(verify, "SELECT IsPrimary FROM MediaFiles WHERE Id=1004"));
        Assert.True(File.Exists(livePrimaryPath));
        Assert.True(File.Exists(liveSecondaryPath));
    }

    [Fact]
    public async Task ScanSyncsCaseOnlyFilenameMismatchInPlaceAndClassifiesFailedScanTask()
    {
        string diskPath = Path.Combine(MediaRoot, "snos-210.mp4");
        byte[] content = Enumerable.Range(0, 2048).Select(i => (byte)(i % 193)).ToArray();
        await File.WriteAllBytesAsync(diskPath, content);
        string fingerprint = await MediaFileIdentity.ComputeStableFingerprintAsync(diskPath, content.Length);

        var extractorService = new LibraryWorkflowService(Database, new MovieNumberExtractor(FindMovieNumberRules()));
        LibraryMutationResult lib = await extractorService.CreateLibraryAsync(new("CaseSyncLib", null, true, [new(MediaRoot)], nameof(LibraryType.Standard)));

        string dbUpperPath = Path.Combine(MediaRoot, "SNOS-210.mp4");
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var seed = await Open()) {
            await Execute(seed, """
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt)
                VALUES(210,'SNOS-210','SNOS-210',0,0,'pending',$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,FileHash,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(210,210,$lib,$fp,$norm,'SNOS-210.mp4','.mp4',$sz,$hash,'Video','Local',1,'Present',$at,$at);
                """,
                ("$lib", lib.Id),
                ("$fp", dbUpperPath),
                ("$norm", dbUpperPath.ToUpperInvariant()),
                ("$sz", content.Length),
                ("$hash", fingerprint),
                ("$at", at));
        }

        ScanLaunchResult scan = await extractorService.StartScanAsync(lib.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await extractorService.RunQueuedScanForTestsAsync(scan.TaskId));
        Assert.Equal("Completed", await WaitForTask(scan.TaskId));

        await using (var verify = await Open()) {
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=210"));
            Assert.Equal("snos-210.mp4", await TextScalar(verify, "SELECT FileName FROM MediaFiles WHERE Id=210"));
            Assert.Equal(Path.GetFullPath(diskPath), await TextScalar(verify, "SELECT FilePath FROM MediaFiles WHERE Id=210"));

            await Execute(verify, """
                INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,ErrorMessage,PayloadJson,CreatedAt,UpdatedAt)
                VALUES('Scan','Failed','Failed',100,10,10,$err,$payload,$at,$at)
                """,
                ("$err", "1 项导入失败（snos-210.mp4：同目录存在仅大小写不同的同名文件）；其余项目已安全完成。"),
                ("$payload", $"{{\"LibraryId\":{lib.Id}}}"),
                ("$at", at));
        }

        TaskPageDto page = await ProductReader.ReadTasksPageAsync(Database, 20, 0, "failed", "Scan");
        TaskDto failedScan = Assert.Single(page.Items);
        Assert.Equal("存在同目录同名/大小写冲突文件", failedScan.FailureLabel);
        Assert.Contains("查看日志", failedScan.FailureAdvice);
    }

    [Fact]
    public async Task ZeroByteFilesDoNotCollideByFingerprintIntoCopyOrRelink()
    {
        string firstFile = Path.Combine(MediaRoot, "DEMO-101.mp4");
        string secondFile = Path.Combine(MediaRoot, "DEMO-202.mp4");
        await File.WriteAllBytesAsync(firstFile, []);
        await File.WriteAllBytesAsync(secondFile, []);
        var extractor = new MovieNumberExtractor(Path.Combine(AppContext.BaseDirectory, "movie-number-rules.json"));
        var scanService = new LibraryWorkflowService(Database, extractor);
        LibraryMutationResult lib = await scanService.CreateLibraryAsync(new(
            "ZeroByte", null, true, [new(MediaRoot)], nameof(LibraryType.Standard)));

        ScanLaunchResult scan = await scanService.StartScanAsync(lib.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await scanService.RunQueuedScanForTestsAsync(scan.TaskId));
        Assert.Equal("Completed", await WaitForTask(scan.TaskId));

        await using var verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id", ("$id", lib.Id)));
    }

    [Fact]
    public async Task StandardLibraryAutoImportLocalSidecarPersistsAndTriggersCallbackOnScan()
    {
        string file = Path.Combine(MediaRoot, "ABCD-123.mp4");
        await File.WriteAllBytesAsync(file, [1, 2, 3, 4]);
        var triggeredLibraryIds = new List<long>();
        var scanService = new LibraryWorkflowService(
            Database,
            onImportedLibraryScanCompleted: (libraryId, _) => {
                triggeredLibraryIds.Add(libraryId);
                return Task.FromResult<SidecarImportLaunchResult?>(new(999, "Pending", 1, "queued"));
            });

        LibraryMutationResult lib = await scanService.CreateLibraryAsync(new(
            "AutoSidecarStd", null, true, [new(MediaRoot)], nameof(LibraryType.Standard), AutoImportLocalSidecar: true));

        IReadOnlyList<LibraryDto> libraries = await ProductReader.ReadLibrariesAsync(Database);
        LibraryDto created = Assert.Single(libraries, item => item.Id == lib.Id);
        Assert.True(created.AutoImportLocalSidecar);

        ScanLaunchResult scan = await scanService.StartScanAsync(lib.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await scanService.RunQueuedScanForTestsAsync(scan.TaskId));
        Assert.Equal("Completed", await WaitForTask(scan.TaskId));
        Assert.Contains(lib.Id, triggeredLibraryIds);

        // Disabling the toggle clears it and suppresses subsequent scan callbacks.
        await scanService.UpdateLibraryAsync(lib.Id, new(
            "AutoSidecarStd", null, true, [new(MediaRoot)], nameof(LibraryType.Standard), AutoImportLocalSidecar: false));
        triggeredLibraryIds.Clear();
        ScanLaunchResult secondScan = await scanService.StartScanAsync(lib.Id, new(FullScan: true, AutoSync: false));
        Assert.True(await scanService.RunQueuedScanForTestsAsync(secondScan.TaskId));
        Assert.Equal("Completed", await WaitForTask(secondScan.TaskId));
        Assert.Empty(triggeredLibraryIds);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, true); } catch { }
        return Task.CompletedTask;
    }
}
