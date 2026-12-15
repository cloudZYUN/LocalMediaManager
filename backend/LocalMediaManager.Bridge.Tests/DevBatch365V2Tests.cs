using System.Text.Json;
using LocalMediaManager.Bridge;
using LocalMediaManager.Migration;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class DevBatch365V2Tests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-dev365v2-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public DevBatch365V2Tests()
    {
        Directory.CreateDirectory(root);
        DatabaseUpgradeRunner.InitializeFreshAsync(root).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    [Fact]
    public async Task ThreeLetterAsciiStageNamesHaveZeroFalseAlarmsWhileStopwordsAndChineseForeignBioAreCaught()
    {
        // Nia & RUU are real 3-letter ASCII stage names (NOT ultra-short generic stopwords).
        Assert.False(ActorNameSanitizer.IsUltraShortGenericName("Nia"));
        Assert.False(ActorNameSanitizer.IsUltraShortGenericName("RUU"));
        Assert.False(ActorNameSanitizer.IsUltraShortGenericName("RIO"));
        Assert.False(ActorNameSanitizer.IsUltraShortGenericName("miru"));
        // Stopwords and <=2 ASCII remain ultra-short generic.
        Assert.True(ActorNameSanitizer.IsUltraShortGenericName("Ai"));
        Assert.True(ActorNameSanitizer.IsUltraShortGenericName("Yu"));
        Assert.True(ActorNameSanitizer.IsUltraShortGenericName("You"));
        Assert.True(ActorNameSanitizer.IsUltraShortGenericName("May"));
        Assert.True(ActorNameSanitizer.IsUltraShortGenericName("Her"));
        Assert.True(ActorNameSanitizer.IsUltraShortGenericName("爱"));
        Assert.True(ActorNameSanitizer.IsUltraShortGenericName("あい"));

        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await ExecuteAsync(conn, """
                INSERT INTO Actors(Id, Name, NormalizedName, Alias, Gender, BirthDate, Description, HeightCm, Cup, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                    (2001, 'Nia', 'NIA', 'にあ, 伊藤梅尔, 伊東愛瑠, 伊東芽瑠, 伊東める, いとうめる, Ito Meru, 伊藤める, Meru Ito, Nia2, ニア', 2, '1999-03-01', NULL, 158, 'D', '{}', $now, $now),
                    (2002, 'RUU', 'RUU', '十束るう, 戸塚真紀', 2, '1998-04-02', NULL, 160, 'C', '{}', $now, $now),
                    (2003, '爱', '爱', 'あい', 2, '1997-02-25', '七濑爱丽丝（日语：七瀬 アリス／ななせ アリス，罗马化：Nanase Alice，1997年2月25日—）是日本AV女优、写真偶像。埼玉县出身，为MOODYZ专属女优。', 155, 'F', '{}', $now, $now);
                """, ("$now", now));
        }

        var catalog = new ActorCatalogService(Database);
        ActorProfilePollutionPreviewDto preview = await catalog.PreviewProfilePollutionAsync();

        // Nia & RUU MUST NOT be flagged; '爱' (whose translated bio says '七濑爱丽丝' containing the char '爱') MUST be caught!
        Assert.DoesNotContain(preview.Items, x => x.Name == "Nia");
        Assert.DoesNotContain(preview.Items, x => x.Name == "RUU");
        PollutedActorItemDto aiItem = Assert.Single(preview.Items, x => x.Name == "爱");
        Assert.Equal("ShortNamePolluted", aiItem.Reason);
        Assert.Equal("ResetAutoProfile", aiItem.RepairAction);

        // Repairing '爱' wipes the foreign bio/birth/alias and sets batch cooldown so it never re-pollutes.
        ActorProfilePollutionRepairResultDto repaired = await catalog.RepairProfilePollutionAsync(
            new(preview.ConfirmationToken, ActorIds: [2003], ClearAutoAvatars: true));
        Assert.Equal(1, repaired.RepairedCount);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Alias, BirthDate, Description, ProfileFieldSourcesJson FROM Actors WHERE Id=2003";
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.True(r.IsDBNull(0));
            Assert.True(r.IsDBNull(1));
            Assert.True(r.IsDBNull(2));
            Assert.Contains(ActorProfileService.BatchNoMetadataCheckedMarker, r.GetString(3));
        }
    }

    [Fact]
    public async Task ShortPureKanaCardsCannotHijackFullNameActressesOrIngestMultiSurnameAliases()
    {
        Assert.True(ActorNameSanitizer.IsShortPureKanaName("ほのか"));
        Assert.True(ActorNameSanitizer.IsShortPureKanaName("みさき"));
        Assert.True(ActorNameSanitizer.IsShortPureKanaName("みつき"));
        Assert.True(ActorNameSanitizer.IsShortPureKanaName("つぼみ"));
        Assert.False(ActorNameSanitizer.IsShortPureKanaName("miru"));
        Assert.False(ActorNameSanitizer.IsShortPureKanaName("桜わかな"));
        Assert.False(ActorNameSanitizer.IsShortPureKanaName("似鳥"));

        Assert.Equal(3, ActorNameSanitizer.CountDisjointKanjiFullSurnames(["古川ほのか", "辻井ほのか", "桜わかな"]));
        Assert.Equal(1, ActorNameSanitizer.CountDisjointKanjiFullSurnames(["橋本ありな", "桥本有菜"]));
        Assert.Equal(0, ActorNameSanitizer.CountDisjointKanjiFullSurnames(["Tsubomi", "蕾"]));

        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await ExecuteAsync(conn, """
                INSERT INTO Actors(Id, Name, NormalizedName, Alias, Gender, BirthDate, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                    (3001, 'ほのか', 'ほのか', '古川ほのか, 辻井ほのか, 桜わかな', 2, NULL, '{}', $now, $now),
                    (3002, 'ほのか', 'ほのか2', '桜わかな', 2, NULL, '{}', $now, $now),
                    (3003, 'つぼみ', 'つぼみ', 'Tsubomi, 蕾', 2, '1987-12-25', '{}', $now, $now),
                    (3004, '橋本ありな', '橋本ありな', '新ありな, Arina Hashimoto', 2, '1996-12-15', '{}', $now, $now),
                    (3005, 'ほのか (22)', 'ほのか (22)', NULL, 2, NULL, '{}', $now, $now);
                """, ("$now", now));

            // 1. Even if ほのか has ONLY 1 alias '桜わかな', ResolveExistingActorForSyncAsync MUST NEVER hijack '桜わかな' onto ほのか!
            long resolvedSakura = await ActorCatalogService.ResolveExistingActorForSyncAsync(conn, null, "桜わかな", [3001, 3002]);
            Assert.Equal(0, resolvedSakura);
            Assert.False(ActorCatalogService.MatchesMovieActorIdentity("桜わかな", "ほのか", "桜わかな"));

            // 2. Real full-name alias matching (新ありな -> 橋本ありな) and exact primary matching (つぼみ -> つぼみ) still work!
            long resolvedArina = await ActorCatalogService.ResolveExistingActorForSyncAsync(conn, null, "新ありな");
            Assert.Equal(3004, resolvedArina);
            long resolvedTsubomi = await ActorCatalogService.ResolveExistingActorForSyncAsync(conn, null, "つぼみ");
            Assert.Equal(3003, resolvedTsubomi);
        }

        // 3. Real 3-kana multi-alias actresses (つぼみ / なごみ / ゆいか / このみ / みくる) MUST have ZERO pollution false alarms!
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await ExecuteAsync(conn, """
                INSERT INTO Actors(Id, Name, NormalizedName, Alias, Gender, BirthDate, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                    (3010, 'なごみ', 'なごみ', '天月叶菜, あまつきかな, Amatsuki Kana, Nagomi, 月見叶菜, つきみかな, Tsukimi Kana, なごみ2, Nagomi2, 叶菜', 2, '1995-05-01', '{}', $now, $now),
                    (3011, 'ゆいか', 'ゆいか', '清水ゆきえ, しみずゆきえ, Simizu Yukie, 池上真子, いけがみまこ, Ikegami Mako, ゆいか2, Yuika, ゆきえ, 真子', 2, '1996-06-01', '{}', $now, $now),
                    (3012, 'このみ', 'このみ', 'みなもとみいな, Minamoto Miina, 青柳早希子, あおやぎさきこ, Aoyagi Sakiko, 中谷美穂, なかたにみほ, Nakatani Miho, Konomi, 美穂', 2, '1994-07-01', '{}', $now, $now),
                    (3013, 'みくる', 'みくる', '神代にな, かみしろにな, Kamishiro Nina, Mikuru, 浜崎美空, はまざきみく, Hamasaki Miku, にな, 美空, みく', 2, '1997-08-01', '{}', $now, $now);
                """, ("$now", now));
            await ExecuteAsync(conn, "UPDATE Actors SET Alias='真希瀬るな, まきせるな, Makise Runa, 吉瀬晴美, きちせはるみ, Kichise Harumi, Tsubomi, 蕾, つぼみん, Runa' WHERE Id=3003");
        }
        var catalog = new ActorCatalogService(Database);
        ActorProfilePollutionPreviewDto pollution = await catalog.PreviewProfilePollutionAsync();
        Assert.DoesNotContain(pollution.Items, x => x.Id is 3003 or 3010 or 3011 or 3012 or 3013);

        // 4. SelectSafeAnchorCandidate accepts clean 3-kana exact match while blocking polluted >=35-alias explosion or ultra-short '爱'.
        ActorProfileCandidate cleanTsubomiCandidate = new("Amane", "つぼみ", "https://example.test/t", 0.97,
            new(BirthDate: "1987-12-25", Aliases: ["Tsubomi", "蕾", "真希瀬るな", "吉瀬晴美"]));
        Assert.NotNull(ActorProfileProviderService.SelectSafeAnchorCandidate("つぼみ", [cleanTsubomiCandidate]));
        Assert.Null(ActorProfileProviderService.SelectSafeAnchorCandidate("爱", [
            new("Amane", "爱", "https://example.test/ai", 0.97, new(Aliases: ["七瀬アリス", "飯島愛"]))]));

        // 5. Duplicate preview must NOT mark 'ほのか' + 'ほのか (22)' as high-confidence duplicates!
        IReadOnlyList<ActorDuplicateGroupDto> dupGroups = await catalog.ReadDuplicateGroupsAsync();
        Assert.DoesNotContain(dupGroups, g => g.HighConfidence
            && g.Actors.Any(a => a.Id == 3001)
            && g.Actors.Any(a => a.Id == 3005));
    }

    [Fact]
    public async Task EmptyActorsOptInShortKanaBucketCleanupProtectsRealActressesAndRemovesAmateurBucketsOnly()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        string userEditedJson = JsonSerializer.Serialize(new Dictionary<string, ActorProfileFieldSource> {
            ["Gender"] = new("User", now, true),
        });
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await ExecuteAsync(conn, """
                INSERT INTO Libraries(Id, Name, LibraryType, IsEnabled, CreatedAt, UpdatedAt)
                VALUES(1, '标准库', 'Standard', 1, $now, $now);
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(101, 'SIRO-1001', 'みつき (22) 素人', 1, 'complete', $now, $now, $now),
                      (102, 'SNOS-177', 'miru 作品', 1, 'complete', $now, $now, $now),
                      (103, 'TSUB-001', 'つぼみ 作品', 1, 'complete', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES(101, 101, 1, 'D:\std\SIRO-1001.mp4', 'd:\std\siro-1001.mp4', 'SIRO-1001.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (102, 102, 1, 'D:\std\SNOS-177.mp4', 'd:\std\snos-177.mp4', 'SNOS-177.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (103, 103, 1, 'D:\std\TSUB-001.mp4', 'd:\std\tsub-001.mp4', 'TSUB-001.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, Source, Gender, BirthDate, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                    (4001, 'みつき', 'みつき', 'Scraper', 2, NULL, '{}', $now, $now),
                    (4002, 'miru', 'MIRU', 'Scraper', 2, NULL, '{}', $now, $now),
                    (4003, 'つぼみ', 'つぼみ', 'Scraper', 2, '1987-12-25', '{}', $now, $now),
                    (4004, 'ほのか', 'ほのか', 'User', 2, NULL, '{}', $now, $now),
                    (4005, 'みさき', 'みさき', 'Scraper', 2, NULL, '{}', $now, $now),
                    (4006, 'ゆい', 'ゆい', 'Scraper', 2, NULL, $userEditedJson, $now, $now);
                INSERT INTO UserEntityFavorites(EntityType, EntityId, CreatedAt)
                VALUES('actor', 4005, $now);
                INSERT INTO Images(MovieId, ActorId, ImageType, FilePath, ValidationStatus, IsPrimary, CreatedAt, UpdatedAt)
                VALUES(NULL, 4001, 'ActorAvatar', 'D:\invalid\placeholder.jpg', 'Missing', 1, $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder)
                VALUES(101, 4001, '', 0), (102, 4002, '', 0), (103, 4003, '', 0), (101, 4004, '', 1), (101, 4005, '', 2), (101, 4006, '', 3);
                """, ("$now", now), ("$userEditedJson", userEditedJson));
        }

        var catalog = new ActorCatalogService(Database);
        // Default OFF: none of the movie-linked actors are eligible; shortKanaBucketCount = 3 (みつき, みさき, ゆい).
        EmptyActorCleanPreviewDto defaultPreview = await catalog.PreviewEmptyActorsCleanAsync();
        Assert.Equal(3, defaultPreview.ShortKanaBucketCount);
        Assert.Equal(0, defaultPreview.EligibleCount);

        // Opt-in ON without favorite/userEdited overrides:
        // - みつき (#4001, even with an Invalid placeholder Images row!) IS eligible;
        // - みさき (#4005, favorited) & ゆい (#4006, userEdited) are protected -> ProtectedSkippedCount == 2,
        //   FavoriteCount == 1, UserEditedCount == 1 (never 0 when holding back opted-in buckets!).
        EmptyActorCleanPreviewDto optInPreview = await catalog.PreviewEmptyActorsCleanAsync(includeShortKanaBuckets: true);
        Assert.Equal(2, optInPreview.ProtectedSkippedCount);
        Assert.Equal(1, optInPreview.FavoriteCount);
        Assert.Equal(1, optInPreview.UserEditedCount);
        EmptyActorItemDto onlyBucket = Assert.Single(optInPreview.Items);
        Assert.Equal(4001, onlyBucket.Id);
        Assert.Equal("ShortKanaBucket", onlyBucket.Reason);

        // Opt-in with favorite + userEdited included -> all 3 short-kana buckets become eligible, while miru, つぼみ, User ほのか stay protected!
        EmptyActorCleanPreviewDto fullOptIn = await catalog.PreviewEmptyActorsCleanAsync(
            includeUserEdited: true, includeFavorites: true, includeShortKanaBuckets: true);
        Assert.Equal(3, fullOptIn.EligibleCount);
        Assert.Equal(0, fullOptIn.ProtectedSkippedCount);
        Assert.DoesNotContain(fullOptIn.Items, x => x.Id is 4002 or 4003 or 4004);

        EmptyActorCleanResultDto cleaned = await catalog.CleanEmptyActorsAsync(new(
            optInPreview.ConfirmationToken,
            ActorIds: [4001],
            IncludeShortKanaBuckets: true));
        Assert.Equal(1, cleaned.DeletedCount);

        // Movie SIRO-1001 still exists untouched; miru, つぼみ, User ほのか, favorited みさき, userEdited ゆい remain intact!
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            Assert.Equal(1L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM Movies WHERE Id=101"));
            Assert.Equal(0L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM Actors WHERE Id=4001"));
            Assert.Equal(5L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM Actors WHERE Id IN (4002,4003,4004,4005,4006)"));
        }
    }

    [Fact]
    public async Task SingleActorCompletionEntersTasksAndBypassesBatchCooldown()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        string cooledJson = JsonSerializer.Serialize(new Dictionary<string, ActorProfileFieldSource> {
            [ActorProfileService.BatchNoMetadataCheckedMarker] = new("System", now, false),
        });
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await ExecuteAsync(conn, """
                INSERT INTO Actors(Id, Name, NormalizedName, Gender, AvatarFetchStatus, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES(5001, '希島あいり', '希島あいり', 2, 'NoSource', $json, $now, $now);
                """, ("$json", cooledJson), ("$now", now));
        }

        var settingsService = new MetadataProviderSettingsService(Database);
        var profileService = new ActorProfileService(Database);
        var providerService = new ActorProfileProviderService(
            Database,
            settingsService,
            new MinnanoActorProfileProvider(),
            new WikipediaJpActorProfileProvider(),
            profileService);
        var taskLogs = new TaskLogService(Database);
        var taskService = new ActorProfileCompleteTaskService(Database, providerService, taskLogs);

        // Both batch mode (cooldown removed) and explicit single-actor ActorId=5001 target her directly.
        Assert.Equal(1, await providerService.CountTargetsAsync(new ActorProfileCompleteCommand(AllActors: true), CancellationToken.None));
        Assert.Equal(1, await providerService.CountTargetsAsync(new ActorProfileCompleteCommand(ActorId: 5001), CancellationToken.None));

        ActorProfileCompleteLaunchResult launched = await taskService.EnqueueAsync(new ActorProfileCompleteCommand(ActorId: 5001));
        Assert.True(launched.TaskId > 0);
        Assert.Equal(1, launched.TotalItems);
        Assert.Equal("Pending", launched.Status);

        // Deduplicating the same single actor returns the same task ID.
        ActorProfileCompleteLaunchResult deduped = await taskService.EnqueueAsync(new ActorProfileCompleteCommand(ActorId: 5001));
        Assert.Equal(launched.TaskId, deduped.TaskId);

        // Verify persisted Task row has Provider='希島あいり' and TaskType='ActorProfileComplete'.
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT TaskType, Provider, TotalItems FROM Tasks WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", launched.TaskId);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("ActorProfileComplete", r.GetString(0));
            Assert.Equal("希島あいり", r.GetString(1));
            Assert.Equal(1, r.GetInt32(2));
        }
    }

    [Fact]
    public async Task ActorMovieRecalibrationFixesHijackedMoviesPreservesLegitimateAndLockedAndFailsClosed()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await ExecuteAsync(conn, """
                INSERT INTO Libraries(Id, Name, LibraryType, IsEnabled, CreatedAt, UpdatedAt)
                VALUES(1, '标准库', 'Standard', 1, $now, $now);
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES
                    (601, 'IPZZ-071', '桜わかな 原标题保持不变', 1, 'complete', $now, $now, $now),
                    (602, 'SNOS-177', 'miru 作品1', 1, 'complete', $now, $now, $now),
                    (603, 'SNOS-078', 'miru 作品2', 1, 'complete', $now, $now, $now),
                    (604, 'LOCK-001', '手工锁定演员片', 1, 'complete', $now, $now, $now),
                    (605, 'FAIL-001', '无刮削结果片', 1, 'complete', $now, $now, $now),
                    (606, 'KISH-001', '希島あいり 正常片', 1, 'complete', $now, $now, $now),
                    (607, 'KAWD-578', 'なごみ 正常片', 1, 'complete', $now, $now, $now),
                    (608, 'SSIS-801', '三上悠亜 未补全片1', 1, 'complete', $now, $now, $now),
                    (609, 'SSIS-802', '三上悠亜 未补全片2', 1, 'complete', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES
                    (601, 601, 1, 'D:\std\IPZZ-071.mp4', 'd:\std\ipzz-071.mp4', 'IPZZ-071.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                    (602, 602, 1, 'D:\std\SNOS-177.mp4', 'd:\std\snos-177.mp4', 'SNOS-177.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                    (603, 603, 1, 'D:\std\SNOS-078.mp4', 'd:\std\snos-078.mp4', 'SNOS-078.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                    (604, 604, 1, 'D:\std\LOCK-001.mp4', 'd:\std\lock-001.mp4', 'LOCK-001.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                    (605, 605, 1, 'D:\std\FAIL-001.mp4', 'd:\std\fail-001.mp4', 'FAIL-001.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                    (606, 606, 1, 'D:\std\KISH-001.mp4', 'd:\std\kish-001.mp4', 'KISH-001.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                    (607, 607, 1, 'D:\std\KAWD-578.mp4', 'd:\std\kawd-578.mp4', 'KAWD-578.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                    (608, 608, 1, 'D:\std\SSIS-801.mp4', 'd:\std\ssis-801.mp4', 'SSIS-801.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                    (609, 609, 1, 'D:\std\SSIS-802.mp4', 'd:\std\ssis-802.mp4', 'SSIS-802.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, Source, Gender, BirthDate, Description, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                    (6001, 'ほのか', 'ほのか', 'Scraper', 2, NULL, NULL, '{}', $now, $now),
                    (6002, 'miru', 'MIRU', 'Scraper', 2, NULL, NULL, '{}', $now, $now),
                    (6003, '希島あいり', '希島あいり', 'Scraper', 2, '1988-12-24', '日本女优', '{}', $now, $now),
                    (6004, 'なごみ', 'なごみ', 'Scraper', 2, '1995-05-01', '元AV女优', '{}', $now, $now),
                    (6005, '三上悠亜', '三上悠亜', 'Scraper', NULL, NULL, NULL, '{}', $now, $now);
                INSERT INTO Images(MovieId, ActorId, ImageType, FilePath, ValidationStatus, IsPrimary, CreatedAt, UpdatedAt)
                VALUES(NULL, 6004, 'ActorAvatar', 'D:\avatars\nagomi.jpg', 'Valid', 1, $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder)
                VALUES
                    (601, 6001, '', 0),
                    (602, 6002, '', 0),
                    (603, 6002, '', 0),
                    (604, 6001, '', 0),
                    (605, 6001, '', 0),
                    (606, 6003, '', 0),
                    (607, 6004, '', 0),
                    (608, 6005, '', 0),
                    (609, 6005, '', 0);
                INSERT INTO MovieManualEdits(MovieId, FieldName, UpdatedAt)
                VALUES(604, 'Actors', $now);
                """, ("$now", now));
        }

        var fakeProvider = new FakeRecalibrationMetadataProvider(new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) {
            ["IPZZ-071"] = ["桜わかな"],
            ["SNOS-177"] = ["miru"],
            ["SNOS-078"] = ["miru"],
            ["LOCK-001"] = ["別女優"],
            ["FAIL-001"] = [], // empty -> fail-closed!
        });

        var settingsService = new MetadataProviderSettingsService(Database);
        var taskLogs = new TaskLogService(Database);
        var service = new ActorMovieRecalibrationTaskService(Database, settingsService, fakeProvider, taskLogs);

        // 1. Preview surfaces ほのか (ShortKanaOrUltraShort, 2 unlocked coded movies: IPZZ-071 & FAIL-001)
        //    and miru (EmptyProfileMultiMovie, 2 coded movies: SNOS-177 & SNOS-078), while skipping 希島あいり & locked LOCK-001!
        ActorMovieRecalibrationPreviewDto preview = await service.PreviewAsync();
        Assert.Equal(2, preview.SuspectActorCount);
        Assert.Equal(4, preview.TotalUniqueCodedMovies);
        Assert.Contains(preview.Candidates, c => c.ActorId == 6001 && c.SuspectReason == "ShortKanaOrUltraShort" && c.CodedMovieCount == 2);
        Assert.Contains(preview.Candidates, c => c.ActorId == 6002 && c.SuspectReason == "EmptyProfileMultiMovie" && c.CodedMovieCount == 2);
        Assert.DoesNotContain(preview.Candidates, c => c.ActorId == 6003);
        Assert.DoesNotContain(preview.Candidates, c => c.ActorId == 6004); // healthy 3-kana なごみ with avatar + birthday + 1 movie is NOT flagged!
        Assert.DoesNotContain(preview.Candidates, c => c.ActorId == 6005); // un-enriched full-name actress 三上悠亜 in 50k-movie library is NOT falsely flagged!

        // 2. Start & execute worker until completion.
        ActorMovieRecalibrationStartResultDto started = await service.StartAsync(new(IncludeAllSuspects: true));
        Assert.False(started.AlreadyRunning);
        Assert.Equal(4, started.ProgressTotal);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await service.StartAsync(cts.Token);
        try {
            ActorMovieRecalibrationLatestStateDto latest;
            while (true) {
                latest = await service.GetLatestAsync(cts.Token);
                if (latest.ActiveTask is null && latest.LatestFinishedTask is not null)
                    break;
                await Task.Delay(100, cts.Token);
            }

            Assert.Equal("Completed", latest.LatestFinishedTask!.Status);
            Assert.NotNull(latest.Result);
            Assert.Equal(4, latest.Result!.CheckedMovies);
            Assert.Equal(1, latest.Result.UpdatedMovies);   // IPZZ-071
            Assert.Equal(2, latest.Result.UnchangedMovies); // SNOS-177, SNOS-078
            Assert.Equal(1, latest.Result.SkippedMovies);   // FAIL-001 (fail-closed)
            Assert.Equal(0, latest.Result.FailedMovies);

            ActorMovieRecalibrationChangeDto change = Assert.Single(latest.Result.RecentChanges);
            Assert.Equal("IPZZ-071", change.Code);
            Assert.Equal(["ほのか"], change.PreviousActors);
            Assert.Equal(["桜わかな"], change.UpdatedActors);
        } finally {
            await service.StopAsync(CancellationToken.None);
        }

        // 3. Verify DB state: IPZZ-071 now belongs to 桜わかな (title & rating untouched!), miru kept SNOS-177/078, LOCK-001 & FAIL-001 untouched!
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            string ipzzActors = await ScalarTextAsync(conn,
                "SELECT group_concat(a.Name, ',') FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=601") ?? "";
            Assert.Equal("桜わかな", ipzzActors);
            Assert.Equal("桜わかな 原标题保持不变", await ScalarTextAsync(conn, "SELECT Title FROM Movies WHERE Id=601"));

            string snosActors = await ScalarTextAsync(conn,
                "SELECT group_concat(a.Name, ',') FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=602") ?? "";
            Assert.Equal("miru", snosActors);

            string lockActors = await ScalarTextAsync(conn,
                "SELECT group_concat(a.Name, ',') FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=604") ?? "";
            Assert.Equal("ほのか", lockActors);

            string failActors = await ScalarTextAsync(conn,
                "SELECT group_concat(a.Name, ',') FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=605") ?? "";
            Assert.Equal("ほのか", failActors);
        }
    }

    [Fact]
    public async Task RealDbProlificFullNameActressesZeroFalseAlarmAndFc2DirtyFilteredOutOfRecalibration()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await ExecuteAsync(conn, """
                INSERT INTO Libraries(Id, Name, LibraryType, IsEnabled, CreatedAt, UpdatedAt)
                VALUES(1, '标准库', 'Standard', 1, $now, $now);
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(701, 'HMN-597', '藤森里穂作品', 1, 'complete', $now, $now, $now),
                      (702, 'MEYD-807', '黒川すみれ作品', 1, 'complete', $now, $now, $now),
                      (703, 'FC2-PPV-4719763', '素人FC2', 1, 'complete', $now, $now, $now),
                      (704, '200GANA-3339', '脏词测试', 1, 'complete', $now, $now, $now),
                      (705, 'SNIS-557', '葵作品1', 1, 'complete', $now, $now, $now),
                      (706, 'SSNI-444', '葵作品2', 1, 'complete', $now, $now, $now),
                      (707, 'DSAM-006', 'うらら串并测试', 1, 'complete', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES(701, 701, 1, 'D:\std\HMN-597.mp4', 'd:\std\hmn-597.mp4', 'HMN-597.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (702, 702, 1, 'D:\std\MEYD-807.mp4', 'd:\std\meyd-807.mp4', 'MEYD-807.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (703, 703, 1, 'D:\std\FC2-PPV-4719763.mp4', 'd:\std\fc2-ppv-4719763.mp4', 'FC2-PPV-4719763.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (704, 704, 1, 'D:\std\200GANA-3339.mp4', 'd:\std\200gana-3339.mp4', '200GANA-3339.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (705, 705, 1, 'D:\std\SNIS-557.mp4', 'd:\std\snis-557.mp4', 'SNIS-557.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (706, 706, 1, 'D:\std\SSNI-444.mp4', 'd:\std\ssni-444.mp4', 'SSNI-444.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (707, 707, 1, 'D:\std\DSAM-006.mp4', 'd:\std\dsam-006.mp4', 'DSAM-006.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, Alias, Gender, BirthDate, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                    (7001, '藤森里穂', '藤森里穂', '藤森里穗, Riho Fujimori, 山本しゅり, はるかみらい, 前田由美, 神戸まなみ, 明日香未来, 森川あやみ, 遥まいみ, 西山里穂, 有村あおい, 瀧本しおり, 井上遥香, 加藤ゆり, 牧野宏美, ふじもりりほ, Fujimori Riho, いのうえはるか, Inoue Haruka, まえだゆみ, Maeda Yumi, かとうゆり, Kato Yuri, しゅり, Shuri, Haruka Mirai, やまもとしゅり, Yamamo Shuri, ありむらあおい, Arimura Aoi, はるかまいみ, Haruka Maimi, あすかみらい, Asuka Mirai, たきもとしおり, Takimoto Shiori, にしやまりほ, Nishiyama Riho', 2, '1996-12-03', '{}', $now, $now),
                    (7002, '黒川すみれ', '黒川すみれ', '稻川夏目, Sumire Kurokawa, 西田那津, 稲川なつめ, 上村ちひろ, 川野由美子, 須河内彩寧, 辻村成美, 西内りりか, 西島すみれ, くろかわすみれ, Kurokawa Sumire, にしうちりりか, Nishiuchi Ririka, 田丸麻紀子, たまるまきこ, Makiko Tamaru, 片瀬真由, かたせまゆ, katase mayu, いながわなつめ, Inagawa Natsume, つじむらなるみ, Tsujimura Narumi, にしだなつ, Nishida Natsu, にしじますみれ, Nishijima Sumire, 篠原かすみ, しのはらかすみ, Sinohara Kasumi', 2, '1991-06-04', '{}', $now, $now),
                    (7003, 'ありな', 'ありな', NULL, 2, NULL, '{}', $now, $now),
                    (7004, '<img', '<IMG', NULL, NULL, NULL, '{}', $now, $now),
                    (7005, '葵', '葵', NULL, 2, NULL, '{}', $now, $now),
                    (7006, 'うらら', 'うらら', '大崎涼, 美谷朱里, 美谷朱音, 三上江里, 花音うらら, 花音麗, 辻みるか, 浦本花音, 丘えりな, 片岡絵里, 葵ひろか, 内山あすか, 榎野香緒里, 立花りこ, 武田保志未, Urara, Akane Mitani, Urara Kanon, Erina Oka, Rico Tachibana, おおざきりょう, みたにあかね, かのんうらら, おかえりな, うちやまあすか, えのかおり, たちばなりこ, Ozaki Ryo, Mitani Akane, Kanon Urara, Oka Erina', 2, '1997-04-15', '{}', $now, $now);
                INSERT INTO Images(MovieId, ActorId, ImageType, FilePath, ValidationStatus, IsPrimary, CreatedAt, UpdatedAt)
                VALUES(NULL, 7005, 'ActorAvatar', 'D:\valid\aoi.jpg', 'Valid', 1, $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder)
                VALUES(701, 7001, '', 0), (702, 7002, '', 0), (703, 7003, '', 0), (704, 7004, '', 0), (705, 7005, '', 0), (706, 7005, '', 0), (707, 7006, '', 0);
                """, ("$now", now));
        }

        var catalog = new ActorCatalogService(Database);
        ActorProfilePollutionPreviewDto poll = await catalog.PreviewProfilePollutionAsync();
        // Prolific real full-name actresses 藤森里穂 (38/13) & 黒川すみれ (31/12) MUST have ZERO false alarms!
        Assert.DoesNotContain(poll.Items, x => x.Id is 7001 or 7002);
        // Polluted 3-kana bucket うらら (31 aliases / 15 kanji) MUST be caught and batch-locked upon repair!
        Assert.Contains(poll.Items, x => x.Id == 7006 && x.Reason == "AliasExplosion");
        await catalog.RepairProfilePollutionAsync(new(poll.ConfirmationToken, ActorIds: [7006], ClearAutoAvatars: true));
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            string json = await ScalarTextAsync(conn, "SELECT ProfileFieldSourcesJson FROM Actors WHERE Id=7006") ?? "";
            Assert.Contains(ActorProfileService.BatchNoMetadataCheckedMarker, json);
        }

        var settings = new MetadataProviderSettingsService(Database);
        var logs = new TaskLogService(Database);
        var recal = new ActorMovieRecalibrationTaskService(Database, settings, new FakeRecalibrationMetadataProvider([]), logs);
        ActorMovieRecalibrationPreviewDto recalPreview = await recal.PreviewAsync();
        // FC2-PPV-only amateur ありな, HTML dirty <img, and healthy avatar-bearing 2-movie S1 actress 葵 MUST NOT be flagged;
        //藤森里穂 & 黒川すみれ MUST NOT be flagged; repaired うらら IS flagged!
        Assert.DoesNotContain(recalPreview.Candidates, c => c.ActorId is 7001 or 7002 or 7003 or 7004 or 7005);
        Assert.Contains(recalPreview.Candidates, c => c.ActorId == 7006);
    }

    [Fact]
    public async Task V4RecalibrationProtectsOmnibusCastPreventsDowngradeRemembersVerifiedAndBlocksImageZoomDirtyName()
    {
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("画像を拡大する"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("画像を拡大"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("出演者なし"));
        Assert.False(ActorNameSanitizer.IsDirtyUiActorName("美咲かんな"));

        string now = DateTimeOffset.UtcNow.ToString("O");
        string priorSourcesJson = JsonSerializer.Serialize(new Dictionary<string, ActorProfileFieldSource> {
            ["Gender"] = new("Amane", now, false),
        });
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await ExecuteAsync(conn, """
                INSERT INTO Libraries(Id, Name, LibraryType, IsEnabled, CreatedAt, UpdatedAt)
                VALUES(1, '标准库', 'Standard', 1, $now, $now);
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(801, 'BMW-250', '68人合集测试', 1, 'complete', $now, $now, $now),
                      (802, '390JAC-160', '美咲かんな素人防降级测试', 1, 'complete', $now, $now, $now),
                      (803, '300MIUM-1304', '真素人ほのか核验记住测试', 1, 'complete', $now, $now, $now),
                      (804, 'FC2-PPV-3165903', 'FC2永不入校正队列测试', 1, 'complete', $now, $now, $now),
                      (805, 'START-588', '美咲かんな第二部', 1, 'complete', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES(801, 801, 1, 'D:\std\BMW-250.mp4', 'd:\std\bmw-250.mp4', 'BMW-250.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (802, 802, 1, 'D:\std\390JAC-160.mp4', 'd:\std\390jac-160.mp4', '390JAC-160.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (803, 803, 1, 'D:\std\300MIUM-1304.mp4', 'd:\std\300mium-1304.mp4', '300MIUM-1304.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (804, 804, 1, 'D:\std\FC2-PPV-3165903.mp4', 'd:\std\fc2-ppv-3165903.mp4', 'FC2-PPV-3165903.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                      (805, 805, 1, 'D:\std\START-588.mp4', 'd:\std\start-588.mp4', 'START-588.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, Gender, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                    (8001, 'ひな', 'ひな', 2, '{}', $now, $now),
                    (8002, '美谷朱里', '美谷朱里', 2, '{}', $now, $now),
                    (8003, '松岡すず', '松岡すず', 2, '{}', $now, $now),
                    (8004, '星宮一花', '星宮一花', 2, '{}', $now, $now),
                    (8005, '葵つかさ', '葵つかさ', 2, '{}', $now, $now),
                    (8006, 'ひなたまり', 'ひなたまり', 2, '{}', $now, $now),
                    (8007, '美咲かんな', '美咲かんな', 2, $prior, $now, $now),
                    (8008, 'ほのか', 'ほのか', 2, '{}', $now, $now),
                    (8009, '画像を拡大する', '画像を拡大する', 2, '{}', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder)
                VALUES(801, 8001, '', 0), (801, 8002, '', 1), (801, 8003, '', 2), (801, 8004, '', 3), (801, 8005, '', 4), (801, 8006, '', 5), (801, 8009, '', 6),
                      (802, 8007, '', 0),
                      (805, 8007, '', 0),
                      (803, 8008, '', 0),
                      (804, 8008, '', 0);
                """, ("$now", now), ("$prior", priorSourcesJson));
        }

        // Provider omits retired actresses 美谷朱里/松岡すず/葵つかさ on omnibus BMW-250, returns amateur かんなさん on 390JAC-160,
        // confirms ほのか on 300MIUM-1304, and would try to attach あい on FC2-PPV-3165903 if it weren't filtered!
        var fakeProvider = new FakeRecalibrationMetadataProvider(new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) {
            ["BMW-250"] = ["星宮一花", "木下ひまり", "ひなたまりん"],
            ["390JAC-160"] = ["かんなさん"],
            ["300MIUM-1304"] = ["ほのか"],
            ["FC2-PPV-3165903"] = ["あい", "姫崎あむ"],
        });

        var settings = new MetadataProviderSettingsService(Database);
        var logs = new TaskLogService(Database);
        var service = new ActorMovieRecalibrationTaskService(Database, settings, fakeProvider, logs);

        // 1. Preview MUST NOT flag full-name 美咲かんな (8007) or dirty 画像を拡大する (8009), MUST flag ひな (8001) & ほのか (8008, only 300MIUM-1304, NOT FC2!).
        ActorMovieRecalibrationPreviewDto beforePreview = await service.PreviewAsync();
        Assert.DoesNotContain(beforePreview.Candidates, c => c.ActorId is 8007 or 8009);
        Assert.Contains(beforePreview.Candidates, c => c.ActorId == 8001);
        ActorMovieRecalibrationCandidateDto honokaBefore = Assert.Single(beforePreview.Candidates, c => c.ActorId == 8008);
        Assert.Equal(1, honokaBefore.CodedMovieCount);
        Assert.Equal(["300MIUM-1304"], honokaBefore.SampleCodes);

        // 2. Run recalibration for ひな (8001), ほのか (8008), and even explicitly pass 美咲かんな (8007) to prove anti-downgrade!
        ActorMovieRecalibrationStartResultDto started = await service.StartAsync(new(ActorIds: [8001, 8007, 8008]));
        Assert.Equal(4, started.ProgressTotal); // BMW-250, 390JAC-160, 300MIUM-1304, START-588 (FC2-PPV-3165903 excluded!)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await service.StartAsync(cts.Token);
        ActorMovieRecalibrationLatestStateDto latest;
        while (true) {
            latest = await service.GetLatestAsync(cts.Token);
            if (latest.ActiveTask is null && latest.LatestFinishedTask is not null) break;
            await Task.Delay(50, cts.Token);
        }
        await service.StopAsync(CancellationToken.None);

        Assert.Equal("Completed", latest.LatestFinishedTask!.Status);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            // Omnibus BMW-250: suspect ひな (8001), dirty 画像を拡大する (8009), truncated ひなたまり (8006) REMOVED;
            // innocent 美谷朱里/松岡すず/星宮一花/葵つかさ 100% PRESERVED; missing 木下ひまり/ひなたまりん ADDED!
            string bmwActors = await ScalarTextAsync(conn,
                "SELECT group_concat(a.Name, ',') FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=801") ?? "";
            Assert.Contains("美谷朱里", bmwActors);
            Assert.Contains("松岡すず", bmwActors);
            Assert.Contains("星宮一花", bmwActors);
            Assert.Contains("葵つかさ", bmwActors);
            Assert.Contains("木下ひまり", bmwActors);
            Assert.Contains("ひなたまりん", bmwActors);
            Assert.DoesNotContain("ひな,", bmwActors + ",");
            Assert.DoesNotContain("画像を拡大する", bmwActors);
            Assert.DoesNotContain("ひなたまり,", bmwActors + ",");

            // Anti-downgrade 390JAC-160: 美咲かんな MUST NOT be downgraded to かんなさん!
            string jacActors = await ScalarTextAsync(conn,
                "SELECT group_concat(a.Name, ',') FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=802") ?? "";
            Assert.Equal("美咲かんな", jacActors);

            // FC2-PPV-3165903 was NEVER touched (still only ほのか, NOT あい)!
            string fc2Actors = await ScalarTextAsync(conn,
                "SELECT group_concat(a.Name, ',') FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=804") ?? "";
            Assert.Equal("ほのか", fc2Actors);
        }

        // 3. Persistent verified-movie memory: 300MIUM-1304 was confirmed as ほのか -> PreviewAsync MUST now return 0 candidates (NO infinite loop)!
        ActorMovieRecalibrationPreviewDto afterPreview = await service.PreviewAsync();
        Assert.DoesNotContain(afterPreview.Candidates, c => c.ActorId is 8001 or 8007 or 8008);
    }

    private sealed class FakeRecalibrationMetadataProvider(Dictionary<string, IReadOnlyList<string>> castByCode) : IMetadataProvider
    {
        public string Name => "FakeAmane";
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, MetadataProviderContext settings, CancellationToken cancellationToken)
        {
            if (!castByCode.ContainsKey(query))
                return Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
            return Task.FromResult<IReadOnlyList<MetadataSearchResult>>([
                new(Name, query, query, query),
            ]);
        }

        public Task<ProviderMetadata?> GetMetadataAsync(MetadataSearchResult result, MetadataProviderContext settings, CancellationToken cancellationToken)
        {
            if (!castByCode.TryGetValue(result.Code, out IReadOnlyList<string>? actors))
                return Task.FromResult<ProviderMetadata?>(null);
            return Task.FromResult<ProviderMetadata?>(new ProviderMetadata(
                Name, result.Code, result.Code, result.Title, null, null, null, null, null,
                null, null, null, [], actors, []));
        }

        public Task<IReadOnlyList<MetadataImage>> GetImagesAsync(ProviderMetadata metadata, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MetadataImage>>([]);

        public Task<ProviderConnectionResult> TestConnectionAsync(MetadataProviderContext settings, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderConnectionResult(true, Name, "OK", 1));
    }

    private static async Task ExecuteAsync(SqliteConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach ((string name, object? value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<string?> ScalarTextAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }
}
