using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class ActorEnrichmentAndCleanupTests
{
    [Fact]
    public void ActorNameSanitizer_SplitsParentheticalNamesAndDetectsDirtyOrAmateurEntries()
    {
        IReadOnlyList<string> expanded1 = ActorNameSanitizer.ExpandQueryNames("渚あいか（渚あいり）");
        Assert.Equal(["渚あいか", "渚あいり", "渚あいか（渚あいり）"], expanded1);

        IReadOnlyList<string> expanded2 = ActorNameSanitizer.ExpandQueryNames("神木彩(月雲よる/旧名テスト)", ["神木彩"]);
        Assert.Equal(["神木彩", "月雲よる", "旧名テスト", "神木彩(月雲よる/旧名テスト)"], expanded2);

        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("▼すべて表示する"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("もっと見る"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("他3名"));
        Assert.False(ActorNameSanitizer.IsDirtyUiActorName("水川スミレ"));
        Assert.False(ActorNameSanitizer.IsDirtyUiActorName("つばさ舞"));

        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("さつきさん 27歳 結婚5年目 専業主婦"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("あさみさん 32歳 結婚7年目 看護師"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("河井さん 29歳 OL"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("現●J●学校一の超絶Eカップ美●女"));
        Assert.False(ActorNameSanitizer.IsAmateurPersonaName("水川スミレ"));
        Assert.False(ActorNameSanitizer.IsAmateurPersonaName("渚あいり"));

        Assert.True(ActorNameSanitizer.IsMaleGenderValue(1));
        Assert.True(ActorNameSanitizer.IsMaleGenderValue("Male"));
        Assert.False(ActorNameSanitizer.IsMaleGenderValue(2));
        Assert.False(ActorNameSanitizer.IsMaleGenderValue(null));
    }

    [Fact]
    public async Task AmaneProvider_SplitsParentheticalNameAndResolvesDuplicateSameNameRows()
    {
        var searchedQueries = new List<string>();
        var provider = new AmaneActorProfileProvider(Factory(request => {
            string path = request.RequestUri!.PathAndQuery;
            if (path.StartsWith("/api/actors?search=", StringComparison.Ordinal)) {
                string q = Uri.UnescapeDataString(path["/api/actors?search=".Length..].Split('&')[0]);
                searchedQueries.Add(q);
                if (q == "渚あいり")
                    return Ok("""{"items":[{"id":77,"name":"渚あいり","aliases":["渚あいか"]}],"total":1}""", "application/json");
                if (q == "水川スミレ")
                    return Ok("""{"items":[{"id":101,"name":"水川スミレ","aliases":[]},{"id":205,"name":"水川 スミレ","aliases":["水川すみれ"]}],"total":2}""", "application/json");
                return Ok("""{"items":[],"total":0}""", "application/json");
            }
            return path switch {
                "/api/actors/77" => Ok("""{"id":77,"name":"渚あいり","aliases":["渚あいか"],"birthday":"2002-01-01","height":160,"cup":"E","image_urls":["/api/resources/77"],"source_urls":{}}""", "application/json"),
                "/api/actors/101" => Ok("""{"id":101,"name":"水川スミレ","aliases":[],"image_urls":[],"source_urls":{}}""", "application/json"),
                "/api/actors/205" => Ok("""{"id":205,"name":"水川 スミレ","aliases":["水川すみれ"],"birthday":"1995-02-03","height":165,"cup":"F","bust":88,"waist":58,"hip":88,"gender":"female","image_urls":["/api/resources/205"],"source_urls":{}}""", "application/json"),
                _ => throw new InvalidOperationException("Unexpected path: " + path),
            };
        }));

        WebMetadataSettingsDto cfg = new(true, 3, "http://amane.test/", 35, 0, "tok", true, true);

        // 1) Parenthetical merged name tries outer ("渚あいか"), then inner ("渚あいり") and succeeds
        ActorProfileCandidate mergedRes = Assert.Single(await provider.SearchAsync("渚あいか（渚あいり）", [], cfg, CancellationToken.None));
        Assert.Equal("渚あいり", mergedRes.MatchedName);
        Assert.Equal(["渚あいか", "渚あいり"], searchedQueries.Take(2).ToArray());

        // 2) Duplicate Amane entries sharing exact same normalized name ("水川スミレ" vs "水川 スミレ") pick richer row 205
        ActorProfileCandidate dupRes = Assert.Single(await provider.SearchAsync("水川スミレ", [], cfg, CancellationToken.None));
        Assert.Equal("1995-02-03", dupRes.Profile.BirthDate);
        Assert.Equal(165, dupRes.Profile.HeightCm);
        Assert.Equal("F", dupRes.Profile.Cup);
        Assert.Equal("http://amane.test/api/resources/205", dupRes.Profile.AvatarUrl);
    }

    [Fact]
    public async Task BatchTargetFilter_SkipsMaleDirtyAmateurAndRecentNoMetadataCooldown()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "lmm-batch-filter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try {
            string dbPath = Path.Combine(tempDir, "test.db");
            await CreateMigratedDbAsync(dbPath);
            string now = DateTimeOffset.UtcNow.ToString("O");
            string expiredCooldownJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> {
                ["_batchNoMetadataChecked"] = new { source = "System", updatedAt = DateTimeOffset.UtcNow.AddDays(-45).ToString("O"), userEdited = false },
            });

            await using (var conn = new SqliteConnection($"Data Source={dbPath}")) {
                await conn.OpenAsync();
                await ExecAsync(conn, $$"""
                    INSERT INTO Actors(Id,Name,NormalizedName,Gender,ProfileFieldSourcesJson,LegacySource,CreatedAt,UpdatedAt) VALUES
                      (1,'正常女优','正常女优',2,'{}','Test','{{now}}','{{now}}'),
                      (2,'大島丈','大島丈',1,'{}','Test','{{now}}','{{now}}'),
                      (3,'▼すべて表示する','▼すべて表示する',NULL,'{}','Test','{{now}}','{{now}}'),
                      (4,'さつきさん 27歳 結婚5年目 専業主婦','さつきさん27歳結婚5年目専業主婦',NULL,'{}','Test','{{now}}','{{now}}'),
                      (5,'刚查无源女优','刚查无源女优',NULL,'{}','Test','{{now}}','{{now}}'),
                      (6,'冷却已过期女优','冷却已过期女优',NULL,'{{expiredCooldownJson}}','Test','{{now}}','{{now}}');
                    """);
            }

            var settingsSvc = new MetadataProviderSettingsService(dbPath);
            var minnano = new MinnanoActorProfileProvider(Factory(_ => Ok("")));
            var wiki = new WikipediaJpActorProfileProvider(Factory(_ => Ok("""{"query":{"pages":[]}}""", "application/json")));
            var profileSvc = new ActorProfileService(dbPath);
            await profileSvc.MarkBatchNoMetadataCheckedAsync(5, CancellationToken.None);
            var service = new ActorProfileProviderService(dbPath, settingsSvc, minnano, wiki, profileSvc);

            int count = await service.CountTargetsAsync(new ActorProfileCompleteCommand(AllActors: true), CancellationToken.None);
            Assert.Equal(3, count); // Skips male/dirty/amateur; no longer hides real actors behind 30-day silent cooldown
        } finally {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task EmptyActorClean_OptionalMaleAndDirtyFlagsDeleteLinksWithoutTouchingMovies()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "lmm-clean-male-dirty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try {
            string dbPath = Path.Combine(tempDir, "test.db");
            await CreateMigratedDbAsync(dbPath);
            string now = DateTimeOffset.UtcNow.ToString("O");

            await using (var conn = new SqliteConnection($"Data Source={dbPath}")) {
                await conn.OpenAsync();
                await ExecAsync(conn, $"""
                    INSERT INTO Movies(Id,Title,CreatedAt,UpdatedAt) VALUES
                      (10,'Sample Movie','{now}','{now}');
                    INSERT INTO MediaFiles(Id,MovieId,FilePath,NormalizedPath,FileName,MediaType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES
                      (100,10,'C:\mock\sample.mp4','c:\mock\sample.mp4','sample.mp4','Video',1,'Exists','{now}','{now}');
                    INSERT INTO Actors(Id,Name,NormalizedName,Gender,Source,LegacySource,CreatedAt,UpdatedAt) VALUES
                      (1,'空演员A','空演员a',NULL,'System','Test','{now}','{now}'),
                      (2,'大島丈','大島丈',1,'System','Test','{now}','{now}'),
                      (3,'▼すべて表示する','▼すべて表示する',NULL,'System','Test','{now}','{now}'),
                      (4,'正常女优','正常女优',2,'System','Test','{now}','{now}'),
                      (5,'收藏男优','收藏男优',1,'System','Test','{now}','{now}');
                    INSERT INTO MovieActors(MovieId,ActorId,SortOrder) VALUES
                      (10,2,0),
                      (10,3,1),
                      (10,4,2),
                      (10,5,3);
                    INSERT INTO UserEntityFavorites(EntityType,EntityId,CreatedAt) VALUES
                      ('actor',5,'{now}');
                    """);
            }

            var catalog = new ActorCatalogService(dbPath);

            // Default preview: ONLY empty actor (1); reports counts of male (2) and dirty (1) available
            EmptyActorCleanPreviewDto defaultPreview = await catalog.PreviewEmptyActorsCleanAsync();
            Assert.Equal(1, defaultPreview.EligibleCount);
            Assert.Equal(2, defaultPreview.MaleActorCount);
            Assert.Equal(1, defaultPreview.DirtyNameCount);
            Assert.Single(defaultPreview.Items);
            Assert.Equal(1, defaultPreview.Items[0].Id);

            // Opt-in male + dirty (without includeFavorites): includes 1 (Empty), 2 (Male, 1 movie), 3 (Dirty, 1 movie); skips favorite male 5 and female 4
            EmptyActorCleanPreviewDto extendedPreview = await catalog.PreviewEmptyActorsCleanAsync(
                includeMaleActors: true, includeDirtyNames: true);
            Assert.Equal(3, extendedPreview.EligibleCount);
            Assert.Contains(extendedPreview.Items, i => i.Id == 1 && i.Reason == "Empty" && i.MovieCount == 0);
            Assert.Contains(extendedPreview.Items, i => i.Id == 2 && i.Reason == "Male" && i.MovieCount == 1);
            Assert.Contains(extendedPreview.Items, i => i.Id == 3 && i.Reason == "DirtyName" && i.MovieCount == 1);
            Assert.DoesNotContain(extendedPreview.Items, i => i.Id == 4);
            Assert.DoesNotContain(extendedPreview.Items, i => i.Id == 5);

            // Execute cleanup for all matching
            EmptyActorCleanResultDto result = await catalog.CleanEmptyActorsAsync(new EmptyActorCleanCommand(
                ConfirmationToken: extendedPreview.ConfirmationToken,
                AllMatching: true,
                IncludeMaleActors: true,
                IncludeDirtyNames: true));
            Assert.Equal(3, result.DeletedCount);

            // Verify Movies row is 100% untouched, links for 2 & 3 are gone, female 4 & favorite male 5 remain linked!
            await using (var conn = new SqliteConnection($"Data Source={dbPath}")) {
                await conn.OpenAsync();
                Assert.Equal(1L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM Movies WHERE Id=10"));
                Assert.Equal(2L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM Actors WHERE Id IN (4,5)"));
                Assert.Equal(0L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM Actors WHERE Id IN (1,2,3)"));
                Assert.Equal(0L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM MovieActors WHERE ActorId IN (2,3)"));
                Assert.Equal(2L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=10 AND ActorId IN (4,5)"));
            }
        } finally {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task CreateMigratedDbAsync(string dbPath)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        string[] files = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "migrations"), "*.sql")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();
        foreach (string file in files) {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = await File.ReadAllTextAsync(file);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task ExecAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static FakeFactory Factory(Func<HttpRequestMessage, HttpResponseMessage> handler) => new(handler);
    private static HttpResponseMessage Ok(string value, string mediaType = "text/html") => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, mediaType) };
    private sealed class FakeFactory(Func<HttpRequestMessage, HttpResponseMessage> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(handler));
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = handler(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
