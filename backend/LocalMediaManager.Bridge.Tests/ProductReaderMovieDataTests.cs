using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class ProductReaderMovieDataTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-movie-data-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "test.db");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        await using var db = new SqliteConnection($"Data Source={Database}");
        await db.OpenAsync();
        foreach (string migration in new[] {
            "0001_InitialSchema.sql", "0003_UserStateAuditAndRatingMemory.sql", "0004_LibraryScanWorkflow.sql",
            "0005_MetadataSyncWorkflow.sql", "0006_ImageAssetWorkflow.sql", "0007_NfoWorkflow.sql",
            "0014_ActorProfileFields.sql", "0015_LibraryTypesAndLocalMedia.sql", "0019_LibrarySourceAvailability.sql",
            "0020_MediaFileIdentity.sql", "0023_MovieGenreFilterIndex.sql", "0024_PersonalRecommendationDuplicateIndexes.sql", "0027_TaskHistoryDismissals.sql", "0031_MediaFilePartsAndFolderPaths.sql"
        })
            await Execute(db, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", migration)));

        await Execute(db, """
            INSERT INTO Libraries(Id,Name,CreatedAt,UpdatedAt) VALUES(1,'isolated','2026-01-01','2026-01-01');
            """);
        for (int id = 1; id <= 6; id++) {
            await Execute(db, """
                INSERT INTO Movies(Id,Code,Title,ReleaseDate,ImportedAt,CreatedAt,UpdatedAt)
                VALUES($id,$name,$name,$date,$date,'2026-01-01','2026-01-01');
                INSERT INTO UserMovieState(MovieId,UserRating,HasUserRating,UpdatedAt) VALUES($id,$rating,1,'2026-01-01');
                """, ("$id", id), ("$name", $"TEST-{id:000}"), ("$date", $"2026-01-{id:00}"), ("$rating", id == 6 ? 1 : id));
        }
        // Movie 1: 300+200 bytes across primary/non-primary videos. Movie 2/3: equal 400.
        // Movie 4/5: unknown; Movie 6: 100. Images and missing video files must not count.
        await AddFile(db, 1, 1, 300);
        await AddFile(db, 2, 1, 200, primary: false);
        await AddFile(db, 3, 1, 9000, primary: false, type: "Image");
        await AddFile(db, 4, 1, 8000, primary: false, state: "Missing");
        await AddFile(db, 5, 2, 400);
        await AddFile(db, 6, 3, 400);
        await AddFile(db, 7, 4, 0);
        await AddFile(db, 8, 5, 0);
        await AddFile(db, 9, 6, 100);
    }

    [Theory]
    [InlineData("size", new long[] { 1, 3, 2, 6, 5, 4 })]
    [InlineData("size:desc", new long[] { 1, 3, 2, 6, 5, 4 })]
    [InlineData("size:asc", new long[] { 6, 2, 3, 1, 4, 5 })]
    public async Task SizeSortUsesAllAvailableVideosAndKeepsUnknownLast(string sort, long[] expected)
    {
        var all = await Search(sort, 24, 0);
        var first = await Search(sort, 2, 0);
        var second = await Search(sort, 2, 2);
        var third = await Search(sort, 2, 4);
        Assert.Equal(6, all.Total);
        Assert.Equal(expected, all.Items.Select(item => item.DataId));
        Assert.Equal(expected, first.Items.Concat(second.Items).Concat(third.Items).Select(item => item.DataId));

        var ids = await ProductReader.ReadAdvancedSearchMovieIdsAsync(Database,
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, sort);
        Assert.Equal(expected, ids);
        var neighbor = await ProductReader.ReadNeighborsAsync(Database, expected[2], "", sort);
        Assert.Equal(expected[1], neighbor.PreviousId);
        Assert.Equal(expected[3], neighbor.NextId);

        var legacy = await ProductReader.ReadVideosPageAsync(Database, "http://localhost", "", sort, 24, 0);
        Assert.Equal(expected, legacy.Items.Select(item => item.DataId));
    }

    [Theory]
    [InlineData("code", 1, 6)]
    [InlineData("title", 1, 6)]
    [InlineData("release", 6, 1)]
    [InlineData("newest", 6, 1)]
    [InlineData("rating", 5, 1)]
    public async Task ExistingSortDefaultsAndBothDirectionsRemainConsistent(string sort, long first, long last)
    {
        var defaults = await Search(sort, 24, 0);
        Assert.Equal(first, defaults.Items[0].DataId);
        Assert.Equal(last, defaults.Items[^1].DataId);
        var ascending = await Search(sort + ":asc", 24, 0);
        var descending = await Search(sort + ":desc", 24, 0);
        Assert.Equal(ascending.Items.Select(item => item.DataId).Reverse(), descending.Items.Select(item => item.DataId));
        var legacy = await ProductReader.ReadVideosPageAsync(Database, "http://localhost", "", sort + ":asc", 24, 0);
        Assert.Equal(ascending.Items.Select(item => item.DataId), legacy.Items.Select(item => item.DataId));
    }

    [Fact]
    public async Task MissingFileCountsIncludeFolderLibraries()
    {
        await using var db = new SqliteConnection($"Data Source={Database}");
        await db.OpenAsync();
        await Execute(db, """
            INSERT INTO Libraries(Id,Name,CreatedAt,UpdatedAt,LibraryType,IsFolder)
            VALUES(2,'folder','2026-01-01','2026-01-01','Local',1);
            INSERT INTO Movies(Id,Code,Title,CreatedAt,UpdatedAt)
            VALUES(7,'FOLDER-001','Folder movie','2026-01-01','2026-01-01');
            INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt)
            VALUES(7,2,'/media/folder/missing.mp4','/MEDIA/FOLDER/MISSING.MP4','missing.mp4',1,'Video','Test',1,'Missing',0,'2026-01-01','2026-01-01');
            """);

        MetadataOverviewDto overview = await ProductReader.ReadMetadataOverviewAsync(Database);
        DiagnosticsDto diagnostics = await ProductReader.ReadDiagnosticsAsync(Database);
        IReadOnlyList<LibraryDto> libraries = await ProductReader.ReadLibrariesAsync(Database);
        SmartOrganizationReportDto orgReport = await SmartOrganizationReader.ReadAsync(Database, null, 200, forceRefresh: true);

        Assert.Equal(1, overview.MissingFiles);
        Assert.Equal(1, diagnostics.Items.Single(item => item.Code == "MISSING_FILE").Count);
        Assert.Equal(1, libraries.Single(l => l.Id == 2).MissingCount);
        Assert.Equal(1, orgReport.Categories.Single(c => c.Key == "missing-media").Count);
    }

    [Fact]
    public async Task SizeSortRetainsSearchAndLibraryFilters()
    {
        var result = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "TEST-002", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", 1, "size:asc", 2, 0);
        Assert.Equal(1, result.Total);
        Assert.Equal(2, Assert.Single(result.Items).DataId);
    }

    [Fact]
    public async Task FileCountSortProjectsValidFilesAndPartSummaryWithoutCountingMissingOrImages()
    {
        await using var db = new SqliteConnection($"Data Source={Database}");
        await db.OpenAsync();
        await AddFile(db, 10, 2, 200, primary: false);
        await AddFile(db, 11, 2, 200, primary: false);
        await Execute(db, "UPDATE MediaFiles SET FileName='FC2-PPV-123-Part1.mp4', FilePath=$path, NormalizedPath=$path WHERE Id=10", ("$path", "C:\\isolated\\FC2-PPV-123-Part1.mp4"));
        await Execute(db, "UPDATE MediaFiles SET FileName='FC2-PPV-123-Part2.mp4', FilePath=$path, NormalizedPath=$path WHERE Id=11", ("$path", "C:\\isolated\\FC2-PPV-123-Part2.mp4"));

        var page = await Search("files:desc", 24, 0);
        Assert.Equal(new long[] { 2, 1, 6, 5, 4, 3 }, page.Items.Select(item => item.DataId));
        var movie = page.Items.Single(item => item.DataId == 2);
        Assert.Equal(3, movie.FileCount);
        Assert.Equal(2, movie.SegmentCount);
        Assert.Equal(2, page.Items.Single(item => item.DataId == 1).FileCount);
        Assert.DoesNotContain(page.Items, item => item.DataId == 4 && item.FileCount > 1);
    }

    [Fact]
    public async Task SizeSortDoesNotLetMissingPrimaryOverrideAvailableSecondarySize()
    {
        await using var db = new SqliteConnection($"Data Source={Database}");
        await db.OpenAsync();
        await Execute(db, "UPDATE MediaFiles SET ExistsState='Missing' WHERE Id=1");
        long[] expected = [6, 1, 2, 3, 4, 5];
        // 默认排除主文件缺失的影片；包含缺失文件时才核对跨文件大小排序。
        Assert.Equal(new long[] { 6, 2, 3, 4, 5 }, (await Search("size:asc", 24, 0)).Items.Select(item => item.DataId));
        var includeMissing = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "include-missing", "all", null, "size:asc", 24, 0);
        Assert.Equal(expected, includeMissing.Items.Select(item => item.DataId));
        Assert.Equal(expected, (await ProductReader.ReadVideosPageAsync(Database, "http://localhost", "", "size:asc", 24, 0)).Items.Select(item => item.DataId));
        Assert.Equal(expected, await ProductReader.ReadAdvancedSearchMovieIdsAsync(Database,
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "include-missing", "all", null, "size:asc"));
        var neighbor = await ProductReader.ReadNeighborsAsync(Database, 1,
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "include-missing", "all", null, "size:asc");
        Assert.Equal(6, neighbor.PreviousId);
        Assert.Equal(2, neighbor.NextId);
    }

    [Fact]
    public async Task DashboardUsesCurrentScopeAndMatchesHistoryIncludingMissingFiles()
    {
        await using var db = new SqliteConnection($"Data Source={Database}");
        await db.OpenAsync();
        await Execute(db, """
            INSERT INTO Libraries(Id,Name,LibraryType,CreatedAt,UpdatedAt) VALUES(2,'local','Local','2026-01-01','2026-01-01');
            UPDATE MediaFiles SET LibraryId=2 WHERE MovieId=2;
            UPDATE MediaFiles SET LibraryId=NULL WHERE MovieId=3;
            UPDATE MediaFiles SET ExistsState='Missing' WHERE MovieId=4;
            DELETE FROM MediaFiles WHERE MovieId=5;
            UPDATE UserMovieState SET PlayCount=1 WHERE MovieId IN (1,4,5);
            """);
        var dashboard = await ProductReader.ReadDashboardAsync(Database, "http://localhost", StaleHealth());
        Assert.Equal(4, dashboard.MovieCount);
        Assert.Equal(2, dashboard.StandardMovieCount);
        Assert.Equal(1, dashboard.LocalMovieCount);
        Assert.Equal(1, dashboard.UnassignedMovieCount);
        Assert.Equal(4, dashboard.FavoriteCount);
        Assert.Equal(1, dashboard.PlayedCount);
        var history = await ProductReader.ReadCollectionAsync(Database, "http://localhost", "history", 24, 0);
        Assert.Equal(history.Total, dashboard.PlayedCount);
    }

    [Fact]
    public async Task PersonalStateRefreshOnlyReplacesFavoriteAndPlayedCounts()
    {
        var snapshot = await ProductReader.ReadDashboardAsync(Database, "http://localhost", StaleHealth());
        await using var db = new SqliteConnection($"Data Source={Database}");
        await db.OpenAsync();
        await Execute(db, """
            UPDATE UserMovieState SET UserRating=0,HasUserRating=0 WHERE MovieId=1;
            UPDATE UserMovieState SET PlayCount=1 WHERE MovieId=2;
            """);
        var refreshed = await ProductReader.RefreshDashboardUserStateAsync(Database, snapshot);
        Assert.Equal(5, refreshed.FavoriteCount);
        Assert.Equal(1, refreshed.PlayedCount);
        Assert.Equal(snapshot with { FavoriteCount=5, PlayedCount=1 }, refreshed);
        Assert.Same(snapshot.Recommendations, refreshed.Recommendations);
        Assert.Same(snapshot.MetadataHealth, refreshed.MetadataHealth);
    }

    [Fact]
    public async Task RecentPlaybackFiltersToThirtyDaysAndMissingMediaIncludesMovieLabel()
    {
        string recentAt = DateTimeOffset.UtcNow.AddDays(-5).ToString("O");
        string staleAt = DateTimeOffset.UtcNow.AddDays(-35).ToString("O");
        await using (var db = new SqliteConnection($"Data Source={Database}")) {
            await db.OpenAsync();
            await Execute(db, """
                INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,HasUserRating,PlayCount,LastPlayedAt,UpdatedAt)
                VALUES(1,0,0,0,1,$recent,$recent),(2,0,0,0,2,$stale,$stale)
                ON CONFLICT(MovieId) DO UPDATE SET PlayCount=excluded.PlayCount, LastPlayedAt=excluded.LastPlayedAt, UpdatedAt=excluded.UpdatedAt;
                UPDATE MediaFiles SET ExistsState='Missing' WHERE MovieId=4;
                """, ("$recent", (object)recentAt), ("$stale", (object)staleAt));
        }

        MediaPageDto history30 = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "", null, null, null, null, null, null, null, true, 0, "all", "all", "include-missing", "all", null, "played", 48, 0, playedWithinDays: 30);
        Assert.Single(history30.Items);
        Assert.Equal(1, history30.Items[0].DataId);

        var dashboard = await ProductReader.ReadDashboardAsync(Database, "http://localhost", StaleHealth());
        Assert.Single(dashboard.RecentPlays);
        Assert.Equal(1, dashboard.RecentPlays[0].DataId);

        var org = await SmartOrganizationReader.ReadAsync(Database, "missing-media", 50, forceRefresh: true);
        SmartOrganizationIssueDto missingIssue = Assert.Single(org.Issues, i => i.MovieId == 4);
        Assert.Contains("TEST-004", missingIssue.Detail);
    }

    [Fact]
    public async Task DashboardMovieCountIncludesFolderAndImportedLibrariesWhileHealthStaysStandardOnly()
    {
        bool hasFolderCol = await HasLibraryColumnAsync("IsFolder");
        bool hasReadOnlyCol = await HasLibraryColumnAsync("IsReadOnlySidecar");
        await using (var db = new SqliteConnection($"Data Source={Database}")) {
            await db.OpenAsync();
            if (!hasFolderCol)
                await Execute(db, "ALTER TABLE Libraries ADD COLUMN IsFolder INTEGER NOT NULL DEFAULT 0;");
            if (!hasReadOnlyCol)
                await Execute(db, "ALTER TABLE Libraries ADD COLUMN IsReadOnlySidecar INTEGER NOT NULL DEFAULT 0;");
            await Execute(db, """
                INSERT INTO Libraries(Id,Name,LibraryType,IsFolder,IsReadOnlySidecar,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(2,'FolderLib','Local',1,0,1,1,'2026-01-01','2026-01-01'),
                      (3,'ImportedLib','Local',0,1,1,2,'2026-01-01','2026-01-01'),
                      (4,'LocalLib','Local',0,0,1,3,'2026-01-01','2026-01-01');
                UPDATE MediaFiles SET LibraryId=2, FolderRelativePath='creator/ep1.mp4' WHERE MovieId=2;
                UPDATE MediaFiles SET LibraryId=3 WHERE MovieId=3;
                UPDATE MediaFiles SET LibraryId=4 WHERE MovieId=4;
                """);
        }

        DashboardDto dashboard = await ProductReader.ReadDashboardAsync(Database, "http://localhost", StaleHealth());
        IReadOnlyList<LibraryDto> libraries = await ProductReader.ReadLibrariesAsync(Database);

        Assert.Equal(libraries.First().UniqueMovieCount, dashboard.MovieCount);
        Assert.Equal(6, dashboard.MovieCount);
        Assert.Equal(3, dashboard.StandardMovieCount);
        Assert.Equal(1, dashboard.LocalMovieCount);
        Assert.Equal("Folder", libraries.Single(l => l.Id == 2).LibraryType);
        Assert.Equal("Imported", libraries.Single(l => l.Id == 3).LibraryType);
        Assert.Equal("Local", libraries.Single(l => l.Id == 4).LibraryType);
    }

    private async Task<bool> HasLibraryColumnAsync(string name)
    {
        await using var db = new SqliteConnection($"Data Source={Database}");
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Libraries') WHERE name=$name";
        cmd.Parameters.AddWithValue("$name", name);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
    }

    private static MetadataHealthSummary StaleHealth() => new(99,0,99,0,[],0,"2026-01-01",
        new(99,98,97,96),
        new(0,0,0,0,0,0,0,new(0,0,0,0),new(0,0,0,0),new(0,0,0,0),new(0,0,0,0),
            new(0,0,0,0,0),0,0,0,true), []);

    private Task<MediaPageDto> Search(string sort, int limit, int offset) =>
        ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, sort, limit, offset);

    private static Task AddFile(SqliteConnection db, int id, int movieId, long size, bool primary = true,
        string type = "Video", string state = "Present") => Execute(db, """
            INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
            VALUES($id,$movie,1,$path,$path,$path,$size,$type,$primary,$state,'2026-01-01','2026-01-01');
            """, ("$id", id), ("$movie", movieId), ("$path", $"C:\\isolated\\{id}.mp4"), ("$size", size),
            ("$type", type), ("$primary", primary ? 1 : 0), ("$state", state));

    private static async Task Execute(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, true); } catch (IOException) { }
        return Task.CompletedTask;
    }
}
