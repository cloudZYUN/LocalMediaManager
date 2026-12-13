using System.Reflection;
using System.Runtime.CompilerServices;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Issue3AmaneAndCoverPriorityTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-issue3-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "test.db");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in new[] {
            "0001_InitialSchema.sql",
            "0003_UserStateAuditAndRatingMemory.sql",
            "0004_LibraryScanWorkflow.sql",
            "0005_MetadataSyncWorkflow.sql",
            "0006_ImageAssetWorkflow.sql",
            "0007_NfoWorkflow.sql",
            "0008_FileOrganizerWorkflow.sql",
            "0009_PlaybackSettings.sql",
            "0012_MediaStorageSettings.sql",
            "0013_DirectorMetadata.sql",
            "0015_LibraryTypesAndLocalMedia.sql",
            "0018_MetadataAutoSyncFailureStats.sql",
        }) {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task AmaneSettings_PersistsAndClampsMaxConcurrent()
    {
        var settings = new MetadataProviderSettingsService(Database);

        await StoreAmaneMaxConcurrentAsync(2);
        settings.InvalidateCache();
        Assert.Equal(2, (await settings.ReadAmaneAsync()).MaxConcurrent);

        await StoreAmaneMaxConcurrentAsync(0);
        settings.InvalidateCache();
        Assert.Equal(3, (await settings.ReadAmaneAsync()).MaxConcurrent);

        await StoreAmaneMaxConcurrentAsync(99);
        settings.InvalidateCache();
        Assert.Equal(12, (await settings.ReadAmaneAsync()).MaxConcurrent);

        Assert.Equal(3, MetadataProviderSettingsService.NormalizeAmane(
            new AmaneSettingsDto(true, "http://amane.local:18086/") with { MaxConcurrent = 0 }).MaxConcurrent);
        Assert.Equal(12, MetadataProviderSettingsService.NormalizeAmane(
            new AmaneSettingsDto(true, "http://amane.local:18086/") with { MaxConcurrent = 99 }).MaxConcurrent);
    }

    [Fact]
    public void AdaptiveMetadataConcurrency_SetMaxCapacity_CapsAmaneRampUpAndShrinksActiveLimit()
    {
        // A zero stable window lets each successful report ramp one tier so the
        // active gate can demonstrably shrink when a lower ceiling is applied.
        var concurrency = new AdaptiveMetadataConcurrency(TimeSpan.Zero);
        Assert.Equal(2, concurrency.Capacity(MetadataConcurrencyLane.AmanePolling));

        concurrency.ReportSuccess(MetadataConcurrencyLane.AmanePolling);
        Assert.Equal(4, concurrency.Capacity(MetadataConcurrencyLane.AmanePolling));

        concurrency.SetMaxCapacity(MetadataConcurrencyLane.AmanePolling, 2);
        Assert.Equal(2, concurrency.Capacity(MetadataConcurrencyLane.AmanePolling));

        for (int index = 0; index < 50; index++)
            concurrency.ReportSuccess(MetadataConcurrencyLane.AmanePolling);

        Assert.Equal(2, concurrency.Capacity(MetadataConcurrencyLane.AmanePolling));
    }

    [Fact]
    public void AmaneProvider_NormalSyncRespectsConfiguredTimeoutBeyond28Seconds()
    {
        // The old 28-second silent hard cap must be gone so 60/90/120-second
        // user-configured timeouts are honored for slow external NAS queues.
        Assert.True(AmaneProvider.MaximumSyncWaitSeconds >= 120);
        Assert.Equal(180, AmaneProvider.MaximumSyncWaitSeconds);
        Assert.True(AmaneProvider.DeepRetryMaxSyncWaitSeconds >= 65);
    }

    [Fact]
    public async Task OfficialPoster_SupersedesUnlockedAutoScreenshot_WhilePreservingManualUserScreenshot()
    {
        byte[] png = CreatePng(32, 48, SKColors.Green);
        string autoScreenshot = Path.Combine(root, "auto-fallback-screenshot.png");
        string autoPoster = Path.Combine(root, "official-auto-poster.png");
        string userScreenshot = Path.Combine(root, "user-pinned-screenshot.png");
        string seededUserPoster = Path.Combine(root, "official-user-seeded-poster.png");
        string insertedUserPoster = Path.Combine(root, "official-user-inserted-poster.png");
        await File.WriteAllBytesAsync(autoScreenshot, png);
        await File.WriteAllBytesAsync(autoPoster, png);
        await File.WriteAllBytesAsync(userScreenshot, png);
        await File.WriteAllBytesAsync(seededUserPoster, png);
        await File.WriteAllBytesAsync(insertedUserPoster, png);

        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection db = await OpenAsync()) {
            await InsertMovieAsync(db, 1, "ISSUE3A", at);
            await InsertMovieAsync(db, 2, "ISSUE3B", at);
            await ExecuteAsync(db, """
                INSERT INTO Images(MovieId,ActorId,ImageType,FilePath,Width,Height,FileSize,IsPrimary,SourceProvider,
                    Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,ValidatedAt,CreatedAt,UpdatedAt)
                VALUES(1,NULL,'Screenshot',$autoScreenshot,32,48,$size,1,'Generated','Generated',0,1,'image/png','Valid',$at,$at,$at),
                      (1,NULL,'Poster',$autoPoster,32,48,$size,1,'Amane','Provider',0,0,'image/png','Valid',$at,$at,$at),
                      (2,NULL,'Screenshot',$userScreenshot,32,48,$size,1,'Upload','User',1,0,'image/png','Valid',$at,$at,$at),
                      (2,NULL,'Poster',$seededUserPoster,32,48,$size,1,'Amane','Provider',0,0,'image/png','Valid',$at,$at,$at)
                """, ("$autoScreenshot", autoScreenshot), ("$autoPoster", autoPoster),
                ("$userScreenshot", userScreenshot), ("$seededUserPoster", seededUserPoster),
                ("$size", png.Length), ("$at", at));
            await ExecuteAsync(db, """
                INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId)
                VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1),
                      (2,'Sync','WritingMetadata',80,1,0,$at,2)
                """, ("$at", at));
        }

        // The SQL source ranking alone must prefer an official poster over an
        // automatic primary screenshot, but keep a user-pinned screenshot first.
        Assert.Equal(autoPoster, await ReadBestThumbnailSourcePathAsync(1));
        Assert.Equal(userScreenshot, await ReadBestThumbnailSourcePathAsync(2));

        // Movie 1: the seeded poster row is updated in place, which must demote
        // the unlocked automatic fallback screenshot and flip CoverSource.
        var metadataA = new ProviderMetadata("Amane", "issue3a", "ISSUE3A", "Issue 3 A", null,
            null, null, null, null, null, null, null, [], [], []);
        await new MetadataWriteService(Database).ApplyAsync(1, new SyncMovie(1, "ISSUE3A", "Issue 3 A", null, null, 0, null, null),
            metadataA, new([
                new SavedImage("Poster", autoPoster, "https://img.example/auto-poster.jpg", png.Length, Created: true,
                    Width: 32, Height: 48, ContentType: "image/png", FileHash: "auto-poster-hash",
                    Ownership: "Provider", IsDerived: false, SourceProvider: "Amane"),
            ], null, [autoPoster]), overwrite: false, CancellationToken.None);

        await using (SqliteConnection verify = await OpenAsync()) {
            Assert.Equal(0L, await ScalarAsync(verify, "SELECT IsPrimary FROM Images WHERE MovieId=1 AND ImageType='Screenshot'"));
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT IsPrimary FROM Images WHERE MovieId=1 AND ImageType='Poster'"));
            Assert.Equal("Scraped", await TextAsync(verify, "SELECT CoverSource FROM Movies WHERE Id=1"));
        }
        Assert.Equal(autoPoster, await ReadBestThumbnailSourcePathAsync(1));

        // Movie 2: the official poster is inserted (not the seeded path), but a
        // user-pinned screenshot must remain primary and keep CoverSource.
        var metadataB = new ProviderMetadata("Amane", "issue3b", "ISSUE3B", "Issue 3 B", null,
            null, null, null, null, null, null, null, [], [], []);
        await new MetadataWriteService(Database).ApplyAsync(2, new SyncMovie(2, "ISSUE3B", "Issue 3 B", null, null, 0, null, null),
            metadataB, new([
                new SavedImage("Poster", insertedUserPoster, "https://img.example/user-poster.jpg", png.Length, Created: true,
                    Width: 32, Height: 48, ContentType: "image/png", FileHash: "user-poster-hash",
                    Ownership: "Provider", IsDerived: false, SourceProvider: "Amane"),
            ], null, [insertedUserPoster]), overwrite: false, CancellationToken.None);

        await using (SqliteConnection verify = await OpenAsync()) {
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT IsPrimary FROM Images WHERE MovieId=2 AND ImageType='Screenshot' AND lower(FilePath)=lower($path)",
                ("$path", userScreenshot)));
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=2 AND ImageType='Poster' AND IsPrimary=1 AND lower(FilePath)=lower($path)",
                ("$path", insertedUserPoster)));
            Assert.Equal("Screenshot", await TextAsync(verify, "SELECT CoverSource FROM Movies WHERE Id=2"));
        }
        Assert.Equal(userScreenshot, await ReadBestThumbnailSourcePathAsync(2));
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, true); } catch { }
        return Task.CompletedTask;
    }

    private async Task StoreAmaneMaxConcurrentAsync(int maxConcurrent)
    {
        AmaneSettingsDto clean = MetadataProviderSettingsService.NormalizeAmane(
            SettingsDefaults.Amane with { MaxConcurrent = maxConcurrent });
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await MetadataProviderSettingsService.StoreAmaneAsync(connection, transaction, clean);
        await transaction.CommitAsync();
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        return connection;
    }

    private async Task<string?> ReadBestThumbnailSourcePathAsync(long movieId)
    {
        MethodInfo method = typeof(ImageAssetService).GetMethod(
            "ReadBestSourceAsync", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ReadBestSourceAsync was not found.");
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        // source='thumbnail' selects the ranking branch fixed for Issue #3.
        Task task = (Task)method.Invoke(null, [connection, movieId, "thumbnail", "thumbnail", CancellationToken.None])!;
        await task;
        object? result = task.GetType().GetProperty("Result")!.GetValue(task);
        return result is ITuple tuple ? tuple[1] as string : null;
    }

    private static Task InsertMovieAsync(SqliteConnection connection, long id, string code, string at) =>
        ExecuteAsync(connection, """
            INSERT INTO Movies(Id,Code,Title,CoverSource,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt)
            VALUES($id,$code,$code,'Screenshot',0,0,'pending','Test',$at,$at)
            """, ("$id", id), ("$code", code), ("$at", at));

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<string?> TextAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static byte[] CreatePng(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(color);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
