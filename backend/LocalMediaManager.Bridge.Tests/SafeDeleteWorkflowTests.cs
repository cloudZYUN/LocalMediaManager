using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

[Collection(RuntimeDiagnosticsCollection.Name)]
public sealed partial class SafeDeleteWorkflowTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Environment.GetEnvironmentVariable("LMM_SAFE_DELETE_TEST_PARENT") ?? Path.GetTempPath(), "lmm-safe-delete-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "test.db");
    private string media = "";
    private string nfo = "";
    private ProductWriter writer = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        media = Path.Combine(root, "SONE-104-C.mp4");
        nfo = Path.Combine(root, "SONE-104.nfo");
        await File.WriteAllBytesAsync(media, new byte[] { 1, 2, 3, 4 });
        await File.WriteAllTextAsync(nfo, "<movie />");
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in new[] { "0001_InitialSchema.sql", "0003_UserStateAuditAndRatingMemory.sql", "0004_LibraryScanWorkflow.sql", "0005_MetadataSyncWorkflow.sql", "0006_ImageAssetWorkflow.sql", "0007_NfoWorkflow.sql", "0008_FileOrganizerWorkflow.sql", "0010_DeletedMovieRatings.sql", "0011_RemoveRatingRetentionClearSetting.sql", "0013_DirectorMetadata.sql", "0016_MovieCoverCropSettings.sql", "0017_GeneratedCoverFallback.sql", "0018_MetadataAutoSyncFailureStats.sql", "0026_DeleteProtection.sql", "0027_TaskHistoryDismissals.sql", "0028_OrphanScanSnapshotLifetime.sql" }) {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }
        string at = DateTimeOffset.UtcNow.ToString("O");
        await Execute(connection, "INSERT INTO Movies(Id,Code,Title,NfoPath,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'SONE-104-C','Movie',$nfo,0,0,'pending','Test',$at,$at)", ("$nfo", nfo), ("$at", at));
        await Execute(connection, "INSERT INTO MediaFiles(Id,MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(1,1,$path,$path,'SONE-104-C.mp4','.mp4',4,'Video','Test',1,'Present',$at,$at)", ("$path", media), ("$at", at));
        await Execute(connection, "INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating) VALUES(1,1,4,2,0,$at,1)", ("$at", at));
        writer = new ProductWriter(Database);
    }

    [Theory]
    [InlineData("SONE-104", "SONE-104")]
    [InlineData("sone104", "SONE-104")]
    [InlineData("SONE_104", "SONE-104")]
    [InlineData("[SONE-104] title", "SONE-104")]
    [InlineData("SONE-104-C", "SONE-104")]
    [InlineData("SONE-104-4K", "SONE-104")]
    public void MovieCodeNormalizerHandlesCommonForms(string input, string expected) =>
        Assert.Equal(expected, MovieCodeNormalizer.Normalize(input));

    [Fact]
    public async Task MetadataDeleteLeavesMediaFileAndDoesNotStoreDeletedRatingHistory()
    {
        MovieDeletePreview preview = await writer.PreviewDeleteMovieAsync(1);
        await writer.DeleteMovieAsync(1, new(preview.ConfirmationToken));

        await using SqliteConnection verify = await Open();
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM DeletedMovieRatings WHERE NormalizedMovieCode='SONE-104'"));
        Assert.True(File.Exists(media));
    }

    [Fact]
    public async Task DeleteMovieCascadesAssociationsWithoutDeletingSharedActorsOrTags()
    {
        await using(var db=await Open()) {
            string at=DateTimeOffset.UtcNow.ToString("O");
            await Execute(db,"INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'KEEP-002','Keep',0,0,'pending','Test',$at,$at)",("$at",at));
            await Execute(db,"INSERT INTO Actors(Id,Name,NormalizedName,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'Shared Actor','shared actor','Test',$at,$at)",("$at",at));
            await Execute(db,"INSERT INTO Tags(Id,Name,NormalizedName,CreatedAt,UpdatedAt) VALUES(1,'Shared Tag','shared tag',$at,$at)",("$at",at));
            await Execute(db,"INSERT INTO Tasks(Id,TaskType,Status,CurrentMovieId,CreatedAt,UpdatedAt) VALUES(1,'Organizer','Completed',1,$at,$at)",("$at",at));
            await Execute(db,"INSERT INTO MovieActors(MovieId,ActorId) VALUES(1,1),(2,1); INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES(1,1,$at),(2,1,$at); INSERT INTO MovieCoverCropSettings(MovieId,UpdatedAt) VALUES(1,$at); INSERT INTO GeneratedCoverInfo(MovieId,SourceVideoPath,SourceVideoModifiedTime,GeneratedCoverPath,FramePosition,Score,CreatedAt) VALUES(1,'source','at','generated',0,1,'at'); INSERT INTO MetadataAutoSyncFailureStats(MovieId,CreatedAt,UpdatedAt) VALUES(1,$at,$at); INSERT INTO FileOperationJournal(TaskId,MovieId,MediaFileId,SourcePath,DestinationPath,OperationType,Status,SourceFingerprint,CreatedAt,UpdatedAt) VALUES(1,1,1,'source','destination','Move','Completed','fingerprint','at','at'); INSERT INTO PlayHistory(MovieId,MediaFileId,StartedAt,PositionSeconds,DurationSeconds) VALUES(1,1,'at',0,0)",("$at",at));
        }
        var preview=await writer.PreviewDeleteMovieAsync(1);
        await writer.DeleteMovieAsync(1,new(preview.ConfirmationToken));

        await using var verify=await Open();
        Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM Movies WHERE Id=1"));
        Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM Movies WHERE Id=2"));
        Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM MovieActors WHERE MovieId=1"));
        Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM MovieActors WHERE MovieId=2 AND ActorId=1"));
        Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM Actors WHERE Id=1"));
        Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM MovieTags WHERE MovieId=1"));
        Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM MovieTags WHERE MovieId=2 AND TagId=1"));
        Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM Tags WHERE Id=1"));
        Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM Tasks WHERE Id=1 AND CurrentMovieId IS NULL"));
        Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM FileOperationJournal WHERE MovieId=1"));
        Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM PlayHistory WHERE MovieId IS NULL AND MediaFileId IS NULL"));
        await using var fk=verify.CreateCommand(); fk.CommandText="PRAGMA foreign_key_check";
        await using var fkRows=await fk.ExecuteReaderAsync(); Assert.False(await fkRows.ReadAsync());
    }

    [Fact]
    public async Task RecycleBinDeleteWithSiblingFileMissingPersistsReceiptAndUpdatesDb()
    {
        string extraPresent = Path.Combine(root, "extra-present.mp4");
        string missingSibling = Path.Combine(root, "already-missing.mp4");
        await File.WriteAllBytesAsync(extraPresent, [1, 2, 3, 4]);
        await using (SqliteConnection db = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(db, """
                INSERT INTO MediaFiles(Id,MovieId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES (2,1,$extra,$extra,'extra-present.mp4',4,'Video','Local',0,'Present',$at,$at),
                       (3,1,$missing,$missing,'already-missing.mp4',0,'Video','Local',0,'Missing',$at,$at)
                """, ("$extra", extraPresent), ("$missing", missingSibling), ("$at", at));
        }

        using var service = new SafeDeleteWorkflowService(Database, writer, new TaskLogService(Database));
        var preview = await service.PreviewAsync(new([1], "media", PreserveMovies: true, MediaFileIds: [2, 3]));
        var launched = await service.ExecuteAsync(
            new SafeDeletePreviewCommand([1], "media", PreserveMovies: true, MediaFileIds: [2, 3]),
            new(preview.ConfirmationToken, true, 1, true));
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed", await AwaitDelete(launched.TaskId));
            Assert.False(File.Exists(extraPresent));
            Assert.True(File.Exists(media));
            await using SqliteConnection verify = await Open();
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=1"));
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=1 AND MediaType='Video'"));
            Assert.Equal(media, await Text(verify, "SELECT FilePath FROM MediaFiles WHERE MovieId=1 AND IsPrimary=1"));
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task RestrictForeignKeyFailureRollsBackMovieDeleteAndPreservesAssociations()
    {
        await using(var db=await Open()) {
            await Execute(db,"CREATE TABLE DeleteExtensionReference(MovieId INTEGER NOT NULL REFERENCES Movies(Id) ON DELETE RESTRICT); INSERT INTO DeleteExtensionReference(MovieId) VALUES(1)");
        }
        var preview=await writer.PreviewDeleteMovieAsync(1);
        var error=await Assert.ThrowsAsync<SqliteException>(()=>writer.DeleteMovieAsync(1,new(preview.ConfirmationToken)));
        Assert.Equal(19,error.SqliteErrorCode);
        await using var verify=await Open();
        Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM Movies WHERE Id=1"));
        Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM UserMovieState WHERE MovieId=1 AND IsFavorite=1 AND UserRating=4"));
        Assert.True(File.Exists(media));
    }

    [Fact]
    public async Task DeleteMediaReportsRestrictingTableAndCanRetryAfterBlockerIsResolved()
    {
        await using(var db=await Open()) await Execute(db,"CREATE TABLE DeleteExtensionReference(MovieId INTEGER NOT NULL REFERENCES Movies(Id) ON DELETE RESTRICT); INSERT INTO DeleteExtensionReference(MovieId) VALUES(1)");
        using var service=PermanentService(new NoopPermanentFiles());
        var preview=await service.PreviewAsync(new([1],"permanent"));
        var task=await service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true));
        await service.StartAsync(default);
        try {
            Assert.Equal("Failed",await AwaitDelete(task.TaskId));
            await using(var db=await Open()) {
                string result=(await Text(db,"SELECT ResultJson FROM Tasks WHERE Id=$id",("$id",task.TaskId)))!;
                Assert.Contains("DeleteExtensionReference.MovieId",result);
                Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM Movies WHERE Id=1"));
                Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM DeleteProtections WHERE MovieId=1 AND TaskId=$id",("$id",task.TaskId)));
            }
            Assert.True(File.Exists(media));
            await using(var db=await Open()) await Execute(db,"DROP TABLE DeleteExtensionReference");
            await service.RetryAsync(task.TaskId);
            Assert.Equal("Completed",await AwaitDelete(task.TaskId));
            await using var verify=await Open();
            Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM Movies WHERE Id=1"));
            Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM DeleteProtections WHERE TaskId=$id",("$id",task.TaskId)));
            await using var fk=verify.CreateCommand();fk.CommandText="PRAGMA foreign_key_check";
            await using var fkRows=await fk.ExecuteReaderAsync();Assert.False(await fkRows.ReadAsync());
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task LinuxDirectPermanentDeleteVerifiesIdentityAndLeavesNoStagingDirectory()
    {
        if (!OperatingSystem.IsLinux()) return;
        var deleter = new PermanentFileDeletion([], root);
        string changed = Path.Combine(root, "receipt-changed.jpg");
        await File.WriteAllTextAsync(changed, "original");
        var oldIdentity = await deleter.InspectAsync(changed, 1, default);
        await File.WriteAllTextAsync(changed, "replacement");
        var current = await deleter.InspectAsync(changed, 1, default);
        Assert.NotEqual(oldIdentity.Ticket, current.Ticket);
        await Assert.ThrowsAsync<IOException>(() => deleter.DeleteAsync(changed, oldIdentity.Ticket, 301, 1, default));
        Assert.Equal("replacement", await File.ReadAllTextAsync(changed));

        string deletable = Path.Combine(root, "receipt-done.jpg");
        await File.WriteAllTextAsync(deletable, "delete me");
        var deleteIdentity = await deleter.InspectAsync(deletable, 1, default);
        await deleter.DeleteAsync(deletable, deleteIdentity.Ticket, 302, 1, default);
        Assert.False(File.Exists(deletable));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName),
            name => name!.StartsWith(".lmm-delete", StringComparison.Ordinal));

        await deleter.DeleteAsync(deletable, deleteIdentity.Ticket, 302, 1, default);
        var state = await deleter.InspectDeleteStateAsync(deletable, deleteIdentity.Ticket, 302, default);
        Assert.True(state.IsConclusive);
        Assert.False(state.HasStagedFile);
    }

    [Fact]
    public void SafeLocalDeleteMatchesIdentityIgnoresVolatileCtimeOnly()
    {
        Assert.True(SafeLocalDelete.MatchesIdentity(
            "8:1:42:1024:1700000000:123:1700000001:456",
            "8:1:42:1024:1700000000:123:1700000099:789"));
        Assert.False(SafeLocalDelete.MatchesIdentity(
            "8:1:42:1025:1700000000:123:1700000001:456",
            "8:1:42:1024:1700000000:123:1700000001:456"));
        Assert.False(SafeLocalDelete.MatchesIdentity(
            "8:1:42:1024:1700000001:123:1700000001:456",
            "8:1:42:1024:1700000000:123:1700000001:456"));
        Assert.False(SafeLocalDelete.MatchesIdentity(
            "8:1:99:1024:1700000000:123:1700000001:456",
            "8:1:42:1024:1700000000:123:1700000001:456"));
    }

    [Fact]
    public void MovieDeleteBackupsRetainOnlyNewestTenAndLeaveOtherOperationsUntouched()
    {
        string operationsRoot = Path.Combine(root, "backups", "operations");
        var expected = new List<string>();
        for (int index = 0; index < 12; index++) {
            string directory = Path.Combine(operationsRoot, $"20260823_1200{index:D2}_000");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "movie-delete-LocalMediaManager.db");
            File.WriteAllText(path, index.ToString());
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 8, 23, 12, 0, 0, DateTimeKind.Utc).AddMinutes(index));
            if (index >= 2) expected.Add(path);
        }
        string otherDirectory = Path.Combine(operationsRoot, "other-operation");
        Directory.CreateDirectory(otherDirectory);
        string otherBackup = Path.Combine(otherDirectory, "tag-delete-LocalMediaManager.db");
        File.WriteAllText(otherBackup, "keep");

        ProductWriter.PruneOperationBackups(operationsRoot, "movie-delete", 10);

        string[] remaining = Directory.EnumerateFiles(operationsRoot, "movie-delete-LocalMediaManager.db", SearchOption.AllDirectories).ToArray();
        Assert.Equal(10, remaining.Length);
        Assert.All(expected, path => Assert.Contains(path, remaining));
        Assert.True(File.Exists(otherBackup));
    }

    [Fact]
    public async Task SharedBatchBackupCanBeReusedForMultipleMovieDeletes()
    {
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'TEST-002','Second',0,0,'pending','Test',$at,$at)", ("$at", at));
        }
        string backupPath = await writer.CreateMovieDeleteBackupAsync();
        MovieDeletePreview first = await writer.PreviewDeleteMovieAsync(1);
        MovieDeletePreview second = await writer.PreviewDeleteMovieAsync(2);

        await writer.DeleteMovieAsync(1, new(first.ConfirmationToken), backupPath);
        await writer.DeleteMovieAsync(2, new(second.ConfirmationToken), backupPath);

        string operationsRoot = Path.Combine(root, "backups", "operations");
        Assert.Single(Directory.EnumerateFiles(operationsRoot, "movie-delete-LocalMediaManager.db", SearchOption.AllDirectories));
        Assert.True(File.Exists(backupPath));
    }

    [Fact]
    public async Task SafeDeletePlanIncludesNfoButExcludesOtherMovieResources()
    {
        string other = Path.Combine(root, "OTHER-001.jpg");
        await File.WriteAllBytesAsync(other, new byte[] { 9 });
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'OTHER-001','Other',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,CreatedAt,UpdatedAt) VALUES(2,'Poster',$path,$at,$at)", ("$path", other), ("$at", at));
        }
        var service = new SafeDeleteWorkflowService(Database, writer, new TaskLogService(Database));

        SafeDeletePreview preview = await service.PreviewAsync(new([1], "media"));

        Assert.Contains(preview.Items[0].Files, file => file.Kind == "NFO" && file.Path == nfo && file.WillDelete);
        Assert.DoesNotContain(preview.Items[0].Files, file => file.Path == other);
    }

    [Fact]
    public async Task DeletePerformanceDiagnosticsDoNotChangeDeletePlan()
    {
        var service = new SafeDeleteWorkflowService(Database, writer, new TaskLogService(Database));
        SafeDeletePreview preview = await service.PreviewAsync(new([1], "media"));

        Assert.Equal(1, preview.MovieCount);
        Assert.Contains(preview.Items[0].Files, file => file.Path == media && file.WillDelete);
        Assert.True(preview.FileCheckMs >= 0);
        Assert.True(preview.MovieQueryMs >= 0);
        Assert.True(preview.MediaFileQueryMs >= 0);
        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=1"));
    }

    [Fact]
    public async Task ExecuteReturnsAfterCreatingTaskWithoutRunningDeleteWorkflow()
    {
        var service = new SafeDeleteWorkflowService(Database, writer, new TaskLogService(Database));
        SafeDeletePreview preview = await service.PreviewAsync(new([1], "media"));

        SafeDeleteLaunchResult result = await service.ExecuteAsync(
            new SafeDeletePreviewCommand([1], "media"),
            new SafeDeleteExecuteCommand(preview.ConfirmationToken, ConfirmOriginalMedia: true));

        Assert.Equal("Pending", result.Status);
        Assert.True(result.TaskId > 0);
        Assert.True(File.Exists(media));
        Assert.True(File.Exists(nfo));
        await using SqliteConnection verify = await Open();
        Assert.Equal("Pending", await Text(verify, "SELECT Status FROM Tasks WHERE Id=$id", ("$id", result.TaskId)));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=1"));
    }

    [Fact]
    public async Task UnsupportedMediaDeleteIsRejectedBeforeTaskOrDataChanges()
    {
        var service = new SafeDeleteWorkflowService(Database, writer, new TaskLogService(Database), () => false);

        PlatformNotSupportedException error = await Assert.ThrowsAsync<PlatformNotSupportedException>(
            () => service.PreviewAsync(new([1], "media")));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => service.ExecuteAsync(
            new SafeDeletePreviewCommand([1], "media"), new SafeDeleteExecuteCommand("any", ConfirmOriginalMedia: true)));

        Assert.Contains("不支持", error.Message);
        Assert.Contains("从资料库移除", error.Message);
        Assert.True(File.Exists(media));
        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=1"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='DeleteMedia'"));
    }

    [Fact]
    public async Task MetadataRemovalCompletesWithoutRecycleBinAndPreservesPhysicalFiles()
    {
        using var service = new SafeDeleteWorkflowService(Database, writer, new TaskLogService(Database), () => false);
        SafeDeletePreview preview = await service.PreviewAsync(new([1], "metadata"));
        SafeDeleteLaunchResult launch = await service.ExecuteAsync(new SafeDeletePreviewCommand([1], "metadata"), new SafeDeleteExecuteCommand(preview.ConfirmationToken));
        await service.StartAsync(CancellationToken.None);
        try {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string? status;
            do {
                await Task.Delay(50, timeout.Token);
                await using SqliteConnection db = await Open();
                status = await Text(db, "SELECT Status FROM Tasks WHERE Id=$id", ("$id", launch.TaskId));
            } while (status is "Pending" or "Running");
            Assert.Equal("Completed", status);
            await using SqliteConnection verify = await Open();
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=1"));
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=1"));
            Assert.True(File.Exists(media));
            Assert.True(File.Exists(nfo));
        } finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ClearingCurrentRatingLeavesNoDeletedMovieRatingsEntry()
    {
        await writer.SetUserStateAsync(1, new(null, 4, false));

        await writer.SetUserStateAsync(1, new(null, null, true));

        await using SqliteConnection verify = await Open();
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM DeletedMovieRatings WHERE NormalizedMovieCode='SONE-104'"));
        Assert.Equal(0, await Scalar(verify, "SELECT COALESCE(HasUserRating,0) FROM UserMovieState WHERE MovieId=1"));
    }

    [Fact]
    public async Task RemovedClearSettingKeyIsNotCreatedByMigration()
    {
        await using SqliteConnection verify = await Open();
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM AppSettings WHERE Key='ratingHistory.deleteOnClear'"));
    }

    [Fact]
    public void FfmpegLocatorUsesBundledBeforeConfiguredPath()
    {
        string bundled = Path.Combine(root, "plugins", "ffmpeg", "ffmpeg.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
        File.WriteAllText(bundled, "");
        var locator = new FfmpegLocator(Database, root);

        FfmpegLookupResult result = locator.Locate();

        Assert.True(result.Found);
        Assert.Equal("插件目录", result.Source);
        Assert.Equal(bundled, result.Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermanentFilesCompleteBeforeDatabaseRemoval(bool multiple)
    {
        var deletion = new TestPermanentFiles();
        string poster = Path.Combine(root, "exclusive.jpg");
        await File.WriteAllTextAsync(poster, "poster");
        await using (var db = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(db, "INSERT INTO Images(MovieId,ImageType,FilePath,CreatedAt,UpdatedAt) VALUES(1,'Poster',$p,$at,$at)", ("$p",poster),("$at",at));
            if (multiple) {
                string second = Path.Combine(root, "part2.mp4"); File.WriteAllText(second,"part2");
                await Execute(db, "INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(1,$p,$p,'part2.mp4','.mp4',5,'Video','Test',0,'Present',$at,$at)", ("$p",second),("$at",at));
            }
        }
        using var service = PermanentService(deletion);
        var preview = await service.PreviewAsync(new([1], "permanent"));
        Assert.True(preview.DeletesOriginalMedia);
        Assert.Equal(multiple ? 2 : 1, preview.Items[0].Files.Count(f=>f.Kind=="Video"));
        var task = await service.ExecuteAsync(new SafeDeletePreviewCommand([1], "permanent"), new(preview.ConfirmationToken, true, 1, true));
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed", await AwaitDelete(task.TaskId));
            await using var db = await Open();
            Assert.Equal(0, await Scalar(db,"SELECT COUNT(*) FROM Movies WHERE Id=1"));
            Assert.All(preview.Items[0].Files.Where(f=>f.WillDelete), f=>Assert.False(File.Exists(f.Path)));
            Assert.True(File.Exists(nfo)); Assert.True(File.Exists(poster));
            Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM RetainedResources WHERE Path=$p",("$p",poster)));
            Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM RetainedResources WHERE Path=$p",("$p",nfo)));
            Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM RetainedResources WHERE Kind='Metadata'"));
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task PermanentBatchPreviewCountsAllVideosAndDeletesOnlySelectedMovies()
    {
        string second = Path.Combine(root, "part2.mp4");
        await File.WriteAllBytesAsync(second, [5, 6, 7]);
        string sharedPoster = Path.Combine(root, "shared-poster.jpg");
        string unselectedVideo = Path.Combine(root, "unselected.mp4");
        await File.WriteAllTextAsync(sharedPoster, "shared image");
        await File.WriteAllBytesAsync(unselectedVideo, [8, 9]);
        await using (var db = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(db, "INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(1,$p,$p,'part2.mp4','.mp4',3,'Video','Test',0,'Present',$at,$at)", ("$p", second), ("$at", at));
            for (int id = 2; id <= 33; id++) {
                string path = Path.Combine(root, $"batch-{id}.mp4");
                await File.WriteAllBytesAsync(path, [1, 2, 3]);
                await Execute(db, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES($id,$code,$code,0,0,'pending','Test',$at,$at)", ("$id", id), ("$code", $"BATCH-{id}"), ("$at", at));
                await Execute(db, "INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES($id,$p,$p,$name,'.mp4',3,'Video','Test',1,'Present',$at,$at)", ("$id", id), ("$p", path), ("$name", Path.GetFileName(path)), ("$at", at));
            }
            await Execute(db, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(34,'KEEP','Keep',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(db, "INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(34,$p,$p,'unselected.mp4','.mp4',2,'Video','Test',1,'Present',$at,$at)", ("$p", unselectedVideo), ("$at", at));
            await Execute(db, "INSERT INTO Images(MovieId,ImageType,FilePath,CreatedAt,UpdatedAt) VALUES(1,'Poster',$p,$at,$at),(34,'Poster',$p,$at,$at)", ("$p", sharedPoster), ("$at", at));
        }

        using var service = PermanentService(new TestPermanentFiles());
        var ids = Enumerable.Range(1, 33).Select(id => (long)id).ToArray();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var preview = await service.PreviewAsync(new(ids, "permanent"));
        long previewMs = timer.ElapsedMilliseconds;
        var videos = preview.Items.SelectMany(item => item.Files).Where(file => file.Kind == "Video" && file.WillDelete && file.Exists).ToArray();
        Assert.Equal(33, preview.MovieCount);
        Assert.Equal(34, videos.Select(file => file.Path).Distinct().Count());
        Assert.All(preview.Items.SelectMany(item => item.Files).Where(file => file.Kind != "Video"), file => Assert.False(file.WillDelete));

        timer.Restart();
        var task = await service.ExecuteAsync(new SafeDeletePreviewCommand(ids, "permanent"),
            new SafeDeleteExecuteCommand(preview.ConfirmationToken, true, 33, true));
        long enqueueMs = timer.ElapsedMilliseconds;
        Assert.Equal(33, task.TotalItems);
        await using (var verify = await Open()) {
            Assert.Equal(34, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='DeleteMedia' AND Status='Pending'"));
        }
        Assert.All(videos, file => Assert.True(File.Exists(file.Path)));
        timer.Restart();
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed", await AwaitDelete(task.TaskId));
            long executionMs = timer.ElapsedMilliseconds;
            Assert.All(videos, file => Assert.False(File.Exists(file.Path)));
            Assert.True(File.Exists(unselectedVideo));
            Assert.True(File.Exists(sharedPoster));
            Assert.True(File.Exists(nfo));
            await using (var verify = await Open()) {
                Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=34"));
                Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id<=33"));
                Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles"));
                Assert.Equal(33, await Scalar(verify, "SELECT COUNT(*) FROM RetainedResources WHERE Kind='Metadata'"));
                Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM RetainedResources WHERE Path=$p", ("$p", sharedPoster)));
                Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM DeleteProtections"));
                var result = System.Text.Json.JsonSerializer.Deserialize<SafeDeleteTaskResult>((await Text(verify, "SELECT ResultJson FROM Tasks WHERE Id=$id", ("$id", task.TaskId)))!);
                Assert.NotNull(result);
                Assert.Equal(33, result.Success);
                Assert.Equal(0, result.Failed);
                Assert.Equal(33, result.Items.Count);
            }
            var scan = await service.StartOrphanScanAsync();
            Assert.Equal("Completed", await AwaitDelete(scan.TaskId));
            await using var scanned = await Open();
            Assert.Equal("Referenced", await Text(scanned, "SELECT s.Classification FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=$task AND r.Path=$p", ("$task", scan.TaskId), ("$p", sharedPoster)));
            Assert.Equal("Confirmed", await Text(scanned, "SELECT s.Classification FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=$task AND r.Path=$p", ("$task", scan.TaskId), ("$p", nfo)));
            Console.WriteLine($"DELETE_BATCH_33_PREVIEW_MS={previewMs}; DELETE_BATCH_33_ENQUEUE_MS={enqueueMs}; DELETE_BATCH_33_EXECUTION_MS={executionMs}; VIDEO_FILES={videos.Length}");
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task PermanentPreviewRejectsVideoReferencedByAnotherMovie()
    {
        await using (var db = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(db, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'OTHER','Other',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(db, "INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(2,$p,$p,'shared.mp4','.mp4',4,'Video','Test',1,'Present',$at,$at)", ("$p", media), ("$at", at));
        }
        using var service = PermanentService(new TestPermanentFiles());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.PreviewAsync(new([1], "permanent")));
        Assert.Contains("引用", error.Message);
        Assert.True(File.Exists(media));
        await using var verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM Movies"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='DeleteMedia'"));
    }

    [Fact]
    public async Task PermanentPartialFailureKeepsDbAndRetriesSameTask()
    {
        string second=Path.Combine(root,"part2.mp4");
        await File.WriteAllTextAsync(second,"test second video");
        await using(var db=await Open()) await Execute(db,"INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(1,$p,$p,'part2.mp4','.mp4',17,'Video','Test',0,'Present','at','at')",("$p",second));
        var deletion = new TestPermanentFiles { FailPath = second };
        using var service = PermanentService(deletion);
        var preview = await service.PreviewAsync(new([1], "permanent"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken)));
        var task = await service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true));
        await Assert.ThrowsAnyAsync<Exception>(()=>service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true)));
        await service.StartAsync(default);
        try {
            Assert.Equal("Failed", await AwaitDelete(task.TaskId));
            await using (var db=await Open()) {
                Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM Movies WHERE Id=1"));
                Assert.Contains("DeleteFailed",(await Text(db,"SELECT ResultJson FROM Tasks WHERE Id=$id",("$id",task.TaskId)))!);
            }
            Assert.False(File.Exists(media)); Assert.True(File.Exists(nfo));
            deletion.FailPath=null;
            await service.RetryAsync(task.TaskId);
            Assert.Equal("Completed",await AwaitDelete(task.TaskId));
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task PermanentSharedImageRetainedAndLateSharedVideoRefused()
    {
        await using (var db=await Open()) {
            string at=DateTimeOffset.UtcNow.ToString("O");
            await Execute(db,"INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'OTHER','Other',0,0,'pending','Test',$at,$at)",("$at",at));
            await Execute(db,"INSERT INTO Images(MovieId,ImageType,FilePath,CreatedAt,UpdatedAt) VALUES(1,'Poster',$p,$at,$at),(2,'Poster',$p,$at,$at)",("$p",nfo),("$at",at));
        }
        using var service=PermanentService(new TestPermanentFiles());
        var preview=await service.PreviewAsync(new([1],"permanent"));
        Assert.Contains(preview.Items[0].Files,f=>f.Path==nfo && !f.WillDelete);
        var task=await service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true));
        await using(var db=await Open()) {
            string at=DateTimeOffset.UtcNow.ToString("O");
            await Execute(db,"INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(2,$p,$p,'shared.mp4','.mp4',4,'Video','Test',1,'Present',$at,$at)",("$p",media),("$at",at));
        }
        await service.StartAsync(default);
        try { Assert.Equal("Failed",await AwaitDelete(task.TaskId)); Assert.True(File.Exists(media)); Assert.True(File.Exists(nfo)); }
        finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task PermanentDeletionLeavesOtherMoviesSharedImagesUntouched()
    {
        await using(var db=await Open()) {
            string at=DateTimeOffset.UtcNow.ToString("O");
            await Execute(db,"INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'OTHER','Other',0,0,'pending','Test',$at,$at)",("$at",at));
            await Execute(db,"INSERT INTO Images(MovieId,ImageType,FilePath,CreatedAt,UpdatedAt) VALUES(1,'Poster',$p,$at,$at),(2,'Poster',$p,$at,$at)",("$p",nfo),("$at",at));
        }
        using var service=PermanentService(new TestPermanentFiles());
        var preview=await service.PreviewAsync(new([1],"permanent"));
        var task=await service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true));
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed",await AwaitDelete(task.TaskId));
            Assert.True(File.Exists(nfo)); Assert.False(File.Exists(media));
            await using var db=await Open();
            Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM Images WHERE MovieId=2"));
            Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM Movies WHERE Id=2"));
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task PermanentDeletionRetainsAuthoritativeThumbnailRegisteredAfterPreview()
    {

        using var service=PermanentService(new TestPermanentFiles());
        var preview=await service.PreviewAsync(new([1],"permanent"));
        var task=await service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true));
        await using(var db=await Open()) await Execute(db,"INSERT INTO ImageCacheEntries(MovieId,SourceImagePath,CachePath,CacheKind,Width,Height,FileSize,CreatedAt,LastAccessedAt) VALUES(1,$p,$p,'Test',1,1,1,'test','test')",("$p",Path.Combine(root,"new.jpg")));
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed",await AwaitDelete(task.TaskId));Assert.False(File.Exists(media));Assert.True(File.Exists(nfo));
            await using var db=await Open();
            Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM RetainedResources WHERE Path=$p",("$p",Path.Combine(root,"new.jpg"))));
        }
        finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task UnconfiguredPermanentExecutorCannotQueueDeletion()
    {
        using var service=new SafeDeleteWorkflowService(Database,writer,new TaskLogService(Database));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(()=>service.PreviewAsync(new([1],"permanent")));
        Assert.True(File.Exists(media));
        await using var db=await Open();
        Assert.Equal(0,await Scalar(db,"SELECT COUNT(*) FROM Tasks WHERE TaskType='DeleteMedia'"));
        Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM Movies WHERE Id=1"));
    }

    [Fact]
    public async Task BorrowedDeletionTransactionIsNotCommittedByWriter()
    {
        string backup=await writer.CreateMovieDeleteBackupAsync();
        var preview=await writer.PreviewDeleteMovieAsync(1);
        await using(var db=await Open()) {
            await using var tx=db.BeginTransaction();
            await writer.DeleteMovieAsync(1,new(preview.ConfirmationToken),backup,null,db,tx);
            await tx.RollbackAsync();
        }
        await using var verify=await Open();
        Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM Movies WHERE Id=1"));
    }

    [Fact]
    public async Task OldDeleteTaskForMissingMovieKeepsFilesAndRecordsFailure()
    {
        using var service = PermanentService(new TestPermanentFiles());
        var preview = await service.PreviewAsync(new([1], "permanent"));
        var task = await service.ExecuteAsync(new SafeDeletePreviewCommand([1], "permanent"), new(preview.ConfirmationToken, true, 1, true));
        var databasePreview = await writer.PreviewDeleteMovieAsync(1);
        await writer.DeleteMovieAsync(1, new(databasePreview.ConfirmationToken));
        await service.StartAsync(default);
        try {
            Assert.Equal("Failed", await AwaitDelete(task.TaskId));
            Assert.True(File.Exists(media));
            await using var db = await Open();
            Assert.Equal(1, await Scalar(db, "SELECT CompletedItems FROM Tasks WHERE Id=$id", ("$id", task.TaskId)));
            Assert.Contains("影片记录已不存在", await Text(db, "SELECT ErrorMessage FROM Tasks WHERE Id=$id", ("$id", task.TaskId)));
            Assert.Equal(0, await Scalar(db, "SELECT COUNT(*) FROM DeleteProtections"));
            Assert.Equal(1, await Scalar(db, "SELECT json_extract(ResultJson,'$.Failed') FROM Tasks WHERE Id=$id", ("$id", task.TaskId)));
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task FailureReceiptForMissingMoviePreservesOriginalError()
    {
        using var service = PermanentService(new TestPermanentFiles());
        var preview = await service.PreviewAsync(new([1], "permanent"));
        var task = await service.ExecuteAsync(new SafeDeletePreviewCommand([1], "permanent"), new(preview.ConfirmationToken, true, 1, true));
        var databasePreview = await writer.PreviewDeleteMovieAsync(1);
        await writer.DeleteMovieAsync(1, new(databasePreview.ConfirmationToken));
        var receipt = new SafeDeleteMovieResult(1, "SONE-104-C", "DeleteFailed", "original identity failure", [], null);
        var method = typeof(SafeDeleteWorkflowService).GetMethod("SaveMovieReceiptAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)method.Invoke(service, [task.TaskId, receipt, CancellationToken.None, null, null])!;
        await using var db = await Open();
        Assert.Contains("original identity failure", await Text(db, "SELECT ResultJson FROM Tasks WHERE Id=$id", ("$id", task.TaskId)));
        Assert.Equal(0, await Scalar(db, "SELECT COUNT(*) FROM Tasks WHERE Id=$id AND CurrentMovieId IS NOT NULL", ("$id", task.TaskId)));
    }

    [Fact]
    public async Task CommittedDeleteReceiptSurvivesInterruptionBeforeProgressUpdate()
    {
        using var service=PermanentService(new TestPermanentFiles());
        var preview=await service.PreviewAsync(new([1],"permanent"));
        var task=await service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true));
        var method=typeof(SafeDeleteWorkflowService).GetMethod("DeletePermanentAsync",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!;
        var outcome=await (Task<SafeDeleteMovieResult>)method.Invoke(service,[task.TaskId,preview.Items[0],true,null,null,CancellationToken.None])!;
        Assert.Equal("Success",outcome.Status);
        // The progress callback never ran; restart recovery must still skip it.
        await service.StartAsync(default);
        try { Assert.Equal("Completed",await AwaitDelete(task.TaskId)); }
        finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task SlowPermanentFileOperationReleasesWriterAndFencesTarget()
    {
        await using(var db=await Open()) {
            await Execute(db,"PRAGMA journal_mode=WAL");
            await Execute(db,"INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'OTHER','Other',0,0,'pending','Test','at','at')");
        }
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var files=new TestPermanentFiles { Entered=entered, Release=release };
        using var service=PermanentService(files);
        var preview=await service.PreviewAsync(new([1],"permanent"));
        var task=await service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true));
        await service.StartAsync(default);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var other=await Open();
            await using var write=other.CreateCommand();
            // Only this isolated contention probe has a one-second budget.
            write.CommandTimeout=1;
            write.CommandText="UPDATE Movies SET UpdatedAt=UpdatedAt WHERE Id=2";
            var elapsed=System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(1,await Task.Run(()=>write.ExecuteNonQuery()));
            Assert.True(elapsed.ElapsedMilliseconds<800);
            Console.WriteLine($"Controlled file wait: unrelated writer completed in {elapsed.ElapsedMilliseconds}ms without Error 5.");
            var error=await Assert.ThrowsAsync<SqliteException>(()=>Execute(other,"INSERT INTO Images(MovieId,ImageType,FilePath,CreatedAt,UpdatedAt) VALUES(2,'Poster',$p,'at','at')",("$p",media)));
            Assert.Equal(19,error.SqliteErrorCode);
            await Assert.ThrowsAnyAsync<IOException>(()=>MediaMutationGuard.EnterAsync(Database,2,[media],default));
            await Assert.ThrowsAsync<SqliteException>(()=>Execute(other,"DELETE FROM Tasks WHERE Id=$id",("$id",task.TaskId)));
            release.TrySetResult();
            Assert.Equal("Completed",await AwaitDelete(task.TaskId));
            await write.ExecuteNonQueryAsync();
        } finally { release.TrySetResult(); await service.StopAsync(default); }
    }

    [Fact]
    public async Task PermanentDeleteCleansRatedOrphanMovieWithNoMediaFiles()
    {
        await using (var db = await Open()) {
            await Execute(db, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(10,'SONE-235','Rated No Media',0,1,'complete','Test','at','at')");
            await Execute(db, "INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating) VALUES(10,1,1,0,0,'at',1)");
            await Execute(db, "INSERT INTO Tags(Id,Name,NormalizedName,CreatedAt,UpdatedAt) VALUES(10,'一星','一星','at','at')");
            await Execute(db, "INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES(10,10,'at')");
        }
        using var service = PermanentService(new TestPermanentFiles());
        SafeDeletePreview preview = await service.PreviewAsync(new([10], "permanent"));
        Assert.Equal(1, preview.MovieCount);
        Assert.Equal(0, preview.Items[0].Files.Count(f => f.Kind == "Video" && f.Exists));
        SafeDeleteLaunchResult task = await service.ExecuteAsync(new SafeDeletePreviewCommand([10], "permanent"), new(preview.ConfirmationToken, true, 1, true));
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed", await AwaitDelete(task.TaskId));
            await using var verify = await Open();
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=10"));
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM UserMovieState WHERE MovieId=10"));
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM MovieTags WHERE MovieId=10"));
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task PermanentDeleteCleansMovieWithStaleOutOfRootMissingPathWithoutDiskDelete()
    {
        string staleMissing = Path.Combine(Path.GetTempPath(), "lmm-nonexistent-" + Guid.NewGuid().ToString("N"), "SNOS-029.mp4");
        string unauthorizedExisting = Path.Combine(Path.GetTempPath(), "lmm-unauthorized-existing-" + Guid.NewGuid().ToString("N") + ".mp4");
        await File.WriteAllBytesAsync(unauthorizedExisting, [9, 8, 7]);
        try {
            await using (var db = await Open()) {
                await Execute(db, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(11,'SNOS-029','Stale Path',0,1,'complete','Test','at','at'),(12,'MIDA-323','Unauthorized Existing',0,1,'complete','Test','at','at')");
                await Execute(db, "INSERT INTO MediaFiles(Id,MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(11,11,$stale,$stale,'SNOS-029.mp4','.mp4',10,'Video','Test',1,'Missing','at','at'),(12,12,$existing,$existing,'MIDA-323.mp4','.mp4',3,'Video','Test',1,'Present','at','at')",
                    ("$stale", staleMissing), ("$existing", unauthorizedExisting));
                await Execute(db, "INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating) VALUES(11,1,1,0,0,'at',1)");
            }
            var deletion = new RootScopedPermanentFiles(root);
            using var service = PermanentService(deletion);

            SafeDeletePreview downgraded = await service.PreviewAsync(new([12], "permanent"));
            Assert.True(downgraded.DowngradedToDatabaseOnly);
            Assert.False(downgraded.DeletesOriginalMedia);
            Assert.False(downgraded.RequiresStrongConfirmation);
            SafeDeletePathPreview retainedVideo = Assert.Single(downgraded.Items[0].Files, f => f.Kind == "Video");
            Assert.False(retainedVideo.WillDelete);
            Assert.True(retainedVideo.Exists);
            Assert.Equal("Downgraded", retainedVideo.Status);

            SafeDeletePreview preview = await service.PreviewAsync(new([11], "permanent"));
            Assert.Equal(1, preview.MovieCount);
            SafeDeletePathPreview plannedVideo = Assert.Single(preview.Items[0].Files, f => f.Kind == "Video");
            Assert.False(plannedVideo.WillDelete);
            Assert.False(plannedVideo.Exists);
            Assert.Equal("Missing", plannedVideo.Status);

            SafeDeleteLaunchResult task = await service.ExecuteAsync(new SafeDeletePreviewCommand([11], "permanent"), new(preview.ConfirmationToken, true, 1, true));
            SafeDeleteLaunchResult downgradedTask = await service.ExecuteAsync(new SafeDeletePreviewCommand([12], "permanent"),
                new(downgraded.ConfirmationToken, ConfirmOriginalMedia: false, ConfirmCount: 1, AllowPermanentDelete: true));
            await service.StartAsync(default);
            try {
                Assert.Equal("Completed", await AwaitDelete(task.TaskId));
                Assert.Equal("Completed", await AwaitDelete(downgradedTask.TaskId));
                Assert.Empty(deletion.DeletedPaths);
                await using var verify = await Open();
                Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=11"));
                Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM UserMovieState WHERE MovieId=11"));
                Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=12"));
                Assert.True(File.Exists(unauthorizedExisting));
            } finally { await service.StopAsync(default); }
        } finally {
            try { File.Delete(unauthorizedExisting); } catch { }
        }
    }

    [Fact]
    public async Task SingleFilePermanentDeleteRemovesOnlyTargetFileAndPromotesRemainingPrimary()
    {
        string primaryToDelete = Path.Combine(root, "movie-91-main.mp4");
        string remaining = Path.Combine(root, "movie-91-keep.mp4");
        await File.WriteAllTextAsync(primaryToDelete, "main");
        await File.WriteAllTextAsync(remaining, "alt");
        await using (var db = await Open()) {
            await Execute(db, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(91,'SINGLE-91','Single 91',0,0,'pending','Test','2026-01-01','2026-01-01')");
            await Execute(db, "INSERT INTO MediaFiles(Id,MovieId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(911,91,$p1,$p1,'movie-91-main.mp4',4,'Video','Local',1,'Present','2026-01-01','2026-01-01')", ("$p1", primaryToDelete));
            await Execute(db, "INSERT INTO MediaFiles(Id,MovieId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(912,91,$p2,$p2,'movie-91-keep.mp4',3,'Video','Local',0,'Present','2026-01-01','2026-01-01')", ("$p2", remaining));
            await Execute(db, "INSERT OR REPLACE INTO UserMovieState(MovieId,IsFavorite,UserRating,HasUserRating,PlayCount,LastPositionSeconds,UpdatedAt) VALUES(91,1,4.5,1,2,0,'2026-01-01')");
        }

        var deletion = new TestPermanentFiles();
        using var service = PermanentService(deletion);
        var cmd = new SafeDeletePreviewCommand([91], "permanent", true, PreserveMovies: true, MediaFileIds: [911]);
        var preview = await service.PreviewAsync(cmd);
        Assert.True(preview.PreserveMovies);
        var launch = await service.ExecuteAsync(cmd, new(preview.ConfirmationToken, true, 1, true));
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed", await AwaitDelete(launch.TaskId));
            Assert.False(File.Exists(primaryToDelete));
            Assert.True(File.Exists(remaining));
            await using var verify = await Open();
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=91"));
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=91 AND MediaType='Video'"));
            Assert.Equal(1, await Scalar(verify, "SELECT IsPrimary FROM MediaFiles WHERE Id=912"));
            Assert.Equal(1, await Scalar(verify, "SELECT IsFavorite FROM UserMovieState WHERE MovieId=91"));
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task ChunkedPermanentAndMetadataDeletesRemoveLargeBatchesCleanly()
    {
        const int batchCount = 30;
        var paths = new List<string>(batchCount);
        await using (var db = await Open()) {
            await using var tx = (SqliteTransaction)await db.BeginTransactionAsync();
            for (int i = 0; i < batchCount; i++) {
                long mid = 500 + i;
                string p = Path.Combine(root, $"batch-{mid}.mp4");
                await File.WriteAllTextAsync(p, "data");
                paths.Add(p);
                await Execute(db, tx, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES($id,$code,$code,0,0,'pending','Test','at','at')", ("$id", mid), ("$code", $"BATCH-{mid}"));
                await Execute(db, tx, "INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES($id,$p,$p,$fn,4,'Video','Local',1,'Present','at','at')", ("$id", mid), ("$p", p), ("$fn", Path.GetFileName(p)));
            }
            await tx.CommitAsync();
        }

        long[] ids = Enumerable.Range(500, batchCount).Select(i => (long)i).ToArray();
        using var service = PermanentService(new TestPermanentFiles());
        var preview = await service.PreviewAsync(new(ids, "permanent"));
        var launch = await service.ExecuteAsync(new SafeDeletePreviewCommand(ids, "permanent"), new(preview.ConfirmationToken, true, ids.Length, true));
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed", await AwaitDelete(launch.TaskId));
            Assert.All(paths, p => Assert.False(File.Exists(p)));
            await using var verify = await Open();
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id>=500 AND Id<530"));
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM DeleteProtections WHERE MovieId>=500 AND MovieId<530"));
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task PermanentDeleteCleansExclusiveManagedImagesInvalidatesSmartOrganizationAndPreservesSharedAndExternalFiles()
    {
        string managedRoot = Path.Combine(root, "MediaStorage");
        Directory.CreateDirectory(managedRoot);
        string exclusiveShot = Path.Combine(managedRoot, "SONE-104", "shot-1.jpg");
        string sharedManagedPoster = Path.Combine(managedRoot, "shared-poster.jpg");
        string outsidePoster = Path.Combine(root, "SONE-104-fanart.jpg");
        string movie2Video = Path.Combine(root, "SONE-104-B.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(exclusiveShot)!);
        await File.WriteAllTextAsync(exclusiveShot, "shot");
        await File.WriteAllTextAsync(sharedManagedPoster, "shared");
        await File.WriteAllTextAsync(outsidePoster, "external");
        await File.WriteAllBytesAsync(movie2Video, [9, 8, 7]);

        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var db = await Open()) {
            await using (var migrate = db.CreateCommand()) {
                migrate.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", "0015_LibraryTypesAndLocalMedia.sql"));
                await migrate.ExecuteNonQueryAsync();
            }
            await Execute(db, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'SONE-104-B','Movie 2',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(db, "INSERT INTO MediaFiles(Id,MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(2,2,$p,$p,'SONE-104-B.mp4','.mp4',3,'Video','Test',1,'Present',$at,$at)", ("$p", movie2Video), ("$at", at));
            await Execute(db, "INSERT INTO Images(MovieId,ImageType,FilePath,CreatedAt,UpdatedAt) VALUES(1,'Screenshot',$s,$at,$at),(1,'Poster',$sp,$at,$at),(1,'Fanart',$ext,$at,$at),(2,'Poster',$sp,$at,$at)",
                ("$s", exclusiveShot), ("$sp", sharedManagedPoster), ("$ext", outsidePoster), ("$at", at));
            await Execute(db, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(3,'MISS-003','Missing Movie',0,0,'pending','Test',$at,$at)", ("$at", at));
        }

        // Prime SmartOrganizationReader cache before deletion.
        var initialOrg = await SmartOrganizationReader.ReadAsync(Database, "missing-media", 50, forceRefresh: true);
        Assert.Contains(initialOrg.Issues, i => i.MovieId == 3);

        using var service = new SafeDeleteWorkflowService(Database, writer, new TaskLogService(Database),
            permanentFiles: new TestPermanentFiles(), orphanImageRoot: managedRoot, autoCleanupManagedResources: true);
        var preview = await service.PreviewAsync(new([1], "permanent"));
        var task = await service.ExecuteAsync(new SafeDeletePreviewCommand([1], "permanent"), new(preview.ConfirmationToken, true, 1, true));
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed", await AwaitDelete(task.TaskId));
            await service.WaitForPostDeleteCleanupAsync();
            await using var verify = await Open();
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Movies WHERE Id=1"));
            Assert.False(File.Exists(media));
            Assert.False(File.Exists(exclusiveShot));
            Assert.True(File.Exists(sharedManagedPoster));
            Assert.True(File.Exists(outsidePoster));
            Assert.True(File.Exists(nfo));
            Assert.Equal("Deleted", await Text(verify, "SELECT Classification FROM RetainedResources WHERE Path=$p", ("$p", exclusiveShot)));
            Assert.NotEqual("Deleted", await Text(verify, "SELECT Classification FROM RetainedResources WHERE Path=$p", ("$p", sharedManagedPoster)));
            Assert.NotEqual("Deleted", await Text(verify, "SELECT Classification FROM RetainedResources WHERE Path=$p", ("$p", outsidePoster)));

            var afterOrg = await SmartOrganizationReader.ReadAsync(Database, "missing-media", 50);
            Assert.DoesNotContain(afterOrg.Issues, i => i.MovieId == 1);
            Assert.Contains(afterOrg.Issues, i => i.MovieId == 3 && i.Detail.Contains("MISS-003"));
        } finally {
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task MetadataAndMissingPurgeDeleteAlsoCleanExclusiveManagedVisualsAndPruneEmptyMovieFolder()
    {
        string customRoot = Path.Combine(root, "CustomMediaStorage");
        string metaFolder = Path.Combine(customRoot, "META-101");
        string metaPoster = Path.Combine(metaFolder, "poster.jpg");
        string purgeFolder = Path.Combine(customRoot, "PURGE-202");
        string purgeThumb = Path.Combine(purgeFolder, "thumb.jpg");
        string sharedPoster = Path.Combine(customRoot, "shared.jpg");
        string outsideImage = Path.Combine(root, "outside-fanart.jpg");
        Directory.CreateDirectory(metaFolder);
        Directory.CreateDirectory(purgeFolder);
        await File.WriteAllTextAsync(metaPoster, "meta-poster");
        await File.WriteAllTextAsync(purgeThumb, "purge-thumb");
        await File.WriteAllTextAsync(sharedPoster, "shared");
        await File.WriteAllTextAsync(outsideImage, "external");

        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var db = await Open()) {
            await Execute(db, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt) VALUES(1,'Std',1,0,$at,$at)", ("$at", at));
            await Execute(db, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(10,'META-101','Meta Delete',0,0,'pending','Test',$at,$at),(20,'PURGE-202','Purge Missing',0,0,'pending','Test',$at,$at),(30,'KEEP-303','Keeper',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(db, "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(10,10,1,'/m/meta.mp4','/m/meta.mp4','meta.mp4','.mp4',10,'Video','Local',1,'Present',$at,$at),(20,20,1,'/m/purge.mp4','/m/purge.mp4','purge.mp4','.mp4',10,'Video','Local',1,'Missing',$at,$at),(30,30,1,'/m/keep.mp4','/m/keep.mp4','keep.mp4','.mp4',10,'Video','Local',1,'Present',$at,$at)", ("$at", at));
            await Execute(db, "INSERT INTO Images(MovieId,ImageType,FilePath,CreatedAt,UpdatedAt) VALUES(10,'Poster',$mp,$at,$at),(10,'Fanart',$sh,$at,$at),(10,'Preview',$ex,$at,$at),(20,'Thumbnail',$pt,$at,$at),(30,'Poster',$sh,$at,$at)",
                ("$mp", metaPoster), ("$sh", sharedPoster), ("$ex", outsideImage), ("$pt", purgeThumb), ("$at", at));
        }

        var resolver = new MediaStoragePathResolver(Database, root, runtimeRootOverride: customRoot);
        using var service = new SafeDeleteWorkflowService(
            Database,
            writer,
            new TaskLogService(Database),
            orphanImageRoot: Path.Combine(root, "DefaultEmptyMediaStorage"),
            autoCleanupManagedResources: true,
            mediaStorageResolver: resolver);

        var metaPreview = await service.PreviewAsync(new([10], "metadata"));
        var metaTask = await service.ExecuteAsync(new SafeDeletePreviewCommand([10], "metadata"), new(metaPreview.ConfirmationToken));
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed", await AwaitDelete(metaTask.TaskId));
            await service.WaitForPostDeleteCleanupAsync();

            Assert.False(File.Exists(metaPoster));
            Assert.False(Directory.Exists(metaFolder));
            Assert.True(File.Exists(sharedPoster));
            Assert.True(File.Exists(outsideImage));

            var libService = new LibraryWorkflowService(Database);
            MissingMoviesPurgePreview purgePreview = await libService.PreviewMissingMoviesPurgeAsync(new(ProtectRatedOrFavorite: false));
            Assert.Equal(1, purgePreview.TargetDeleteCount);
            MissingMoviesPurgeResult purgeResult = await libService.ExecuteMissingMoviesPurgeAsync(
                new(null, null, null, null, false, purgePreview.ConfirmationToken, purgePreview.TargetDeleteCount));
            Assert.NotNull(purgeResult.DeletedMovieIds);
            service.ScheduleExternalDeletedMovieCleanup(purgeResult.DeletedMovieIds!);
            await service.WaitForPostDeleteCleanupAsync();

            Assert.False(File.Exists(purgeThumb));
            Assert.False(Directory.Exists(purgeFolder));
            Assert.True(File.Exists(sharedPoster));

            await using var verify = await Open();
            Assert.Equal("Deleted", await Text(verify, "SELECT Classification FROM RetainedResources WHERE Path=$p", ("$p", metaPoster)));
            Assert.Equal("Deleted", await Text(verify, "SELECT Classification FROM RetainedResources WHERE Path=$p", ("$p", purgeThumb)));
        } finally {
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task PermanentAndMetadataDeleteCleanManagedNfoSubtitlesSkipMetadataArchiveAndPruneMovieFolder()
    {
        string managedRoot = Path.Combine(root, "ManagedAllClean");
        string permDir = Path.Combine(managedRoot, "SONE-104");
        string permSubDir = Path.Combine(permDir, "subtitles");
        string permPoster = Path.Combine(permDir, "SONE-104-poster.jpg");
        string permShot = Path.Combine(permDir, "SONE-104-screenshot-01.jpg");
        string permNfo = Path.Combine(permDir, "SONE-104.nfo");
        string permSub = Path.Combine(permSubDir, "SONE-104.chs.srt");

        string sharedDir = Path.Combine(managedRoot, "DUP-500");
        string sharedSubDir = Path.Combine(sharedDir, "subtitles");
        string sharedPoster = Path.Combine(managedRoot, "dup-shared-poster.jpg");
        string sharedSub = Path.Combine(sharedSubDir, "DUP-500.chs.srt");
        string outsideNfo = nfo; // movie 1 also has an external NFO path outside MediaStorage -> must remain untouched

        string metaDir = Path.Combine(managedRoot, "META-900");
        string metaSubDir = Path.Combine(metaDir, "subtitles");
        string metaPoster = Path.Combine(metaDir, "META-900-poster.jpg");
        string metaNfo = Path.Combine(metaDir, "META-900.nfo");
        string metaSub = Path.Combine(metaSubDir, "META-900.srt");
        string metaVideo = Path.Combine(root, "META-900.mp4");

        Directory.CreateDirectory(permSubDir);
        Directory.CreateDirectory(sharedSubDir);
        Directory.CreateDirectory(metaSubDir);
        await File.WriteAllTextAsync(permPoster, "poster");
        await File.WriteAllTextAsync(permShot, "shot");
        await File.WriteAllTextAsync(permNfo, "<movie />");
        await File.WriteAllTextAsync(permSub, "1\n00:00:01,000 --> 00:00:02,000\nhi\n");
        await File.WriteAllTextAsync(sharedPoster, "shared-poster");
        await File.WriteAllTextAsync(sharedSub, "1\n00:00:01,000 --> 00:00:02,000\nshared\n");
        await File.WriteAllTextAsync(metaPoster, "meta-poster");
        await File.WriteAllTextAsync(metaNfo, "<movie />");
        await File.WriteAllTextAsync(metaSub, "1\n00:00:01,000 --> 00:00:02,000\nmeta\n");
        await File.WriteAllBytesAsync(metaVideo, [1, 2, 3, 4]);

        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var db = await Open()) {
            await Execute(db, "INSERT INTO Movies(Id,Code,Title,NfoPath,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(11,'DUP-500','Dup A',NULL,0,0,'pending','Test',$at,$at),(12,'DUP-500','Dup B',NULL,0,0,'pending','Test',$at,$at),(13,'META-900','Meta Movie',$mnfo,0,0,'pending','Test',$at,$at)",
                ("$mnfo", metaNfo), ("$at", at));
            await Execute(db, "INSERT INTO MediaFiles(Id,MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(13,13,$mv,$mv,'META-900.mp4','.mp4',4,'Video','Local',1,'Present',$at,$at)",
                ("$mv", metaVideo), ("$at", at));
            await Execute(db, "INSERT INTO Images(MovieId,ImageType,FilePath,CreatedAt,UpdatedAt) VALUES(1,'Poster',$pp,$at,$at),(1,'Screenshot',$ps,$at,$at),(11,'Poster',$sp,$at,$at),(12,'Poster',$sp,$at,$at),(13,'Poster',$mp,$at,$at)",
                ("$pp", permPoster), ("$ps", permShot), ("$sp", sharedPoster), ("$mp", metaPoster), ("$at", at));
            await Execute(db, "INSERT INTO NfoDocuments(MovieId,FilePath,CreatedAt,UpdatedAt) VALUES(1,$pn,$at,$at),(13,$mnfo,$at,$at)",
                ("$pn", permNfo), ("$mnfo", metaNfo), ("$at", at));
        }

        var resolver = new MediaStoragePathResolver(Database, root, runtimeRootOverride: managedRoot);
        using var service = new SafeDeleteWorkflowService(
            Database,
            writer,
            new TaskLogService(Database),
            permanentFiles: new TestPermanentFiles(),
            orphanImageRoot: managedRoot,
            autoCleanupManagedResources: true,
            mediaStorageResolver: resolver);

        var p1 = await service.PreviewAsync(new([1], "permanent"));
        var t1 = await service.ExecuteAsync(new SafeDeletePreviewCommand([1], "permanent"), new(p1.ConfirmationToken, true, 1, true));
        var p11 = await service.PreviewAsync(new([11], "metadata"));
        var t11 = await service.ExecuteAsync(new SafeDeletePreviewCommand([11], "metadata"), new(p11.ConfirmationToken));
        var p13 = await service.PreviewAsync(new([13], "metadata"));
        var t13 = await service.ExecuteAsync(new SafeDeletePreviewCommand([13], "metadata"), new(p13.ConfirmationToken));

        await service.StartAsync(default);
        try {
            Assert.Equal("Completed", await AwaitDelete(t1.TaskId));
            Assert.Equal("Completed", await AwaitDelete(t11.TaskId));
            Assert.Equal("Completed", await AwaitDelete(t13.TaskId));
            await service.WaitForPostDeleteCleanupAsync();

            // Permanent delete cleans video + exclusive managed poster/screenshot/NFO/subtitles and prunes folder
            Assert.False(File.Exists(media));
            Assert.False(File.Exists(permPoster));
            Assert.False(File.Exists(permShot));
            Assert.False(File.Exists(permNfo));
            Assert.False(File.Exists(permSub));
            Assert.False(Directory.Exists(permDir));
            Assert.True(File.Exists(outsideNfo));

            // Metadata delete keeps video file but cleans exclusive managed poster/NFO/subtitles and prunes folder
            Assert.True(File.Exists(metaVideo));
            Assert.False(File.Exists(metaPoster));
            Assert.False(File.Exists(metaNfo));
            Assert.False(File.Exists(metaSub));
            Assert.False(Directory.Exists(metaDir));

            // Shared movie with remaining same-code row retains shared image & subtitle folder
            Assert.True(File.Exists(sharedPoster));
            Assert.True(File.Exists(sharedSub));

            await using var verify = await Open();
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM RetainedResources WHERE Kind='Metadata'"));
            Assert.Equal("Deleted", await Text(verify, "SELECT Classification FROM RetainedResources WHERE Path=$p", ("$p", permNfo)));
            Assert.Equal("Deleted", await Text(verify, "SELECT Classification FROM RetainedResources WHERE Path=$p", ("$p", metaNfo)));
        } finally {
            await service.StopAsync(default);
        }
    }

    private sealed class RootScopedPermanentFiles(string authorizedRoot) : IPermanentFileDeletion
    {
        private readonly object gate = new();
        public List<string> DeletedPaths { get; } = [];
        public Task<PermanentFileIdentity> InspectAsync(string path, long movieId, CancellationToken token)
        {
            if (!Path.GetFullPath(path).StartsWith(Path.GetFullPath(authorizedRoot), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("文件不属于已授权媒体目录或应用图片目录。");
            return Task.FromResult(new PermanentFileIdentity(File.Exists(path) ? path : "missing", File.Exists(path) ? new FileInfo(path).Length : 0));
        }
        public Task DeleteAsync(string path, string ticket, long taskId, long movieId, CancellationToken token)
        {
            lock (gate) DeletedPaths.Add(path);
            if (File.Exists(path)) File.Delete(path);
            return Task.CompletedTask;
        }
    }

    private SafeDeleteWorkflowService PermanentService(IPermanentFileDeletion deletion)=>new(Database,writer,new TaskLogService(Database),permanentFiles:deletion,orphanImageRoot:root);
    private async Task<string?> AwaitDelete(long id)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while(true) { await Task.Delay(30,timeout.Token); await using var db=await Open(); var status=await Text(db,"SELECT Status FROM Tasks WHERE Id=$id",("$id",id)); if(status is not ("Pending" or "Running")) return status; }
    }
    private sealed class TestPermanentFiles:IPermanentFileDeletion
    {
        public string? FailPath;
        public TaskCompletionSource? Entered, Release;
        public int DelayMs;
        private readonly object gate = new();
        private readonly HashSet<string> done=[];
        public Task<PermanentFileIdentity> InspectAsync(string path,long movieId,CancellationToken token)=>Task.FromResult(new PermanentFileIdentity(File.Exists(path)?path:"missing",File.Exists(path)?new FileInfo(path).Length:0));
        public async Task DeleteAsync(string path,string ticket,long taskId,long movieId,CancellationToken token) {
            token.ThrowIfCancellationRequested();
            if(Entered is not null) { Entered.TrySetResult(); await Release!.Task.WaitAsync(token); }
            if(DelayMs>0) await Task.Delay(DelayMs,token);
            if(path==FailPath) throw new UnauthorizedAccessException("isolated permission denied");
            bool first;
            lock (gate) first = done.Add(path);
            if(first) File.Delete(path);
        }
    }

    private sealed class NoopPermanentFiles:IPermanentFileDeletion
    {
        public Task<PermanentFileIdentity> InspectAsync(string path,long movieId,CancellationToken token)=>Task.FromResult(new PermanentFileIdentity(File.Exists(path)?path:"missing",File.Exists(path)?new FileInfo(path).Length:0));
        public Task DeleteAsync(string path,string ticket,long taskId,long movieId,CancellationToken token)=>Task.CompletedTask;
    }

    public Task DisposeAsync() { SqliteConnection.ClearAllPools(); try { Directory.Delete(root, true); } catch { } return Task.CompletedTask; }
    private async Task<SqliteConnection> Open() { var connection = new SqliteConnection($"Data Source={Database}"); await connection.OpenAsync(); return connection; }
    private static async Task<long> Scalar(SqliteConnection connection, string sql, params (string, object?)[] values) { await using var command = connection.CreateCommand(); command.CommandText = sql; foreach ((string name, object? value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value); return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L); }
    private static async Task<string?> Text(SqliteConnection connection, string sql, params (string, object?)[] values) { await using var command = connection.CreateCommand(); command.CommandText = sql; foreach ((string name, object? value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value); return (await command.ExecuteScalarAsync())?.ToString(); }
    private static async Task Execute(SqliteConnection connection, string sql, params (string, object?)[] values) { await using var command = connection.CreateCommand(); command.CommandText = sql; foreach ((string name, object? value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value); await command.ExecuteNonQueryAsync(); }
    private static async Task Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string, object?)[] values) { await using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql; foreach ((string name, object? value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value); await command.ExecuteNonQueryAsync(); }
}
