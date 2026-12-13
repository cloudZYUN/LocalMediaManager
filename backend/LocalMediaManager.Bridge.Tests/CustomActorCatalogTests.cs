using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class CustomActorCatalogTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-custom-actor-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");
    private ActorCatalogService catalog = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(root, "data"));
        await DatabaseUpgradeRunner.InitializeFreshAsync(root);
        catalog = new ActorCatalogService(Database);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task CategoryCrudReorderDeleteAndCustomActorCreatePromoteMergeDeleteWork()
    {
        IReadOnlyList<ActorCategoryDto> initial = await catalog.ReadGroupsAsync();
        Assert.Equal(4, initial.Count);

        var (newCatId, createCatRes) = await catalog.CreateCategoryAsync(new("推特精选博主"));
        Assert.True(createCatRes.Changed);
        Assert.True(newCatId > 0);

        MutationResult renamedCat = await catalog.UpdateCategoryAsync(newCatId, new("精选博主"));
        Assert.True(renamedCat.Changed);

        MutationResult reordered = await catalog.ReorderCategoryAsync(newCatId, new(0));
        Assert.True(reordered.Changed);

        // Create custom actor with alias + auto movie linking
        await SeedSampleMoviesAsync();
        var (customId, promoted, linked, _) = await catalog.CreateCustomActorAsync(new("是小桃呢", "小桃,Xiaotao", CategoryId: newCatId, LinkMovieIds: [1]));
        Assert.False(promoted);
        Assert.Equal(1, linked);

        // Creating same-named scraped actor promotes it to Source='User' cleanly
        var (scrapedId, wasPromoted, linkedCount, _) = await catalog.CreateCustomActorAsync(new("小桃本尊", "小桃Alias", CategoryId: newCatId, LinkMovieIds: [2]));
        Assert.False(wasPromoted);
        Assert.Equal(1, linkedCount);

        // Non-empty category cannot be deleted
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.DeleteCategoryAsync(newCatId));

        // Promote existing scraped actor id=100 into newCatId
        var (promotedId, secondPromoted, promotedLinks, _) = await catalog.CreateCustomActorAsync(new("现有刮削演员", CategoryId: newCatId, LinkMovieIds: [2]));
        Assert.Equal(100L, promotedId);
        Assert.True(secondPromoted);
        Assert.Equal(1, promotedLinks);

        // Merge customId + scrapedId into "小桃"
        ActorMergeMutationResult merged = await catalog.MergeAsync(new([customId, scrapedId], "小桃", newCatId));
        Assert.True(merged.Changed);
        Assert.Equal(2, merged.MovieCount);

        // Move remaining actors out of newCatId so category can be deleted
        long defaultCatId = initial[0].Id;
        await catalog.AssignCategoryAsync(merged.TargetId, new(defaultCatId));
        await catalog.AssignCategoryAsync(promotedId, new(defaultCatId));
        MutationResult deletedCat = await catalog.DeleteCategoryAsync(newCatId);
        Assert.True(deletedCat.Changed);

        // Safe delete refuses while linked; once unlinked, delete confirms cleanly
        ImpactPreview preview = await catalog.PreviewDeleteAsync(merged.TargetId);
        Assert.Equal(2, preview.AffectedMovies);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.DeleteAsync(merged.TargetId, new(preview.ConfirmationToken)));
        await using (var unlinkConn = new SqliteConnection($"Data Source={Database}")) {
            await unlinkConn.OpenAsync();
            await ExecuteAsync(unlinkConn, "DELETE FROM MovieActors WHERE ActorId=$id", ("$id", merged.TargetId));
        }
        ImpactPreview cleanPreview = await catalog.PreviewDeleteAsync(merged.TargetId);
        Assert.Equal(0, cleanPreview.AffectedMovies);
        MutationResult deletedActor = await catalog.DeleteAsync(merged.TargetId, new(cleanPreview.ConfirmationToken));
        Assert.True(deletedActor.Changed);
        Assert.Null(await ProductReader.ReadActorAsync(Database, merged.TargetId));
    }

    [Fact]
    public async Task RecommendationsAdoptIgnoreAndProductReaderActorFiltersWork()
    {
        await SeedSampleMoviesAsync();

        // Global recommendations should detect folder ("跳跳羊"), title_bracket ("热带鱼"), western_pattern ("Skye West"), and NOT library root "media"
        IReadOnlyList<ActorRecommendationDto> global = await catalog.ReadRecommendationsAsync();
        Assert.DoesNotContain(global, r => r.Name == "media");
        Assert.Contains(global, r => r.Name == "跳跳羊" && r.Source == "folder");
        Assert.Contains(global, r => r.Name == "热带鱼" && r.Source == "title_bracket");
        Assert.Contains(global, r => r.Name == "Skye West" && r.Source == "western_pattern");

        // Movie-specific recommendations for movie 1
        IReadOnlyList<ActorRecommendationDto> movie1Recs = await catalog.ReadRecommendationsAsync(movieId: 1);
        Assert.Contains(movie1Recs, r => r.Name == "热带鱼");

        // Ignore one recommendation then verify it hides until cleared
        await catalog.IgnoreRecommendationsAsync(new(["热带鱼"]));
        IReadOnlyList<ActorRecommendationDto> afterIgnore = await catalog.ReadRecommendationsAsync();
        Assert.DoesNotContain(afterIgnore, r => r.Name == "热带鱼");
        await catalog.ClearIgnoredRecommendationsAsync();
        Assert.Contains(await catalog.ReadRecommendationsAsync(), r => r.Name == "热带鱼");

        // Adopt "热带鱼" into category 1 with movie linking enabled
        IReadOnlyList<ActorCategoryDto> categories = await catalog.ReadGroupsAsync();
        long catId = categories[0].Id;
        ActorRecommendationAdoptResult adopted = await catalog.AdoptRecommendationsAsync(new([
            new("热带鱼", "Redaiyu", catId, true, [1]),
            new("跳跳羊", null, catId, true, [2])
        ]));
        Assert.Equal(2, adopted.CreatedCount);
        Assert.Equal(2, adopted.LinkedRelations);

        // Filter via ProductReader.ReadEntitiesPageAsync:
        // categoryId = -1 -> only Source='User' (2 actors)
        EntityPageDto userOnly = await ProductReader.ReadEntitiesPageAsync(Database, "", "actors", "", "count", 48, 0, categoryId: -1);
        Assert.Equal(2, userOnly.Total);
        // categoryId = -2 -> only Scraper (actor 100)
        EntityPageDto scraperOnly = await ProductReader.ReadEntitiesPageAsync(Database, "", "actors", "", "count", 48, 0, categoryId: -2);
        Assert.Equal(1, scraperOnly.Total);
        Assert.Equal("现有刮削演员", scraperOnly.Items[0].Name);
        // categoryId = catId -> specific category (2 actors)
        EntityPageDto catOnly = await ProductReader.ReadEntitiesPageAsync(Database, "", "actors", "", "count", 48, 0, categoryId: catId);
        Assert.Equal(2, catOnly.Total);
        // Alias search matches "Redaiyu" -> finds "热带鱼"
        EntityPageDto aliasSearch = await ProductReader.ReadEntitiesPageAsync(Database, "", "actors", "Redaiyu", "count", 48, 0);
        Assert.Single(aliasSearch.Items);
        Assert.Equal("热带鱼", aliasSearch.Items[0].Name);
    }

    [Fact]
    public async Task DeduplicationClusteringAutoLinkDuplicateGroupsAndIncludeMissingSearchWork()
    {
        string libRoot = Path.Combine(root, "uncoded");
        string ranDir3 = Path.Combine(libRoot, "冉冉学姐3");
        string ranDir4 = Path.Combine(libRoot, "冉冉学姐4");
        string mengDir = Path.Combine(libRoot, "萌白酱复出");
        Directory.CreateDirectory(ranDir3);
        Directory.CreateDirectory(ranDir4);
        Directory.CreateDirectory(mengDir);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            string at = DateTimeOffset.UtcNow.ToString("O");
            await ExecuteAsync(conn,
                "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType,IsFolder) VALUES(1,'国产短片',1,0,$at,$at,'Local',1)",
                ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO LibraryFolders(Id,LibraryId,FolderPath,NormalizedPath,IsEnabled,CreatedAt,UpdatedAt) VALUES(1,1,$root,$normRoot,1,$at,$at)",
                ("$root", libRoot), ("$normRoot", libRoot.ToUpperInvariant()), ("$at", at));

            await ExecuteAsync(conn,
                "INSERT INTO Movies(Id,Code,Title,ReleaseDate,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'','校园日记','',0,0,'pending','Test',$at,$at)",
                ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO Movies(Id,Code,Title,ReleaseDate,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'','周末出游','',0,0,'pending','Test',$at,$at)",
                ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO Movies(Id,Code,Title,ReleaseDate,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(3,'','萌白酱-11小魅魔','',0,0,'pending','Test',$at,$at)",
                ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO Movies(Id,Code,Title,ReleaseDate,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(4,'','小宝寻花-离线影片','',0,0,'pending','Test',$at,$at)",
                ("$at", at));

            string p1 = Path.Combine(ranDir3, "校园日记.mp4");
            string p2 = Path.Combine(ranDir4, "周末出游.mp4");
            string p3 = Path.Combine(mengDir, "萌白酱-11小魅魔.mp4");
            string p4 = Path.Combine(libRoot, "小宝寻花-离线影片.mp4");
            await ExecuteAsync(conn,
                "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(1,1,1,$p,$n,'校园日记.mp4','.mp4',10,'Video','Local',1,'Present',0,$at,$at)",
                ("$p", p1), ("$n", p1.ToUpperInvariant()), ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(2,2,1,$p,$n,'周末出游.mp4','.mp4',10,'Video','Local',1,'Present',0,$at,$at)",
                ("$p", p2), ("$n", p2.ToUpperInvariant()), ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(3,3,1,$p,$n,'萌白酱-11小魅魔.mp4','.mp4',10,'Video','Local',1,'Present',0,$at,$at)",
                ("$p", p3), ("$n", p3.ToUpperInvariant()), ("$at", at));
            // ExistsState='Missing' primary file for movie 4
            await ExecuteAsync(conn,
                "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(4,4,1,$p,$n,'小宝寻花-离线影片.mp4','.mp4',10,'Video','Local',1,'Missing',0,$at,$at)",
                ("$p", p4), ("$n", p4.ToUpperInvariant()), ("$at", at));

            // Legacy duplicate User actors seeded directly in DB for ReadDuplicateGroupsAsync test
            long fallbackCat = Convert.ToInt64(await new SqliteCommand("SELECT Id FROM ActorCategories ORDER BY SortOrder LIMIT 1", conn).ExecuteScalarAsync());
            await ExecuteAsync(conn, "INSERT INTO Actors(Id,Name,NormalizedName,Alias,Source,CategoryId,CreatedAt,UpdatedAt) VALUES(501,'桶主任','桶主任',NULL,'User',$cat,$at,$at)", ("$cat", fallbackCat), ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO Actors(Id,Name,NormalizedName,Alias,Source,CategoryId,CreatedAt,UpdatedAt) VALUES(502,'桶主任的日常','桶主任的日常','桶主任','User',$cat,$at,$at)", ("$cat", fallbackCat), ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO Actors(Id,Name,NormalizedName,Alias,Source,CategoryId,CreatedAt,UpdatedAt) VALUES(503,'完具','完具',NULL,'User',$cat,$at,$at)", ("$cat", fallbackCat), ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO Actors(Id,Name,NormalizedName,Alias,Source,CategoryId,CreatedAt,UpdatedAt) VALUES(504,'完具酱酱m','完具酱酱m',NULL,'User',$cat,$at,$at)", ("$cat", fallbackCat), ("$at", at));
        }

        // 1. Creating actor strips self-alias and actor movie counts exclude Missing movies
        var (baoId, _, _, _) = await catalog.CreateCustomActorAsync(new("小宝寻花", Alias: "小宝寻花, Xiaobao", LinkMovieIds: [4]));
        ActorDetailDto? bao = await ProductReader.ReadActorAsync(Database, baoId);
        Assert.NotNull(bao);
        Assert.Equal("Xiaobao", bao!.Alias);

        // Movie 4 has ExistsState='Missing': actor badge counts across ReadGroupsAsync / ReadDuplicateGroupsAsync / ReadEntitiesPageAsync must all report 0
        IReadOnlyList<ActorCategoryDto> customGroups = await catalog.ReadGroupsAsync();
        CustomActorOptionDto baoOption = customGroups.SelectMany(g => g.Actors).Single(a => a.Id == baoId);
        Assert.Equal(0, baoOption.MovieCount);

        EntityPageDto entityActors = await ProductReader.ReadEntitiesPageAsync(Database, "", "actors", "小宝寻花", "count", 24, 0, categoryId: -1);
        Assert.Equal(0, Assert.Single(entityActors.Items, a => a.Id == baoId).MovieCount);

        // Default ActorDetailPage search excludes Missing movie 4; explicit include-missing still finds it
        MediaPageDto defaultActorMovies = await ProductReader.AdvancedSearchAsync(Database, "", "", baoId, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, "newest", 48, 0);
        Assert.Equal(0, defaultActorMovies.Total);
        MediaPageDto actorMovies = await ProductReader.AdvancedSearchAsync(Database, "", "", baoId, null, null, null, null, null, null, null, 0, "all", "all", "include-missing", "all", null, "newest", 48, 0);
        Assert.Equal(1, actorMovies.Total);
        Assert.Equal(4, actorMovies.Items[0].DataId);

        var (mengId, _, mengLinked, _) = await catalog.CreateCustomActorAsync(new("萌白酱", AutoLinkMatchedMovies: true));
        Assert.Equal(1, mengLinked);

        // 2. Duplicate creation blocked by alias / core name match
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.CreateCustomActorAsync(new("Xiaobao")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.CreateCustomActorAsync(new("萌白酱复出")));

        // 3. Global recommendations cluster 冉冉学姐3 + 冉冉学姐4 into single "冉冉学姐" bucket (MovieCount=2)
        IReadOnlyList<ActorRecommendationDto> recs = await catalog.ReadRecommendationsAsync();
        ActorRecommendationDto ranRec = Assert.Single(recs, r => r.Name == "冉冉学姐");
        Assert.Equal(2, ranRec.MovieCount);

        // Adopting with edited name + null CategoryId creates cleanly and links both movies
        ActorRecommendationAdoptResult adoptRes = await catalog.AdoptRecommendationsAsync(new([
            new("冉冉学姐主名", null, null, true, ranRec.MovieIds, OriginalName: ranRec.Name)
        ]));
        Assert.Equal(1, adoptRes.CreatedCount);
        Assert.Equal(2, adoptRes.LinkedRelations);

        // Re-adopting the alias merges into existing User actor without creating a duplicate
        ActorRecommendationAdoptResult reAdopt = await catalog.AdoptRecommendationsAsync(new([
            new("冉冉学姐", null, null, true, [1, 2])
        ]));
        Assert.Equal(0, reAdopt.CreatedCount);
        Assert.Equal(1, reAdopt.MergedCount);

        // 4. Duplicate groups detect high-confidence ("桶主任"+"桶主任的日常"); prefix-only ("完具"+"完具酱酱m") must NOT be grouped
        IReadOnlyList<ActorDuplicateGroupDto> dupGroups = await catalog.ReadDuplicateGroupsAsync();
        ActorDuplicateGroupDto bucketGroup = Assert.Single(dupGroups, g => g.Actors.Any(a => a.Id == 501) && g.Actors.Any(a => a.Id == 502));
        Assert.True(bucketGroup.HighConfidence);
        Assert.Equal("桶主任", bucketGroup.SuggestedTargetName);

        Assert.DoesNotContain(dupGroups, g => g.Actors.Any(a => a.Id == 503) && g.Actors.Any(a => a.Id == 504));

        // Merging without CategoryId succeeds and strips self-alias
        ActorMergeMutationResult mergeNullCat = await catalog.MergeAsync(new([501, 502], "桶主任"));
        Assert.True(mergeNullCat.Changed);
        ActorDetailDto? mergedBucket = await ProductReader.ReadActorAsync(Database, mergeNullCat.TargetId);
        Assert.NotNull(mergedBucket);
        Assert.DoesNotContain("桶主任,", mergedBucket!.Alias ?? string.Empty);

        // 5. Explicitly calling LinkMatchedMoviesAsync for a user actor works
        ActorLinkMatchedResult linkCheck = await catalog.LinkMatchedMoviesAsync(mengId);
        Assert.Equal(1, linkCheck.TotalMovies);
    }

    [Fact]
    public async Task ReadDuplicateGroups_RejectsOneWayAliasAndShortNicknameAndSharedAliasFalsePositives_KeepsMutualAlias()
    {
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            string at = DateTimeOffset.UtcNow.ToString("O");
            long cat = Convert.ToInt64(await new SqliteCommand("SELECT Id FROM ActorCategories ORDER BY SortOrder LIMIT 1", conn).ExecuteScalarAsync());
            async Task SeedActorAsync(long id, string name, string? alias) =>
                await ExecuteAsync(conn,
                    "INSERT INTO Actors(Id,Name,NormalizedName,Alias,Source,CategoryId,CreatedAt,UpdatedAt) VALUES($id,$name,$name,$alias,'User',$cat,$at,$at)",
                    ("$id", id), ("$name", name), ("$alias", alias), ("$cat", cat), ("$at", at));

            // 双向别名互指：同一人，必须成组
            await SeedActorAsync(601, "東雲みれい", "宇野みれい");
            await SeedActorAsync(602, "宇野みれい", "東雲みれい");
            // 一边有别名、另一边别名空：完整名可低置信度提示成组
            await SeedActorAsync(610, "星美りか旧艺名", "星美りか");
            await SeedActorAsync(611, "星美りか", null);
            // 短英文单向别名：禁止成组
            await SeedActorAsync(612, "星川みな", "Mina");
            await SeedActorAsync(613, "Mina", null);
            // 短昵称指向仍有自己别名的演员：不是同一人，禁止成组
            await SeedActorAsync(603, "夕美しおん", "しおん");
            await SeedActorAsync(604, "しおん", "西堀静");
            // 三位演员仅共享同一昵称别名：禁止互相串联
            await SeedActorAsync(605, "神木麗", "しおり");
            await SeedActorAsync(606, "柊るい", "しおり");
            await SeedActorAsync(607, "枢木あおい", "しおり");
            // 仅主名前缀相同：禁止成组
            await SeedActorAsync(608, "風見渚月", null);
            await SeedActorAsync(609, "風見渚", null);
        }

        IReadOnlyList<ActorDuplicateGroupDto> groups = await catalog.ReadDuplicateGroupsAsync();
        bool SameGroup(long firstId, long secondId) =>
            groups.Any(g => g.Actors.Any(a => a.Id == firstId) && g.Actors.Any(a => a.Id == secondId));

        ActorDuplicateGroupDto mutualGroup = Assert.Single(groups, g => g.Actors.Any(a => a.Id == 601) && g.Actors.Any(a => a.Id == 602));
        Assert.True(mutualGroup.HighConfidence);
        Assert.Contains("双方别名互相指向", mutualGroup.Reason);

        ActorDuplicateGroupDto oneWayGroup = Assert.Single(groups, g => g.Actors.Any(a => a.Id == 610) && g.Actors.Any(a => a.Id == 611));
        Assert.False(oneWayGroup.HighConfidence);
        Assert.Contains("单向别名", oneWayGroup.Reason);

        Assert.False(SameGroup(612, 613));
        Assert.False(SameGroup(603, 604));
        Assert.False(SameGroup(605, 606));
        Assert.False(SameGroup(605, 607));
        Assert.False(SameGroup(606, 607));
        Assert.False(SameGroup(608, 609));
    }

    [Fact]
    public async Task ReadDuplicateGroups_SuggestsHigherMovieCountAndCjkNameOverShortAsciiAlias()
    {
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            string at = DateTimeOffset.UtcNow.ToString("O");
            long cat = Convert.ToInt64(await new SqliteCommand("SELECT Id FROM ActorCategories ORDER BY SortOrder LIMIT 1", conn).ExecuteScalarAsync());
            async Task SeedActorAsync(long id, string name, string? alias) =>
                await ExecuteAsync(conn,
                    "INSERT INTO Actors(Id,Name,NormalizedName,Alias,Source,CategoryId,CreatedAt,UpdatedAt) VALUES($id,$name,$name,$alias,'User',$cat,$at,$at)",
                    ("$id", id), ("$name", name), ("$alias", alias), ("$cat", cat), ("$at", at));
            async Task SeedActiveMovieAsync(long movieId, long actorId)
            {
                await ExecuteAsync(conn,
                    "INSERT INTO Movies(Id,Code,Title,ReleaseDate,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES($id,'',$title,'',0,0,'pending','Test',$at,$at)",
                    ("$id", movieId), ("$title", $"duplicate-movie-{movieId}"), ("$at", at));
                string path = Path.Combine(root, $"duplicate-movie-{movieId}.mp4");
                await ExecuteAsync(conn,
                    "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES($mid,NULL,$p,$n,$fn,'.mp4',10,'Video','Local',1,'Present',0,$at,$at)",
                    ("$mid", movieId), ("$p", path), ("$n", path.ToUpperInvariant()), ("$fn", Path.GetFileName(path)), ("$at", at));
                await ExecuteAsync(conn,
                    "INSERT INTO MovieActors(MovieId,ActorId) VALUES($mid,$aid)",
                    ("$mid", movieId), ("$aid", actorId));
            }

            // 影片数优先：橘メアリー（2 部）应胜过只有 1 部的 ASCII 别名 TINA
            await SeedActorAsync(701, "橘メアリー", "TINA");
            await SeedActorAsync(702, "TINA", "橘メアリー");
            await SeedActiveMovieAsync(701, 701);
            await SeedActiveMovieAsync(702, 701);
            await SeedActiveMovieAsync(703, 702);

            // 影片数相同：优先 CJK 姓名而不是短的 ASCII 别名
            await SeedActorAsync(703, "安齋らら", "RION");
            await SeedActorAsync(704, "RION", "安齋らら");
            await SeedActiveMovieAsync(704, 703);
            await SeedActiveMovieAsync(705, 704);

            // 规范化同名（仅空白差异）：优先无空格的原始姓名
            await SeedActorAsync(705, "あやみ旬果", "Shunka Ayami");
            await SeedActorAsync(706, "あやみ 旬果", null);

            // 别名与主名仅空白差异：优先无空格的姓名
            await SeedActorAsync(707, "松永さな", "今永さな");
            await SeedActorAsync(708, "今永 さな", null);
            await SeedActiveMovieAsync(707, 707);
            await SeedActiveMovieAsync(708, 708);

            // 单部影片时：有别名的主名优先于仅作为别名存在的姓名
            await SeedActorAsync(709, "小那海あや", "佐々波綾");
            await SeedActorAsync(710, "佐々波綾", null);
            await SeedActiveMovieAsync(709, 709);
            await SeedActiveMovieAsync(710, 710);

            // 带括号注释的姓名应让位于干净主名
            await SeedActorAsync(711, "羽生アリサ", "羽生ありさ");
            await SeedActorAsync(712, "羽生アリサ（羽生ありさ）", null);
            await SeedActiveMovieAsync(711, 711);
            await SeedActiveMovieAsync(712, 712);
        }

        IReadOnlyList<ActorDuplicateGroupDto> groups = await catalog.ReadDuplicateGroupsAsync();

        ActorDuplicateGroupDto higherMovieCountGroup = Assert.Single(groups, g => g.Actors.Any(a => a.Id == 701) && g.Actors.Any(a => a.Id == 702));
        Assert.Equal("橘メアリー", higherMovieCountGroup.SuggestedTargetName);

        ActorDuplicateGroupDto cjkOverAsciiGroup = Assert.Single(groups, g => g.Actors.Any(a => a.Id == 703) && g.Actors.Any(a => a.Id == 704));
        Assert.Equal("安齋らら", cjkOverAsciiGroup.SuggestedTargetName);

        ActorDuplicateGroupDto normalizedSameNameGroup = Assert.Single(groups, g => g.Actors.Any(a => a.Id == 705) && g.Actors.Any(a => a.Id == 706));
        Assert.Equal("あやみ旬果", normalizedSameNameGroup.SuggestedTargetName);

        ActorDuplicateGroupDto whitespaceAliasGroup = Assert.Single(groups, g => g.Actors.Any(a => a.Id == 707) && g.Actors.Any(a => a.Id == 708));
        Assert.Equal("松永さな", whitespaceAliasGroup.SuggestedTargetName);

        ActorDuplicateGroupDto aliasCountGroup = Assert.Single(groups, g => g.Actors.Any(a => a.Id == 709) && g.Actors.Any(a => a.Id == 710));
        Assert.Equal("小那海あや", aliasCountGroup.SuggestedTargetName);

        ActorDuplicateGroupDto annotationGroup = Assert.Single(groups, g => g.Actors.Any(a => a.Id == 711) && g.Actors.Any(a => a.Id == 712));
        Assert.Equal("羽生アリサ", annotationGroup.SuggestedTargetName);
    }

    [Fact]
    public async Task NestedFolderSegmentsBatchLinkAndFolderLibrarySearchWork()
    {
        string libRoot = Path.Combine(root, "folder-lib");
        string huanNested = Path.Combine(libRoot, "焕儿", "日常视频");
        string milaNested = Path.Combine(libRoot, "MilaGrace", "Season 1");
        Directory.CreateDirectory(huanNested);
        Directory.CreateDirectory(milaNested);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            string at = DateTimeOffset.UtcNow.ToString("O");
            await ExecuteAsync(conn,
                "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType,IsFolder) VALUES(1,'文件夹库',1,0,$at,$at,'Local',1)",
                ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO LibraryFolders(Id,LibraryId,FolderPath,NormalizedPath,IsEnabled,CreatedAt,UpdatedAt) VALUES(1,1,$root,$normRoot,1,$at,$at)",
                ("$root", libRoot), ("$normRoot", libRoot.ToUpperInvariant()), ("$at", at));

            await ExecuteAsync(conn,
                "INSERT INTO Movies(Id,Code,Title,ReleaseDate,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'','001','',0,0,'pending','Test',$at,$at)",
                ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO Movies(Id,Code,Title,ReleaseDate,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'','002','',0,0,'pending','Test',$at,$at)",
                ("$at", at));

            string p1 = Path.Combine(huanNested, "001.mp4");
            string p2 = Path.Combine(milaNested, "002.mp4");
            await ExecuteAsync(conn,
                "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(1,1,1,$p,$n,'001.mp4','.mp4',10,'Video','Local',1,'Present',0,$at,$at)",
                ("$p", p1), ("$n", p1.ToUpperInvariant()), ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(2,2,1,$p,$n,'002.mp4','.mp4',10,'Video','Local',1,'Present',0,$at,$at)",
                ("$p", p2), ("$n", p2.ToUpperInvariant()), ("$at", at));
        }

        var (huanId, _, _, _) = await catalog.CreateCustomActorAsync(new("焕儿", AutoLinkMatchedMovies: false));
        var (milaId, _, _, _) = await catalog.CreateCustomActorAsync(new("MilaGrace", AutoLinkMatchedMovies: false));

        ActorLinkAllMatchedResult batchResult = await catalog.LinkAllCustomActorsMatchedMoviesAsync();
        Assert.Equal(2, batchResult.ScannedActors);
        Assert.Equal(2, batchResult.UpdatedActors);
        Assert.Equal(2, batchResult.LinkedRelations);

        ActorLinkAllMatchedResult secondPass = await catalog.LinkAllCustomActorsMatchedMoviesAsync();
        Assert.Equal(0, secondPass.LinkedRelations);

        MediaPageDto huanMovies = await ProductReader.AdvancedSearchAsync(
            Database, "", "", huanId, null, null, null, null, null, null, null, 0,
            "all", "all", "include-missing", "all", 1L, "newest", 48, 0);
        Assert.Equal(1, huanMovies.Total);
        Assert.Equal(1, huanMovies.Items[0].DataId);

        MediaPageDto milaMovies = await ProductReader.AdvancedSearchAsync(
            Database, "", "", milaId, null, null, null, null, null, null, null, 0,
            "all", "all", "include-missing", "all", 1L, "newest", 48, 0);
        Assert.Equal(1, milaMovies.Total);
        Assert.Equal(2, milaMovies.Items[0].DataId);
    }

    [Fact]
    public async Task UnlinkMoviesOnDeleteAndActorAvatarUploadOrFromMovieWork()
    {
        await SeedSampleMoviesAsync();

        // 1. UnlinkMovies=false refuses while linked; UnlinkMovies=true unlinks MovieActors, deletes Actor, keeps Movies row
        var (actorId, _, linked, _) = await catalog.CreateCustomActorAsync(new("临时误建演员", LinkMovieIds: [1]));
        Assert.Equal(1, linked);
        ImpactPreview preview = await catalog.PreviewDeleteAsync(actorId);
        Assert.Equal(1, preview.AffectedMovies);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.DeleteAsync(actorId, new(preview.ConfirmationToken, UnlinkMovies: false)));

        ImpactPreview preview2 = await catalog.PreviewDeleteAsync(actorId);
        MutationResult unlinkedDelete = await catalog.DeleteAsync(actorId, new(preview2.ConfirmationToken, UnlinkMovies: true));
        Assert.True(unlinkedDelete.Changed);
        Assert.Null(await ProductReader.ReadActorAsync(Database, actorId));
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            long movieCount = Convert.ToInt64(await new SqliteCommand("SELECT COUNT(*) FROM Movies WHERE Id=1", conn).ExecuteScalarAsync());
            long linkCount = Convert.ToInt64(await new SqliteCommand($"SELECT COUNT(*) FROM MovieActors WHERE ActorId={actorId}", conn).ExecuteScalarAsync());
            Assert.Equal(1L, movieCount);
            Assert.Equal(0L, linkCount);
        }

        // 2. ReplaceActorAvatarAsync stores locked User avatar under MediaStorage/Actresses and serves latest on subsequent upload
        string mediaStorageRoot = Path.Combine(root, "data", "MediaStorage");
        Directory.CreateDirectory(mediaStorageRoot);
        var resolver = new MediaStoragePathResolver(Database, root, mediaStorageRoot);
        var workflow = new ImageWorkflowService(Database, mediaStorageRoot, resolver);
        await using var assetService = new ImageAssetService(Database, mediaStorageRoot);

        byte[] png1 = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        byte[] png2;
        using (var bmp = new SkiaSharp.SKBitmap(2, 2)) {
            bmp.Erase(SkiaSharp.SKColors.CornflowerBlue);
            using var img = SkiaSharp.SKImage.FromBitmap(bmp);
            using var encoded = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            png2 = encoded.ToArray();
        }
        string uploadFile1 = Path.Combine(root, "avatar1.png");
        string uploadFile2 = Path.Combine(root, "avatar2.png");
        await File.WriteAllBytesAsync(uploadFile1, png1);
        await File.WriteAllBytesAsync(uploadFile2, png2);

        var (customId, _, _, _) = await catalog.CreateCustomActorAsync(new("有头像网红", LinkMovieIds: [1]));
        ImageMutationResult firstRes = await workflow.ReplaceActorAvatarAsync(customId, uploadFile1);
        Assert.True(firstRes.Changed);
        ImageAssetContent? served1 = await assetService.ResolveActorAsync(customId, "thumbnail");
        Assert.NotNull(served1);

        ImageMutationResult secondRes = await workflow.ReplaceActorAvatarAsync(customId, uploadFile2);
        Assert.True(secondRes.Changed);
        ImageAssetContent? served2 = await assetService.ResolveActorAsync(customId, null);
        Assert.NotNull(served2);
        Assert.Equal(png2.LongLength, new FileInfo(served2!.Path).Length);

        // 3. SetActorAvatarFromMovieAsync picks a linked movie's existing cover image
        string moviePoster = Path.Combine(root, "movie1-poster.png");
        await File.WriteAllBytesAsync(moviePoster, png1);
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            string at = DateTimeOffset.UtcNow.ToString("O");
            await ExecuteAsync(conn,
                "INSERT INTO Images(MovieId,ActorId,ImageType,FilePath,Width,Height,FileSize,IsPrimary,Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,ValidatedAt,CreatedAt,UpdatedAt) VALUES(1,NULL,'Poster',$p,1,1,$sz,1,'User',0,0,'image/png','Valid',$at,$at,$at)",
                ("$p", moviePoster), ("$sz", png1.LongLength), ("$at", at));
        }

        ImageMutationResult fromMovieRes = await workflow.SetActorAvatarFromMovieAsync(customId, 1);
        Assert.True(fromMovieRes.Changed);
        ImageAssetContent? served3 = await assetService.ResolveActorAsync(customId, null);
        Assert.NotNull(served3);
        Assert.Equal(png1.LongLength, new FileInfo(served3!.Path).Length);
    }

    private async Task SeedSampleMoviesAsync()
    {
        string libRoot = Path.Combine(root, "media");
        Directory.CreateDirectory(Path.Combine(libRoot, "跳跳羊"));

        await using var conn = new SqliteConnection($"Data Source={Database}");
        await conn.OpenAsync();
        string at = DateTimeOffset.UtcNow.ToString("O");
        await ExecuteAsync(conn,
            "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType,IsFolder) VALUES(1,'国产短片',1,0,$at,$at,'Local',1)",
            ("$at", at));
        await ExecuteAsync(conn,
            "INSERT INTO LibraryFolders(Id,LibraryId,FolderPath,NormalizedPath,IsEnabled,CreatedAt,UpdatedAt) VALUES(1,1,$root,$normRoot,1,$at,$at)",
            ("$root", libRoot), ("$normRoot", libRoot.ToUpperInvariant()), ("$at", at));

        await ExecuteAsync(conn,
            "INSERT INTO Movies(Id,Code,Title,ReleaseDate,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'','【热带鱼】徐州极品小妹','',0,0,'pending','Test',$at,$at)",
            ("$at", at));
        await ExecuteAsync(conn,
            "INSERT INTO Movies(Id,Code,Title,ReleaseDate,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'','长腿嫩妻','',0,0,'pending','Test',$at,$at)",
            ("$at", at));
        await ExecuteAsync(conn,
            "INSERT INTO Movies(Id,Code,Title,ReleaseDate,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(3,'','Blacked - Skye West - Night Show','',0,0,'pending','Test',$at,$at)",
            ("$at", at));

        string p1 = Path.Combine(libRoot, "热带鱼-徐州极品小妹.mp4");
        string p2 = Path.Combine(libRoot, "跳跳羊", "长腿嫩妻.mp4");
        string p3 = Path.Combine(libRoot, "Blacked - Skye West - Night Show.mp4");
        await ExecuteAsync(conn,
            "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(1,1,1,$p,$n,'热带鱼-徐州极品小妹.mp4','.mp4',10,'Video','Local',1,'Present',0,$at,$at)",
            ("$p", p1), ("$n", p1.ToUpperInvariant()), ("$at", at));
        await ExecuteAsync(conn,
            "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(2,2,1,$p,$n,'长腿嫩妻.mp4','.mp4',10,'Video','Local',1,'Present',0,$at,$at)",
            ("$p", p2), ("$n", p2.ToUpperInvariant()), ("$at", at));
        await ExecuteAsync(conn,
            "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(3,3,1,$p,$n,'Blacked - Skye West - Night Show.mp4','.mp4',10,'Video','Local',1,'Present',0,$at,$at)",
            ("$p", p3), ("$n", p3.ToUpperInvariant()), ("$at", at));

        await ExecuteAsync(conn,
            "INSERT INTO Actors(Id,Name,NormalizedName,Source,CategoryId,CreatedAt,UpdatedAt) VALUES(100,'现有刮削演员','现有刮削演员','Scraper',NULL,$at,$at)",
            ("$at", at));
    }

    [Fact]
    public async Task MergePreservesSourceActorImagesBioFieldsAndExternalIds()
    {
        var service = new ActorCatalogService(Database);
        string avatar1 = Path.Combine(root, "avatar1.jpg");
        string avatar2 = Path.Combine(root, "avatar2.jpg");
        await File.WriteAllBytesAsync(avatar1, [1, 2, 3]);
        await File.WriteAllBytesAsync(avatar2, [4, 5, 6]);
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await ExecuteAsync(conn, """
                INSERT INTO Actors(Id,Name,NormalizedName,Gender,BirthDate,HeightCm,Cup,Description,Source,CreatedAt,UpdatedAt)
                VALUES (201,'主演员','主演员',2,NULL,NULL,NULL,NULL,'User',$at,$at),
                       (202,'别名演员','别名演员',2,'1995-05-05',162,'D','源简介','Scraper',$at,$at)
                """, ("$at", at));
            await ExecuteAsync(conn, """
                INSERT INTO Images(MovieId,ActorId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ValidationStatus,CreatedAt,UpdatedAt)
                VALUES (NULL,201,'ActorAvatar',$a1,1,'Manual','User',1,0,'Valid',$at,$at),
                       (NULL,202,'ActorAvatar',$a2,1,'JavBus','Provider',0,0,'Valid',$at,$at)
                """, ("$a1", avatar1), ("$a2", avatar2), ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO ExternalIds(EntityType,EntityId,Provider,ExternalId) VALUES('Actor',202,'JavBus','star-202')",
                ("$at", at));
        }

        var merged = await service.MergeAsync(new([201, 202], "主演员", null));
        Assert.True(merged.Changed);

        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using (var cmd = verify.CreateCommand()) {
            cmd.CommandText = "SELECT BirthDate, HeightCm, Cup, Description FROM Actors WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", merged.TargetId);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("1995-05-05", r.GetString(0));
            Assert.Equal(162, r.GetInt32(1));
            Assert.Equal("D", r.GetString(2));
            Assert.Equal("源简介", r.GetString(3));
        }
        await using (var imgCmd = verify.CreateCommand()) {
            imgCmd.CommandText = "SELECT COUNT(*), SUM(CASE WHEN IsPrimary=1 THEN 1 ELSE 0 END) FROM Images WHERE ActorId=$id AND ImageType='ActorAvatar'";
            imgCmd.Parameters.AddWithValue("$id", merged.TargetId);
            await using var r = await imgCmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal(2, r.GetInt64(0));
            Assert.Equal(1, r.GetInt64(1));
        }
        await using (var extCmd = verify.CreateCommand()) {
            extCmd.CommandText = "SELECT COUNT(*) FROM ExternalIds WHERE EntityType='Actor' AND EntityId=$id AND Provider='JavBus' AND ExternalId='star-202'";
            extCmd.Parameters.AddWithValue("$id", merged.TargetId);
            Assert.Equal(1L, Convert.ToInt64(await extCmd.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task AutoLinkRespectsManualActorsLockAllowsCoStarsAndTracksProfileFieldSources()
    {
        string libRoot = Path.Combine(root, "co-stars-lib");
        string duoDir = Path.Combine(libRoot, "双人合集");
        Directory.CreateDirectory(duoDir);
        string lockedVideo = Path.Combine(duoDir, "[Alice] & [Bob] locked.mp4");
        string unlockedVideo = Path.Combine(duoDir, "[Alice] & [Bob] unlocked.mp4");

        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await ExecuteAsync(conn,
                "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType,IsFolder) VALUES(1,'双人库',1,0,$at,$at,'Local',1)",
                ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO LibraryFolders(Id,LibraryId,FolderPath,NormalizedPath,IsEnabled,CreatedAt,UpdatedAt) VALUES(1,1,$root,$normRoot,1,$at,$at)",
                ("$root", libRoot), ("$normRoot", libRoot.ToUpperInvariant()), ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(10,'','[Alice] & [Bob] locked',0,0,'pending','Test',$at,$at),(11,'','[Alice] & [Bob] unlocked',0,0,'pending','Test',$at,$at)",
                ("$at", at));
            await ExecuteAsync(conn,
                "INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt) VALUES(10,10,1,$p1,$n1,'locked.mp4','.mp4',10,'Video','Local',1,'Present',0,$at,$at),(11,11,1,$p2,$n2,'unlocked.mp4','.mp4',10,'Video','Local',1,'Present',0,$at,$at)",
                ("$p1", lockedVideo), ("$n1", lockedVideo.ToUpperInvariant()), ("$p2", unlockedVideo), ("$n2", unlockedVideo.ToUpperInvariant()), ("$at", at));
            // User manually removed actors from Movie 10 -> Actors lock set
            await ExecuteAsync(conn, "INSERT INTO MovieManualEdits(MovieId,FieldName,UpdatedAt) VALUES(10,'Actors',$at)", ("$at", at));
            // Scraped actor "Charlie" ready to be promoted
            await ExecuteAsync(conn, "INSERT INTO Actors(Id,Name,NormalizedName,LegacySource,CreatedAt,UpdatedAt) VALUES(301,'Charlie','CHARLIE','MetaTube',$at,$at)", ("$at", at));
        }

        // Auto-link Alice & Bob -> unlocked Movie 11 gets BOTH (auto-link doesn't self-lock Actors), locked Movie 10 stays empty!
        var (aliceId, _, aliceLinked, _) = await catalog.CreateCustomActorAsync(new("Alice", "Alis", Description: "Bio", AutoLinkMatchedMovies: true));
        Assert.Equal(1, aliceLinked);
        var (bobId, _, bobLinked, _) = await catalog.CreateCustomActorAsync(new("Bob", AutoLinkMatchedMovies: true));
        Assert.Equal(1, bobLinked);

        // Explicitly linking Movie 10 overrides lock and marks Actors lock
        await catalog.CreateCustomActorAsync(new("Charlie", Alias: "Chaz", LinkMovieIds: [10], AutoLinkMatchedMovies: false));
        // Batch auto-link must still skip locked Movie 10
        await catalog.LinkAllCustomActorsMatchedMoviesAsync();

        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using (var cmd = verify.CreateCommand()) {
            cmd.CommandText = "SELECT ActorId FROM MovieActors WHERE MovieId=11 ORDER BY ActorId";
            var linked11 = new List<long>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) linked11.Add(r.GetInt64(0));
            Assert.Equal([aliceId, bobId], linked11);
        }
        await using (var cmd = verify.CreateCommand()) {
            cmd.CommandText = "SELECT COUNT(*) FROM MovieActors WHERE MovieId=10 AND ActorId IN ($a,$b)";
            cmd.Parameters.AddWithValue("$a", aliceId);
            cmd.Parameters.AddWithValue("$b", bobId);
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }

        // Verify ProfileFieldSourcesJson tracked user edits on both created & promoted custom actors
        var profileService = new ActorProfileService(Database);
        ActorProfileMergeResult createMerge = await profileService.MergeAsync(aliceId, new("Minnano", "Alice", "https://example.test", 0.99, new(Description: "Remote Bio", Aliases: ["Other"])), CancellationToken.None);
        Assert.Contains("Description:userEdited", createMerge.Conflicts);
        Assert.Contains("Alias:userEdited", createMerge.Conflicts);

        ActorProfileMergeResult promoteMerge = await profileService.MergeAsync(301, new("Minnano", "Charlie", "https://example.test", 0.99, new(Aliases: ["RemoteAlias"])), CancellationToken.None);
        Assert.Contains("Alias:userEdited", promoteMerge.Conflicts);
    }

    [Fact]
    public async Task ReadGroupsReflectsFavoriteAndUnlinkDeleteClearsActorsLockOnlyForMoviesLeftWithoutActors()
    {
        await SeedSampleMoviesAsync();
        var writer = new ProductWriter(Database);

        var (favoriteId, _, _, _) = await catalog.CreateCustomActorAsync(new("收藏测试演员"));
        EntityFavoriteResultDto favoriteOn = await writer.SetEntityFavoriteAsync("actor", favoriteId, true);
        Assert.True(favoriteOn.Favorite);
        CustomActorOptionDto favoriteOption = (await catalog.ReadGroupsAsync())
            .SelectMany(group => group.Actors)
            .Single(actor => actor.Id == favoriteId);
        Assert.True(favoriteOption.IsFavorite);

        EntityFavoriteResultDto favoriteOff = await writer.SetEntityFavoriteAsync("actor", favoriteId, false);
        Assert.False(favoriteOff.Favorite);
        CustomActorOptionDto unfavoriteOption = (await catalog.ReadGroupsAsync())
            .SelectMany(group => group.Actors)
            .Single(actor => actor.Id == favoriteId);
        Assert.False(unfavoriteOption.IsFavorite);

        var (deleteId, _, _, _) = await catalog.CreateCustomActorAsync(new("待解除关联演员", LinkMovieIds: [1, 3]));
        var (keepId, _, _, _) = await catalog.CreateCustomActorAsync(new("保留关联演员", LinkMovieIds: [1, 2]));
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            string at = DateTimeOffset.UtcNow.ToString("O");
            await ExecuteAsync(conn,
                "INSERT OR REPLACE INTO MovieManualEdits(MovieId,FieldName,UpdatedAt) VALUES(1,'Actors',$at),(2,'Actors',$at),(3,'Actors',$at)",
                ("$at", at));
        }

        ImpactPreview preview = await catalog.PreviewDeleteAsync(deleteId);
        Assert.Equal(2, preview.AffectedMovies);
        await catalog.DeleteAsync(deleteId, new(preview.ConfirmationToken, UnlinkMovies: true));

        await using var verify = new SqliteConnection($"Data Source={Database};Mode=ReadOnly");
        await verify.OpenAsync();
        async Task<long> ActorsLockCountAsync(long movieId) {
            await using var cmd = verify.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM MovieManualEdits WHERE MovieId=$movie AND FieldName='Actors'";
            cmd.Parameters.AddWithValue("$movie", movieId);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        Assert.Equal(1L, await ActorsLockCountAsync(1));
        Assert.Equal(1L, await ActorsLockCountAsync(2));
        Assert.Equal(0L, await ActorsLockCountAsync(3));

        await using (var remain = verify.CreateCommand()) {
            remain.CommandText = "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1 AND ActorId=$id";
            remain.Parameters.AddWithValue("$id", keepId);
            Assert.Equal(1L, Convert.ToInt64(await remain.ExecuteScalarAsync()));
        }
    }

    private static async Task ExecuteAsync(SqliteConnection conn, string sql, params (string, object?)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }
}
