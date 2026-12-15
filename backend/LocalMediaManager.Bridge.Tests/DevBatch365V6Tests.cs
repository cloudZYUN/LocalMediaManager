using LocalMediaManager.Bridge;
using LocalMediaManager.Migration;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class DevBatch365V6Tests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-dev365v6-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");
    private string ConfigDatabase => Path.Combine(root, "config", "app_configs.sqlite");

    public DevBatch365V6Tests()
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
    public async Task BatchCompletionSkipsNonStandardOnlyCustomCreatorsButKeepsStandardManualActresses()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,IsFolder,IsEnabled,CreatedAt,UpdatedAt) VALUES
                  (10,'标准库','Standard',0,1,$at,$at),
                  (11,'非常规库','Local',1,1,$at,$at);
                INSERT INTO Movies(Id,Title,Code,CreatedAt,UpdatedAt) VALUES
                  (101,'Standard Jav','SSIS-001',$at,$at),
                  (102,'OnlyFans Clip','',$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,CreatedAt,UpdatedAt) VALUES
                  (201,101,10,'/media/std/SSIS-001.mp4','/media/std/ssis-001.mp4','SSIS-001.mp4',1024,$at,$at),
                  (202,102,11,'/media/custom/MilaGrace/clip1.mp4','/media/custom/milagrace/clip1.mp4','clip1.mp4',1024,$at,$at);
                INSERT INTO Actors(Id,Name,NormalizedName,Alias,Source,CategoryId,CreatedAt,UpdatedAt) VALUES
                  (301,'MilaGrace','milagrace',NULL,'User',1,$at,$at),
                  (302,'新垣結衣テスト','新垣結衣テスト',NULL,'User',1,$at,$at),
                  (303,'未挂片手动女优','未挂片手动女优',NULL,'User',1,$at,$at),
                  (304,'ハッピー池田','ハッピー池田','男優','Scraper',NULL,$at,$at);
                INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES
                  (102,301,'',1),
                  (101,302,'',1);
                """;
            cmd.Parameters.AddWithValue("$at", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var settings = new MetadataProviderSettingsService(Database);
        var profiles = new ActorProfileService(Database);
        var providerService = new ActorProfileProviderService(
            Database, settings, new MinnanoActorProfileProvider(), new WikipediaJpActorProfileProvider(), profiles);

        int count = await providerService.CountTargetsAsync(new ActorProfileCompleteCommand("", 50, AllActors: true), CancellationToken.None);
        // 301 MilaGrace (non-standard-only custom) skipped; 304 ハッピー池田 (Alias=男優) skipped;
        // 302 新垣結衣テスト (custom linked to Standard movie) kept; 303 未挂片手动女优 (0 non-standard movies) kept.
        Assert.Equal(2, count);
    }

    [Fact]
    public void SanitizerCatchesNewLargeLibraryDirtyAmateurMaleAndCjkSpaceRulesWithZeroFalsePositives()
    {
        // New dirty names
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("HUNTC-094"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("???"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("ニキータ \uFFFD"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("無名"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("覆面"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("黒人"));
        Assert.True(ActorNameSanitizer.IsDirtyUiActorName("かすみ 28歳 デザイナー  かすみ 28歳 デザイナー"));

        // Truncated names with unclosed paren / trailing dot are kept out of IsDirtyUiActorName so they can merge
        Assert.False(ActorNameSanitizer.IsDirtyUiActorName("めぐり（藤"));
        Assert.False(ActorNameSanitizer.IsDirtyUiActorName("キャシー・"));

        // New amateur descriptions (full-width digits, masking symbols, occupations)
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("ヒカリ１８歳"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("花蓮２３歳Gカップ"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("SS級Eカップ〇〇生"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("秋〇原コンカフェ嬢"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("純正大和撫子"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("なな 20歳 豆腐屋"));
        Assert.True(ActorNameSanitizer.IsAmateurPersonaName("高三学妹"));

        // Real actresses must NEVER false-positive
        Assert.False(ActorNameSanitizer.IsAmateurPersonaName("ちゃんよた"));
        Assert.False(ActorNameSanitizer.IsAmateurPersonaName("つぼみ"));
        Assert.False(ActorNameSanitizer.IsAmateurPersonaName("美咲かんな"));
        Assert.False(ActorNameSanitizer.IsAmateurPersonaName("美谷朱音（美谷朱里）"));
        Assert.False(ActorNameSanitizer.IsDirtyUiActorName("美谷朱音"));

        // Male alias detection & generic short alias filter
        Assert.True(ActorNameSanitizer.HasExplicitMaleAlias("男優"));
        Assert.True(ActorNameSanitizer.HasExplicitMaleAlias("林太一, AV男優"));
        Assert.False(ActorNameSanitizer.HasExplicitMaleAlias("美咲かんな, Misaki Kanna"));
        Assert.True(ActorNameSanitizer.IsGenericShortAliasToken("JD"));
        Assert.True(ActorNameSanitizer.IsGenericShortAliasToken("JK"));
        Assert.False(ActorNameSanitizer.IsGenericShortAliasToken("AIKA"));

        // CJK spaced query expansion (but NOT ASCII names)
        IReadOnlyList<string> cjkExpanded = ActorNameSanitizer.ExpandQueryNames("若菜 奈央", null);
        Assert.Contains("若菜奈央", cjkExpanded);
        IReadOnlyList<string> kataExpanded = ActorNameSanitizer.ExpandQueryNames("ニキータ デニス", null);
        Assert.Contains("ニキータデニス", kataExpanded);
        IReadOnlyList<string> asciiExpanded = ActorNameSanitizer.ExpandQueryNames("John Doe", null);
        Assert.DoesNotContain("JohnDoe", asciiExpanded);
    }

    [Fact]
    public async Task DuplicateDetectorCatchesConfirmedHonorificsFiveCharTruncationsParensAndBlocksGenericAliases()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Actors(Id,Name,NormalizedName,Alias,BirthDate,Source,CategoryId,CreatedAt,UpdatedAt) VALUES
                  (1,'美咲かんな','美咲かんな',NULL,'1994-07-03','Scraper',NULL,$at,$at),
                  (2,'かんなさん','かんなさん','美咲かんな, Misaki Kanna','1994-07-03','Scraper',NULL,$at,$at),
                  (3,'高橋しょう子','高橋しょう子',NULL,'1993-05-13','Scraper',NULL,$at,$at),
                  (4,'高橋しょう','高橋しょう',NULL,NULL,'Scraper',NULL,$at,$at),
                  (5,'キャシー・デルシア','キャシーデルシア',NULL,NULL,'Scraper',NULL,$at,$at),
                  (6,'キャシー・','キャシー',NULL,NULL,'Scraper',NULL,$at,$at),
                  (7,'めぐり','めぐり','藤浦めぐ','1989-05-04','Scraper',NULL,$at,$at),
                  (8,'めぐり（藤','めぐり藤',NULL,NULL,'Scraper',NULL,$at,$at),
                  (9,'美谷朱里','美谷朱里',NULL,'1997-04-15','Scraper',NULL,$at,$at),
                  (10,'美谷朱音（美谷朱里）','美谷朱音美谷朱里',NULL,NULL,'Scraper',NULL,$at,$at),
                  (11,'みう','みう','JD',NULL,'Scraper',NULL,$at,$at),
                  (12,'みく','みく','JK, JD',NULL,'Scraper',NULL,$at,$at);
                """;
            cmd.Parameters.AddWithValue("$at", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);
        IReadOnlyList<ActorDuplicateGroupDto> groups = await catalog.ReadDuplicateGroupsAsync();

        // 1. かんなさん (with real BirthDate+Alias) pairs with 美咲かんな, suggesting 美咲かんな
        ActorDuplicateGroupDto? kanna = groups.FirstOrDefault(g => g.Actors.Any(a => a.Id == 1) && g.Actors.Any(a => a.Id == 2));
        Assert.NotNull(kanna);
        Assert.Equal("美咲かんな", kanna!.SuggestedTargetName);

        // 2. 5-char truncations detected as low-confidence ("历史5字截断待确认"), suggesting full clean name
        ActorDuplicateGroupDto? takahashi = groups.FirstOrDefault(g => g.Actors.Any(a => a.Id == 3) && g.Actors.Any(a => a.Id == 4));
        Assert.NotNull(takahashi);
        Assert.False(takahashi!.HighConfidence);
        Assert.Equal("高橋しょう子", takahashi.SuggestedTargetName);

        ActorDuplicateGroupDto? kathy = groups.FirstOrDefault(g => g.Actors.Any(a => a.Id == 5) && g.Actors.Any(a => a.Id == 6));
        Assert.NotNull(kathy);
        Assert.False(kathy!.HighConfidence);
        Assert.Equal("キャシー・デルシア", kathy.SuggestedTargetName);

        ActorDuplicateGroupDto? meguri = groups.FirstOrDefault(g => g.Actors.Any(a => a.Id == 7) && g.Actors.Any(a => a.Id == 8));
        Assert.NotNull(meguri);
        Assert.False(meguri!.HighConfidence);
        Assert.Equal("めぐり", meguri.SuggestedTargetName);

        // 3. Parenthetical compound name 美谷朱音（美谷朱里） matches standalone 美谷朱里
        ActorDuplicateGroupDto? mitani = groups.FirstOrDefault(g => g.Actors.Any(a => a.Id == 9) && g.Actors.Any(a => a.Id == 10));
        Assert.NotNull(mitani);

        // 4. Generic 2-letter aliases JK/JD do NOT group みう and みく
        Assert.DoesNotContain(groups, g => g.Actors.Any(a => a.Id == 11) && g.Actors.Any(a => a.Id == 12));
    }

    [Fact]
    public async Task CustomActorFolderLinkingValidatesLibraryBoundaryAndLinksSubfolderMovies()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,IsFolder,IsEnabled,CreatedAt,UpdatedAt) VALUES
                  (1,'非常规影片','Local',1,1,$at,$at);
                INSERT INTO LibraryFolders(Id,LibraryId,FolderPath,NormalizedPath,IncludeSubfolders,IsEnabled,ScanMode,CreatedAt,UpdatedAt) VALUES
                  (1,1,'/media/custom','/media/custom',1,1,'Full',$at,$at);
                INSERT INTO Movies(Id,Title,Code,CreatedAt,UpdatedAt) VALUES
                  (1,'Clip A','',$at,$at),
                  (2,'Clip B Sub','',$at,$at),
                  (3,'Other Creator','',$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,CreatedAt,UpdatedAt) VALUES
                  (1,1,1,'/media/custom/CreatorA/a.mp4','/media/custom/creatora/a.mp4','a.mp4',100,$at,$at),
                  (2,2,1,'/media/custom/CreatorA/sub/b.mp4','/media/custom/creatora/sub/b.mp4','b.mp4',100,$at,$at),
                  (3,3,1,'/media/custom/CreatorAB/c.mp4','/media/custom/creatorab/c.mp4','c.mp4',100,$at,$at);
                """;
            cmd.Parameters.AddWithValue("$at", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);
        IReadOnlyList<LibraryFolderOptionDto> folders = await catalog.ListLibraryFoldersAsync("CreatorA");
        Assert.True(folders.Count >= 2);
        Assert.Contains(folders, f => f.FolderPath == "/media/custom/CreatorA" && f.DisplayPath.Contains("非常规影片"));

        // Reject path outside configured library and path traversal
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.CreateCustomActorAsync(
            new CustomActorCreateCommand("非法路径演员", FolderPaths: ["/etc/passwd"])));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.CreateCustomActorAsync(
            new CustomActorCreateCommand("跳转路径演员", FolderPaths: ["/media/custom/../outside"])));

        // Valid folder links CreatorA + CreatorA/sub (2 movies), NOT CreatorAB (boundary check!)
        var created = await catalog.CreateCustomActorAsync(
            new CustomActorCreateCommand("博主A", FolderPaths: ["/media/custom/CreatorA"]));
        Assert.Equal(2, created.LinkedMovies);

        // Idempotent re-link on existing actor links 0 new movies
        ActorLinkFoldersResultDto relink = await catalog.LinkActorToFoldersAsync(created.Id, ["/media/custom/CreatorA"]);
        Assert.Equal(0, relink.LinkedCount);
    }

    [Fact]
    public void DirectWebAccessServiceIsFailClosedPersistsAndMirrorsFlagFile()
    {
        string flagPath = Path.Combine(root, "run", "direct-web-enabled");

        var unavailable = new DirectWebAccessService(ConfigDatabase, portOverride: 0, flagPathOverride: flagPath);
        Assert.False(unavailable.Available);
        Assert.False(unavailable.Status().Enabled);
        Assert.Throws<InvalidOperationException>(() => unavailable.SetEnabled(true));

        var svc = new DirectWebAccessService(ConfigDatabase, portOverride: 47832, flagPathOverride: flagPath);
        Assert.True(svc.Available);
        Assert.False(svc.Status().Enabled);
        Assert.False(File.Exists(flagPath));

        DirectWebAccessStatusDto on = svc.SetEnabled(true);
        Assert.True(on.Enabled);
        Assert.Equal(47832, on.Port);
        Assert.True(File.Exists(flagPath));

        // Restart restores enabled state and recreates flag file if missing
        File.Delete(flagPath);
        var restarted = new DirectWebAccessService(ConfigDatabase, portOverride: 47832, flagPathOverride: flagPath);
        Assert.True(restarted.Status().Enabled);
        Assert.True(File.Exists(flagPath));

        DirectWebAccessStatusDto off = restarted.SetEnabled(false);
        Assert.False(off.Enabled);
        Assert.False(File.Exists(flagPath));
    }
}
