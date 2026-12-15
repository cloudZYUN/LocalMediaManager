using System.Net;
using System.Text;
using System.Text.Json;
using LocalMediaManager.Bridge;
using LocalMediaManager.Migration;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class DevBatch365V1Tests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-dev365v1-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public DevBatch365V1Tests()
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
    public async Task LegitimateMultiAliasActressesHaveZeroPollutionFalsePositivesAndZeroDeathLoops()
    {
        // All 10 real multi-stage-name actresses observed in production Amane enrichment (3 scripts per stage name).
        (long Id, string Name, string Alias)[] actresses = [
            (1001, "望月あやか", "もちづきあやか, Mochizuki Ayaka, 太田さえこ, おおたさえこ, Ohta Saeko, 卯月亜矢, うづきあや, Uzuki Aya, 桜井あやか, さくらいあやか, Sakurai Ayaka, 望月綾香, もちづきあやか2, Ayaka Mochizuki, 望月彩花, 望月あや, Aya"),
            (1002, "堀沢茉由", "ほりさわまゆ, Horisawa Mayu, 堀北まゆ, ほりきたまゆ, Horikita Mayu, 安田ひとみ, やすだひとみ, Yasuda Hitomi, 沢口まゆ, さわぐちまゆ, Sawaguchi Mayu, 堀沢まゆ, Mayu Horisawa, 堀北茉由, まゆ, Mayu, Hitomi"),
            (1003, "横宮七海", "よこみやななみ, Yokomiya Nanami, 真島奈央, まじまなお, Majima Nao, 白石もえ, しらいしもえ, Shiraishi Moe, 青山七海, あおやまななみ, Aoyama Nanami, 横宮ななみ, Nanami Yokomiya, もえ, Nao, 七海"),
            (1004, "夏希まろん", "夏花まろん, なつきまろん, Natsuki Maron, まろん, Maron, 夏夜える, なつよえる, Natsuyo Eru, 夏希マロン, Maron Natsuki, 夏木まろん, なつきマロン, 夏希真論, Eru, える, 夏希"),
            (1005, "御坂りあ", "みさかりあ, Misaka Ria, 奏ミサ, かなでみさ, Kanade Misa, あやか, Ayaka, 奏みさ, Ria Misaka, 御坂リア, Misa Kanade, みさ, りあ, Ria"),
            (1006, "似鳥", "似鳥日菜, にとり, Nitori, 綾瀬凛, あやせりん, Ayase Rin, にとりひな, Nitori Hina, 似鳥ひな, Hina Nitori, Rin Ayase, ひな"),
            (1007, "美園和花", "みそのわか, Misono Waka, 矢田結衣, やだゆい, Yada Yui, 松岡和花, まつおかわか, Matsuoka Waka, 和花, Waka Misono, わか, Yui Yada, 和花ちゃん"),
            (1008, "由良かな", "ゆらかな, Yura Kana, 早野結香, はやのゆか, YUKA HAYANO, Kana Yura, ゆら, かな, 結香"),
            (1009, "根尾あかり", "ねおあかり, Neo Akari, 小嶋亜美, こじまあみ, Kojima Ami, 根尾明里, Akari Neo, あかり"),
            (1010, "JULIA", "じゅりあ, 京香じゅりあ, きょうかじゅりあ, Kyouka Julia, Julia Boin"),
        ];

        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            foreach (var (id, name, alias) in actresses) {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO Actors(Id, Name, NormalizedName, Alias, Gender, BirthDate, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                    VALUES($id, $name, $norm, $alias, 2, '1997-05-10', '{}', $now, $now);
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$name", name);
                cmd.Parameters.AddWithValue("$norm", name.ToUpperInvariant());
                cmd.Parameters.AddWithValue("$alias", alias);
                cmd.Parameters.AddWithValue("$now", now);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        var catalog = new ActorCatalogService(Database);
        ActorProfilePollutionPreviewDto preview = await catalog.PreviewProfilePollutionAsync();
        Assert.Equal(actresses.Length, preview.TotalScanned);
        Assert.Equal(0, preview.TotalAffected);
        Assert.Empty(preview.Items);

        // Verify mathematical invariant: ActorProfileService write caps (25 incoming / 30 total / 10 kanji-full)
        // are strictly below InspectActorPollution thresholds (35 total / 12 kanji-full), so a clean merge NEVER trips pollution.
        var profileService = new ActorProfileService(Database);
        string[] safe24Mixed = [
            "あおい1", "Aoi One", "あおい2", "Aoi Two", "あおい3", "Aoi Three",
            "あおい4", "Aoi Four", "あおい5", "Aoi Five", "あおい6", "Aoi Six",
            "あおい7", "Aoi Seven", "あおい8", "Aoi Eight",
            "葵つかさ", "葵司", "高梨つかさ", "白石つかさ", "水沢つかさ", "星野つかさ", "花沢つかさ", "神崎つかさ",
        ]; // 24 total, 8 kanji-full => accepted!
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO Actors(Id, Name, NormalizedName, ProfileFieldSourcesJson, CreatedAt, UpdatedAt) VALUES(1099, '葵つかさテスト', '葵つかさテスト', '{}', $now, $now)";
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }
        ActorProfileMergeResult okMerge = await profileService.MergeAsync(1099,
            new("Amane", "葵つかさテスト", "https://example.test/1099", 0.98, new(Aliases: safe24Mixed)), CancellationToken.None);
        Assert.Contains("Alias", okMerge.UpdatedFields);

        // Immediately after enrichment, pollution scanner must STILL report 0!
        ActorProfilePollutionPreviewDto afterEnrich = await catalog.PreviewProfilePollutionAsync();
        Assert.Equal(0, afterEnrich.TotalAffected);

        // Exceeding 10 kanji-full aliases in a single candidate must trip the circuit breaker.
        string[] elevenKanji = Enumerable.Range(1, 11).Select(i => $"別名女優{i:00}").ToArray();
        var (_, kanjiConflict) = ActorProfileService.MergeAliasesGuarded("三上悠亜", null, elevenKanji);
        Assert.NotNull(kanjiConflict);
        Assert.StartsWith("Alias:tooManyIncoming", kanjiConflict);
    }

    [Fact]
    public async Task UltraShortNamePollutedByOtherActressIsRepairedAndPermanentlySkippedAgainstLoop()
    {
        // ExpandQueryNames must never inject ultra-short inner token "あい" from "星野あい（あい）".
        IReadOnlyList<string> expanded = ActorNameSanitizer.ExpandQueryNames("星野あい（あい）", ["あい"]);
        Assert.DoesNotContain("あい", expanded);
        Assert.Contains("星野あい", expanded);

        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt) VALUES(1, 'StandardLib', 'Standard', $now, $now);
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, '300MIUM-1411', 'Sample', 1, 'complete', $now, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, Alias, BirthDate, HeightCm, Cup, Description, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES(2001, '爱', '爱', 'あい', '1997-02-25', 155, 'F', '七瀬アリス（ななせ アリス、1997年2月25日 - ）は日本のAV女優。埼玉県出身。', '{}', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES(1, 2001, '', 0);
                INSERT INTO Images(MovieId, ActorId, ImageType, FilePath, IsPrimary, SourceProvider, Ownership, IsLocked, CreatedAt, UpdatedAt)
                VALUES(NULL, 2001, 'ActorAvatar', 'C:\fake\auto_alice.jpg', 1, 'Amane', 'Provider', 0, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);
        ActorProfilePollutionPreviewDto preview = await catalog.PreviewProfilePollutionAsync();
        PollutedActorItemDto hit = Assert.Single(preview.Items);
        Assert.Equal(2001, hit.Id);
        Assert.Equal("ShortNamePolluted", hit.Reason);
        Assert.Equal("ResetAutoProfile", hit.RepairAction);
        Assert.True(hit.HasAutoAvatar);

        ActorProfilePollutionRepairResultDto repaired = await catalog.RepairProfilePollutionAsync(
            new(preview.ConfirmationToken, ActorIds: [2001], ClearAutoAvatars: true));
        Assert.Equal(1, repaired.RepairedCount);
        Assert.Equal(1, repaired.ResetProfileCount);
        Assert.Equal(1, repaired.ClearedAvatarCount);

        // Re-scanning after repair must return 0!
        ActorProfilePollutionPreviewDto postScan = await catalog.PreviewProfilePollutionAsync();
        Assert.Equal(0, postScan.TotalAffected);

        // Verify cooldown marker + AvatarFetchStatus='NoSource' + movie link preserved.
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Alias, BirthDate, Description, AvatarFetchStatus, ProfileFieldSourcesJson, (SELECT COUNT(*) FROM MovieActors WHERE ActorId=2001) FROM Actors WHERE Id=2001";
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.True(r.IsDBNull(0));
            Assert.True(r.IsDBNull(1));
            Assert.True(r.IsDBNull(2));
            Assert.Equal("NoSource", r.GetString(3));
            Assert.True(ActorProfileService.IsBatchNoMetadataCooldownActive(r.GetString(4)));
            Assert.Equal(1L, r.GetInt64(5));
        }

        // Batch completion permanently skips ultra-short names even without cooldown.
        Assert.True(ActorProfileProviderService.ShouldSkipInBatchCompletion("爱", null, null));
        Assert.True(ActorProfileProviderService.ShouldSkipInBatchCompletion("あい", null, null));

        // SelectSafeAnchorCandidate refuses to anchor ultra-short names even on exact name match (closes Death Loop #2).
        var exactHitCandidate = new ActorProfileCandidate("Amane", "あい", "https://example.test/ai", 0.99, new(BirthDate: "1997-02-25"));
        Assert.Null(ActorProfileProviderService.SelectSafeAnchorCandidate("あい", [exactHitCandidate]));
        Assert.Null(ActorProfileProviderService.SelectSafeAnchorCandidate("爱", [exactHitCandidate]));
    }

    [Fact]
    public async Task DuplicateDetectionBlocksTransitiveBirthDateAndGenderConflictsAndIsolatesLowConfidenceEdges()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Actors(Id, Name, NormalizedName, Alias, BirthDate, Gender, Source, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                  (3001, '佐藤美咲', '佐藤美咲', '美咲みさき', '1994-10-24', 2, 'Scraper', '{}', $now, $now),
                  (3002, '美咲みさき', '美咲みさき', '佐藤美咲, 鈴木美咲', NULL, 2, 'Scraper', '{}', $now, $now),
                  (3003, '鈴木美咲', '鈴木美咲', '美咲みさき', '2000-01-01', 2, 'Scraper', '{}', $now, $now),
                  (3004, '高橋れん', '高橋れん', 'れんれんテスト', '1995-03-03', 2, 'Scraper', '{}', $now, $now),
                  (3005, 'れんれんテスト', 'れんれんテスト', '高橋れん', '1995-03-03', 1, 'Scraper', '{}', $now, $now),
                  (3006, '橋本ありな', '橋本ありな', '新ありな, 高橋しょう子', '1996-12-15', 2, 'Scraper', '{}', $now, $now),
                  (3007, '新ありな', '新ありな', '橋本ありな', '1996-12-15', 2, 'Scraper', '{}', $now, $now),
                  (3008, '高橋しょう子', '高橋しょう子', '', NULL, 2, 'Scraper', '{}', $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);
        IReadOnlyList<ActorDuplicateGroupDto> groups = await catalog.ReadDuplicateGroupsAsync();

        // 1) A(1994) and C(2000) MUST NEVER end up in the same group via B(null)!
        Assert.DoesNotContain(groups, g => g.Actors.Any(a => a.Id == 3001) && g.Actors.Any(a => a.Id == 3003));

        // 2) Male (3005) and Female (3004) MUST NEVER be grouped!
        Assert.DoesNotContain(groups, g => g.Actors.Any(a => a.Id == 3004) && g.Actors.Any(a => a.Id == 3005));

        // 3) High-confidence mutual alias group (3006 + 3007) must NOT swallow one-way low-confidence 3008 as HighConfidence!
        ActorDuplicateGroupDto? arinaGroup = groups.FirstOrDefault(g => g.Actors.Any(a => a.Id == 3006) && g.Actors.Any(a => a.Id == 3007));
        Assert.NotNull(arinaGroup);
        Assert.True(arinaGroup!.HighConfidence);
        Assert.DoesNotContain(arinaGroup.Actors, a => a.Id == 3008);
    }

    [Fact]
    public async Task MergeAsyncPreservesUserEditedLocksDropsZeroDatesAvoidsUserTaintAndMigratesAvatarStatus()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, IsEnabled, CreatedAt, UpdatedAt) VALUES(1, 'MainStd', 'Standard', 1, $now, $now);
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(401, 'SSIS-901', 'Sample Coded', 1, 'complete', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES(401, 401, 1, 'C:\std\SSIS-901.mp4', 'c:\std\ssis-901.mp4', 'SSIS-901.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);

                INSERT INTO Actors(Id, Name, NormalizedName, Alias, Source, Gender, BirthDate, HeightCm, Description, AvatarFetchStatus, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                  (4001, '橋本ありな', '橋本ありな', '', 'Scraper', 2, '1996-12-15', NULL, '我的手工简介', 'NoSource',
                   '{"Description":{"source":"User","updatedAt":"2026-12-14T00:00:00Z","userEdited":true}}', $now, $now),
                  (4002, '新ありな', '新ありな', 'Arina Arata', 'User', 0, '0001-01-01', 166, '自动抓取简介', 'Ready',
                   '{"HeightCm":{"source":"User","updatedAt":"2026-12-14T00:00:00Z","userEdited":true},"BirthDate":{"source":"MetaTube","updatedAt":"2026-12-14T00:00:00Z","userEdited":false}}', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES(401, 4001, '', 0);
                INSERT INTO Images(MovieId, ActorId, ImageType, FilePath, IsPrimary, SourceProvider, Ownership, IsLocked, CreatedAt, UpdatedAt)
                VALUES(NULL, 4002, 'ActorAvatar', 'C:\fake\arina.jpg', 1, 'Amane', 'Provider', 0, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);
        ActorMergeMutationResult res = await catalog.MergeAsync(new([4001, 4002], "橋本ありな"));
        Assert.True(res.Changed);
        Assert.Equal(4001, res.TargetId);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Source, Gender, BirthDate, HeightCm, Description, AvatarFetchStatus, ProfileFieldSourcesJson FROM Actors WHERE Id=4001";
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("Scraper", r.GetString(0)); // Standard-library actress must NOT be tainted into 'User'!
            Assert.Equal(2, r.GetInt32(1));          // Valid Gender=2 preserved (never overwritten by 0)
            Assert.Equal("1996-12-15", r.GetString(2)); // Valid BirthDate preserved (never overwritten by 0001-01-01)
            Assert.Equal(166, r.GetInt32(3));        // Inherited HeightCm from source
            Assert.Equal("我的手工简介", r.GetString(4)); // UserEdited Description preserved
            Assert.Equal("Ready", r.GetString(5));   // Avatar status refreshed to Ready
            var sources = ActorProfileService.ParseSources(r.GetString(6));
            Assert.True(sources.TryGetValue("Description", out var descSrc) && descSrc.UserEdited);
            Assert.True(sources.TryGetValue("HeightCm", out var heightSrc) && heightSrc.UserEdited);
        }
    }

    [Fact]
    public async Task UncodedAutoMatchBlocksAllSevenWesternTitlesAndMislinkedMaintenanceUnlinksSafely()
    {
        string[] westernTitles = [
            "comatozze - Step Sis Are you Crazy? You...",
            "Gattouz0 - Can you stretch my Pink Pussy? CREAMPIE [6916871fd64ad]",
            "ManipulativeMedia - \"I'll Let You Suck My...\"",
            "Stepsister, where are you going in that...",
            "Her body is designed for you to enjoy ~",
            "WET DRIPPING PUSSY MAKES YOU CUM...",
            "Hot Babe will make you Cum in her Tight Pussy",
        ];

        // 1) Token matcher must reject all unsafe short/common English words on all 7 Western titles!
        foreach (string title in westernTitles) {
            foreach (string badToken in new[] { "You", "Ai", "May", "Her", "Can", "Hot", "Cum", "Pink", "Step", "Babe", "爱", "あい" }) {
                Assert.False(UncodedTitleCleaner.MatchesActorToken(title, badToken),
                    $"Token '{badToken}' must NEVER match Western title '{title}'");
            }
        }

        // 2) Seed '爱' linked to 1 Standard coded movie + all 7 Western movies + 1 manually-locked Western movie + 1 CJK Local movie.
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, IsEnabled, CreatedAt, UpdatedAt)
                VALUES (1, 'StdLib', 'Standard', 1, $now, $now), (2, 'WesternLocal', 'Local', 1, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, Alias, Source, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES (5001, '爱', '爱', 'あい, You', 'Scraper', '{}', $now, $now);

                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES (500, '300MIUM-1411', '日系番号电影', 1, 'complete', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES (500, 500, 1, 'C:\std\300MIUM-1411.mp4', 'c:\std\300mium-1411.mp4', '300MIUM-1411.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES(500, 5001, '', 0);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();

            for (int i = 0; i < westernTitles.Length; i++) {
                long mId = 510 + i;
                string fPath = $@"C:\western\{westernTitles[i]}.mp4";
                await using var mc = conn.CreateCommand();
                mc.CommandText = """
                    INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                    VALUES ($id, '', $title, 0, 'pending', $now, $now, $now);
                    INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                    VALUES ($id, $id, 2, $fp, $nfp, $fn, '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);
                    INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES($id, 5001, '', 0);
                    """;
                mc.Parameters.AddWithValue("$id", mId);
                mc.Parameters.AddWithValue("$title", westernTitles[i]);
                mc.Parameters.AddWithValue("$fp", fPath);
                mc.Parameters.AddWithValue("$nfp", fPath.ToLowerInvariant());
                mc.Parameters.AddWithValue("$fn", $"{westernTitles[i]}.mp4");
                mc.Parameters.AddWithValue("$now", now);
                await mc.ExecuteNonQueryAsync();
            }

            // Manually locked Western movie (520) -> MUST be respected and skipped!
            // CJK uncoded movie (521) -> MUST NOT be flagged as Western mislink!
            await using var extra = conn.CreateCommand();
            extra.CommandText = """
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES (520, '', 'Manually Locked Western Video', 0, 'pending', $now, $now, $now),
                       (521, '', '国产日常vlog片段', 0, 'pending', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES (520, 520, 2, 'C:\western\locked.mp4', 'c:\western\locked.mp4', 'locked.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                       (521, 521, 2, 'C:\local\国产日常.mp4', 'c:\local\国产日常.mp4', '国产日常.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES(520, 5001, '', 0), (521, 5001, '', 0);
                INSERT INTO MovieManualEdits(MovieId, FieldName, UpdatedAt) VALUES(520, 'Actors', $now);
                """;
            extra.Parameters.AddWithValue("$now", now);
            await extra.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);
        MislinkedActorMoviesPreviewDto preview = await catalog.PreviewMislinkedActorMoviesAsync();
        Assert.Equal(7, preview.TotalAffected);
        Assert.Equal(1, preview.AffectedActorCount);
        Assert.DoesNotContain(preview.Items, x => x.MovieId == 500);
        Assert.DoesNotContain(preview.Items, x => x.MovieId == 520);
        Assert.DoesNotContain(preview.Items, x => x.MovieId == 521);

        MislinkedActorMoviesUnlinkResultDto unlinked = await catalog.UnlinkMislinkedActorMoviesAsync(
            new(preview.ConfirmationToken, AllMatching: true));
        Assert.Equal(7, unlinked.UnlinkedCount);

        // Direct UnlinkMoviesAsync removes movie 521 cleanly without deleting movie row.
        ActorUnlinkMoviesResultDto manualUnlink = await catalog.UnlinkMoviesAsync(5001, new([521]));
        Assert.Equal(1, manualUnlink.UnlinkedCount);
        Assert.Equal(2L, manualUnlink.RemainingMovies); // 500 + 520 remain!
    }

    [Fact]
    public async Task MisclassifiedCustomActorsDemoteSafelyMovieEditorStaysScraperAndScraperActorCanBeDeleted()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, IsEnabled, CreatedAt, UpdatedAt)
                VALUES (1, 'StdLib', 'Standard', 1, $now, $now), (2, 'LocalLib', 'Local', 1, $now, $now);
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES (601, 'SSIS-001', 'Coded Japanese Movie', 1, 'complete', $now, $now, $now),
                       (602, '', '玩偶姐姐日常', 0, 'pending', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES (601, 601, 1, 'C:\std\SSIS-001.mp4', 'c:\std\ssis-001.mp4', 'SSIS-001.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                       (602, 602, 2, 'C:\local\玩偶姐姐.mp4', 'c:\local\玩偶姐姐.mp4', '玩偶姐姐.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, Alias, Source, CategoryId, Description, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES (6001, '桥本有菜', '桥本有菜', '橋本ありな', 'User', 1, '知名女优简介', '{}', $now, $now),
                       (6002, '玩偶姐姐', '玩偶姐姐', 'HongKongDoll', 'User', 1, '国产博主', '{}', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES(601, 6001, '', 0), (602, 6002, '', 0);
                INSERT INTO Images(MovieId, ActorId, ImageType, FilePath, IsPrimary, SourceProvider, Ownership, IsLocked, CreatedAt, UpdatedAt)
                VALUES(NULL, 6001, 'ActorAvatar', 'C:\fake\hashimoto.jpg', 1, 'Amane', 'Provider', 0, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);
        MisclassifiedCustomActorPreviewDto preview = await catalog.PreviewMisclassifiedCustomActorsAsync();
        Assert.Equal(2, preview.TotalCustomActors);
        MisclassifiedCustomActorItemDto item = Assert.Single(preview.Items);
        Assert.Equal(6001, item.Id);
        Assert.Equal(1, item.StandardMovieCount);

        ActorDemoteResultDto demoted = await catalog.DemoteToStandardAsync(new([6001]));
        Assert.Equal(1, demoted.DemotedCount);

        // Verify 桥本有菜 is now Source='Scraper', CategoryId=NULL, with bio/alias/avatar/movie link 100% preserved!
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Source, CategoryId, Alias, Description, (SELECT COUNT(*) FROM MovieActors WHERE ActorId=6001), (SELECT COUNT(*) FROM Images WHERE ActorId=6001) FROM Actors WHERE Id=6001";
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("Scraper", r.GetString(0));
            Assert.True(r.IsDBNull(1));
            Assert.Equal("橋本ありな", r.GetString(2));
            Assert.Equal("知名女优简介", r.GetString(3));
            Assert.Equal(1L, r.GetInt64(4));
            Assert.Equal(1L, r.GetInt64(5));
        }

        // MovieMetadataEditorService adding a new actor on Standard coded movie 601 must create Source='Scraper' (NOT 'User')!
        var editor = new MovieMetadataEditorService(
            Database,
            new NfoService(Database, new MediaStoragePathResolver(Database, root)),
            new MovieNumberExtractor(FindMovieNumberRules()));
        await editor.SaveAsync(601, new MovieMetadataEditorSaveCommand(
            Code: "SSIS-001",
            Title: "Coded Japanese Movie",
            OriginalTitle: null,
            ReleaseDate: null,
            RuntimeMinutes: 0,
            ProviderRating: null,
            UserRating: null,
            ClearUserRating: false,
            Studio: null,
            Director: null,
            Series: null,
            Publisher: null,
            Description: null,
            Actors: ["桥本有菜", "瀬戸環奈"],
            Genres: null,
            Tags: null,
            LockedFields: null,
            WriteNfo: false,
            NfoPolicy: null));

        long newActorId;
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, Source, CategoryId FROM Actors WHERE Name='瀬戸環奈'";
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            newActorId = r.GetInt64(0);
            Assert.Equal("Scraper", r.GetString(1));
            Assert.True(r.IsDBNull(2));
        }

        // Safe delete works for Scraper actors with UnlinkMovies=true without deleting movie 601!
        ImpactPreview delPreview = await catalog.PreviewDeleteAsync(newActorId);
        Assert.Equal(1, delPreview.AffectedMovies);
        MutationResult delRes = await catalog.DeleteAsync(newActorId, new(delPreview.ConfirmationToken, UnlinkMovies: true));
        Assert.True(delRes.Changed);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var c1 = conn.CreateCommand();
            c1.CommandText = "SELECT COUNT(*) FROM Actors WHERE Id=$id";
            c1.Parameters.AddWithValue("$id", newActorId);
            Assert.Equal(0L, Convert.ToInt64(await c1.ExecuteScalarAsync()));
            await using var c2 = conn.CreateCommand();
            c2.CommandText = "SELECT COUNT(*) FROM Movies WHERE Id=601";
            Assert.Equal(1L, Convert.ToInt64(await c2.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task AiBatchTranslateRestrictsToStandardLibrariesFiltersGibberishCustomAndShortActors()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            await MetadataProviderSettingsService.StoreAiProviderAsync(conn, tx, MetadataProviderSettingsService.NormalizeAiProvider(
                new AiProviderSettingsDto(true, "https://ai.example.test/v1", "sk-test", "gpt-test", ApiKeyUpdateRequested: true)));
            await tx.CommitAsync();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, IsEnabled, CreatedAt, UpdatedAt)
                VALUES (1, '电影', 'Standard', 1, $now, $now), (2, '普通影片', 'Local', 1, $now, $now);

                INSERT INTO Movies(Id, Code, Title, Description, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES
                  (701, 'SONE-701', 'aH78sl9Mc8qxrzXU', '美しい物語が始まる。', 1, 'complete', $now, $now, $now),
                  (702, 'IPZZ-354', 'IPZZ-354-LTX', '感動のストーリー。', 1, 'complete', $now, $now, $now),
                  (703, '', 'Gattouz0 - Can you stretch my Pink Pussy?', 'English description.', 0, 'pending', $now, $now, $now);

                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES
                  (701, 701, 1, 'C:\std\SONE-701.mp4', 'c:\std\sone-701.mp4', 'SONE-701.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                  (702, 702, 1, 'C:\std\IPZZ-354-LTX.mp4', 'c:\std\ipzz-354-ltx.mp4', 'IPZZ-354-LTX.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                  (703, 703, 2, 'C:\local\western.mp4', 'c:\local\western.mp4', 'western.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);

                INSERT INTO Actors(Id, Name, NormalizedName, Source, Gender, Description, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                  (7001, 'Momo Sakura', 'MOMO SAKURA', 'Scraper', 2, 'Japanese actress.', '{}', $now, $now),
                  (7002, 'あい', 'あい', 'Scraper', 2, '', '{}', $now, $now),
                  (7003, 'JULIA', 'JULIA', 'Scraper', 2, '', '{}', $now, $now),
                  (7004, 'HongKongDoll', 'HONGKONGDOLL', 'User', 2, 'Creator bio.', '{}', $now, $now),
                  (7005, 'しみけん', 'しみけん', 'Scraper', 1, 'Male actor bio.', '{}', $now, $now);

                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder)
                VALUES (701, 7001, '', 0), (701, 7002, '', 1), (701, 7003, '', 2), (701, 7004, '', 3), (701, 7005, '', 4), (703, 7004, '', 0);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var handler = new StubHttpHandler(_ => JsonResponse("""
            {
              "choices": [{
                "message": {
                  "content": "{\"items\":[{\"actorId\":7001,\"name\":\"樱空桃\",\"description\":\"日本女演员。\",\"birthPlace\":\"\"}]}"
                }
              }]
            }
            """, HttpStatusCode.OK));
        var ai = new AiMetadataService(
            Database,
            new MetadataProviderSettingsService(Database),
            new AiProviderClient((_, _) => new HttpClient(handler, false)),
            new AiResultCache(root));

        // 1) Untranslated movies: ONLY Standard library movies (701 & 702), and their gibberish/code titles are skipped!
        AiUntranslatedMoviesPageDto moviePage = await ai.ListUntranslatedMoviesAsync(null, null, 50, 0);
        Assert.Equal(2, moviePage.Total);
        Assert.DoesNotContain(moviePage.Items, m => m.MovieId == 703);
        Assert.All(moviePage.Items, m => {
            Assert.False(m.TitleNeedsTranslation);
            Assert.True(m.DescriptionNeedsTranslation);
        });

        // 2) Untranslated actors: ONLY Momo Sakura (7001); excludes あい (7002), JULIA (7003), User HongKongDoll (7004), Male (7005)!
        AiUntranslatedActorsPageDto actorPage = await ai.ListUntranslatedActorsAsync(null, 50, 0);
        AiUntranslatedActorCandidateDto onlyActor = Assert.Single(actorPage.Items);
        Assert.Equal(7001, onlyActor.ActorId);

        // 3) Translating Momo Sakura preserves primary Name (never translated by AI) while translating Description.
        AiActorBatchTranslateResultDto tr = await ai.TranslateActorsBatchAsync(new([7001, 7004], TranslateName: true, TranslateDescription: true));
        Assert.Equal(1, tr.TranslatedCount);
        Assert.Equal(1, tr.SkippedCount);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Name, Description FROM Actors WHERE Id=7001";
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("Momo Sakura", r.GetString(0));
            Assert.Contains("日本女演员", r.GetString(1));
        }
    }

    [Fact]
    public async Task MislinkedWesternPreviewCatchesOnlyFansWithNonStandardCodeAndRatingSuffixInChineseFolder()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, IsEnabled, CreatedAt, UpdatedAt)
                VALUES (1, '电影', 'Standard', 1, $now, $now), (2, '非常规影片', 'Local', 1, $now, $now);

                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES
                  (801, '300MIUM-1279', 'シーシャバー勤務のれいちゃん', 1, 'complete', $now, $now, $now),
                  (802, 'OnlyFans - mari_wam', 'OnlyFans - mari_wam', 0, 'pending', $now, $now, $now);

                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES
                  (801, 801, 1, 'C:\std\300MIUM-1279.mp4', 'c:\std\300mium-1279.mp4', '300MIUM-1279.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now),
                  (802, 802, 2, 'C:\data\非常规影片\OnlyFans - mari_wam+五星.mp4', 'c:\data\非常规影片\onlyfans - mari_wam+五星.mp4', 'OnlyFans - mari_wam+五星.mp4', '.mp4', 100, 'Video', 'Local', 1, 'Present', 60, $now, $now);

                INSERT INTO Actors(Id, Name, NormalizedName, Source, Gender, CreatedAt, UpdatedAt)
                VALUES (813, 'れい', 'れい', 'Scraper', 2, $now, $now);

                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder)
                VALUES (801, 813, '', 0), (802, 813, '', 0);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);
        MislinkedActorMoviesPreviewDto preview = await catalog.PreviewMislinkedActorMoviesAsync();
        MislinkedActorMovieItemDto hit = Assert.Single(preview.Items);
        Assert.Equal(813, hit.ActorId);
        Assert.Equal(802, hit.MovieId);
        Assert.Equal("WesternCrossLibraryMislink", hit.Reason);
    }

    [Fact]
    public async Task PreserveCodeSuffixTogglePersistsViaCoordinatorAndDisambiguatesMultiFileMovies()
    {
        // 1) Legacy settings JSON without PreserveCodeSuffix must default to true.
        Assert.True(RenameSettingsDto.Default.PreserveCodeSuffix);
        var renameService = new RenameSettingsService(Database);
        RenameSettingsDto initial = await renameService.ReadAsync();
        Assert.True(initial.PreserveCodeSuffix);

        // 2) Toggle to false via SettingsSaveCoordinator single-transaction save.
        string legacyDb = Path.Combine(root, "legacy.db");
        var coordinator = new SettingsSaveCoordinator(
            Database,
            root,
            legacyDb,
            new MetadataProviderSettingsService(Database),
            new NfoService(Database, new MediaStoragePathResolver(Database, root)),
            new PlaybackSettingsService(Database, legacyDb));
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        UnifiedSettingsSaveResult saved = await coordinator.SaveAsync(
            current with { Rename = (current.Rename ?? RenameSettingsDto.Default) with { PreserveCodeSuffix = false } },
            createMissingMediaStorageRoot: true);
        Assert.False(saved.Settings.Rename!.PreserveCodeSuffix);
        Assert.False((await renameService.ReadAsync()).PreserveCodeSuffix);

        // 3) Create test files: single -C, single -LTX, multi-part -C-cd1, and multi-file movie (-C + plain).
        string dir = Path.Combine(root, "suffix-toggle");
        Directory.CreateDirectory(dir);
        string p1 = Path.Combine(dir, "IPZZ-354-C.mp4");
        string p2 = Path.Combine(dir, "WAAA-714-LTX.mp4");
        string p3 = Path.Combine(dir, "SONE-100-C-cd1.mp4");
        string p4a = Path.Combine(dir, "ABP-100-C.mp4");
        string p4b = Path.Combine(dir, "ABP-100.mp4");
        foreach (string p in new[] { p1, p2, p3, p4a, p4b })
            await File.WriteAllBytesAsync(p, [1, 2, 3, 4]);

        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Movies(Id, Code, Title, DurationSeconds, IsScraped, ScrapeStatus, LegacySource, CreatedAt, UpdatedAt)
                VALUES
                  (901, 'IPZZ-354', 'T1', 0, 1, 'complete', 'Test', $now, $now),
                  (902, 'WAAA-714', 'T2', 0, 1, 'complete', 'Test', $now, $now),
                  (903, 'SONE-100', 'T3', 0, 1, 'complete', 'Test', $now, $now),
                  (904, 'ABP-100', 'T4', 0, 1, 'complete', 'Test', $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, CreatedAt, UpdatedAt) VALUES(911, '相沢みなみ', '相沢みなみ', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES(901, 911, '', 0), (902, 911, '', 0), (903, 911, '', 0), (904, 911, '', 0);
                INSERT INTO MediaFiles(Id, MovieId, FilePath, NormalizedPath, FileName, OriginalFileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES
                  (951, 901, $p1, $np1, 'IPZZ-354-C.mp4', 'IPZZ-354-C.mp4', '.mp4', 4, 'Video', 'Local', 1, 'Present', 0, $now, $now),
                  (952, 902, $p2, $np2, 'WAAA-714-LTX.mp4', 'WAAA-714-LTX.mp4', '.mp4', 4, 'Video', 'Local', 1, 'Present', 0, $now, $now),
                  (953, 903, $p3, $np3, 'SONE-100-C-cd1.mp4', 'SONE-100-C-cd1.mp4', '.mp4', 4, 'Video', 'Local', 1, 'Present', 0, $now, $now),
                  (954, 904, $p4a, $np4a, 'ABP-100-C.mp4', 'ABP-100-C.mp4', '.mp4', 4, 'Video', 'Local', 1, 'Present', 0, $now, $now),
                  (955, 904, $p4b, $np4b, 'ABP-100.mp4', 'ABP-100.mp4', '.mp4', 4, 'Video', 'Local', 0, 'Present', 0, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$p1", p1); cmd.Parameters.AddWithValue("$np1", p1.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$p2", p2); cmd.Parameters.AddWithValue("$np2", p2.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$p3", p3); cmd.Parameters.AddWithValue("$np3", p3.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$p4a", p4a); cmd.Parameters.AddWithValue("$np4a", p4a.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$p4b", p4b); cmd.Parameters.AddWithValue("$np4b", p4b.ToLowerInvariant());
            await cmd.ExecuteNonQueryAsync();
        }

        var organizer = new FileOrganizerService(Database, new TaskLogService(Database));

        // PreserveCodeSuffix = false (via saved settings)
        OrganizerPreview offPreview = await organizer.DryRunAsync(new([901, 902, 903, 904], "{Code}+{Actors}", null, "+", "+", UseRenameSettings: true));
        Assert.Equal(0, offPreview.ConflictItems);
        Assert.EndsWith("IPZZ-354+相沢みなみ.mp4", Assert.Single(offPreview.Items, i => i.MediaFileId == 951).DestinationPath);
        Assert.EndsWith("WAAA-714+相沢みなみ.mp4", Assert.Single(offPreview.Items, i => i.MediaFileId == 952).DestinationPath);
        // -cd1 part token MUST still be preserved even when PreserveCodeSuffix is false!
        Assert.EndsWith("SONE-100-cd1+相沢みなみ.mp4", Assert.Single(offPreview.Items, i => i.MediaFileId == 953).DestinationPath);
        // Multi-file movie (954 has -C, 955 plain) MUST NOT collide!
        string dest954 = Assert.Single(offPreview.Items, i => i.MediaFileId == 954).DestinationPath;
        string dest955 = Assert.Single(offPreview.Items, i => i.MediaFileId == 955).DestinationPath;
        Assert.NotEqual(dest954, dest955);

        // Explicit override PreserveCodeSuffix = true keeps -C and -LTX.
        OrganizerPreview onPreview = await organizer.DryRunAsync(new([901, 902], "{Code}+{Actors}", null, "+", "+", UseRenameSettings: true, PreserveCodeSuffix: true));
        Assert.EndsWith("IPZZ-354-C+相沢みなみ.mp4", Assert.Single(onPreview.Items, i => i.MediaFileId == 951).DestinationPath);
        Assert.EndsWith("WAAA-714-LTX+相沢みなみ.mp4", Assert.Single(onPreview.Items, i => i.MediaFileId == 952).DestinationPath);
    }

    [Fact]
    public async Task WikipediaJpParserRejectsNonTargetHomonymsStripsCssGarbageAndDropsNicknames()
    {
        var handler = new StubHttpHandler(_ => JsonResponse("""
            {
              "query": {
                "pages": [
                  {
                    "title": "棚橋弘至",
                    "fullurl": "https://ja.wikipedia.org/wiki/wrestler",
                    "extract": "棚橋弘至は日本のプロレスラー。身長181cm。",
                    "revisions": [{"slots": {"main": {"content": "{{Infobox プロレスラー\n| 生年月日 = {{生年月日と年齢|1976|11|13}}\n}}"}}} ]
                  },
                  {
                    "title": "テスト (曖昧さ回避)",
                    "fullurl": "https://ja.wikipedia.org/wiki/disambig",
                    "extract": "曖昧さ回避のページ。",
                    "revisions": [{"slots": {"main": {"content": "{{Aimai}}"}}} ]
                  },
                  {
                    "title": "しみけん",
                    "fullurl": "https://ja.wikipedia.org/wiki/male",
                    "extract": "しみけんは日本のAV男優。",
                    "revisions": [{"slots": {"main": {"content": "{{Infobox 人物\n| 性別 = 男性\n| 生年月日 = {{生年月日と年齢|1979|9|1}}\n}}"}}} ]
                  },
                  {
                    "title": "瀬戸環奈",
                    "fullurl": "https://ja.wikipedia.org/wiki/seto",
                    "extract": ".mw-parser-output .infobox{width:22em} 瀬戸環奈（せと かんな、2004年5月10日 - ）は日本のAV女優・グラビアアイドル。神奈川県出身&nbsp;S1&amp;専属。",
                    "revisions": [{"slots": {"main": {"content": "{{Infobox 人物\n| 名前 = 瀬戸環奈\n| 愛称 = セトカン、かんちゃん\n| 別名 = 瀬戸 環奈\n| 出身地 = {{JPN}}神奈川県\n| 身長 = 170 cm\n| スリーサイズ = 101 - 59 - 91 cm\n| カップサイズ = J\n}}"}}} ]
                  }
                ]
              }
            }
            """, HttpStatusCode.OK));

        var wiki = new WikipediaJpActorProfileProvider(new StubHttpClientFactory(handler));
        WebMetadataSettingsDto cfg = new(true, 5, "https://ja.wikipedia.org/", 15, 0, "", true, true);

        Assert.Empty(await wiki.SearchAsync("棚橋弘至", [], cfg, CancellationToken.None));
        Assert.Empty(await wiki.SearchAsync("しみけん", [], cfg, CancellationToken.None));

        IReadOnlyList<ActorProfileCandidate> hits = await wiki.SearchAsync("瀬戸環奈", [], cfg, CancellationToken.None);
        ActorProfileCandidate hit = Assert.Single(hits);
        Assert.Equal("瀬戸環奈", hit.MatchedName);
        Assert.Equal("2004-05-10", hit.Profile.BirthDate);
        Assert.Equal(170, hit.Profile.HeightCm);
        Assert.Equal("J", hit.Profile.Cup);
        Assert.DoesNotContain(".mw-parser-output", hit.Profile.Description ?? "");
        Assert.DoesNotContain("&nbsp;", hit.Profile.Description ?? "");
        Assert.DoesNotContain("&amp;", hit.Profile.Description ?? "");
        Assert.Contains("S1&専属", hit.Profile.Description ?? "");
        // Nicknames (愛称) must NOT be imported into Aliases!
        Assert.DoesNotContain("セトカン", hit.Profile.Aliases ?? []);
        Assert.DoesNotContain("かんちゃん", hit.Profile.Aliases ?? []);
    }

    private static string FindMovieNumberRules()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent) {
            string file = Path.Combine(current.FullName, "backend", "LocalMediaManager.Bridge", "movie-number-rules.json");
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException("movie-number-rules.json not found.");
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
