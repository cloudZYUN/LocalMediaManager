using System.Diagnostics;
using System.Text.Json;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;
using Xunit.Abstractions;

namespace LocalMediaManager.Bridge.Tests;

public sealed class ProductReaderSmartSearchTests : IAsyncLifetime
{
    private readonly ITestOutputHelper output;
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-smart-search-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "test.db");

    public ProductReaderSmartSearchTests(ITestOutputHelper output) => this.output = output;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in new[] { "0001_InitialSchema.sql", "0003_UserStateAuditAndRatingMemory.sql", "0004_LibraryScanWorkflow.sql", "0005_MetadataSyncWorkflow.sql", "0006_ImageAssetWorkflow.sql", "0007_NfoWorkflow.sql", "0014_ActorProfileFields.sql", "0015_LibraryTypesAndLocalMedia.sql", "0019_LibrarySourceAvailability.sql", "0020_MediaFileIdentity.sql", "0023_MovieGenreFilterIndex.sql", "0024_PersonalRecommendationDuplicateIndexes.sql", "0027_TaskHistoryDismissals.sql", "0031_MediaFilePartsAndFolderPaths.sql" }) {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }

        await Execute(connection, """
            CREATE TABLE Directors (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL COLLATE NOCASE UNIQUE
            );
            CREATE TABLE MovieDirectors (
                MovieId INTEGER NOT NULL REFERENCES Movies(Id) ON DELETE CASCADE,
                DirectorId INTEGER NOT NULL REFERENCES Directors(Id) ON DELETE CASCADE,
                PRIMARY KEY(MovieId, DirectorId)
            );
            """);
        await Execute(connection, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt) VALUES(1,'本地影片',1,0,$at,$at),(2,'归档库',1,1,$at,$at)", ("$at", At));
        await Execute(connection, """
            INSERT INTO Movies(Id,Code,Title,OriginalTitle,ReleaseDate,Description,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt)
            VALUES
            (1,'SONE-104','办公室长发故事','Office Long Hair','2024-05-01','办公室里的长发主题',0,1,'complete','Test',$at,$at,$at),
            (2,'SONE-105','办公室故事','Office Story','2023-01-01','只有办公室',0,1,'complete','Test',$at,$at,$at),
            (3,'ABP-001','其他影片','Other','2022-01-01','其他简介',0,1,'complete','Test',$at,$at,$at)
            """, ("$at", At));
        await Execute(connection, """
            INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt)
            VALUES
            (1,1,1,'C:\media\SONE-104.mp4','c:\media\sone-104.mp4','SONE-104.mp4',1,'Video','Local',1,'Present',0,$at,$at),
            (2,2,1,'C:\media\SONE-105.mp4','c:\media\sone-105.mp4','SONE-105.mp4',1,'Video','Local',1,'Present',0,$at,$at),
            (3,3,2,'D:\archive\ABP-001.mp4','d:\archive\abp-001.mp4','ABP-001.mp4',1,'Video','Local',1,'Present',0,$at,$at),
            (4,1,1,'C:\media\SONE-104-copy.mp4','c:\media\sone-104-copy.mp4','SONE-104-copy.mp4',1,'Video','Local',1,'Present',0,$at,$at)
            """, ("$at", At));
        await Execute(connection, "INSERT INTO Actors(Id,Name,NormalizedName,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'三上悠亚','三上悠亚','Test',$at,$at),(2,'其他演员','其他演员','Test',$at,$at)", ("$at", At));
        await Execute(connection, "INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES(1,1,'',0),(2,2,'',0)");
        await Execute(connection, "INSERT INTO Directors(Id,Name,NormalizedName) VALUES(1,'导演A','导演a'),(2,'导演B','导演b')");
        await Execute(connection, "INSERT INTO MovieDirectors(MovieId,DirectorId) VALUES(1,1),(2,2)");
        await Execute(connection, "INSERT INTO Tags(Id,Name,NormalizedName,Source,CreatedAt,UpdatedAt) VALUES(1,'长发','长发','Scraper',$at,$at),(2,'收藏候选','收藏候选','User',$at,$at),(3,'legacy stamp','legacy stamp','LegacyStamp',$at,$at),(4,'space tag + alpha','space tag + alpha','NFO',$at,$at),(5,'已收藏','已收藏','LegacyLabel',$at,$at),(6,'新加入','新加入','LegacyStamp',$at,$at)", ("$at", At));
        await Execute(connection, "INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES(1,1,$at),(1,2,$at),(2,3,$at),(1,4,$at),(1,5,$at),(2,6,$at)", ("$at", At));
        await Execute(connection, "INSERT INTO Genres(Id,Name,NormalizedName) VALUES(1,'办公室','办公室')");
        await Execute(connection, "INSERT INTO MovieGenres(MovieId,GenreId) VALUES(1,1)");
        await Execute(connection, "INSERT INTO Studios(Id,Name,NormalizedName) VALUES(1,'S1','s1'),(2,'','empty-studio')");
        await Execute(connection, "INSERT INTO MovieStudios(MovieId,StudioId,RelationType) VALUES(1,1,'Studio'),(1,1,'Publisher'),(2,2,'Studio')");
        await Execute(connection, "INSERT INTO Series(Id,Name,NormalizedName) VALUES(1,'SONE','sone')");
        await Execute(connection, "INSERT INTO MovieSeries(MovieId,SeriesId,SortOrder) VALUES(1,1,0)");
        await Execute(connection, """
            INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating)
            VALUES(1,1,4.5,0,0,$at,1),(2,0,3,1,0,$at,1),(3,1,5,2,0,$at,1)
            """, ("$at", At));
    }

    [Theory]
    [InlineData("SONE104")]
    [InlineData("演员:三上悠亚")]
    [InlineData("导演:导演A")]
    [InlineData("标签:长发 自定义标签:收藏候选")]
    [InlineData("系列:SONE 厂商:S1")]
    [InlineData("媒体库:本地影片 年份>=2024")]
    public async Task StructuredSearchFindsExpectedMovie(string query)
    {
        MediaPageDto result = await Search(query);

        Assert.Equal([1], result.Items.Select(item => item.DataId).ToArray());
        Assert.Equal(1, result.Total);
    }

    [Fact]
    public async Task AllMissingMovieIsHiddenFromSearchDashboardFavoritesAndRecent()
    {
        await using (var connection = await Open()) {
            await Execute(connection, "UPDATE MediaFiles SET ExistsState='Missing' WHERE MovieId=3");
            await Execute(connection, "UPDATE UserMovieState SET HasUserRating=1,UserRating=5,PlayCount=3,LastPlayedAt=$at WHERE MovieId=3", ("$at", At));
        }
        GlobalSearchDto search = await ProductReader.SearchAsync(Database, "http://localhost", "其他", 10);
        Assert.DoesNotContain(search.Movies, item => item.DataId == 3);
        DashboardDto dashboard = await ProductReader.ReadDashboardAsync(Database, "http://localhost", null);
        Assert.Equal(2, dashboard.MovieCount);
        Assert.Equal(2, dashboard.FavoriteCount);
        Assert.Equal(1, dashboard.PlayedCount);
    }

    [Fact]
    public async Task PlainKeywordsUseAndAcrossTerms()
    {
        MediaPageDto result = await Search("办公室 长发");

        Assert.Equal([1], result.Items.Select(item => item.DataId).ToArray());
    }

    [Theory]
    [InlineData("actor:\"三上悠亚\"|\"不存在演员\"")]
    [InlineData("tag:长发|不存在标签")]
    [InlineData("director:导演A|不存在导演")]
    [InlineData("series:SONE|不存在系列")]
    [InlineData("studio:S1|不存在厂商")]
    [InlineData("title:办公室长发故事|不存在标题")]
    [InlineData("intro:办公室里的长发主题|不存在简介")]
    public async Task FieldAlternativesUseOrInsideTheField(string query)
    {
        MediaPageDto result = await Search(query);

        Assert.Equal([1], result.Items.Select(item => item.DataId).ToArray());
    }

    [Fact]
    public async Task OrGroupAndAnotherFieldUseAnd()
    {
        MediaPageDto matching = await Search("actor:三上悠亚|其他演员 tag:长发");
        MediaPageDto missing = await Search("actor:三上悠亚|其他演员 tag:不存在标签");

        Assert.Equal([1], matching.Items.Select(item => item.DataId).ToArray());
        Assert.Empty(missing.Items);
    }

    [Fact]
    public async Task MultipleOrGroupsAreCombinedWithAnd()
    {
        MediaPageDto result = await Search("actor:三上悠亚|不存在演员 tag:长发|不存在标签");

        Assert.Equal([1], result.Items.Select(item => item.DataId).ToArray());
    }

    [Fact]
    public async Task CodeAlternativesNormalizeEachCandidateIndependently()
    {
        MediaPageDto first = await Search("code:SONE104|ABC999");
        MediaPageDto second = await Search("code:missing|\"abp 001\"");

        Assert.Equal([1], first.Items.Select(item => item.DataId).ToArray());
        Assert.Equal([3], second.Items.Select(item => item.DataId).ToArray());
    }

    [Fact]
    public async Task OrGroupWithNoMatchReturnsEmpty()
    {
        MediaPageDto result = await Search("actor:不存在A|不存在B");

        Assert.Empty(result.Items);
    }

    [Theory]
    [InlineData("actor:三上悠亚|")]
    [InlineData("actor:|三上悠亚")]
    [InlineData("actor:三上悠亚||不存在演员")]
    public async Task EmptyOrItemsAreIgnored(string query)
    {
        MediaPageDto result = await Search(query);

        Assert.Equal([1], result.Items.Select(item => item.DataId).ToArray());
    }

    [Fact]
    public async Task AllEmptyOrItemsDoNotCrashOrFilterEverything()
    {
        MediaPageDto result = await Search("actor:|");

        Assert.Equal([1, 2, 3], result.Items.Select(item => item.DataId).Order().ToArray());
    }

    [Fact]
    public async Task SearchConditionsMergeWithFilterBarConditions()
    {
        MediaPageDto result = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "演员:三上悠亚 评分>=4", null, null, null, null, null, null, true, null, 0, "all", "all", "all", "all", 1, "newest", 24, 0);

        Assert.Equal([1], result.Items.Select(item => item.DataId).ToArray());
    }

    [Theory]
    [InlineData("missing-director", "3")]
    [InlineData("missing-actors", "3")]
    [InlineData("missing-series", "2,3")]
    [InlineData("missing-fanart", "1,2,3")]
    public async Task MetadataHealthFiltersReturnOnlyMatchingMovies(string status, string expectedIds)
    {
        MediaPageDto result = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", status, null, "newest", 24, 0);

        long[] expected = expectedIds.Split(',').Select(long.Parse).ToArray();
        Assert.Equal(expected.Order(), result.Items.Select(item => item.DataId).Order());
    }

    [Fact]
    public async Task MetadataStatusSeparatesCompleteIncompleteAndUnscrapedMovies()
    {
        string assets = Path.Combine(root, "metadata-status-assets");
        Directory.CreateDirectory(assets);
        string video = Path.Combine(assets, "META-004.mp4");
        string poster = Path.Combine(assets, "META-004-poster.jpg");
        string fanart = Path.Combine(assets, "META-004-fanart.jpg");
        string nfo = Path.Combine(assets, "META-004.nfo");
        await File.WriteAllBytesAsync(video, [1]);
        await File.WriteAllBytesAsync(poster, [1]);
        await File.WriteAllBytesAsync(fanart, [1]);
        await File.WriteAllTextAsync(nfo, "<movie />");

        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,ReleaseDate,IsScraped,ScrapeStatus,NfoPath,LegacySource,CreatedAt,UpdatedAt,ImportedAt) VALUES(4,'META-004','完整影片','2024-06-01',1,'complete',$nfo,'Test',$at,$at,$at),(5,'META-005','未同步影片','2024-06-02',0,'pending',NULL,'Test',$at,$at,$at)", ("$nfo", nfo), ("$at", At));
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(4,1,$video,$video,'META-004.mp4',1,'Video','Local',1,'Present',0,$at,$at),(5,1,'C:\\media\\META-005.mp4','c:\\media\\meta-005.mp4','META-005.mp4',1,'Video','Local',1,'Present',0,$at,$at)", ("$video", video), ("$at", At));
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt) VALUES(4,'Poster',$poster,1,$at,$at),(4,'Fanart',$fanart,0,$at,$at)", ("$poster", poster), ("$fanart", fanart), ("$at", At));
            await Execute(connection, "INSERT INTO NfoDocuments(MovieId,FilePath,Ownership,IsLocked,EncodingName,CreatedAt,UpdatedAt) VALUES(4,$nfo,'User',1,'utf-8',$at,$at)", ("$nfo", nfo), ("$at", At));
            await Execute(connection, "INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES(4,1,'',0); INSERT INTO MovieGenres(MovieId,GenreId) VALUES(4,1); INSERT INTO MovieStudios(MovieId,StudioId,RelationType) VALUES(4,1,'Studio')");
        }

        MediaPageDto complete = await SearchByMetadataStatus("complete");
        MediaPageDto incomplete = await SearchByMetadataStatus("incomplete");
        MediaPageDto unscraped = await SearchByMetadataStatus("unscraped");

        Assert.Equal([4], complete.Items.Select(item => item.DataId).ToArray());
        Assert.Equal("已同步", complete.Items.Single().MetadataStatus.Label);
        Assert.Equal([1, 2, 3], incomplete.Items.Select(item => item.DataId).Order().ToArray());
        Assert.All(incomplete.Items, item => Assert.Equal("缺少信息", item.MetadataStatus.Label));
        Assert.Equal([5], unscraped.Items.Select(item => item.DataId).ToArray());
        Assert.Equal("未同步", unscraped.Items.Single().MetadataStatus.Label);
    }

    [Fact]
    public async Task PersonalRecommendationsUsePositiveHistoryExplainSimilarityAndExcludeDuplicates()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt) VALUES(4,'LIKE-004','可能喜欢',1,'complete','Test',$at,$at,$at),(5,'SONE-104','重复番号',1,'complete','Test',$at,$at,$at),(6,'MISSING-006','文件缺失',1,'complete','Test',$at,$at,$at)", ("$at", At));
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(4,1,'C:\\media\\LIKE-004.mp4','c:\\media\\like-004.mp4','LIKE-004.mp4',1,'Video','Local',1,'Present',0,$at,$at),(5,1,'C:\\media\\SONE-104-duplicate.mp4','c:\\media\\sone-104-duplicate.mp4','SONE-104-duplicate.mp4',1,'Video','Local',1,'Present',0,$at,$at),(6,1,'C:\\media\\MISSING-006.mp4','c:\\media\\missing-006.mp4','MISSING-006.mp4',1,'Video','Local',1,'Missing',0,$at,$at)", ("$at", At));
            await Execute(connection, "INSERT INTO Actors(Id,Name,NormalizedName,LegacySource,CreatedAt,UpdatedAt) VALUES(3,'共同演员','共同演员','Test',$at,$at); INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES(1,3,'',1),(4,1,'',0),(4,3,'',1); INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES(4,1,$at),(4,2,$at); INSERT INTO MovieGenres(MovieId,GenreId) VALUES(4,1); INSERT INTO MovieStudios(MovieId,StudioId,RelationType) VALUES(4,1,'Studio'); INSERT INTO MovieSeries(MovieId,SeriesId,SortOrder) VALUES(4,1,0); INSERT INTO MovieDirectors(MovieId,DirectorId) VALUES(4,1)", ("$at", At));
        }

        IReadOnlyList<PersonalRecommendationDto> result = await ProductReader.ReadPersonalRecommendationsAsync(Database, "http://localhost");

        PersonalRecommendationDto recommendation = Assert.Single(result);
        Assert.Equal(4, recommendation.Item.DataId);
        Assert.Contains(recommendation.Reasons, r => r.StartsWith("同演员偏好", StringComparison.Ordinal));
        Assert.Contains(recommendation.Reasons, r => r.StartsWith("相似标签", StringComparison.Ordinal));
        Assert.Contains(recommendation.Reasons, r => r.StartsWith("同系列", StringComparison.Ordinal));
        Assert.True(recommendation.Score >= 60);
        Assert.DoesNotContain(result, item => item.Item.DataId is 5 or 6);
    }

    [Fact]
    public async Task PersonalRecommendationsAreEmptyWithoutPositiveHistory()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "DELETE FROM UserMovieState");
        }

        IReadOnlyList<PersonalRecommendationDto> result = await ProductReader.ReadPersonalRecommendationsAsync(Database, "http://localhost");

        Assert.Empty(result);
    }

    [Fact]
    public async Task PersonalRecommendationDuplicateIndexesPreserveCandidateSemantics()
    {
        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, """
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt) VALUES
                    (10,NULL,'null code',1,'complete','Test',$at,$at,$at),
                    (11,'','empty code',1,'complete','Test',$at,$at,$at),
                    (12,' Code-Case ','code owner',1,'complete','Test',$at,$at,$at),
                    (13,'code-case','code duplicate',1,'complete','Test',$at,$at,$at),
                    (14,'unique-14','hash duplicate',1,'complete','Test',$at,$at,$at),
                    (15,'same-code','same code owner',1,'complete','Test',$at,$at,$at),
                    (16,' SAME-CODE ','same code duplicate',1,'complete','Test',$at,$at,$at),
                    (17,'hash-owner','hash owner',1,'complete','Test',$at,$at,$at),
                    (18,'hash-other','hash duplicate case',1,'complete','Test',$at,$at,$at),
                    (19,'primary-owner','primary video',1,'complete','Test',$at,$at,$at),
                    (20,'missing-video','missing video',1,'complete','Test',$at,$at,$at)
                """, ("$at", At));
            await Execute(connection, """
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,FileHash,DurationSeconds,CreatedAt,UpdatedAt) VALUES
                    (10,1,'C:\\media\\10.mp4','c:\\media\\10.mp4','10.mp4',1,'Video','Local',1,'Present',NULL,0,$at,$at),
                    (11,1,'C:\\media\\11.mp4','c:\\media\\11.mp4','11.mp4',1,'Video','Local',1,'Present','',0,$at,$at),
                    (12,1,'C:\\media\\12.mp4','c:\\media\\12.mp4','12.mp4',1,'Video','Local',1,'Present',' Hash-Case ',0,$at,$at),
                    (13,1,'C:\\media\\13.mp4','c:\\media\\13.mp4','13.mp4',1,'Video','Local',1,'Present','unique-13',0,$at,$at),
                    (14,1,'C:\\media\\14.mp4','c:\\media\\14.mp4','14.mp4',1,'Video','Local',1,'Present','hash-case',0,$at,$at),
                    (15,1,'C:\\media\\15.mp4','c:\\media\\15.mp4','15.mp4',1,'Video','Local',1,'Present','hash-15',0,$at,$at),
                    (16,1,'C:\\media\\16.mp4','c:\\media\\16.mp4','16.mp4',1,'Video','Local',1,'Present','hash-16',0,$at,$at),
                    (17,1,'C:\\media\\17.mp4','c:\\media\\17.mp4','17.mp4',1,'Video','Local',1,'Present',' SAME-HASH ',0,$at,$at),
                    (18,1,'C:\\media\\18.mp4','c:\\media\\18.mp4','18.mp4',1,'Video','Local',1,'Present','same-hash',0,$at,$at),
                    (19,1,'C:\\media\\19-primary.mp4','c:\\media\\19-primary.mp4','19-primary.mp4',1,'Video','Local',1,'Present','hash-19',0,$at,$at),
                    (19,1,'C:\\media\\19-extra.mp4','c:\\media\\19-extra.mp4','19-extra.mp4',1,'Video','Local',0,'Present','hash-extra',0,$at,$at),
                    (20,1,'C:\\media\\20.mp4','c:\\media\\20.mp4','20.mp4',1,'Video','Local',1,'Missing','hash-20',0,$at,$at)
                """, ("$at", At));
            await Execute(connection, """
                INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder)
                SELECT Id,1,'',0 FROM Movies WHERE Id BETWEEN 10 AND 20;
                """);
        }

        string[] before;
        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, "DROP INDEX IF EXISTS IX_Movies_NormalizedCodeExpression; DROP INDEX IF EXISTS IX_MediaFiles_NormalizedFileHashExpression;");
            before = (await CandidateRowsAsync(connection)).Select(row => $"{row.MovieId}:{row.Code}:{row.FileHash}").ToArray();
        }
        SqliteConnection.ClearAllPools();
        IReadOnlyList<PersonalRecommendationDto> resultBefore = await ProductReader.ReadPersonalRecommendationsAsync(Database, "http://localhost", 24);

        await using (SqliteConnection restore = await Open()) {
            await Execute(restore, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", "0024_PersonalRecommendationDuplicateIndexes.sql")));
        }
        SqliteConnection.ClearAllPools();
        string[] after;
        await using (SqliteConnection connection = await Open())
            after = (await CandidateRowsAsync(connection)).Select(row => $"{row.MovieId}:{row.Code}:{row.FileHash}").ToArray();
        IReadOnlyList<PersonalRecommendationDto> resultAfter = await ProductReader.ReadPersonalRecommendationsAsync(Database, "http://localhost", 24);

        Assert.Equal(before, after);
        Assert.Contains(before, row => row.StartsWith("10:", StringComparison.Ordinal));
        Assert.Contains(before, row => row.StartsWith("11:", StringComparison.Ordinal));
        Assert.DoesNotContain(before, row => row.StartsWith("13:", StringComparison.Ordinal));
        Assert.DoesNotContain(before, row => row.StartsWith("16:", StringComparison.Ordinal));
        Assert.DoesNotContain(before, row => row.StartsWith("18:", StringComparison.Ordinal));
        Assert.DoesNotContain(before, row => row.StartsWith("20:", StringComparison.Ordinal));
        Assert.Equal(resultBefore.Select(item => (item.Item.DataId, item.Score)), resultAfter.Select(item => (item.Item.DataId, item.Score)));
    }

    [Fact]
    public async Task PersonalRecommendationExplainUsesExpressionIndexesForDuplicateChecks()
    {
        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, "DROP INDEX IF EXISTS IX_Movies_NormalizedCodeExpression; DROP INDEX IF EXISTS IX_MediaFiles_NormalizedFileHashExpression;");
            string before = await ExplainAsync(connection, CandidateExplainSql);
            output.WriteLine($"RECOMMENDATION_PLAN_BEFORE={before}");
            Assert.Contains("SCAN", before, StringComparison.OrdinalIgnoreCase);

            await Execute(connection, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", "0024_PersonalRecommendationDuplicateIndexes.sql")));
            string after = await ExplainAsync(connection, CandidateExplainSql);
            Assert.Contains("IX_Movies_NormalizedCodeExpression", after, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("IX_MediaFiles_NormalizedFileHashExpression", after, StringComparison.OrdinalIgnoreCase);
            output.WriteLine($"RECOMMENDATION_PLAN_AFTER={after}");
        }
    }

    [Fact]
    public async Task PersonalRecommendation2383MovieFixtureMeetsLatencyTargets()
    {
        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, """
                WITH RECURSIVE seq(id) AS (SELECT 4 UNION ALL SELECT id+1 FROM seq WHERE id<2383)
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt)
                SELECT id,'BENCH-'||id,'Benchmark '||id,0,1,'complete','Test',$at,$at,$at FROM seq;
                """, ("$at", At));
            await Execute(connection, """
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,FileHash,DurationSeconds,CreatedAt,UpdatedAt)
                SELECT Id,1,'C:\\media\\BENCH-'||Id||'.mp4','c:\\media\\bench-'||Id||'.mp4','BENCH-'||Id||'.mp4',1,'Video','Local',1,'Present',NULL,0,$at,$at
                  FROM Movies WHERE Id>=4;
                INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) SELECT Id,1,'',0 FROM Movies WHERE Id>=4;
                """, ("$at", At));
        }

        SqliteConnection.ClearAllPools();
        Stopwatch cold = Stopwatch.StartNew();
        _ = await ProductReader.ReadPersonalRecommendationsAsync(Database, "http://localhost");
        cold.Stop();
        Stopwatch warm = Stopwatch.StartNew();
        _ = await ProductReader.ReadPersonalRecommendationsAsync(Database, "http://localhost");
        warm.Stop();

        List<double> runs = [];
        for (int i = 0; i < 20; i++) {
            Stopwatch timer = Stopwatch.StartNew();
            IReadOnlyList<PersonalRecommendationDto> result = await ProductReader.ReadPersonalRecommendationsAsync(Database, "http://localhost");
            timer.Stop();
            Assert.NotEmpty(result);
            runs.Add(timer.Elapsed.TotalMilliseconds);
        }
        double p50 = Percentile(runs, 0.50), p95 = Percentile(runs, 0.95), max = runs.Max();
        output.WriteLine($"RECOMMENDATION_PERF movies=2383 coldMs={cold.Elapsed.TotalMilliseconds:F2} warmMs={warm.Elapsed.TotalMilliseconds:F2} p50Ms={p50:F2} p95Ms={p95:F2} maxMs={max:F2}");
        Assert.True(p50 < 200, $"p50 total latency was {p50:F2}ms");
        Assert.True(p95 < 500, $"p95 total latency was {p95:F2}ms");
        Assert.True(max < 1000, $"max total latency was {max:F2}ms");
    }

    [Fact]
    public async Task PersonalRecommendationsDoNotBlockConcurrentSettingsLibrariesAndSearchReads()
    {
        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, "WITH RECURSIVE seq(id) AS (SELECT 4 UNION ALL SELECT id+1 FROM seq WHERE id<2383) INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt) SELECT id,'CONC-'||id,'Concurrent '||id,0,1,'complete','Test',$at,$at,$at FROM seq", ("$at", At));
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,FileHash,DurationSeconds,CreatedAt,UpdatedAt) SELECT Id,1,'C:\\media\\CONC-'||Id||'.mp4','c:\\media\\conc-'||Id||'.mp4','CONC-'||Id||'.mp4',1,'Video','Local',1,'Present',NULL,0,$at,$at FROM Movies WHERE Id>=4", ("$at", At));
            await Execute(connection, "INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) SELECT Id,1,'',0 FROM Movies WHERE Id>=4");
        }

        SettingsSaveCoordinator settings = new(Database, root, Path.Combine(root, "legacy.db"),
            new MetadataProviderSettingsService(Database),
            new NfoService(Database, new MediaStoragePathResolver(Database, root)),
            new PlaybackSettingsService(Database, Path.Combine(root, "legacy.db")));
        Task<TimeSpan> recommendation = MeasureAsync(ProductReader.ReadPersonalRecommendationsAsync(Database, "http://localhost"));
        Task<TimeSpan> settingsRead = MeasureAsync(settings.ReadAsync());
        Task<TimeSpan> librariesRead = MeasureAsync(ProductReader.ReadLibrariesAsync(Database));
        Task<TimeSpan> searchRead = MeasureAsync(ProductReader.AdvancedSearchAsync(Database, "http://localhost", "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, "newest", 24, 0));
        TimeSpan[] timings = await Task.WhenAll(recommendation, settingsRead, librariesRead, searchRead);
        output.WriteLine($"RECOMMENDATION_CONCURRENCY recommendationMs={timings[0].TotalMilliseconds:F2} settingsMs={timings[1].TotalMilliseconds:F2} librariesMs={timings[2].TotalMilliseconds:F2} searchMs={timings[3].TotalMilliseconds:F2}");
        Assert.InRange(timings[1].TotalMilliseconds, 0, 500);
        Assert.InRange(timings[2].TotalMilliseconds, 0, 500);
        Assert.InRange(timings[3].TotalMilliseconds, 0, 500);
    }

    [Fact]
    public async Task HealthFilterAndUserFilterAreCombined()
    {
        MediaPageDto result = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "ABP", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "missing-director", null, "newest", 24, 0);

        Assert.Equal([3], result.Items.Select(item => item.DataId).ToArray());
    }

    [Fact]
    public async Task FileStatusMissingIncludesMoviesWithMissingMediaAndZeroMediaFiles()
    {
        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, """
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt)
                VALUES (501,'MISS-501','Missing File',0,1,'complete','Test',$at,$at,$at),
                       (502,'MISS-502','Zero MediaFiles',0,1,'complete','Test',$at,$at,$at),
                       (503,'PRES-503','Present File',0,1,'complete','Test',$at,$at,$at);
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,FileHash,DurationSeconds,CreatedAt,UpdatedAt)
                VALUES (501,1,'C:\\media\\MISS-501.mp4','c:\\media\\miss-501.mp4','MISS-501.mp4',1,'Video','Local',1,'Missing',NULL,0,$at,$at),
                       (503,1,'C:\\media\\PRES-503.mp4','c:\\media\\pres-503.mp4','PRES-503.mp4',1,'Video','Local',1,'Present',NULL,0,$at,$at);
                INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating)
                VALUES (501,1,1,0,0,$at,1),
                       (502,1,1,0,0,$at,1),
                       (503,1,5,0,0,$at,1);
                """, ("$at", At));
        }

        MediaPageDto result = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "", null, null, null, null, null, null, true, null, 0, "all", "all", "missing", "all", null, "newest", 24, 0);

        long[] ids = result.Items.Select(item => item.DataId).Order().ToArray();
        Assert.Equal([501L, 502L], ids);
    }

    [Fact]
    public async Task RecentDaysFilterReturnsOnlyRecentlyImportedMovies()
    {
        string twoDaysAgo = DateTimeOffset.UtcNow.AddDays(-2).ToString("O");
        string fiveDaysAgoZ = DateTimeOffset.UtcNow.AddDays(-5).ToString("yyyy-MM-ddTHH:mm:ssZ");
        string twelveDaysAgo = DateTimeOffset.UtcNow.AddDays(-12).ToString("O");
        string oldAt = "2020-01-01T00:00:00Z";

        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, "UPDATE Movies SET CreatedAt=$old, UpdatedAt=$old, ImportedAt=$old WHERE Id IN (1,2,3)", ("$old", oldAt));
            await Execute(connection, """
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt)
                VALUES (601,'REC-601','Two Days Ago',0,1,'complete','Test',$two,$two,$two),
                       (602,'REC-602','Five Days Ago Fallback',0,1,'complete','Test',$five,$five,''),
                       (603,'REC-603','Twelve Days Ago',0,1,'complete','Test',$twelve,$twelve,$twelve);
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,FileHash,DurationSeconds,CreatedAt,UpdatedAt)
                VALUES (601,1,'C:\media\REC-601.mp4','c:\media\rec-601.mp4','REC-601.mp4',1,'Video','Local',1,'Present',NULL,0,$two,$two),
                       (602,1,'C:\media\REC-602.mp4','c:\media\rec-602.mp4','REC-602.mp4',1,'Video','Local',1,'Present',NULL,0,$five,$five),
                       (603,1,'C:\media\REC-603.mp4','c:\media\rec-603.mp4','REC-603.mp4',1,'Video','Local',1,'Present',NULL,0,$twelve,$twelve);
                """, ("$two", twoDaysAgo), ("$five", fiveDaysAgoZ), ("$twelve", twelveDaysAgo));
        }

        MediaPageDto page = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, "newest", 24, 0, recentDays: 7);
        Assert.Equal(2, page.Total);
        Assert.Equal([601L, 602L], page.Items.Select(item => item.DataId).Order().ToArray());

        IReadOnlyList<long> ids = await ProductReader.ReadAdvancedSearchMovieIdsAsync(Database,
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, "newest", recentDays: 7);
        Assert.Equal([601L, 602L], ids.Order().ToArray());

        RandomMovieDto random = await ProductReader.ReadRandomMovieAsync(Database, "http://localhost",
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, "newest", 24, recentDays: 7);
        Assert.Equal(2, random.Total);
        Assert.Equal([601L, 602L], random.Items.Select(item => item.DataId).Order().ToArray());

        NeighborsDto neighbors = await ProductReader.ReadNeighborsAsync(Database, 601,
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, "newest", recentDays: 7);
        Assert.Null(neighbors.PreviousId);
        Assert.Equal(602L, neighbors.NextId);
    }

    [Fact]
    public async Task MetadataHealthAnalysisReturnsAndCachesCompleteResult()
    {
        var service = new MetadataHealthAnalysisService(Database, new MediaStoragePathResolver(Database, root));

        MetadataHealthSummary result = await service.GetAsync();
        MetadataHealthAnalysisState state = service.GetState();

        Assert.Equal(3, result.TotalMovies);
        Assert.False(state.Running);
        Assert.False(state.Invalidated);
        Assert.Same(result, state.Result);
    }

    [Fact]
    public async Task MetadataHealthSnapshotPersistsAndRejectsCorruptOrForeignState()
    {
        MetadataHealthAnalysisService first = new(Database, new MediaStoragePathResolver(Database, root));
        MetadataHealthSummary result = await first.GetAsync();
        string snapshotPath = Path.Combine(root, "cache", "dashboard-snapshot.json");
        await WaitForFileAsync(snapshotPath);
        string firstPersisted = await File.ReadAllTextAsync(snapshotPath);
        using JsonDocument firstDocument = JsonDocument.Parse(firstPersisted);
        string previousGeneratedAt = firstDocument.RootElement.GetProperty("GeneratedAt").GetString()!;

        MetadataHealthAnalysisService restarted = new(Database, new MediaStoragePathResolver(Database, root));
        Assert.Equal(result.TotalMovies, restarted.TryGetSnapshot()?.TotalMovies);
        Assert.Equal(result.TotalMovies, restarted.GetState().Result?.TotalMovies);
        await WaitForSnapshotRefreshAsync(snapshotPath, previousGeneratedAt);

        string original = await File.ReadAllTextAsync(snapshotPath);
        await File.WriteAllTextAsync(snapshotPath, "{");
        Assert.Null(new MetadataHealthAnalysisService(Database, new MediaStoragePathResolver(Database, root)).TryGetSnapshot());

        await File.WriteAllTextAsync(snapshotPath, original.Replace("\"SchemaVersion\":1", "\"SchemaVersion\":999", StringComparison.Ordinal));
        Assert.Null(new MetadataHealthAnalysisService(Database, new MediaStoragePathResolver(Database, root)).TryGetSnapshot());

        using JsonDocument savedSnapshot = JsonDocument.Parse(original);
        string currentVersion = savedSnapshot.RootElement.GetProperty("AppVersion").GetString()!;
        string[] versionParts = currentVersion.Split('.');
        string compatibleVersion = $"{versionParts[0]}.{versionParts[1]}.{(versionParts[2] == "9" ? "8" : "9")}";
        string compatibleSnapshot = original.Replace($"\"AppVersion\":\"{currentVersion}\"",
            $"\"AppVersion\":\"{compatibleVersion}\"", StringComparison.Ordinal);
        await File.WriteAllTextAsync(snapshotPath, compatibleSnapshot);
        Assert.NotNull(new MetadataHealthAnalysisService(Database, new MediaStoragePathResolver(Database, root)).TryGetSnapshot());

        await File.WriteAllTextAsync(snapshotPath, original.Replace($"\"AppVersion\":\"{currentVersion}\"",
            "\"AppVersion\":\"0.0.1\"", StringComparison.Ordinal));
        Assert.Null(new MetadataHealthAnalysisService(Database, new MediaStoragePathResolver(Database, root)).TryGetSnapshot());

        string alternateRoot = Path.Combine(root, "alternate");
        Directory.CreateDirectory(Path.Combine(alternateRoot, "cache"));
        string alternateDatabase = Path.Combine(alternateRoot, "test.db");
        File.Copy(Database, alternateDatabase);
        await File.WriteAllTextAsync(Path.Combine(alternateRoot, "cache", "dashboard-snapshot.json"), original);
        Assert.Null(new MetadataHealthAnalysisService(alternateDatabase, new MediaStoragePathResolver(alternateDatabase, alternateRoot)).TryGetSnapshot());
    }

    [Fact]
    public async Task MetadataHealthSnapshotWriteFailureDoesNotFailDashboardData()
    {
        string blockedRoot = Path.Combine(root, "blocked-snapshot");
        Directory.CreateDirectory(Path.Combine(blockedRoot, "cache", "dashboard-snapshot.json"));
        string database = Path.Combine(blockedRoot, "test.db");
        File.Copy(Database, database);
        MetadataHealthAnalysisService service = new(database, new MediaStoragePathResolver(database, blockedRoot));

        MetadataHealthSummary result = await service.GetAsync();

        Assert.Equal(3, result.TotalMovies);
        Assert.Equal(3, service.TryGetSnapshot()?.TotalMovies);
    }

    [Fact]
    public async Task DashboardForcedRefreshReturnsUpdatedRatingsInsteadOfPreviousSnapshot()
    {
        MetadataHealthAnalysisService health = new(Database, new MediaStoragePathResolver(Database, root));
        await health.GetAsync();
        DashboardSnapshotService service = new(Database, "http://localhost", health, root);
        Assert.Equal(3, (await service.GetSnapshotAsync(true))!.FavoriteCount);
        int fullRefreshCount = service.RefreshCountForTests;
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "UPDATE UserMovieState SET HasUserRating=0,UserRating=0 WHERE MovieId=1");
        }
        Assert.Equal(2, (await service.GetUserStateSnapshotAsync())!.FavoriteCount);
        Assert.Equal(fullRefreshCount, service.RefreshCountForTests);
        Assert.Equal(2, (await service.GetSnapshotAsync(true))!.FavoriteCount);
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "UPDATE UserMovieState SET HasUserRating=1,UserRating=5 WHERE MovieId=1");
        }
        Assert.Equal(3, (await service.GetSnapshotAsync(true))!.FavoriteCount);
    }

    [Fact]
    public async Task DashboardReturnsExistingSnapshotWhileRevisionRefreshRuns()
    {
        MetadataHealthAnalysisService health = new(Database, new MediaStoragePathResolver(Database, root));
        await health.GetAsync();
        DashboardSnapshotService service = new(Database, "http://localhost", health, root);
        Assert.Equal(3, (await service.GetSnapshotAsync(true))!.FavoriteCount);

        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "UPDATE UserMovieState SET HasUserRating=0,UserRating=0 WHERE MovieId=1");
        }

        DashboardDto? stale = await service.GetSnapshotAsync(false).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.NotNull(stale);
        Assert.Equal(3, stale!.FavoriteCount);
        Assert.Equal(2, (await service.GetSnapshotAsync(true))!.FavoriteCount);
    }

    [Fact]
    public async Task DashboardCacheFileInventoryCompletesOutsideTheResponseAndUpdatesTheSnapshot()
    {
        string missingCache = Path.Combine(root, "missing-card-cache.jpg");
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, """
                INSERT INTO ImageCacheEntries(MovieId,SourceImagePath,CachePath,CacheKind,CreatedAt)
                VALUES(1,$path,$path,'CardThumbnail',$at)
                """, ("$path", missingCache), ("$at", At));
        }
        MetadataHealthAnalysisService health = new(Database, new MediaStoragePathResolver(Database, root));
        MetadataHealthSummary healthSnapshot = await health.GetAsync();
        Assert.Equal(1, (await ProductReader.ReadDashboardAsync(Database, "http://localhost", healthSnapshot))
            .Maintenance.CacheProblems);

        DashboardSnapshotService service = new(Database, "http://localhost", health, root);
        DashboardDto first = (await service.GetSnapshotAsync(true))!;
        Assert.True(first.Maintenance.CacheProblems is null or 1);
        Task? inventory = service.CacheFileCheckTaskForTests;
        if (inventory is not null) await inventory;
        Assert.Equal(1, service.GetSnapshotAndRefresh(false)!.Maintenance.CacheProblems);
        Assert.Equal(1, (await service.GetSnapshotAsync(true))!.Maintenance.CacheProblems);
    }

    [Fact]
    public async Task DashboardRestartRefreshesCountsWhileResourceAnalysisIsStarting()
    {
        MetadataHealthAnalysisService health = new(Database, new MediaStoragePathResolver(Database, root));
        await health.GetAsync();
        DashboardSnapshotService first = new(Database, "http://localhost", health, root);
        Assert.Equal(3, (await first.GetSnapshotAsync(true))!.FavoriteCount);
        await WaitForFileAsync(Path.Combine(root, "cache", "dashboard-response-snapshot.json"));
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "UPDATE UserMovieState SET HasUserRating=0,UserRating=0,PlayCount=1 WHERE MovieId=1");
        }
        MetadataHealthAnalysisService coldHealth = new(Database, new MediaStoragePathResolver(Database, root), Path.Combine(root, "cold-health"));
        Assert.Null(coldHealth.TryGetSnapshot());
        DashboardSnapshotService restarted = new(Database, "http://localhost", coldHealth, root);
        try {
            DashboardDto refreshed = (await restarted.GetSnapshotAsync(true))!;
            Assert.Equal(2, refreshed.FavoriteCount);
            Assert.Equal(3, refreshed.PlayedCount);
        } finally {
            coldHealth.Cancel();
            await coldHealth.GetAsync();
        }
    }

    [Fact]
    public async Task DashboardTwentyConcurrentGetsUseOneRefreshAndPersistOnlyAfterBuild()
    {
        MetadataHealthAnalysisService health = new(Database, new MediaStoragePathResolver(Database, root));
        await health.GetAsync();
        DashboardSnapshotService first = new(Database, "http://localhost", health, root);
        DashboardDto?[] pending = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => first.GetSnapshotAndRefresh(false))));
        Assert.All(pending, item => Assert.Null(item));
        Task? build = first.RefreshTaskForTests;
        if (build is not null) await build;
        Task? cacheInventory = first.CacheFileCheckTaskForTests;
        if (cacheInventory is not null) await cacheInventory;
        DashboardDto? completed = first.GetSnapshotAndRefresh(false);
        Assert.NotNull(completed);
        Assert.Equal(1, first.RefreshCountForTests);
        string path = Path.Combine(root, "cache", "dashboard-response-snapshot.json");
        await WaitForFileAsync(path);
        Stopwatch timer = Stopwatch.StartNew();
        DashboardDto?[] cached = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => first.GetSnapshotAndRefresh(false))));
        timer.Stop();
        Assert.All(cached, item => Assert.Same(completed, item));
        Assert.True(timer.Elapsed < TimeSpan.FromMilliseconds(500));
        Assert.Equal(1, first.RefreshCountForTests);
        DashboardSnapshotService restarted = new(Database, "http://localhost", health, root);
        Assert.NotNull(restarted.GetSnapshotAndRefresh(false));
    }

    [Fact]
    public async Task ActorDetailTicketAndImageHttpChainSkipsMissingImageWithinSession()
    {
        ResourceAccessTicketService tickets = new();
        ImageAssetService images = new(Database, root);
        int imageRequests = 0;
        int ticketRequests = 0;
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication app = builder.Build();
        app.MapGet("/api/actors/{id:long}", async (long id) => await ProductReader.ReadActorAsync(Database, id));
        app.MapGet("/api/resources/actor/{id:long}/image-ticket", async (long id, CancellationToken token) => {
            Interlocked.Increment(ref ticketRequests);
            return await ImageTicketHttp.IssueAsync("actor", id, tickets, images, token);
        });
        app.MapGet("/api/actors/{id:long}/image", () => { Interlocked.Increment(ref imageRequests); return Results.NotFound(); });
        await app.StartAsync();
        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };
        try {
            HashSet<long> noImageActors = [];
            for (int visit = 0; visit < 3; visit++) {
                using JsonDocument actor = JsonDocument.Parse(await client.GetStringAsync("/api/actors/1"));
                long id = actor.RootElement.GetProperty("id").GetInt64();
                if (noImageActors.Contains(id)) continue;
                using JsonDocument ticket = JsonDocument.Parse(await client.GetStringAsync($"/api/resources/actor/{id}/image-ticket"));
                if (!ticket.RootElement.GetProperty("hasImage").GetBoolean()) { noImageActors.Add(id); continue; }
                await client.GetAsync($"/api/actors/{id}/image");
            }
            Assert.Equal(1, ticketRequests);
            Assert.Equal(0, imageRequests);
        } finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task MetadataHealthInvalidationKeepsPreviousCompleteResult()
    {
        var service = new MetadataHealthAnalysisService(Database, new MediaStoragePathResolver(Database, root));
        MetadataHealthSummary result = await service.GetAsync();

        service.Invalidate();
        MetadataHealthAnalysisState state = service.GetState();

        Assert.True(state.Invalidated);
        Assert.Same(result, state.Result);
    }

    [Fact]
    public async Task MetadataHealthCacheInvalidatesAfterDatabaseWrite()
    {
        var service = new MetadataHealthAnalysisService(Database, new MediaStoragePathResolver(Database, root));
        await service.GetAsync();
        await Task.Delay(20);
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "UPDATE Movies SET UpdatedAt=$at WHERE Id=1", ("$at", DateTimeOffset.UtcNow.ToString("O")));
        }

        Assert.True(service.GetState().Invalidated);
    }

    [Fact]
    public async Task MetadataHealthReaderHonorsCancellationBetweenQueries()
    {
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress<(string Stage, int Completed, int Total)>(_ => cancellation.Cancel());

        MediaStorageSettingsDto storage = await new MediaStoragePathResolver(Database, root).GetSettingsAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MetadataHealthReader.ReadAsync(Database, storage, progress, cancellation.Token));
    }

    [Fact]
    public async Task FilteredMovieIdsIgnoreWallPaging()
    {
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        for (int id = 4; id <= 30; id++) {
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt) VALUES($id,$code,$code,0,0,'pending','Test',$at,$at,$at)",
                ("$id", id), ("$code", $"PAGE-{id:000}"), ("$at", At));
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES($movie,1,$path,$path,$name,1,'Video','Local',1,'Present',0,$at,$at)",
                ("$movie", id), ("$path", $"C:\\media\\PAGE-{id:000}.mp4"), ("$name", $"PAGE-{id:000}.mp4"), ("$at", At));
        }

        MediaPageDto page = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", 1, "newest", 24, 0);
        IReadOnlyList<long> ids = await ProductReader.ReadAdvancedSearchMovieIdsAsync(Database,
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", 1, "newest");

        Assert.Equal(24, page.Items.Count);
        Assert.Equal(29, ids.Count);
    }

    [Fact]
    public async Task NeighborsStayInsideFavoriteWallScope()
    {
        NeighborsDto result = await ProductReader.ReadNeighborsAsync(Database, 1,
            "", null, null, null, null, null, null, true, null, 0, "all", "all", "all", "all", null, "newest");

        Assert.Equal(2, result.PreviousId);
        Assert.Null(result.NextId);
    }

    [Fact]
    public async Task FavoriteViewsUseRatingAndLeaveLegacyFavoriteOnlyStateUntouched()
    {
        await using (var connection = await Open())
            await Execute(connection, "UPDATE UserMovieState SET IsFavorite=1,UserRating=0,HasUserRating=0 WHERE MovieId=2");

        MediaPageDto favorites = await ProductReader.ReadCollectionAsync(Database, "http://localhost", "favorites", 24, 0);
        MovieDetailDto legacy = (await ProductReader.ReadMovieAsync(Database, "http://localhost", 2))!;
        await using var verify = await Open();
        long oldFavorite = await ScalarAsync(verify, "SELECT IsFavorite FROM UserMovieState WHERE MovieId=2");

        Assert.Equal([1L, 3L], favorites.Items.Select(item => item.DataId).Order().ToArray());
        Assert.False(legacy.Favorite);
        Assert.Equal(1, oldFavorite);
    }

    [Fact]
    public async Task NeighborsRespectCombinedWallFiltersAndSort()
    {
        NeighborsDto result = await ProductReader.ReadNeighborsAsync(Database, 1,
            "SONE", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", 1, "code");

        Assert.Null(result.PreviousId);
        Assert.Equal(2, result.NextId);
    }

    [Fact]
    public async Task DuplicateCodeSearchAndWallPreferPresentMovieRecords()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt) VALUES(50,'SONE-104','Missing legacy duplicate',0,1,'migrated','Jvedio5',$at,$at,$at)",
                ("$at", DateTimeOffset.UtcNow.AddDays(1).ToString("O")));
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(50,1,'C:\\old\\SONE-104.mp4','c:\\old\\sone-104.mp4','SONE-104.mp4',1,'Video','Local',1,'Missing',0,$at,$at)",
                ("$at", DateTimeOffset.UtcNow.AddDays(1).ToString("O")));
        }

        GlobalSearchDto global = await ProductReader.SearchAsync(Database, "http://localhost", "SONE-104", 10);
        MediaPageDto wall = await ProductReader.ReadVideosPageAsync(Database, "http://localhost", "SONE-104", "newest", 10, 0);

        Assert.Equal(1, global.Movies.First().DataId);
        Assert.Equal(1, wall.Items.First().DataId);
    }

    [Theory]
    [InlineData("ABP001", 3)]
    [InlineData("abp 001", 3)]
    [InlineData("S1", 1)]
    [InlineData("Office Long Hair", 1)]
    public async Task GlobalSearchUsesTheSameMetadataAndNormalizedCodeMatching(string query, long expectedMovieId)
    {
        GlobalSearchDto result = await ProductReader.SearchAsync(Database, "http://localhost", query, 10);

        Assert.Contains(result.Movies, item => item.DataId == expectedMovieId);
    }

    [Fact]
    public async Task WallCardsDoNotProbeNetworkResourcesForMetadataStatus()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection,
                "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt) VALUES(1,'Poster',$path,1,$at,$at)",
                ("$path", @"\\192.0.2.1\offline\poster.jpg"), ("$at", At));
        }

        MediaPageDto wall = await ProductReader.ReadVideosPageAsync(Database, "http://localhost", "SONE-104", "newest", 10, 0);

        MediaCardDto item = Assert.Single(wall.Items);
        Assert.NotNull(item.CoverUrl);
        Assert.False(item.MetadataStatus.Checks.Single(check => check.Key == "cover").Complete);
    }

    [Fact]
    public async Task FolderPageUsesSingleCharacterSqliteLikeEscape()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType,IsFolder) VALUES(3,'视频合集',1,2,$at,$at,'Local',1)", ("$at", At));
            await Execute(connection, "UPDATE MediaFiles SET LibraryId=3,FolderRelativePath='分类/SONE-104.mp4' WHERE Id=1");
        }

        FolderPageDto page = await ProductReader.ReadFolderPageAsync(Database, "http://localhost", 3, "分类", "name", 24, 0);

        Assert.Empty(page.Folders);
        Assert.Equal([1], page.Movies.Items.Select(item => item.DataId).ToArray());
    }

    [Fact]
    public async Task EntityListsReturnDistinctMovieCounts()
    {
        EntityPageDto directors = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "directors", "", "count", 24, 0);
        EntityPageDto series = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "series", "", "count", 24, 0);
        EntityPageDto movieTags = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "movie-tags", "", "count", 24, 0);
        EntityPageDto genres = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "genres", "", "count", 24, 0);
        EntityPageDto studios = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "studios", "", "count", 24, 0);

        Assert.Equal(1, directors.Items.Single(item => item.Name == "导演A").MovieCount);
        Assert.Equal(1, series.Items.Single(item => item.Name == "SONE").MovieCount);
        Assert.Equal(1, movieTags.Items.Single(item => item.Name == "长发").MovieCount);
        Assert.Equal(1, genres.Items.Single(item => item.Name == "办公室").MovieCount);
        Assert.Equal(1, studios.Items.Single(item => item.Name == "S1").MovieCount);
    }

    [Fact]
    public async Task StudioListCanBeScopedToLibraryAndSorted()
    {
        EntityPageDto scoped = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "studios", "", "count", 24, 0, libraryId: 1);
        EntityPageDto archived = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "studios", "", "count", 24, 0, libraryId: 2);
        EntityPageDto ascending = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "studios", "", "count-asc", 24, 0);

        Assert.Contains(scoped.Items, item => item.Name == "S1" && item.MovieCount == 1);
        Assert.DoesNotContain(archived.Items, item => item.Name == "S1");
        Assert.True(ascending.Items.First().MovieCount <= ascending.Items.Last().MovieCount);
    }

    [Fact]
    public async Task DirectorListCanBeSearchedScopedToLibraryAndSorted()
    {
        EntityPageDto searched = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "directors", "导演A", "count", 24, 0);
        EntityPageDto scoped = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "directors", "", "count", 24, 0, libraryId: 1);
        EntityPageDto archived = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "directors", "", "count", 24, 0, libraryId: 2);
        EntityPageDto descending = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "directors", "", "name-desc", 24, 0);

        Assert.Equal(["导演A"], searched.Items.Select(item => item.Name).ToArray());
        Assert.Contains(scoped.Items, item => item.Name == "导演A" && item.MovieCount == 1);
        Assert.Contains(scoped.Items, item => item.Name == "导演B" && item.MovieCount == 1);
        Assert.DoesNotContain(archived.Items, item => item.Name is "导演A" or "导演B");
        Assert.Equal(["导演B", "导演A"], descending.Items.Select(item => item.Name).ToArray());
    }

    [Fact]
    public async Task TagCategoriesDoNotFilterHistoricalTagsBySource()
    {
        EntityPageDto movieTags = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "movie-tags", "", "name", 24, 0);
        EntityPageDto customTags = await ProductReader.ReadEntitiesPageAsync(Database, "http://localhost", "tags", "", "name", 24, 0);

        Assert.Contains(movieTags.Items, item => item.Name == "长发");
        Assert.Contains(movieTags.Items, item => item.Name == "收藏候选");
        Assert.Contains(movieTags.Items, item => item.Name == "legacy stamp");
        Assert.Contains(movieTags.Items, item => item.Name == "space tag + alpha");
        Assert.DoesNotContain(movieTags.Items, item => item.Name == "已收藏");
        Assert.Contains(customTags.Items, item => item.Name == "收藏候选");
        Assert.Contains(customTags.Items, item => item.Name == "legacy stamp");
        Assert.Contains(customTags.Items, item => item.Name == "长发");
        Assert.Contains(customTags.Items, item => item.Name == "space tag + alpha");
        Assert.DoesNotContain(customTags.Items, item => item.Name == "新加入");
        Assert.DoesNotContain(customTags.Items, item => item.Name == "已收藏");
    }

    [Fact]
    public async Task CategoryFiltersComposeWithSearchAndFilterBar()
    {
        MediaPageDto director = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "评分>=4", null, null, 1, null, null, null, true, null, 0, "all", "all", "all", "all", null, "newest", 24, 0);
        MediaPageDto directorWithFilterBar = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "", null, null, 1, null, null, null, null, null, 0, "5", "all", "all", "all", null, "newest", 24, 0);
        MediaPageDto series = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "标签:长发", null, null, null, null, null, 1, null, null, 0, "all", "all", "all", "all", null, "newest", 24, 0);
        MediaPageDto movieTag = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "自定义标签:收藏候选", null, null, null, 1, null, null, null, null, 0, "all", "all", "all", "all", null, "newest", 24, 0);
        MediaPageDto genre = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "评分>=4", null, null, null, null, null, null, true, null, 0, "all", "all", "all", "all", null, "newest", 24, 0, genreId: 1);
        MediaPageDto studio = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "评分>=4", null, null, null, null, null, null, true, null, 0, "all", "all", "all", "all", null, "newest", 24, 0, studioId: 1);
        MediaPageDto studioWithFilterBar = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "", null, null, null, null, null, null, null, null, 0, "5", "all", "all", "all", 1, "newest", 24, 0, studioId: 1);

        Assert.Equal([1], director.Items.Select(item => item.DataId).ToArray());
        Assert.Empty(directorWithFilterBar.Items);
        Assert.Equal([1], series.Items.Select(item => item.DataId).ToArray());
        Assert.Equal([1], movieTag.Items.Select(item => item.DataId).ToArray());
        Assert.Equal([1], genre.Items.Select(item => item.DataId).ToArray());
        Assert.Equal([1], studio.Items.Select(item => item.DataId).ToArray());
        Assert.Empty(studioWithFilterBar.Items);
    }

    [Fact]
    public async Task ActorAndGenreFiltersUseReverseIndexesAtThreeThousandMovies()
    {
        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, "WITH RECURSIVE seq(id) AS (SELECT 4 UNION ALL SELECT id+1 FROM seq WHERE id<3003) INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt) SELECT id,'BENCH-'||id,'Benchmark '||id,0,0,'pending','Test',$at,$at,$at FROM seq", ("$at", At));
            await Execute(connection, "INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) SELECT Id,1,'',0 FROM Movies WHERE Id>=4 AND Id%10=0");
            await Execute(connection, "INSERT INTO MovieGenres(MovieId,GenreId) SELECT Id,1 FROM Movies WHERE Id>=4 AND Id%8=0");
        }

        string actorPlan = await ExplainAsync("SELECT COUNT(*) FROM Movies m WHERE EXISTS(SELECT 1 FROM MovieActors ma WHERE ma.MovieId=m.Id AND ma.ActorId=1)");
        string actorIndexedPlan = await ExplainAsync("SELECT COUNT(*) FROM Movies m WHERE m.Id IN (SELECT MovieId FROM MovieActors WHERE ActorId=1)");
        string genrePlan = await ExplainAsync("SELECT COUNT(*) FROM Movies m WHERE EXISTS(SELECT 1 FROM MovieGenres mg WHERE mg.MovieId=m.Id AND mg.GenreId=1)");
        string genreIndexedPlan = await ExplainAsync("SELECT COUNT(*) FROM Movies m WHERE m.Id IN (SELECT MovieId FROM MovieGenres WHERE GenreId=1)");
        await using (SqliteConnection verify = await Open()) {
            Assert.Equal(300, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE ActorId=1 AND MovieId>=4"));
            Assert.Equal(375, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieGenres WHERE GenreId=1 AND MovieId>=4"));
        }

        Assert.Contains("CORRELATED SCALAR SUBQUERY", actorPlan, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IX_MovieActors_ActorId", actorIndexedPlan);
        Assert.DoesNotContain("SCAN mg", genrePlan, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IX_MovieGenres_GenreId", genreIndexedPlan);
        output.WriteLine($"FILTER_QUERY_PLAN ACTOR_BEFORE={actorPlan}");
        output.WriteLine($"FILTER_QUERY_PLAN ACTOR_AFTER={actorIndexedPlan}");
        output.WriteLine($"FILTER_QUERY_PLAN GENRE_BEFORE={genrePlan}");
        output.WriteLine($"FILTER_QUERY_PLAN GENRE_AFTER={genreIndexedPlan}");

        Stopwatch actorTimer = Stopwatch.StartNew();
        MediaPageDto actors = await Filter(actorId: 1);
        actorTimer.Stop();
        Stopwatch genreTimer = Stopwatch.StartNew();
        MediaPageDto genres = await Filter(genreId: 1);
        genreTimer.Stop();

        Assert.Equal(301, actors.Total);
        Assert.Equal(376, genres.Total);
        output.WriteLine($"FILTER_QUERY_TOTAL ACTOR_MS={actorTimer.Elapsed.TotalMilliseconds:F2}");
        output.WriteLine($"FILTER_QUERY_TOTAL GENRE_MS={genreTimer.Elapsed.TotalMilliseconds:F2}");
        Assert.True(actorTimer.Elapsed < TimeSpan.FromSeconds(1), $"Actor filter took {actorTimer.ElapsedMilliseconds}ms. Before: {actorPlan} After: {actorIndexedPlan}");
        Assert.True(genreTimer.Elapsed < TimeSpan.FromSeconds(1), $"Genre filter took {genreTimer.ElapsedMilliseconds}ms. Before: {genrePlan} After: {genreIndexedPlan}");
    }

    [Fact]
    public async Task CategoryFiltersHandleSpecialCharacters()
    {
        MediaPageDto result = await ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "标签:space tag + alpha", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, "newest", 24, 0);

        Assert.Equal([1], result.Items.Select(item => item.DataId).ToArray());
    }

    [Fact]
    public async Task DuplicateResultsExposeOrganizerDisplayFieldsAndKeepReasons()
    {
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        await Execute(connection, "UPDATE Movies SET Code='DUP-001' WHERE Id IN (1,2)");
        await Execute(connection, "UPDATE MediaFiles SET FileSize=4096,ResolutionWidth=1920,ResolutionHeight=1080 WHERE Id=1");
        await Execute(connection, "UPDATE MediaFiles SET FileSize=1024,ResolutionWidth=1280,ResolutionHeight=720 WHERE Id=2");

        DuplicateResultsDto result = await ProductReader.ReadDuplicateResultsAsync(Database, "code", 10);

        DuplicateGroupDto group = Assert.Single(result.Groups);
        Assert.Equal("code", group.Rule);
        Assert.Equal(2, group.Count);
        DuplicateMovieDto movie = Assert.Single(group.Items, item => item.MovieId == 1);
        Assert.Equal("SONE-104.mp4", movie.FileName);
        Assert.Equal(4096, movie.FileSize);
        Assert.Equal(1920, movie.ResolutionWidth);
        Assert.Equal(1080, movie.ResolutionHeight);
        Assert.True(movie.Favorite);
        Assert.True(movie.UserRatingSet);
        Assert.False(string.IsNullOrWhiteSpace(movie.LibraryName));
        Assert.Equal("Local", movie.SourceType);
        Assert.Equal("建议保留", movie.Recommendation);
        Assert.Contains("分辨率最高", movie.RecommendationReasons);
        Assert.Contains("文件最大", movie.RecommendationReasons);
        Assert.Contains("收藏", movie.RecommendationReasons);
        Assert.Contains("已评分", movie.RecommendationReasons);
        Assert.Contains("元数据更完整", movie.RecommendationReasons);
    }

    [Fact]
    public async Task DuplicateRecommendationPrioritizesLmmOrganizedFile()
    {
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        await Execute(connection, "UPDATE Movies SET Code='DUP-002' WHERE Id IN (1,2)");
        await Execute(connection, "UPDATE MediaFiles SET RenamedByLmm=1,FileSize=1 WHERE Id=2");
        DuplicateResultsDto result = await ProductReader.ReadDuplicateResultsAsync(Database, "code", 10);
        DuplicateGroupDto group = Assert.Single(result.Groups);
        DuplicateMovieDto organized = Assert.Single(group.Items, item => item.MovieId == 2);
        Assert.Equal("建议保留", organized.Recommendation);
        Assert.Contains("已由 LMM 重命名/整理", organized.RecommendationReasons);
    }

    [Fact]
    public async Task DuplicateRecommendationSamePathOrHashPrefersRealCoverAndTagsOverHollowHigherResShell()
    {
        string imagesRoot = Path.Combine(root, "dup-visual-storage");
        string realPoster = Path.Combine(imagesRoot, "DUP-003", "DUP-003-poster.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(realPoster)!);
        await File.WriteAllBytesAsync(realPoster, [1, 2, 3, 4]);
        string hollowShot = Path.Combine(imagesRoot, "DUP-003-SHELL", "missing.jpg"); // does not exist on disk

        string sharedVideo = Path.Combine(root, "dup-shared.mp4");
        await File.WriteAllBytesAsync(sharedVideo, [9, 8, 7, 6]);
        string normVideo = Path.GetFullPath(sharedVideo);
        string at = DateTimeOffset.UtcNow.ToString("O");

        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "INSERT INTO Libraries(Id,Name,LibraryType,IsFolder,IsEnabled,SortOrder,CreatedAt,UpdatedAt) VALUES(10,'DupLib','Local',1,1,10,$at,$at)", ("$at", at));
            // 100: older entry with real physical cover & custom tag (0x0 pixels)
            // 101: newer hollow shell with 1920x1080 pixels and broken image DB row pointing to missing file
            await Execute(connection, """
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt)
                VALUES (100,'DUP-003','Real Cover Movie',0,1,'complete','Test',$at,$at,$at),
                       (101,'DUP-003','Hollow Shell Movie',0,0,'pending','Test',$at,$at,$at)
                """, ("$at", at));
            await Execute(connection, """
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,ResolutionWidth,ResolutionHeight,FileHash,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES (100,100,10,$vp,$vn,'dup-shared.mp4',4096,0,0,'samehash','Video','Local',1,'Present',$at,$at),
                       (101,101,10,$vp,$vn,'dup-shared.mp4',4096,1920,1080,'samehash','Video','Local',1,'Present',$at,$at)
                """, ("$vp", sharedVideo), ("$vn", normVideo), ("$at", at));
            await Execute(connection, """
                INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt)
                VALUES (100,'Poster',$real,1,$at,$at),
                       (101,'Screenshot',$hollow,1,$at,$at)
                """, ("$real", realPoster), ("$hollow", hollowShot), ("$at", at));
            await Execute(connection, "INSERT INTO Tags(Id,Name,NormalizedName,Source,CreatedAt,UpdatedAt) VALUES(90,'精挑','精挑','User',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES(100,90,$at)", ("$at", at));
        }

        DuplicateResultsDto pathResult = await ProductReader.ReadDuplicateResultsAsync(Database, "path", 10, imagesRoot);
        DuplicateGroupDto pathGroup = Assert.Single(pathResult.Groups, g => g.Items.Any(i => i.MovieId == 100));
        DuplicateMovieDto keepMovie = Assert.Single(pathGroup.Items, i => i.MovieId == 100);
        DuplicateMovieDto hollowMovie = Assert.Single(pathGroup.Items, i => i.MovieId == 101);
        Assert.Equal("建议保留", keepMovie.Recommendation);
        Assert.Contains("有封面/截图", keepMovie.RecommendationReasons);
        Assert.Contains("标签更完整", keepMovie.RecommendationReasons);
        Assert.Equal("待选择", hollowMovie.Recommendation);
        Assert.True(keepMovie.MetadataScore > hollowMovie.MetadataScore);
    }

    [Fact]
    public async Task RandomMovieUsesCurrentQueryScope()
    {
        await AssertRandomInSet(await RandomMovie(), [1, 2, 3]);
        await AssertRandomInSet(await RandomMovie(libraryId: 2), [3]);
        await AssertRandomInSet(await RandomMovie(favorite: true), [1, 2, 3]);
        await AssertRandomInSet(await RandomMovie(movieTagId: 1), [1]);
        await AssertRandomInSet(await RandomMovie(seriesId: 1), [1]);
        await AssertRandomInSet(await RandomMovie(studioId: 1), [1]);
        await AssertRandomInSet(await RandomMovie(customTagId: 2), [1]);
        await AssertRandomInSet(await RandomMovie(query: "ABP"), [3]);
        await AssertRandomInSet(await RandomMovie(ratingFilter: "5"), [3]);
        await AssertRandomInSet(await RandomMovie(query: "评分>=4", studioId: 1, favorite: true, libraryId: 1), [1]);
    }

    [Fact]
    public async Task RandomMovieHandlesEmptyAndSingleResultScopes()
    {
        RandomMovieDto empty = await RandomMovie(directorId: 999);
        RandomMovieDto single = await RandomMovie(query: "SONE-105");

        Assert.Null(empty.Item);
        Assert.Empty(empty.Items);
        Assert.Equal(0, empty.Total);
        Assert.Equal(2, single.Item?.DataId);
        Assert.Equal([2], single.Items.Select(item => item.DataId).ToArray());
        Assert.Equal(1, single.Total);
    }

    [Fact]
    public async Task FalseBooleanAndRatingComparisonAreApplied()
    {
        MediaPageDto result = await Search("未收藏 评分<4");

        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task InvalidStructuredConditionDoesNotThrow()
    {
        MediaPageDto result = await Search("评分>>4");

        Assert.Empty(result.Items);
        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task SmartOrganizationDuplicateCountUsesHandlingPageRules()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            // The handling page compares trimmed codes, not punctuation-stripped codes.
            await Execute(connection, "UPDATE Movies SET Code='SONE104' WHERE Id=2");
        }
        DuplicateResultsDto list = await ProductReader.ReadDuplicateResultsAsync(Database, "all", 100);
        SmartOrganizationReportDto summary = await SmartOrganizationReader.ReadAsync(Database, "duplicates", 500);
        Assert.Empty(list.Groups);
        Assert.Empty(summary.Issues);
        Assert.Equal(list.Groups.Count, summary.Categories.Single(item => item.Key == "duplicates").Count);
        Assert.Equal(new SmartDuplicateBreakdownDto(0, 0, 0), summary.DuplicateBreakdown);
    }

    [Fact]
    public async Task SmartOrganizationDoesNotCountCompleteMovieWithoutSyncFlagAsIncomplete()
    {
        string assets = Path.Combine(root, "complete-without-sync-flag");
        Directory.CreateDirectory(assets);
        string poster = Path.Combine(assets, "poster.jpg");
        string fanart = Path.Combine(assets, "fanart.jpg");
        string nfo = Path.Combine(assets, "movie.nfo");
        await File.WriteAllBytesAsync(poster, [1]);
        await File.WriteAllBytesAsync(fanart, [1]);
        await File.WriteAllTextAsync(nfo, "<movie />");
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "UPDATE Movies SET IsScraped=0,NfoPath=$nfo WHERE Id=1", ("$nfo", nfo));
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt) VALUES(1,'Poster',$poster,1,$at,$at),(1,'Fanart',$fanart,0,$at,$at)", ("$poster", poster), ("$fanart", fanart), ("$at", At));
        }

        SmartOrganizationReportDto report = await SmartOrganizationReader.ReadAsync(Database, "metadata", 500);
        Assert.DoesNotContain(report.Issues, item => item.MovieId == 1);
    }

    [Fact]
    public async Task SmartOrganizationDetectsOnlyReadOnlyProblemsAndKeepsHealthyMovieOutOfResults()
    {
        string assets = Path.Combine(root, "smart-organization-assets");
        Directory.CreateDirectory(assets);
        string video = Path.Combine(assets, "healthy.mp4");
        string poster = Path.Combine(assets, "healthy-poster.jpg");
        string fanart = Path.Combine(assets, "healthy-fanart.jpg");
        string nfo = Path.Combine(assets, "healthy.nfo");
        await File.WriteAllBytesAsync(video, [1]);
        await File.WriteAllBytesAsync(poster, [1]);
        await File.WriteAllBytesAsync(fanart, [1]);
        await File.WriteAllTextAsync(nfo, "<movie />");

        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "UPDATE MediaFiles SET FileHash='same-hash' WHERE Id=1");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,ReleaseDate,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt) VALUES(4,'SONE104','重复番号', '2024-02-01',1,'complete','Test',$at,$at,$at),(5,'MISS-005','缺失文件','2024-02-01',1,'complete','Test',$at,$at,$at),(6,'RAW-006','未同步','2024-02-01',0,'pending','Test',$at,$at,$at),(7,'GOOD-007','正常影片','2024-02-01',1,'complete','Test',$at,$at,$at)", ("$at", At));
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileHash,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(4,1,'C:\\media\\duplicate.mp4','c:\\media\\duplicate.mp4','duplicate.mp4','same-hash',1,'Video','Local',1,'Present',0,$at,$at),(5,1,'C:\\media\\missing.mp4','c:\\media\\missing.mp4','missing.mp4',NULL,1,'Video','Local',1,'Missing',0,$at,$at),(6,1,'C:\\media\\raw.mp4','c:\\media\\raw.mp4','raw.mp4',NULL,1,'Video','Local',1,'Present',0,$at,$at),(7,1,$video,$video,'healthy.mp4',NULL,1,'Video','Local',1,'Present',0,$at,$at)", ("$video", video), ("$at", At));
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt) VALUES(7,'Poster',$poster,1,$at,$at),(7,'Fanart',$fanart,0,$at,$at),(4,'Poster','C:\\media\\missing-poster.jpg',1,$at,$at)", ("$poster", poster), ("$fanart", fanart), ("$at", At));
            await Execute(connection, "INSERT INTO NfoDocuments(MovieId,FilePath,Ownership,IsLocked,EncodingName,CreatedAt,UpdatedAt) VALUES(7,$nfo,'User',1,'utf-8',$at,$at)", ("$nfo", nfo), ("$at", At));
            await Execute(connection, "INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES(7,1,'',0); INSERT INTO MovieGenres(MovieId,GenreId) VALUES(7,1); INSERT INTO MovieStudios(MovieId,StudioId,RelationType) VALUES(7,1,'Studio')");
            await Execute(connection, "INSERT INTO Tasks(TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES('Sync','Failed',0,1,0,$at,6),('Screenshot','Blocked',0,1,0,$at,4)", ("$at", At));
        }

        SmartOrganizationReportDto all = await SmartOrganizationReader.ReadAsync(Database, null, 200);
        SmartOrganizationReportDto tasks = await SmartOrganizationReader.ReadAsync(Database, "tasks", 200);

        Assert.Equal(1, all.Categories.Single(item => item.Key == "duplicates").Count);
        Assert.Equal(new SmartDuplicateBreakdownDto(1, 0, 0), all.DuplicateBreakdown);
        Assert.True(all.Issues.Count(item => item.Category == "duplicates") >= 2);
        SmartOrganizationReportDto withVisual = SmartOrganizationReader.WithVisualDuplicates(all, 3);
        Assert.Equal(4, withVisual.Categories.Single(item => item.Key == "duplicates").Count);
        Assert.Equal(new SmartDuplicateBreakdownDto(1, 0, 3), withVisual.DuplicateBreakdown);
        Assert.Equal(1, all.Categories.Single(item => item.Key == "missing-media").Count);
        Assert.Contains(all.Issues, item => item.Category == "metadata" && item.MovieId == 6 && item.Title == "未同步");
        Assert.DoesNotContain(all.Issues, item => item.Category == "metadata" && item.TaskId is not null);
        Assert.Contains(all.Issues, item => item.Category == "images" && item.MovieId == 4 && item.Detail.Contains("图片文件丢失"));
        Assert.Contains(tasks.Issues, item => item.TaskId is not null && item.Detail.Contains("当前状态"));
        Assert.DoesNotContain(all.Issues, item => item.MovieId == 7);
    }

    [Fact]
    public async Task SmartOrganizationExplicitRefreshRebuildsWithoutDatabaseChange()
    {
        await SmartOrganizationReader.ReadAsync(Database, "images", 200);
        Assert.Equal(1, SmartOrganizationReader.BuildCountForTests(Database));

        await SmartOrganizationReader.ReadAsync(Database, "images", 200, forceRefresh: true);
        Assert.Equal(2, SmartOrganizationReader.BuildCountForTests(Database));

        await SmartOrganizationReader.ReadAsync(Database, "images", 200);
        Assert.Equal(2, SmartOrganizationReader.BuildCountForTests(Database));
    }

    [Fact]
    public async Task SmartOrganizationConcurrentReadsShareOneFullScanAndReuseTheSnapshot()
    {
        Task<SmartOrganizationReportDto>[] reads = [
            SmartOrganizationReader.ReadAsync(Database, null, 200),
            SmartOrganizationReader.ReadAsync(Database, "tasks", 200),
            SmartOrganizationReader.ReadAsync(Database, "images", 200),
            SmartOrganizationReader.ReadAsync(Database, null, 50),
        ];

        SmartOrganizationReportDto[] reports = await Task.WhenAll(reads);

        Assert.Equal(4, reports.Length);
        Assert.Equal(1, SmartOrganizationReader.BuildCountForTests(Database));
        SmartOrganizationReportDto cached = await SmartOrganizationReader.ReadAsync(Database, "tasks", 200);
        Assert.Equal(1, SmartOrganizationReader.BuildCountForTests(Database));
        Assert.All(cached.Issues, item => Assert.Equal("tasks", item.Category));
    }

    [Fact]
    public async Task TaskByIdReturnsOnlyTheRequestedTask()
    {
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, """
                INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId)
                VALUES(9001,'Sync','Completed',100,1,1,$at,1),(9002,'Sync','Failed',0,1,0,$at,1)
                """, ("$at", At));
        }

        TaskDto? task = await ProductReader.ReadTaskAsync(Database, 9001);
        TaskDto? missing = await ProductReader.ReadTaskAsync(Database, 9999);

        Assert.NotNull(task);
        Assert.Equal(9001, task!.Id);
        Assert.Equal("Completed", task.Status);
        Assert.Null(missing);
    }

    [Fact]
    public async Task SmartOrganizationRebuildsOnlyAfterDatabaseStampChanges()
    {
        SmartOrganizationReportDto initial = await SmartOrganizationReader.ReadAsync(Database, "tasks", 200);
        Assert.Empty(initial.Issues);
        Assert.Equal(1, SmartOrganizationReader.BuildCountForTests(Database));

        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await Execute(connection, "INSERT INTO Tasks(TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES('Sync','Failed',0,1,0,$at,1)", ("$at", At));
        }
        File.SetLastWriteTimeUtc(Database, DateTime.UtcNow.AddMinutes(1));

        SmartOrganizationReportDto refreshed = await SmartOrganizationReader.ReadAsync(Database, "tasks", 200);

        Assert.Equal(2, SmartOrganizationReader.BuildCountForTests(Database));
        Assert.Contains(refreshed.Issues, item => item.TaskId is not null && item.Category == "tasks");
    }

    private Task<MediaPageDto> Search(string query) =>
        ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            query, null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, "newest", 24, 0);

    private Task<MediaPageDto> SearchByMetadataStatus(string metadataStatus) =>
        ProductReader.AdvancedSearchAsync(Database, "http://localhost",
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", metadataStatus, null, "newest", 24, 0);

    private Task<RandomMovieDto> RandomMovie(string query = "", long? directorId = null, long? movieTagId = null, long? customTagId = null, long? seriesId = null,
        bool? favorite = null, string ratingFilter = "all", long? libraryId = null, long? genreId = null, long? studioId = null) =>
        ProductReader.ReadRandomMovieAsync(Database, "http://localhost",
            query, null, null, directorId, movieTagId, customTagId, seriesId, favorite, null, 0, ratingFilter, "all", "all", "all", libraryId, "newest", 24, genreId, studioId);

    private Task<MediaPageDto> Filter(long? actorId = null, long? genreId = null) =>
        ProductReader.AdvancedSearchAsync(Database, "http://localhost", "", actorId, null, null, null, null, null,
            null, null, 0, "all", "all", "include-missing", "all", null, "newest", 48, 0, genreId);

    private async Task<string> ExplainAsync(string sql)
    {
        await using SqliteConnection connection = await Open();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        List<string> rows = [];
        while (await reader.ReadAsync()) rows.Add(reader.GetString(3));
        return string.Join(" | ", rows);
    }

    private static async Task<string> ExplainAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        List<string> rows = [];
        while (await reader.ReadAsync()) rows.Add(reader.GetString(3));
        return string.Join(" | ", rows);
    }

    private static async Task<List<CandidateRow>> CandidateRowsAsync(SqliteConnection connection)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = CandidateExplainSql;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        List<CandidateRow> rows = [];
        while (await reader.ReadAsync())
            rows.Add(new(reader.GetInt64(0), reader.IsDBNull(1) ? "" : reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2)));
        return rows;
    }

    private static async Task<TimeSpan> MeasureAsync<T>(Task<T> operation)
    {
        Stopwatch timer = Stopwatch.StartNew();
        await operation;
        timer.Stop();
        return timer.Elapsed;
    }

    private static double Percentile(IReadOnlyList<double> values, double percentile)
    {
        double[] ordered = values.Order().ToArray();
        double position = (ordered.Length - 1) * percentile;
        int lower = (int)Math.Floor(position);
        int upper = (int)Math.Ceiling(position);
        if (lower == upper) return ordered[lower];
        return ordered[lower] + (ordered[upper] - ordered[lower]) * (position - lower);
    }

    [Fact]
    public async Task MissingMediaMetadataFilterFindsMissingFileMoviesAndMovieDetailProjectsDuration()
    {
        await using (SqliteConnection db = await Open()) {
            await Execute(db, """
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt)
                VALUES (701,'MISS-701','Missing Movie',0,1,'completed','Test',$at,$at),
                       (702,'OK-702','Present Movie',3600,1,'completed','Test',$at,$at)
                """, ("$at", At));
            await Execute(db, """
                INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,FileSize,DurationSeconds,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES (701,'/v/miss-701.mp4','/v/miss-701.mp4','miss-701.mp4',100,0,'Video','Local',1,'Missing',$at,$at),
                       (702,'/v/ok-702.mp4','/v/ok-702.mp4','ok-702.mp4',200,5400,'Video','Local',1,'Present',$at,$at)
                """, ("$at", At));
        }

        MediaPageDto missingWall = await ProductReader.AdvancedSearchAsync(
            Database, "http://localhost", "", null, null, null, null, null, null, null, null, 0, "all",
            "all", "missing", "missing-media", null, "newest", 24, 0);
        Assert.Equal([701L], missingWall.Items.Select(i => i.DataId).ToArray());

        MovieDetailDto? detail = await ProductReader.ReadMovieAsync(Database, "http://localhost", 702);
        Assert.NotNull(detail);
        Assert.Single(detail!.MediaFiles);
        Assert.Equal(5400L, detail.MediaFiles[0].DurationSeconds);
    }

    private sealed record CandidateRow(long MovieId, string Code, string FileHash);

    private const string CandidateExplainSql = """
        WITH Positive AS (
            SELECT s.MovieId FROM UserMovieState s
             WHERE COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5
                OR (COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=3.5)
                OR COALESCE(s.PlayCount,0)>0
        )
        SELECT DISTINCT m.Id,m.Code,f.FileHash
          FROM Movies m JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video' AND f.ExistsState<>'Missing'
         WHERE NOT EXISTS(SELECT 1 FROM Positive p WHERE p.MovieId=m.Id)
           AND NOT EXISTS(
               SELECT 1 FROM Movies dm JOIN MediaFiles df ON df.MovieId=dm.Id AND df.IsPrimary=1 AND df.MediaType='Video' AND df.ExistsState<>'Missing'
                WHERE dm.Id<>m.Id AND trim(COALESCE(m.Code,''))<>''
                  AND lower(trim(dm.Code))=lower(trim(m.Code)))
           AND NOT EXISTS(
               SELECT 1 FROM MediaFiles df
                WHERE df.MovieId<>m.Id AND df.IsPrimary=1 AND df.MediaType='Video' AND df.ExistsState<>'Missing'
                  AND trim(COALESCE(f.FileHash,''))<>'' AND lower(trim(df.FileHash))=lower(trim(f.FileHash)))
         ORDER BY m.Id
        """;

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }

    private async Task<SqliteConnection> Open()
    {
        SqliteConnection connection = new($"Data Source={Database}");
        await connection.OpenAsync();
        return connection;
    }

    private static Task AssertRandomInSet(RandomMovieDto result, long[] expected)
    {
        Assert.NotNull(result.Item);
        Assert.Contains(result.Item!.DataId, expected);
        Assert.Equal(expected.Order().ToArray(), result.Items.Select(item => item.DataId).Order().ToArray());
        Assert.Equal(expected.Length, result.Total);
        return Task.CompletedTask;
    }

    private const string At = "2026-07-18T00:00:00Z";

    private static async Task Execute(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WaitForFileAsync(string path)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5)) {
            if (File.Exists(path) && new FileInfo(path).Length > 0) return;
            await Task.Delay(25);
        }
        Assert.Fail("Dashboard snapshot was not persisted.");
    }

    private static async Task WaitForSnapshotRefreshAsync(string path, string previousGeneratedAt)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5)) {
            try {
                using JsonDocument snapshot = JsonDocument.Parse(await File.ReadAllTextAsync(path));
                if (snapshot.RootElement.GetProperty("GeneratedAt").GetString() != previousGeneratedAt) return;
            } catch (IOException) { }
            await Task.Delay(25);
        }
        Assert.Fail("Dashboard snapshot was not refreshed after restart.");
    }

    [Fact]
    public async Task ImageStatusMissingScreenshotFiltersMoviesWithoutPhysicalScreenshot()
    {
        string aliveShot = Path.Combine(root, "m1-shot.png");
        string deadShot = Path.Combine(root, "m2-missing-shot.png");
        string alivePoster = Path.Combine(root, "m3-poster.png");
        await File.WriteAllBytesAsync(aliveShot, [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4]);
        await File.WriteAllBytesAsync(alivePoster, [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4]);

        await using (var db = new SqliteConnection($"Data Source={Database}")) {
            await db.OpenAsync();
            await Execute(db, """
                INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,ValidationStatus,CreatedAt,UpdatedAt)
                VALUES (1,'Screenshot',$aliveShot,1,'Valid',$at,$at),
                       (2,'Screenshot',$deadShot,1,'Missing',$at,$at),
                       (3,'Poster',$alivePoster,1,'Valid',$at,$at)
                """, ("$aliveShot", aliveShot), ("$deadShot", deadShot), ("$alivePoster", alivePoster), ("$at", At));
        }

        MediaPageDto missingShots = await ProductReader.AdvancedSearchAsync(
            Database, "http://localhost", "", null, null, null, null, null, null, null, null, 0, "all",
            "all", "all", "all", null, "newest", 24, 0, imageStatus: "missing-screenshot");

        long[] matched = missingShots.Items.Select(item => item.DataId).Order().ToArray();
        Assert.Equal([2L, 3L], matched);
    }

    [Fact]
    public async Task DuplicateCountAndRecommendationsExcludeDisabledOfflineAndMissingLibraries()
    {
        await using (var db = new SqliteConnection($"Data Source={Database}")) {
            await db.OpenAsync();
            // Create two extra libraries: one disabled (#20), one offline (#30), plus movie 4 & 5 duplicating code of movie 1 ('SONE-104').
            await Execute(db, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,LibraryType,SourceType,AvailabilityStatus,CreatedAt,UpdatedAt) VALUES(20,'DisabledLib',0,1,'Standard','LocalStorage','Online',$at,$at),(30,'OfflineLib',1,2,'Standard','RemoteMount','Offline',$at,$at)", ("$at", At));
            await Execute(db, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt) VALUES(4,'SONE-104','DisabledDup',120,1,'complete','Test',$at,$at,$at),(5,'SONE-104','MissingDup',120,1,'complete','Test',$at,$at,$at)", ("$at", At));
            await Execute(db, """
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt)
                VALUES (4,20,'C:\\disabled\\dup.mp4','c:\\disabled\\dup.mp4','dup.mp4',1,'Video','Local',1,'Present',0,$at,$at),
                       (5,1,'C:\\missing\\dup.mp4','c:\\missing\\dup.mp4','dup.mp4',1,'Video','Local',1,'Missing',0,$at,$at)
                """, ("$at", At));
        }

        DashboardDto dashboard = await ProductReader.ReadDashboardAsync(Database, "http://localhost", null);
        Assert.Equal(0, dashboard.Maintenance.DuplicateMovies);

        IReadOnlyList<PersonalRecommendationDto> recs = await ProductReader.ReadPersonalRecommendationsAsync(Database, "http://localhost", 12);
        Assert.DoesNotContain(recs, rec => rec.Item.DataId is 4 or 5);

        // Verify SmartOrganizationReader.Invalidate clears the 60s cache window immediately.
        SmartOrganizationReportDto before = await SmartOrganizationReader.ReadAsync(Database, "all", 50);
        Assert.Equal(1, SmartOrganizationReader.BuildCountForTests(Database));
        SmartOrganizationReportDto cached = await SmartOrganizationReader.ReadAsync(Database, "all", 50);
        Assert.Equal(1, SmartOrganizationReader.BuildCountForTests(Database));
        SmartOrganizationReader.Invalidate(Database);
        Assert.Equal(0, SmartOrganizationReader.BuildCountForTests(Database));
        SmartOrganizationReportDto after = await SmartOrganizationReader.ReadAsync(Database, "all", 50);
        Assert.Equal(1, SmartOrganizationReader.BuildCountForTests(Database));
        Assert.NotNull(cached);
        Assert.NotNull(after);
        Assert.NotNull(before);
    }

    [Fact]
    public async Task OldestSortOrdersAscendingAndTaskPagePopulatesLibraryId()
    {
        await using (var db = await Open()) {
            await Execute(db, """
                UPDATE Movies SET ImportedAt='2025-01-01T00:00:00Z' WHERE Id=1;
                UPDATE Movies SET ImportedAt='2025-02-01T00:00:00Z' WHERE Id=2;
                UPDATE Movies SET ImportedAt='2025-03-01T00:00:00Z' WHERE Id=3;
                INSERT INTO Tasks(Id,TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
                VALUES (900,'Scan','Running','Running',10,10,1,'{"LibraryId":1}',$at,$at);
                """, ("$at", At));
        }

        MediaPageDto oldestPage = await ProductReader.AdvancedSearchAsync(
            Database, "http://localhost", "", null, null, null, null, null, null, null, null, 0, "all",
            "all", "all", "all", null, "oldest", 24, 0);
        Assert.Equal([1L, 2L, 3L], oldestPage.Items.Select(x => x.DataId).ToArray());

        MediaPageDto newestPage = await ProductReader.AdvancedSearchAsync(
            Database, "http://localhost", "", null, null, null, null, null, null, null, null, 0, "all",
            "all", "all", "all", null, "newest", 24, 0);
        Assert.Equal([3L, 2L, 1L], newestPage.Items.Select(x => x.DataId).ToArray());

        TaskPageDto tasks = await ProductReader.ReadTasksPageAsync(Database, 20, 0, "active", "Scan");
        TaskDto scanTask = Assert.Single(tasks.Items, t => t.Id == 900);
        Assert.Equal(1L, scanTask.LibraryId);
    }

    [Fact]
    public async Task FolderPageAcceptsCancellationTokenAndLegacyMediaStorageResolutionCachesPerMovieDir()
    {
        string imgRoot = Path.Combine(root, "img-root");
        string movieDir = Path.Combine(imgRoot, "SONE-104");
        Directory.CreateDirectory(movieDir);
        string posterFile = Path.Combine(movieDir, "SONE-104-poster.jpg");
        await File.WriteAllBytesAsync(posterFile, [0xFF, 0xD8, 0xFF, 0xD9]);
        await using (var db = await Open()) {
            await Execute(db, """
                INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType,IsFolder)
                VALUES(4,'文件夹库',1,3,$at,$at,'Local',1);
                UPDATE MediaFiles SET LibraryId=4,FolderRelativePath='Sub/SONE-104.mp4' WHERE Id=1;
                INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt)
                VALUES(1,'Poster',$legacyPoster,1,$at,$at),
                      (1,'Preview','/data/MediaStorage/Previews/SONE-104/01.jpg',0,$at,$at);
                """, ("$legacyPoster", posterFile), ("$at", At));
        }

        string? resolved = MediaStoragePathCompatibility.ResolveExistingPath(
            posterFile, imgRoot, perMovieDirectoryFiles: dir => Directory.Exists(dir) ? Directory.GetFiles(dir) : null);
        Assert.Equal(posterFile, resolved);

        FolderPageDto page = await ProductReader.ReadFolderPageAsync(
            Database, "http://localhost", 4, "Sub", "folderNameAsc", 24, 0, CancellationToken.None);
        Assert.Single(page.Movies.Items);
    }

    [Fact]
    public async Task LibraryFilteredAdvancedSearchUsesNonCorrelatedLibrarySubqueryWithoutAnalyze()
    {
        string indexedDb = Path.Combine(root, "indexed-library-plan.db");
        await using (var db = new SqliteConnection($"Data Source={indexedDb}")) {
            await db.OpenAsync();
            foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "migrations"), "*.sql").OrderBy(Path.GetFileName, StringComparer.Ordinal)) {
                await using SqliteCommand cmd = db.CreateCommand();
                cmd.CommandText = await File.ReadAllTextAsync(file);
                await cmd.ExecuteNonQueryAsync();
            }

            await using var tx = await db.BeginTransactionAsync();
            await using (var libCmd = db.CreateCommand()) {
                libCmd.Transaction = (SqliteTransaction)tx;
                libCmd.CommandText = """
                    INSERT INTO Libraries(Id,Name,LibraryType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                    VALUES (1,'标准库','Standard',1,0,$at,$at),(2,'本地库','Local',1,1,$at,$at);
                    """;
                libCmd.Parameters.AddWithValue("$at", At);
                await libCmd.ExecuteNonQueryAsync();
            }
            await using (var movCmd = db.CreateCommand()) {
                movCmd.Transaction = (SqliteTransaction)tx;
                movCmd.CommandText = "INSERT INTO Movies(Id,Code,Title,ReleaseDate,Description,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt) VALUES($id,$code,$title,'2025-01-01','',1,'complete',$at,$at,$imp)";
                var pId = movCmd.Parameters.Add("$id", SqliteType.Integer);
                var pCode = movCmd.Parameters.Add("$code", SqliteType.Text);
                var pTitle = movCmd.Parameters.Add("$title", SqliteType.Text);
                var pImp = movCmd.Parameters.Add("$imp", SqliteType.Text);
                movCmd.Parameters.AddWithValue("$at", At);

                await using var fileCmd = db.CreateCommand();
                fileCmd.Transaction = (SqliteTransaction)tx;
                fileCmd.CommandText = "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES($id,$id,$lid,$fp,$fp,$fn,$size,'Video','Local',1,$state,$at,$at)";
                var fId = fileCmd.Parameters.Add("$id", SqliteType.Integer);
                var fLid = fileCmd.Parameters.Add("$lid", SqliteType.Integer);
                var fFp = fileCmd.Parameters.Add("$fp", SqliteType.Text);
                var fFn = fileCmd.Parameters.Add("$fn", SqliteType.Text);
                var fSize = fileCmd.Parameters.Add("$size", SqliteType.Integer);
                var fState = fileCmd.Parameters.Add("$state", SqliteType.Text);
                fileCmd.Parameters.AddWithValue("$at", At);

                for (int i = 1; i <= 400; i++) {
                    long libId = i <= 150 ? 1 : 2;
                    string state = (libId == 1 && i > 140) ? "Missing" : "Present";
                    pId.Value = i;
                    pCode.Value = $"LIB-{i:000}";
                    pTitle.Value = $"Movie {i}";
                    pImp.Value = DateTimeOffset.Parse(At).AddMinutes(i).ToString("O");
                    await movCmd.ExecuteNonQueryAsync();

                    fId.Value = i;
                    fLid.Value = libId;
                    fFp.Value = $@"C:\lib{libId}\{i:000}.mp4";
                    fFn.Value = $"{i:000}.mp4";
                    fSize.Value = 1000L + i;
                    fState.Value = state;
                    await fileCmd.ExecuteNonQueryAsync();
                }
            }
            await tx.CommitAsync();
        }

        // Verify SQL shape for all / missing / include-missing without running ANALYZE.
        foreach (string status in new[] { "all", "missing", "include-missing" }) {
            AdvancedSearchPlan plan = await ProductReader.BuildAdvancedSearchPlanAsync(
                indexedDb, "", null, null, null, null, null, null, null, null, 0, "all",
                "all", status, "all", 1, "newest");
            Assert.Contains("m.Id IN (SELECT pf.MovieId FROM MediaFiles pf WHERE", plan.Condition, StringComparison.Ordinal);
            Assert.DoesNotContain("EXISTS(SELECT 1 FROM MediaFiles pf WHERE", plan.Condition, StringComparison.Ordinal);

            await using var checkConn = new SqliteConnection($"Data Source={indexedDb};Mode=ReadOnly");
            await checkConn.OpenAsync();
            foreach (string sql in new[] {
                $"SELECT COUNT(*) FROM Movies m WHERE {plan.Condition}",
                $"SELECT m.Id FROM Movies m WHERE {plan.Condition} ORDER BY {plan.OrderBy} LIMIT 33 OFFSET 0",
            }) {
                await using var explainCmd = checkConn.CreateCommand();
                explainCmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
                foreach ((string name, object value) in plan.Parameters) explainCmd.Parameters.AddWithValue(name, value);
                var details = new List<string>();
                await using var reader = await explainCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync()) details.Add(reader.GetString(3));
                string joined = string.Join(" | ", details);
                Assert.Contains("LIST SUBQUERY", joined, StringComparison.Ordinal);
                Assert.Contains("IX_MediaFiles_LibraryId", joined, StringComparison.Ordinal);
                Assert.DoesNotContain("CORRELATED SCALAR SUBQUERY", joined, StringComparison.Ordinal);
            }
        }

        MediaPageDto present = await ProductReader.AdvancedSearchAsync(
            indexedDb, "http://localhost", "", null, null, null, null, null, null, null, null, 0, "all",
            "all", "all", "all", 1, "newest", 33, 33);
        Assert.Equal(140, present.Total);
        Assert.Equal(33, present.Items.Count);
        Assert.All(present.Items, item => Assert.InRange(item.DataId, 1, 140));

        MediaPageDto missing = await ProductReader.AdvancedSearchAsync(
            indexedDb, "http://localhost", "", null, null, null, null, null, null, null, null, 0, "all",
            "all", "missing", "all", 1, "newest", 33, 0);
        Assert.Equal(10, missing.Total);
        Assert.Equal(10, missing.Items.Count);
        Assert.All(missing.Items, item => Assert.InRange(item.DataId, 141, 150));

        MediaPageDto includeMissing = await ProductReader.AdvancedSearchAsync(
            indexedDb, "http://localhost", "", null, null, null, null, null, null, null, null, 0, "all",
            "all", "include-missing", "all", 1, "size", 33, 0);
        Assert.Equal(150, includeMissing.Total);
        Assert.Equal(33, includeMissing.Items.Count);
    }

    [Fact]
    public async Task ReadAdvancedSearchMovieIdsAndFolderDirectMovieIdsReturnAllMatchesAcrossPages()
    {
        IReadOnlyList<long> allIds = await ProductReader.ReadAdvancedSearchMovieIdsAsync(
            Database, "", null, null, null, null, null, null, null, null,
            0, "all", "all", "all", "all", null, "newest");
        Assert.True(allIds.Count >= 3);
        Assert.Contains(1L, allIds);
        Assert.Contains(2L, allIds);

        IReadOnlyList<long> codeFilteredIds = await ProductReader.ReadAdvancedSearchMovieIdsAsync(
            Database, "SONE-105", null, null, null, null, null, null, null, null,
            0, "all", "all", "all", "all", null, "newest");
        Assert.Equal([2L], codeFilteredIds);

        string folderDb = Path.Combine(root, "folder-ids.db");
        await using (var connection = new SqliteConnection($"Data Source={folderDb}")) {
            await connection.OpenAsync();
            foreach (string file in new[] { "0001_InitialSchema.sql", "0003_UserStateAuditAndRatingMemory.sql", "0004_LibraryScanWorkflow.sql", "0015_LibraryTypesAndLocalMedia.sql", "0031_MediaFilePartsAndFolderPaths.sql" }) {
                await Execute(connection, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file)));
            }
            await Execute(connection,
                "INSERT INTO Libraries(Id,Name,LibraryType,IsFolder,IsEnabled,SortOrder,CreatedAt,UpdatedAt) VALUES(10,'FolderLib','Local',1,1,0,$at,$at)",
                ("$at", At));
            await Execute(connection,
                "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(11,'','A Root',0,0,'pending','Test',$at,$at),(12,'','B Sub',0,0,'pending','Test',$at,$at),(13,'','C Deep',0,0,'pending','Test',$at,$at)",
                ("$at", At));
            await Execute(connection,
                """
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,FolderRelativePath,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES
                (11,11,10,'C:\f\a.mp4','C:\F\A.MP4','a.mp4','a.mp4','.mp4',1,'Video','Local',1,'Present',0,$at,$at),
                (12,12,10,'C:\f\sub\b.mp4','C:\F\SUB\B.MP4','b.mp4','sub/b.mp4','.mp4',1,'Video','Local',1,'Present',0,$at,$at),
                (13,13,10,'C:\f\sub\deep\c.mp4','C:\F\SUB\DEEP\C.MP4','c.mp4','sub/deep/c.mp4','.mp4',1,'Video','Local',1,'Present',0,$at,$at);
                """, ("$at", At));
        }

        IReadOnlyList<long> rootIds = await ProductReader.ReadFolderDirectMovieIdsAsync(folderDb, 10, "");
        IReadOnlyList<long> subIds = await ProductReader.ReadFolderDirectMovieIdsAsync(folderDb, 10, "sub");
        Assert.Equal([11L], rootIds);
        Assert.Equal([12L], subIds);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, true); } catch { }
        return Task.CompletedTask;
    }
}

file sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
