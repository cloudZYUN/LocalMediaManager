using System.Text.Json;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Release356MergedActorSyncTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-r356-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");
    private string InstallRoot => Path.Combine(root, "InstallRoot");
    private string Video => Path.Combine(root, "media", "SNOS-488.mp4");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.GetDirectoryName(Video)!);
        Directory.CreateDirectory(InstallRoot);
        await File.WriteAllBytesAsync(Video, [0, 1, 2, 3]);
        await DatabaseUpgradeRunner.InitializeFreshAsync(root);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task MergedActorReSyncDoesNotRecreateDuplicateOrReportActorsAdded()
    {
        string at = Now();
        await using (SqliteConnection conn = await OpenAsync()) {
            await InsertMovieAsync(conn, 1, "SNOS-488", "SNOS-488", at);
            await InsertActorAsync(conn, 100, "松永さな", "今永さな", at);
            await LinkActorAsync(conn, 1, 100, 0);
            await InsertTaskAsync(conn, 1, at);
        }

        string applied = await ApplyAsync(1, 1, ["今永さな"], overwrite: false, "SNOS-488");

        using JsonDocument document = JsonDocument.Parse(applied);
        int actorsWritten = document.RootElement.GetProperty("ActorsWritten").GetInt32();
        string[] addedFields = document.RootElement.GetProperty("AddedFields")
            .EnumerateArray().Select(value => value.GetString() ?? string.Empty).ToArray();

        Assert.Equal(0, actorsWritten);
        Assert.DoesNotContain("演员", addedFields);
        await using SqliteConnection verify = await OpenAsync();
        Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM Actors"));
        Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1"));
        Assert.Equal(100, await ScalarAsync(verify, "SELECT ActorId FROM MovieActors WHERE MovieId=1"));
    }

    [Fact]
    public async Task NewMovieScrapeReusesMergedAliasSpaceAndBracketAnnotatedActors()
    {
        string at = Now();
        await using (SqliteConnection conn = await OpenAsync()) {
            await InsertMovieAsync(conn, 1, "SNOS-488", "SNOS-488", at);
            await InsertActorAsync(conn, 100, "松永さな", "今永さな", at);
            await InsertActorAsync(conn, 101, "羽生アリサ", "羽生ありさ", at);
            await InsertActorAsync(conn, 102, "あやみ旬果", "あやみ 旬果", at);
            await InsertTaskAsync(conn, 1, at);
        }

        await ApplyAsync(1, 1, ["今永さな（旧名）", "羽生アリサ（羽生ありさ）", "あやみ 旬果"], overwrite: false, "SNOS-488");

        await using SqliteConnection verify = await OpenAsync();
        Assert.Equal(3, await ScalarAsync(verify, "SELECT COUNT(*) FROM Actors"));
        Assert.Equal(3, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1"));
        Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1 AND ActorId=100"));
        Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1 AND ActorId=101"));
        Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1 AND ActorId=102"));
    }

    [Fact]
    public async Task ShortNicknamesShortLatinAndPlaceholdersAreNotMisbound()
    {
        string at = Now();
        await using (SqliteConnection conn = await OpenAsync()) {
            await InsertMovieAsync(conn, 1, "SNOS-488", "SNOS-488", at);
            await InsertActorAsync(conn, 100, "倉木しおり", "しおり", at);
            await InsertActorAsync(conn, 101, "橘メアリー", "TINA", at);
            await InsertActorAsync(conn, 102, "某演员", "小雪", at);
            await InsertTaskAsync(conn, 1, at);
        }

        string applied = await ApplyAsync(1, 1, ["しおり", "TINA", "小雪", "素人"], overwrite: false, "SNOS-488");

        using JsonDocument document = JsonDocument.Parse(applied);
        // "素人" is blocked by amateur-persona sanitizer so only 3 non-misbound actors are created.
        Assert.Equal(3, document.RootElement.GetProperty("ActorsWritten").GetInt32());
        await using SqliteConnection verify = await OpenAsync();
        Assert.Equal(3, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1"));
        Assert.Equal(0, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1 AND ActorId IN (100,101,102)"));
        Assert.Equal(3, await ScalarAsync(verify, "SELECT COUNT(*) FROM Actors WHERE Id NOT IN (100,101,102)"));
    }

    [Fact]
    public async Task SharedAliasAcrossMultipleActorsRefusesToGuess()
    {
        string at = Now();
        await using (SqliteConnection conn = await OpenAsync()) {
            await InsertMovieAsync(conn, 1, "SNOS-488", "SNOS-488", at);
            await InsertActorAsync(conn, 100, "演员甲", "共同旧艺名", at);
            await InsertActorAsync(conn, 101, "演员乙", "共同旧艺名", at);
            await InsertTaskAsync(conn, 1, at);
        }

        string applied = await ApplyAsync(1, 1, ["共同旧艺名"], overwrite: false, "SNOS-488");

        using JsonDocument document = JsonDocument.Parse(applied);
        Assert.Equal(1, document.RootElement.GetProperty("ActorsWritten").GetInt32());
        await using SqliteConnection verify = await OpenAsync();
        Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1"));
        Assert.Equal(0, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1 AND ActorId IN (100,101)"));
        Assert.Equal("共同旧艺名", await TextAsync(verify, "SELECT a.Name FROM Actors a JOIN MovieActors ma ON ma.ActorId=a.Id WHERE ma.MovieId=1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameMovieShortAliasProtectionWorksForBothOverwriteModes(bool overwrite)
    {
        string at = Now();
        await using (SqliteConnection conn = await OpenAsync()) {
            await InsertMovieAsync(conn, 1, "SNOS-488", "SNOS-488", at);
            await InsertActorAsync(conn, 100, "橘メアリー", "TINA", at);
            await LinkActorAsync(conn, 1, 100, 0);
            await InsertTaskAsync(conn, 1, at);
        }

        string applied = await ApplyAsync(1, 1, ["TINA"], overwrite, "SNOS-488");

        using JsonDocument document = JsonDocument.Parse(applied);
        if (!overwrite) {
            Assert.Equal(0, document.RootElement.GetProperty("ActorsWritten").GetInt32());
            string[] addedFields = document.RootElement.GetProperty("AddedFields")
                .EnumerateArray().Select(value => value.GetString() ?? string.Empty).ToArray();
            Assert.DoesNotContain("演员", addedFields);
        }
        await using SqliteConnection verify = await OpenAsync();
        Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM Actors"));
        Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1"));
        Assert.Equal(100, await ScalarAsync(verify, "SELECT ActorId FROM MovieActors WHERE MovieId=1"));
        Assert.Equal(0, await ScalarAsync(verify, "SELECT COUNT(*) FROM Actors WHERE Name='TINA'"));
    }

    [Fact]
    public async Task BracketInnerContradictionAndSharedShortBracketPrefixRefuseToBind()
    {
        string at = Now();
        await using (SqliteConnection conn = await OpenAsync()) {
            await InsertMovieAsync(conn, 1, "SNOS-488", "SNOS-488", at);
            await InsertMovieAsync(conn, 2, "SONE-248", "SONE-248", at);
            await InsertActorAsync(conn, 100, "星野明", null, at);
            await InsertActorAsync(conn, 101, "星野光", null, at);
            await InsertActorAsync(conn, 102, "さくら（新人A）", null, at);
            await InsertActorAsync(conn, 103, "さくら（新人B）", null, at);
            await InsertTaskAsync(conn, 1, at);
            await InsertTaskAsync(conn, 2, at);
        }

        await ApplyAsync(1, 1, ["星野明（星野光）"], overwrite: false, "SNOS-488");
        await ApplyAsync(2, 2, ["さくら（新人C）"], overwrite: false, "SONE-248");

        await using SqliteConnection verify = await OpenAsync();
        Assert.Equal(0, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1 AND ActorId IN (100,101)"));
        Assert.Equal("星野明（星野光）",
            await TextAsync(verify, "SELECT a.Name FROM Actors a JOIN MovieActors ma ON ma.ActorId=a.Id WHERE ma.MovieId=1"));
        Assert.Equal(0, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=2 AND ActorId IN (102,103)"));
        Assert.Equal("さくら（新人C）",
            await TextAsync(verify, "SELECT a.Name FROM Actors a JOIN MovieActors ma ON ma.ActorId=a.Id WHERE ma.MovieId=2"));
    }

    [Fact]
    public async Task NfoImportEditorSaveAndIdentityMatcherUseStrictGuards()
    {
        string at = Now();
        string nfoPath = Path.ChangeExtension(Video, ".nfo");
        await File.WriteAllTextAsync(nfoPath, """
            <movie>
              <id>SNOS-488</id>
              <title>NFO Actor Reuse</title>
              <actor><name>今永さな</name></actor>
            </movie>
            """);

        await using (SqliteConnection conn = await OpenAsync()) {
            await InsertMovieAsync(conn, 1, "SNOS-488", "SNOS-488", at, nfoPath);
            await InsertMovieAsync(conn, 2, "SONE-248", "SONE-248", at);
            await InsertMediaAsync(conn, 1, Video, at);
            await InsertActorAsync(conn, 100, "松永さな", "今永さな", at);
            await InsertActorAsync(conn, 101, "倉木しおり", "しおり", at);
            await InsertActorAsync(conn, 102, "河北彩伽", "河北彩花", at);
            await InsertActorAsync(conn, 103, "羽生アリサ", "羽生ありさ", at);
            await LinkActorAsync(conn, 1, 100, 0);
        }

        var nfoService = new NfoService(Database, new MediaStoragePathResolver(Database, InstallRoot));
        NfoPreview preview = await nfoService.PreviewImportAsync(1);
        await nfoService.ImportAsync(1, preview.ConfirmationToken);

        await using (SqliteConnection verify = await OpenAsync()) {
            Assert.Equal(0, await ScalarAsync(verify, "SELECT COUNT(*) FROM Actors WHERE Name='今永さな'"));
            Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1 AND ActorId=100"));
        }

        var editor = new MovieMetadataEditorService(
            Database,
            nfoService,
            new MovieNumberExtractor(FindMovieNumberRules()));
        MovieMetadataEditorSaveResult saved = await editor.SaveAsync(2, new MovieMetadataEditorSaveCommand(
            Code: "SONE-248",
            Title: "Editor Title",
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
            Actors: ["しおり", "河北彩花"],
            Genres: [],
            Tags: [],
            LockedFields: [],
            WriteNfo: false,
            NfoPolicy: "none"));
        Assert.True(saved.Changed);

        await using (SqliteConnection verify = await OpenAsync()) {
            Assert.Equal(2, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=2"));
            Assert.Equal(0, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=2 AND ActorId=101"));
            Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=2 AND ActorId=102"));
            Assert.Equal(0, await ScalarAsync(verify, "SELECT COUNT(*) FROM Actors WHERE Name='河北彩花'"));
            Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM Actors WHERE Name='しおり'"));
            Assert.Equal(1, await ScalarAsync(verify, "SELECT COUNT(*) FROM Actors WHERE Name='倉木しおり'"));
        }

        Assert.True(ActorCatalogService.MatchesMovieActorIdentity("今永さな", "松永さな", "今永さな"));
        Assert.True(ActorCatalogService.MatchesMovieActorIdentity("松永 さな", "松永さな", null));
        Assert.True(ActorCatalogService.MatchesMovieActorIdentity("羽生アリサ（羽生ありさ）", "羽生アリサ", null));
        Assert.False(ActorCatalogService.MatchesMovieActorIdentity("さくら（新人B）", "さくら（新人A）", null));
        Assert.False(ActorCatalogService.MatchesMovieActorIdentity("素人", "松永さな", "今永さな"));
    }

    private async Task<string> ApplyAsync(long movieId, long taskId, IReadOnlyList<string> actors, bool overwrite, string code)
    {
        var metadata = new ProviderMetadata(
            "TestProvider", $"external-{movieId}", code, "Provider Title", "Provider Plot",
            null, null, null, null, null, null, null, [], actors, []);
        var movie = new SyncMovie(movieId, code, "SNOS-488", null, null, 0, movieId == 1 ? Video : null, null);
        return await new MetadataWriteService(Database).ApplyAsync(
            taskId, movie, metadata, new PreparedFiles([], null, []), overwrite, CancellationToken.None);
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        return connection;
    }

    private static async Task InsertMovieAsync(SqliteConnection conn, long id, string code, string title, string at, string? nfoPath = null)
    {
        await ExecuteAsync(conn, """
            INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,NfoPath)
            VALUES($id,$code,$title,0,0,'pending','Test',$at,$at,$nfo)
            """, ("$id", id), ("$code", code), ("$title", title), ("$at", at), ("$nfo", nfoPath));
    }

    private static async Task InsertMediaAsync(SqliteConnection conn, long movieId, string path, string at)
    {
        await ExecuteAsync(conn, """
            INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt)
            VALUES($movie,$path,$path,$name,'.mp4',4,'Video','Local',1,'Present',0,$at,$at)
            """, ("$movie", movieId), ("$path", path), ("$name", Path.GetFileName(path)), ("$at", at));
    }

    private static async Task InsertActorAsync(SqliteConnection conn, long id, string name, string? alias, string at)
    {
        await ExecuteAsync(conn, """
            INSERT INTO Actors(Id,Name,NormalizedName,Alias,LegacySource,Source,CreatedAt,UpdatedAt)
            VALUES($id,$name,$normalized,$alias,'Test','Scraper',$at,$at)
            """, ("$id", id), ("$name", name), ("$normalized", Normalize(name)), ("$alias", alias), ("$at", at));
    }

    private static async Task LinkActorAsync(SqliteConnection conn, long movieId, long actorId, int sortOrder)
    {
        await ExecuteAsync(conn,
            "INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES($movie,$actor,'',$sort)",
            ("$movie", movieId), ("$actor", actorId), ("$sort", sortOrder));
    }

    private static async Task InsertTaskAsync(SqliteConnection conn, long id, string at)
    {
        await ExecuteAsync(conn,
            "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt) VALUES($id,'Sync','WritingMetadata',80,1,0,$at)",
            ("$id", id), ("$at", at));
    }

    private static async Task ExecuteAsync(SqliteConnection conn, string sql, params (string Name, object? Value)[] args)
    {
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection conn, string sql, params (string Name, object? Value)[] args)
    {
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<string?> TextAsync(SqliteConnection conn, string sql)
    {
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync());
    }

    private static string Normalize(string value) =>
        string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    private static string FindMovieNumberRules()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent) {
            string file = Path.Combine(current.FullName, "backend", "LocalMediaManager.Bridge", "movie-number-rules.json");
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException("movie-number-rules.json");
    }
}
