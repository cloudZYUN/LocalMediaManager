using System.Text.Json;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Dev366V2FixesTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-dev-366-v2-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "app.db");
    private string LegacyDatabase => Path.Combine(root, "legacy.db");
    private string InstallRoot => Path.Combine(root, "install");
    private SettingsSaveCoordinator coordinator = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(InstallRoot);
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
            "0010_DeletedMovieRatings.sql",
            "0011_RemoveRatingRetentionClearSetting.sql",
            "0012_MediaStorageSettings.sql",
        }) {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }
        coordinator = new SettingsSaveCoordinator(
            Database,
            InstallRoot,
            LegacyDatabase,
            new MetadataProviderSettingsService(Database),
            new NfoService(Database, new MediaStoragePathResolver(Database, InstallRoot)),
            new PlaybackSettingsService(Database, LegacyDatabase));
        Directory.CreateDirectory(SettingsDefaults.MediaStorageForEnvironment(InstallRoot, Database).RootPath);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task SaveAllPersistsDefaultMutedAndVolumePreferencesAcrossReload()
    {
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        UnifiedSettingsDto updated = current with {
            Playback = current.Playback with {
                DefaultMuted = true,
                RememberVolume = false,
                PlaybackRate = 1.5,
                Volume = 0.35,
            },
        };

        await coordinator.SaveAsync(updated);

        // Read back through a fresh PlaybackSettingsService and coordinator to prove SQLite persistence.
        var freshPlayback = new PlaybackSettingsService(Database, LegacyDatabase);
        PlaybackSettingsDto persisted = await freshPlayback.ReadAsync();
        Assert.True(persisted.DefaultMuted);
        Assert.False(persisted.RememberVolume);
        Assert.Equal(1.5, persisted.PlaybackRate, 2);
        Assert.Equal(0.35, persisted.Volume, 2);

        UnifiedSettingsDto reloaded = await coordinator.ReadAsync();
        Assert.True(reloaded.Playback.DefaultMuted);
        Assert.False(reloaded.Playback.RememberVolume);
    }

    [Fact]
    public async Task PlayableVideoExtensionsAllowIsoAndRmvbAndHlsSkipsIsoProbe()
    {
        Assert.True(MediaFileExtensions.IsPlayableVideoFile(@"D:\Media\DEMO-001.iso"));
        Assert.True(MediaFileExtensions.IsPlayableVideoFile(@"D:\Media\DEMO-002.rmvb"));
        Assert.True(MediaFileExtensions.IsDiscImageFile(@"D:\Media\DEMO-001.ISO"));
        Assert.False(MediaFileExtensions.IsDiscImageFile(@"D:\Media\DEMO-001.mp4"));

        string isoFile = Path.Combine(root, "DEMO-001.iso");
        await File.WriteAllBytesAsync(isoFile, new byte[64]);
        var locator = new FfmpegLocator(Database, InstallRoot);
        using var hls = new AdaptivePlaybackHlsService(locator, new FfmpegPluginSettingsService(Database, locator), new Mp4CttsRepairService());
        PlaybackPlanDto plan = await hls.ProbePlaybackPlanAsync(isoFile, CancellationToken.None);
        Assert.Equal("direct", plan.Mode);
        Assert.Contains("ISO", plan.RepairReason ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadTagMovieIdsReturnsAllAssignedMoviesForTag()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Movies(Id, Code, Title, CreatedAt, UpdatedAt) VALUES
                    (101, 'AAA-001', 'Alpha', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
                    (102, 'AAA-002', 'Beta', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
                    (103, 'AAA-003', 'Gamma', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                INSERT INTO Tags(Id, Name, NormalizedName, Source, CreatedAt, UpdatedAt)
                    VALUES (501, '自定义测试', '自定义测试', 'User', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                INSERT INTO MovieTags(MovieId, TagId, CreatedAt) VALUES
                    (101, 501, '2026-01-01T00:00:00Z'),
                    (103, 501, '2026-01-01T00:00:00Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new TagCatalogService(Database);
        long[] ids = await catalog.ReadTagMovieIdsAsync(501);
        Assert.Equal([101L, 103L], ids);
    }

    [Fact]
    public void ImageQualityRankerPrefersCleanHighResOfficialOverWatermarkedAndLowRes()
    {
        string watermarked = "https://cdn.airav.wiki/storage/cover/watermark_abc.jpg";
        string javdb = "https://c0.jdbstatic.com/covers/ab/abc123.jpg";
        string dmmTiny = "https://pics.dmm.co.jp/digital/video/ssis00123/ssis00123pt.jpg";
        string dmmLowPoster = "https://pics.dmm.co.jp/digital/video/ssis00123/ssis00123ps.jpg";
        string javbusClean = "https://www.javbus.com/pics/cover/abc_b.jpg";
        string dmmHd = "https://awsimgsrc.dmm.co.jp/pics_dig/digital/video/ssis00123/ssis00123pl.jpg";

        IReadOnlyList<string> rankedFanart = MetadataImageQualityRanker.RankUrls(
            [watermarked, javdb, dmmTiny, dmmLowPoster, javbusClean, dmmHd],
            "Fanart");

        Assert.Equal(dmmHd, rankedFanart[0]);
        Assert.Equal(javbusClean, rankedFanart[1]);
        Assert.Equal(watermarked, rankedFanart[^1]);

        IReadOnlyList<string> rankedPoster = MetadataImageQualityRanker.RankUrls(
            [watermarked, javdb, dmmLowPoster, javbusClean, dmmHd],
            "Poster");
        Assert.Equal(dmmHd, rankedPoster[0]);
        Assert.True(MetadataImageQualityRanker.Score(javbusClean, "Poster") > MetadataImageQualityRanker.Score(dmmLowPoster, "Poster"));
        Assert.True(MetadataImageQualityRanker.Score(javbusClean, "Poster") > MetadataImageQualityRanker.Score(javdb, "Poster"));
    }

    [Fact]
    public void CompositeMergeUpgradesWatermarkedPrimaryWithCleanOfficialAndPreservesFallback()
    {
        var primaryWatermarked = new ProviderMetadata(
            "Amane", "SSIS-123", "SSIS-123", "Test Title", null, null, null, null, null,
            null, null, null, [], [],
            [
                new MetadataImage("Poster", "https://c0.jdbstatic.com/covers/ab/abc.jpg", "Amane"),
                new MetadataImage("Fanart", "https://cdn.airav.wiki/cover/abc_wm.jpg", "Amane"),
            ]);
        var secondaryOfficial = new ProviderMetadata(
            "JavBus", "SSIS-123", "SSIS-123", "Test Title", null, null, null, null, null,
            null, null, null, [], [],
            [
                new MetadataImage("Poster", "https://awsimgsrc.dmm.co.jp/pics_dig/digital/video/ssis00123/ssis00123pl.jpg", "JavBus"),
                new MetadataImage("Fanart", "https://www.javbus.com/pics/cover/abc_b.jpg", "JavBus"),
            ]);

        ProviderMetadata merged = CompositeMetadataProvider.Merge(primaryWatermarked, secondaryOfficial);
        Assert.Equal("https://awsimgsrc.dmm.co.jp/pics_dig/digital/video/ssis00123/ssis00123pl.jpg",
            merged.Images.First(i => i.Type == "Poster").Url);
        Assert.Equal("https://www.javbus.com/pics/cover/abc_b.jpg",
            merged.Images.First(i => i.Type == "Fanart").Url);
        Assert.Contains(merged.FallbackImages ?? [], i => i.Type == "Poster" && i.Url == "https://c0.jdbstatic.com/covers/ab/abc.jpg");
        Assert.Contains(merged.FallbackImages ?? [], i => i.Type == "Fanart" && i.Url == "https://cdn.airav.wiki/cover/abc_wm.jpg");
    }

    [Fact]
    public void AmaneRemoteWatermarkDetectionSpotsEnabledWatermarkFlag()
    {
        using JsonDocument enabledDoc = JsonDocument.Parse("""{"scraping":{"watermark":{"enabled":true}}}""");
        using JsonDocument disabledDoc = JsonDocument.Parse("""{"scraping":{"watermark":{"enabled":false}}}""");
        Assert.True(AmaneConfigSyncService.HasRemoteWatermarkEnabled(enabledDoc.RootElement));
        Assert.False(AmaneConfigSyncService.HasRemoteWatermarkEnabled(disabledDoc.RootElement));
    }
}
