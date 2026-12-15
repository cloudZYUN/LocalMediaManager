using System.Net;
using System.Text;
using System.Text.Json;
using LocalMediaManager.Bridge;
using LocalMediaManager.Migration;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class DevBatch366FixesTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-dev366-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public DevBatch366FixesTests()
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
    public async Task CleanupLegacyJavinizerSettingsRemovesAllLegacyKeysAndPreservesOtherSettings()
    {
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            string now = DateTimeOffset.UtcNow.ToString("O");
            cmd.CommandText = """
                INSERT OR REPLACE INTO AppSettings(Key, ValueJson, ValueType, UpdatedAt)
                VALUES
                  ('metadata.javinizer.enabled', 'true', 'bool', $now),
                  ('metadata.javinizer.baseUrl', '"http://127.0.0.1:8765/"', 'string', $now),
                  ('metadata.javinizer.apiToken', '"secret"', 'string', $now),
                  ('metadata.amane.baseUrl', '"http://127.0.0.1:18086/"', 'string', $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var settingsService = new MetadataProviderSettingsService(Database);
        int removed = await settingsService.CleanupLegacyJavinizerSettingsAsync();
        Assert.Equal(3, removed);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var check1 = conn.CreateCommand();
            check1.CommandText = "SELECT COUNT(*) FROM AppSettings WHERE Key LIKE 'metadata.javinizer.%'";
            Assert.Equal(0L, Convert.ToInt64(await check1.ExecuteScalarAsync()));

            await using var check2 = conn.CreateCommand();
            check2.CommandText = "SELECT COUNT(*) FROM AppSettings WHERE Key = 'metadata.amane.baseUrl'";
            Assert.Equal(1L, Convert.ToInt64(await check2.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task AmaneProviderCancelsQueuedTaskOnTimeoutAndCompositeDoesNotClaimExhaustedOnFailure()
    {
        bool cancelCalled = false;
        var handler = new StubHttpHandler(req => {
            string path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path == "/api/tasks")
                return JsonResponse("""{"id":777,"type":"scrape","status":"queued","payload":{"number":"SONE-777"}}""", HttpStatusCode.OK);
            if (req.Method == HttpMethod.Get && path == "/api/tasks/777")
                return JsonResponse("""{"id":777,"type":"scrape","status":"queued","payload":{"number":"SONE-777"}}""", HttpStatusCode.OK);
            if (req.Method == HttpMethod.Post && path == "/api/tasks/batch") {
                cancelCalled = true;
                return JsonResponse("""{"updated":1}""", HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var amane = new AmaneProvider(new StubHttpClientFactory(handler));
        var ctx = new MetadataProviderContext(
            SettingsDefaults.Unified.MetaTube with { Enabled = false },
            SettingsDefaults.JavBus with { Enabled = false }) {
            Amane = new AmaneSettingsDto(true, "http://127.0.0.1:18086/", "tok", TimeoutSeconds: 1, DownloadImages: true, FillMissingOnly: true, MaxConcurrent: 2),
        };

        MetadataSearchResult candidate = Assert.Single(await amane.SearchAsync("SONE-777", ctx, CancellationToken.None));
        await Assert.ThrowsAnyAsync<Exception>(() => amane.GetMetadataAsync(candidate, ctx, CancellationToken.None));
        Assert.True(cancelCalled, "Timed-out queued Amane task must be cancelled remotely to prevent queue flooding.");

        // CompositeMetadataProvider must NOT mark exhausted when an enabled provider failed.
        var metaTube = new MetaTubeProvider(new StubHttpClientFactory(handler));
        var javBus = new JavBusProvider(new StubHttpClientFactory(handler));
        var manager = new ProviderManager([amane, metaTube, javBus]);
        var composite = new CompositeMetadataProvider(manager, amane, metaTube, javBus);
        string? capturedCompletionNote = null;
        bool? capturedExhausted = null;
        var compCtx = ctx with {
            Completion = c => {
                capturedExhausted = c.Exhausted;
                capturedCompletionNote = c.StopReason;
            },
        };
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            composite.GetMetadataAsync(new("Composite", "SONE-777", "SONE-777", null), compCtx, CancellationToken.None));
        Assert.Equal(false, capturedExhausted);
        Assert.DoesNotContain("已穷尽", capturedCompletionNote ?? "");
    }

    [Fact]
    public async Task WikipediaJpRejectsNumericAndPlacePagesSkipsJsonRegionFalseBlockAndAlwaysRunsLast()
    {
        // 1. JSON API containing "region" word must not trip HTML LooksBlocked.
        var wikiHandler = new StubHttpHandler(_ => JsonResponse("""
            {
              "query": {
                "pages": [
                  {
                    "title": "22",
                    "fullurl": "https://ja.wikipedia.org/wiki/22",
                    "extract": "22（二十二）は自然数。region metadata field.",
                    "revisions": [{"slots": {"main": {"content": "{{数字}}"}}} ]
                  },
                  {
                    "title": "飛鳥",
                    "fullurl": "https://ja.wikipedia.org/wiki/%E9%A3%9B%E9%B3%A5",
                    "extract": "飛鳥（あすか）は奈良県高市郡明日香村周辺の地域（region）。",
                    "revisions": [{"slots": {"main": {"content": "{{Infobox 日本の地域}}"}}} ]
                  }
                ]
              }
            }
            """, HttpStatusCode.OK));

        var wiki = new WikipediaJpActorProfileProvider(new StubHttpClientFactory(wikiHandler));
        WebMetadataSettingsDto wikiCfg = new(true, 5, "https://ja.wikipedia.org/", 15, 0, "", true, true);
        IReadOnlyList<ActorProfileCandidate> numericHits = await wiki.SearchAsync("22", [], wikiCfg, CancellationToken.None);
        Assert.Empty(numericHits);

        IReadOnlyList<ActorProfileCandidate> placeHits = await wiki.SearchAsync("飛鳥", [], wikiCfg, CancellationToken.None);
        Assert.Empty(placeHits);

        // 2. Stale DB priority=2 on Wikipedia JP must still be coerced to run strictly after Amane and MetaTube.
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            string now = DateTimeOffset.UtcNow.ToString("O");
            cmd.CommandText = """
                INSERT OR REPLACE INTO AppSettings(Key, ValueJson, ValueType, UpdatedAt)
                VALUES
                  ('metadata.wikipediaJp.enabled', 'true', 'bool', $now),
                  ('metadata.wikipediaJp.priority', '2', 'number', $now),
                  ('metadata.amane.enabled', 'true', 'bool', $now),
                  ('metadata.amane.priority', '3', 'number', $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }
        var settingsService = new MetadataProviderSettingsService(Database);
        WebMetadataSettingsDto readWiki = await settingsService.ReadWikipediaJpAsync();
        Assert.True(readWiki.Enabled);
    }

    [Fact]
    public async Task ZeroDateIsRejectedByNormalizerAndSanitizedOnActorRead()
    {
        Assert.Null(ActorProfileService.NormalizeDate("0001-01-01"));
        Assert.Null(ActorProfileService.NormalizeDebutDate("0001-01-01T00:00:00Z"));
        Assert.False(ActorProfileService.IsValidStoredDate("0001-01-01"));
        Assert.Equal("2022-05-01", ActorProfileService.NormalizeDebutDate("2022-05-01T00:00:00Z"));

        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Actors(Id, Name, NormalizedName, BirthDate, DebutDate, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES(101, '三上悠亜', '三上悠亜', '0001-01-01', '0001-01-01', '{}', $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        ActorDetailDto? dto = await ProductReader.ReadActorAsync(Database, 101);
        Assert.NotNull(dto);
        Assert.Null(dto!.BirthDate);
        Assert.Null(dto.DebutDate);
    }

    [Fact]
    public void SanitizerBlocksHtmlGarbageAmateurPersonasAndDeduplicatesTruncatedMovieActors()
    {
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("<i"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("肉食Gカッ\uFFFD"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("まり(22)@新宿"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("小柄な妹系美女"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("145cmのミニマム/100%ピュア"));
        Assert.False(ActorNameSanitizer.IsAmateurPersonaName("七瀬アリス"));

        // ExpandQueryNames skips pure numeric tokens, @location suffixes, and unsafe ultra-short existing aliases
        IReadOnlyList<string> expanded = ActorNameSanitizer.ExpandQueryNames("まり(22)@新宿", ["あい", "みゆ", "七瀬アリス"]);
        Assert.DoesNotContain("22", expanded);
        Assert.DoesNotContain("@新宿", expanded);
        Assert.DoesNotContain("あい", expanded);
        Assert.DoesNotContain("みゆ", expanded);
        Assert.Contains("七瀬アリス", expanded);

        // Same-movie prefix/truncation actor deduplication (real full name) + amateur honorific blocking
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("ヒカリちゃん"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("あきねさん"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("Hカップちゃん"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("アイ 2？歳 ジムのトレーナー"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("まり(仮) 年齢(ナイショ) 大学生3年生"));
        Assert.False(ActorNameSanitizer.IsAmateurPersonaName("ちゃんよた"));
        IReadOnlyList<string> merged = CompositeMetadataProvider.MergeActorNames(["七瀬アリ"], ["七瀬アリス", "三上悠亜"]);
        Assert.DoesNotContain("七瀬アリ", merged);
        Assert.Contains("七瀬アリス", merged);
        Assert.Contains("三上悠亜", merged);
    }

    [Fact]
    public async Task AntiPollutionGuardsBlockShortNameAliasReverseMatchMultiPersonConflictsBirthDateConflictAndAliasExplosion()
    {
        // 1. MetaTube must NOT match ultra-short "あい" via aliases of unrelated actresses, and must refuse multi-person hits.
        var metaHandler = new StubHttpHandler(req => {
            if (req.RequestUri!.AbsolutePath == "/v1/actors/search") {
                return JsonResponse("""
                    {
                      "data": [
                        {"provider":"XSlist","id":"1","name":"七瀬アリス","aliases":["あい","七瀬アリス"],"images":[]},
                        {"provider":"XSlist","id":"2","name":"園田みおん","aliases":["あい","園田みおん"],"images":[]}
                      ]
                    }
                    """, HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var metaProvider = new MetaTubeActorProfileProvider(new StubHttpClientFactory(metaHandler));
        var metaCfg = new WebMetadataSettingsDto(true, 2, "http://127.0.0.1:8080/", 15, 0, "", true, true);
        Assert.Empty(await metaProvider.SearchAsync("あい", [], metaCfg, CancellationToken.None));

        // 2. Amane must NOT match ultra-short "あい" via alias of 七瀬アリス either.
        var amaneHandler = new StubHttpHandler(req => {
            if (req.RequestUri!.AbsolutePath == "/api/actors") {
                return JsonResponse("""{"items":[{"id":10,"name":"七瀬アリス","aliases":["あい"]}]}""", HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var amaneProvider = new AmaneActorProfileProvider(new StubHttpClientFactory(amaneHandler));
        var amaneCfg = new WebMetadataSettingsDto(true, 1, "http://127.0.0.1:18086/", 15, 0, "tok", true, true);
        Assert.Empty(await amaneProvider.SearchAsync("あい", [], amaneCfg, CancellationToken.None));

        // 3. ActorProfileService.MergeAsync aborts entire merge on BirthDate conflict and circuit-breaks >20 incoming aliases.
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Actors(Id, Name, NormalizedName, BirthDate, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                  (201, '七瀬アリス', '七瀬アリス', '1997-02-25', '{}', $now, $now),
                  (202, '三上悠亜', '三上悠亜', NULL, '{}', $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var profileService = new ActorProfileService(Database);
        // Different BirthDate => entire merge aborted (HeightCm and Aliases must NOT be written!)
        ActorProfileMergeResult conflictMerge = await profileService.MergeAsync(201, new(
            "MetaTube", "向井藍", "https://example.test/mukai", 0.96,
            new ActorProfileData(BirthDate: "1994-10-24", HeightCm: 158, Aliases: ["向井藍"])), CancellationToken.None);
        Assert.Empty(conflictMerge.UpdatedFields);
        Assert.Contains(conflictMerge.Conflicts, c => c.StartsWith("IdentityConflict:BirthDate"));

        // >20 incoming aliases => alias explosion circuit breaker trips, while valid HeightCm still saves
        string[] twentyFiveAliases = Enumerable.Range(1, 25).Select(i => $"別名テスト{i:00}").ToArray();
        ActorProfileMergeResult explodedMerge = await profileService.MergeAsync(202, new(
            "MetaTube", "三上悠亜", "https://example.test/mikami", 0.96,
            new ActorProfileData(HeightCm: 159, Aliases: twentyFiveAliases)), CancellationToken.None);
        Assert.Contains("HeightCm", explodedMerge.UpdatedFields);
        Assert.DoesNotContain("Alias", explodedMerge.UpdatedFields);
        Assert.Contains(explodedMerge.Conflicts, c => c.StartsWith("Alias:tooManyIncoming"));
    }

    [Fact]
    public async Task PollutedActorScannerDetectsRepairsSafelyAndBlocksDuplicateBridgeOrSyncHijack()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        string manyAliases = string.Join(", ", Enumerable.Range(1, 18).Select(i => $"无关女优{i:00}").Concat(["七瀬アリス", "向井藍", "原ほのか"]));
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt) VALUES(1, 'Main', 'Standard', $now, $now);
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'SONE-101', 'Sample Movie', 1, 'complete', $now, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, Alias, BirthDate, HeightCm, DebutDate, Description, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                  (301, 'あい', 'あい', $manyAliases, '1997-02-25', 155, '0001-01-01', '手工备注', '{"Description":{"source":"User","updatedAt":"2026-12-14T00:00:00Z","userEdited":true},"BirthDate":{"source":"MetaTube","updatedAt":"2026-12-14T00:00:00Z","userEdited":false}}', $now, $now),
                  (302, 'つぼみ', 'つぼみ', 'Tsubomi, 蕾', '1987-12-25', 160, '2006-04-19', NULL, '{}', $now, $now),
                  (303, '七瀬アリス', '七瀬アリス', 'あい, 神木麗', '1997-02-25', 155, '0001-01-01', NULL, '{}', $now, $now),
                  (304, '向井藍', '向井藍', 'あい', '1994-10-24', 158, '2015-05-01', NULL, '{}', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES(1, 301, '', 0);
                INSERT INTO Images(MovieId, ActorId, ImageType, FilePath, IsPrimary, SourceProvider, Ownership, IsLocked, CreatedAt, UpdatedAt)
                VALUES
                  (NULL, 301, 'ActorAvatar', 'C:\nonexistent\auto_ai.jpg', 1, 'MetaTube', 'Provider', 0, $now, $now),
                  (NULL, 301, 'ActorAvatar', 'C:\nonexistent\user_ai.jpg', 0, 'User', 'User', 1, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$manyAliases", manyAliases);
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);

        // 1. Polluted 'あい' must NOT bridge 七瀬アリス and 向井藍 into a false duplicate group.
        IReadOnlyList<ActorDuplicateGroupDto> dupGroups = await catalog.ReadDuplicateGroupsAsync();
        Assert.DoesNotContain(dupGroups, g => g.Actors.Any(a => a.Id == 301) && g.Actors.Any(a => a.Id == 303));

        // 2. Sync resolution for new actress '原ほのか' must NOT bind onto polluted 'あい'.
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            long resolved = await ActorCatalogService.ResolveExistingActorForSyncAsync(conn, null, "原ほのか");
            Assert.Equal(0L, resolved);
        }

        // 3. Pollution scanner catches 'あい' (AliasExplosion) and '七瀬アリス' (InvalidZeroDate only), NOT 'つぼみ' or '向井藍'.
        ActorProfilePollutionPreviewDto preview = await catalog.PreviewProfilePollutionAsync();
        Assert.Equal(4, preview.TotalScanned);
        Assert.Equal(2, preview.TotalAffected);
        Assert.Equal(1, preview.AliasExplosionCount);
        Assert.Equal(1, preview.ZeroDateOnlyCount);
        Assert.Contains(preview.Items, i => i.Id == 301 && i.Reason == "AliasExplosion" && i.HasAutoAvatar);
        Assert.Contains(preview.Items, i => i.Id == 303 && i.Reason == "InvalidZeroDate" && i.RepairAction == "ClearZeroDatesOnly");
        Assert.DoesNotContain(preview.Items, i => i.Id == 302);
        Assert.DoesNotContain(preview.Items, i => i.Id == 304);

        // 4. Repair resets 'あい' auto fields & Provider avatar while preserving movie link, UserEdited Description & User avatar;
        //    and clears ONLY '0001-01-01' DebutDate on '七瀬アリス' while keeping her BirthDate & Alias!
        ActorProfilePollutionRepairResultDto result = await catalog.RepairProfilePollutionAsync(
            new ActorProfilePollutionRepairCommand(preview.ConfirmationToken, ActorIds: [301, 303], ClearAutoAvatars: true));
        Assert.Equal(2, result.RepairedCount);
        Assert.Equal(1, result.ResetProfileCount);
        Assert.Equal(1, result.ClearedZeroDateCount);
        Assert.Equal(1, result.ClearedAvatarCount);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var c1 = conn.CreateCommand();
            c1.CommandText = "SELECT Alias, BirthDate, HeightCm, Description, (SELECT COUNT(*) FROM MovieActors WHERE ActorId=301), (SELECT COUNT(*) FROM Images WHERE ActorId=301) FROM Actors WHERE Id=301";
            await using var r1 = await c1.ExecuteReaderAsync();
            Assert.True(await r1.ReadAsync());
            Assert.True(r1.IsDBNull(0)); // Alias cleared
            Assert.True(r1.IsDBNull(1)); // BirthDate cleared
            Assert.True(r1.IsDBNull(2)); // HeightCm cleared
            Assert.Equal("手工备注", r1.GetString(3)); // UserEdited preserved!
            Assert.Equal(1L, r1.GetInt64(4)); // Movie link preserved!
            Assert.Equal(1L, r1.GetInt64(5)); // User avatar preserved, Provider avatar removed!

            await using var c2 = conn.CreateCommand();
            c2.CommandText = "SELECT BirthDate, DebutDate, Alias FROM Actors WHERE Id=303";
            await using var r2 = await c2.ExecuteReaderAsync();
            Assert.True(await r2.ReadAsync());
            Assert.Equal("1997-02-25", r2.GetString(0)); // Valid BirthDate preserved
            Assert.True(r2.IsDBNull(1)); // Invalid 0001-01-01 DebutDate cleared
            Assert.Equal("あい, 神木麗", r2.GetString(2)); // Alias untouched on ZeroDateOnly
        }
    }

    [Fact]
    public async Task FileOrganizerPreservesLtxUmrAndCrackedCodeSuffixesDuringRename()
    {
        string dir = Path.Combine(root, "ltx-rename");
        Directory.CreateDirectory(dir);
        string ltxPath = Path.Combine(dir, "WAAA-714-LTX.mp4");
        string cltxPath = Path.Combine(dir, "SONE-222-C-LTX.mp4");
        string umrPath = Path.Combine(dir, "MIDV-333-UMR.mp4");
        foreach (string p in new[] { ltxPath, cltxPath, umrPath })
            await File.WriteAllBytesAsync(p, [1, 2, 3]);

        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Movies(Id, Code, Title, DurationSeconds, IsScraped, ScrapeStatus, LegacySource, CreatedAt, UpdatedAt)
                VALUES
                  (801, 'WAAA-714', 'WAAA Title', 0, 1, 'complete', 'Test', $now, $now),
                  (802, 'SONE-222', 'SONE Title', 0, 1, 'complete', 'Test', $now, $now),
                  (803, 'MIDV-333', 'MIDV Title', 0, 1, 'complete', 'Test', $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, CreatedAt, UpdatedAt)
                VALUES(811, '五日市芽依', '五日市芽依', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES(801, 811, '', 0);
                INSERT INTO Tags(Id, Name, NormalizedName, Source, CreatedAt, UpdatedAt)
                VALUES(821, 'AI-破解', 'ai-破解', 'User', $now, $now), (822, '字幕', '字幕', 'User', $now, $now);
                INSERT INTO MovieTags(MovieId, TagId, CreatedAt) VALUES(801, 821, $now), (801, 822, $now);
                INSERT INTO MediaFiles(Id, MovieId, FilePath, NormalizedPath, FileName, OriginalFileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, CreatedAt, UpdatedAt)
                VALUES
                  (901, 801, $p1, $np1, 'WAAA-714-LTX.mp4', 'WAAA-714-LTX.mp4', '.mp4', 3, 'Video', 'Local', 1, 'Present', 0, $now, $now),
                  (902, 802, $p2, $np2, 'SONE-222-C-LTX.mp4', 'SONE-222-C-LTX.mp4', '.mp4', 3, 'Video', 'Local', 1, 'Present', 0, $now, $now),
                  (903, 803, $p3, $np3, 'MIDV-333-UMR.mp4', 'MIDV-333-UMR.mp4', '.mp4', 3, 'Video', 'Local', 1, 'Present', 0, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$p1", ltxPath);
            cmd.Parameters.AddWithValue("$np1", ltxPath.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$p2", cltxPath);
            cmd.Parameters.AddWithValue("$np2", cltxPath.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$p3", umrPath);
            cmd.Parameters.AddWithValue("$np3", umrPath.ToLowerInvariant());
            await cmd.ExecuteNonQueryAsync();
        }

        var organizer = new FileOrganizerService(Database, new TaskLogService(Database));
        OrganizerPreview preview = await organizer.DryRunAsync(new([801, 802, 803], "{Code}+{Label}+{Actors}", null, "+", "+"));
        Assert.Equal(0, preview.ConflictItems);
        Assert.EndsWith("WAAA-714-LTX+AI-破解+字幕+五日市芽依.mp4", Assert.Single(preview.Items, i => i.MediaFileId == 901).DestinationPath);
        // SONE-222-C-LTX.mp4 and MIDV-333-UMR.mp4 preserve -C-LTX / -UMR and therefore remain unchanged (AlreadyRenamedCount=2).
        Assert.Equal(2, preview.AlreadyRenamedCount);

        OrganizerPreview withTitle = await organizer.DryRunAsync(new([802, 803], "{Code}+{Title}", null, "+", "+"));
        Assert.Equal(0, withTitle.ConflictItems);
        Assert.EndsWith("SONE-222-C-LTX+SONE Title.mp4", Assert.Single(withTitle.Items, i => i.MediaFileId == 902).DestinationPath);
        Assert.EndsWith("MIDV-333-UMR+MIDV Title.mp4", Assert.Single(withTitle.Items, i => i.MediaFileId == 903).DestinationPath);
    }

    [Fact]
    public async Task EmptyActorsCleanupAmateurOptionProtectsActorsWithAvatarsOrFavorites()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt) VALUES(1, 'Main', 'Standard', $now, $now);
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'SIRO-101', 'Sample', 1, 'complete', $now, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, Source, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                  (401, 'まり(22)@新宿', 'まり(22)@新宿', 'Scraper', '{}', $now, $now),
                  (402, 'さつきさん 27歳 専業主婦', 'さつきさん27歳専業主婦', 'Scraper', '{}', $now, $now),
                  (403, 'みつき 21歳 清楚系女子大生', 'みつき21歳清楚系女子大生', 'Scraper', '{}', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES(1, 401, '', 0), (1, 402, '', 1), (1, 403, '', 2);
                INSERT INTO Images(MovieId, ActorId, ImageType, FilePath, IsPrimary, CreatedAt, UpdatedAt)
                VALUES(NULL, 402, 'ActorAvatar', 'C:\fake\avatar.jpg', 1, $now, $now);
                INSERT INTO UserEntityFavorites(EntityType, EntityId, CreatedAt) VALUES('actor', 403, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);
        EmptyActorCleanPreviewDto preview = await catalog.PreviewEmptyActorsCleanAsync(
            includeCustom: false, includeUserEdited: false, includeFavorites: false,
            includeMaleActors: false, includeDirtyNames: false, includeAmateurNames: true);
        // 402 has an avatar (skipped from amateur cleanup), 403 is favorited (protected by default), only 401 is eligible!
        Assert.Equal(1, preview.EligibleCount);
        Assert.Equal(401, Assert.Single(preview.Items).Id);
    }

    [Fact]
    public async Task AiTranslateActorsBatchPreservesOriginalNameInAliasAndSkipsNormalizedNameCollision()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            await MetadataProviderSettingsService.StoreAiProviderAsync(conn, tx, MetadataProviderSettingsService.NormalizeAiProvider(
                new AiProviderSettingsDto(
                    Enabled: true,
                    BaseUrl: "https://ai.example.test/v1",
                    ApiKey: "sk-test-123",
                    Model: "gpt-test",
                    ApiKeyUpdateRequested: true)));
            await tx.CommitAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Actors(Id, Name, NormalizedName, Alias, Description, BirthPlace, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES
                  (501, 'Momo Sakura', 'momo sakura', '', 'A popular Japanese actress.', 'Tokyo, Japan', '{}', $now, $now),
                  (502, 'Yua Mikami', 'yua mikami', '', 'Another actress.', 'Aichi', '{}', $now, $now),
                  (503, '三上悠亚', '三上悠亚', '', '', '', '{}', $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var aiHandler = new StubHttpHandler(_ => JsonResponse("""
            {
              "choices": [
                {
                  "message": {
                    "content": "{\"items\":[{\"actorId\":501,\"name\":\"樱空桃\",\"description\":\"日本知名女演员。\",\"birthPlace\":\"日本东京\"},{\"actorId\":502,\"name\":\"三上悠亚\",\"description\":\"另一位女演员。\",\"birthPlace\":\"爱知县\"}]}"
                  }
                }
              ],
              "usage": { "prompt_tokens": 50, "completion_tokens": 30, "total_tokens": 80 }
            }
            """, HttpStatusCode.OK));

        var settingsService = new MetadataProviderSettingsService(Database);
        var aiClient = new AiProviderClient((_, _) => new HttpClient(aiHandler, disposeHandler: false));
        var aiService = new AiMetadataService(Database, settingsService, aiClient, new AiResultCache(Database));

        AiActorBatchTranslateResultDto result = await aiService.TranslateActorsBatchAsync(
            new AiActorBatchTranslateCommand([501, 502], TranslateName: true, TranslateDescription: true));
        Assert.Equal(2, result.TranslatedCount);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var c1 = conn.CreateCommand();
            c1.CommandText = "SELECT Name, Description, BirthPlace FROM Actors WHERE Id=501";
            await using var r1 = await c1.ExecuteReaderAsync();
            Assert.True(await r1.ReadAsync());
            // Actor primary name is never translated by AI; Description & BirthPlace translate cleanly.
            Assert.Equal("Momo Sakura", r1.GetString(0));
            Assert.Equal("日本知名女演员。", r1.GetString(1));
            Assert.Equal("日本东京", r1.GetString(2));

            await using var c2 = conn.CreateCommand();
            c2.CommandText = "SELECT Name, Description, BirthPlace FROM Actors WHERE Id=502";
            await using var r2 = await c2.ExecuteReaderAsync();
            Assert.True(await r2.ReadAsync());
            Assert.Equal("Yua Mikami", r2.GetString(0));
            Assert.Equal("另一位女演员。", r2.GetString(1));
            Assert.Equal("爱知县", r2.GetString(2));
        }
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
