using System.Text;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class StorageLayoutMergeConflictTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-merge-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");
    private string MediaStorageRoot => Path.Combine(root, "MediaStorage");

    public StorageLayoutMergeConflictTests()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(MediaStorageRoot);
        DatabaseUpgradeRunner.InitializeFreshAsync(root).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    private MediaStoragePathResolver Resolver() => new(Database, root, MediaStorageRoot);

    private async Task<long> CreateLibraryAsync(string name, string folder)
    {
        var settings = new SettingsSaveCoordinator(Database, root, Path.Combine(root, "legacy-absent.db"),
            new MetadataProviderSettingsService(Database), new NfoService(Database, Resolver()),
            new PlaybackSettingsService(Database, Path.Combine(root, "legacy-absent.db")), MediaStorageRoot);
        UnifiedSettingsDto current = await settings.ReadAsync();
        await settings.SaveAsync(current with { MediaStorage = current.MediaStorage with {
            RootPath = MediaStorageRoot, LayoutMode = "per_movie_folder", LayoutChoiceConfirmed = true,
        } }, createMissingMediaStorageRoot: true);
        var libraries = new LibraryWorkflowService(Database, new MovieNumberExtractor(FindMovieNumberRules()));
        LibraryMutationResult library = await libraries.CreateLibraryAsync(new(name, null, true, [new(folder)],
            "Standard", "LocalStorage", "per_movie_folder"));
        return library.Id;
    }

    private static string FindMovieNumberRules()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            string file = Path.Combine(current.FullName, "backend", "LocalMediaManager.Bridge", "movie-number-rules.json");
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException("movie-number-rules.json");
    }

    private async Task<(long MovieId, long LibraryId, string LibraryRoot)> SeedMovieAsync(string code, string libraryName)
    {
        string libraryRoot = Path.Combine(root, libraryName);
        Directory.CreateDirectory(libraryRoot);
        long libraryId = await CreateLibraryAsync(libraryName, libraryRoot);
        string video = Path.Combine(libraryRoot, code + ".mp4");
        await File.WriteAllBytesAsync(video, [1, 2, 3, 4]);
        long movieId;
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        await using (var movie = connection.CreateCommand())
        {
            movie.CommandText = """
                INSERT INTO Movies(Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
                VALUES($code,$code,1,'done',$at,$at,$at); SELECT last_insert_rowid();
                """;
            movie.Parameters.AddWithValue("$code", code);
            movie.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            movieId = Convert.ToInt64(await movie.ExecuteScalarAsync());
        }
        await using (var file = connection.CreateCommand())
        {
            file.CommandText = """
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES($movie,$lib,$path,lower($path),$name,'.mp4',4,'Video','Standard',1,'Present',$at,$at);
                """;
            file.Parameters.AddWithValue("$movie", movieId);
            file.Parameters.AddWithValue("$lib", libraryId);
            file.Parameters.AddWithValue("$path", video);
            file.Parameters.AddWithValue("$name", Path.GetFileName(video));
            file.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await file.ExecuteNonQueryAsync();
        }
        return (movieId, libraryId, libraryRoot);
    }

    private static async Task AddImageAsync(string database, long movieId, string type, string path)
    {
        await using var connection = new SqliteConnection($"Data Source={database}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,IsLocked,Ownership,CreatedAt,UpdatedAt) VALUES($m,$t,$p,1,0,'Provider',$at,$at)";
        command.Parameters.AddWithValue("$m", movieId);
        command.Parameters.AddWithValue("$t", type);
        command.Parameters.AddWithValue("$p", path);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AddNfoAsync(string database, long movieId, string path)
    {
        await using var connection = new SqliteConnection($"Data Source={database}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Movies SET NfoPath=$p WHERE Id=$m; INSERT INTO NfoDocuments(MovieId,FilePath,Ownership,IsLocked,CreatedAt,UpdatedAt) VALUES($m,$p,'Provider',0,$at,$at)";
        command.Parameters.AddWithValue("$m", movieId);
        command.Parameters.AddWithValue("$p", path);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(StorageLayoutMigrationService migration, long libraryId)
    {
        StorageLayoutMigrationPreviewDto preview = await migration.PreviewAsync(new(libraryId, "per_movie_folder", true));
        StorageLayoutMigrationLaunchResult launch = await migration.ExecuteConfirmedAsync(new(libraryId, "per_movie_folder", true, preview.ConfirmationToken));
        await migration.ExecuteTaskAsync(launch.TaskId, CancellationToken.None);
    }

    [Fact]
    public async Task PreviewImageCollisionKeepsNewestAndDoesNotBlockMovie()
    {
        (long movieId, long libraryId, string libraryRoot) = await SeedMovieAsync("IPX-656", "merge-image");
        string source = Path.Combine(MediaStorageRoot, "IPX-656", "extrafanart", "IPX-656-preview-01.jpg");
        string target = Path.Combine(libraryRoot, "IPX-656", "extrafanart", "IPX-656-preview-01.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        byte[] expected = CreatePng(8, 8, SKColors.Red);
        await File.WriteAllBytesAsync(source, expected);
        await File.WriteAllBytesAsync(target, CreatePng(8, 8, SKColors.Blue));
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-2));
        await AddImageAsync(Database, movieId, "Preview", source);

        var migration = new StorageLayoutMigrationService(Database, Resolver(), new TaskLogService(Database));
        StorageLayoutMigrationPreviewDto preview = await migration.PreviewAsync(new(libraryId, "per_movie_folder", true));
        Assert.Equal(0, preview.ConflictMovies);
        Assert.True(preview.AutoMergedAssets >= 1);
        await ExecuteAsync(migration, libraryId);

        Assert.Equal(expected, await File.ReadAllBytesAsync(target));
        Assert.True(File.Exists(target));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public async Task PreviewNfoCollisionKeepsValidTargetAndRefreshesDatabase()
    {
        (long movieId, long libraryId, string libraryRoot) = await SeedMovieAsync("IPX-657", "merge-nfo");
        string source = Path.Combine(MediaStorageRoot, "IPX-657", "IPX-657.nfo");
        string target = Path.Combine(libraryRoot, "IPX-657", "IPX-657.nfo");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(source, "<movie><title>OLD</title>");
        await File.WriteAllTextAsync(target, "<movie><title>NEW</title><plot>valid</plot></movie>");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
        await AddNfoAsync(Database, movieId, source);

        var migration = new StorageLayoutMigrationService(Database, Resolver(), new TaskLogService(Database));
        StorageLayoutMigrationPreviewDto preview = await migration.PreviewAsync(new(libraryId, "per_movie_folder", true));
        Assert.Equal(0, preview.ConflictMovies);
        await ExecuteAsync(migration, libraryId);

        Assert.True(File.Exists(target));
        Assert.Contains("NEW", await File.ReadAllTextAsync(target));
        Assert.False(File.Exists(source));
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT NfoPath FROM Movies WHERE Id=$id";
        command.Parameters.AddWithValue("$id", movieId);
        Assert.Equal(target, await command.ExecuteScalarAsync() as string);
    }

    [Fact]
    public async Task DuplicateNfoDocumentsCollapseToSingleTargetRow()
    {
        (long movieId, long libraryId, string libraryRoot) = await SeedMovieAsync("IPX-670", "merge-nfo-rows");
        string source = Path.Combine(MediaStorageRoot, "IPX-670", "IPX-670.nfo");
        string target = Path.Combine(libraryRoot, "IPX-670", "IPX-670.nfo");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(source, "<movie><title>SOURCE</title></movie>");
        await File.WriteAllTextAsync(target, "<movie><title>TARGET</title><plot>valid</plot></movie>");
        await AddNfoAsync(Database, movieId, source);
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO NfoDocuments(MovieId,FilePath,Ownership,IsLocked,CreatedAt,UpdatedAt) VALUES($m,$p,'Local',0,$at,$at)";
            insert.Parameters.AddWithValue("$m", movieId);
            insert.Parameters.AddWithValue("$p", target);
            insert.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await insert.ExecuteNonQueryAsync();
        }
        var migration = new StorageLayoutMigrationService(Database, Resolver(), new TaskLogService(Database));
        StorageLayoutMigrationPreviewDto preview = await migration.PreviewAsync(new(libraryId, "per_movie_folder", true));
        Assert.Equal(0, preview.ConflictMovies);
        await ExecuteAsync(migration, libraryId);
        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using var count = verify.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM NfoDocuments WHERE MovieId=$m AND FilePath=$p COLLATE NOCASE";
        count.Parameters.AddWithValue("$m", movieId);
        count.Parameters.AddWithValue("$p", target);
        Assert.Equal(1L, Convert.ToInt64(await count.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task PreviewSubtitleCollisionKeepsBothWithNumberedSuffix()
    {
        (long movieId, long libraryId, string libraryRoot) = await SeedMovieAsync("IPX-658", "merge-subtitle");
        string source = Path.Combine(MediaStorageRoot, "IPX-658", "subtitles", "IPX-658.srt");
        string target = Path.Combine(libraryRoot, "IPX-658", "IPX-658.srt");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(source, "1\n00:00:01,000 --> 00:00:02,000\nA\n");
        await File.WriteAllTextAsync(target, "1\n00:00:01,000 --> 00:00:02,000\nB\n");

        var migration = new StorageLayoutMigrationService(Database, Resolver(), new TaskLogService(Database));
        StorageLayoutMigrationPreviewDto preview = await migration.PreviewAsync(new(libraryId, "per_movie_folder", true));
        Assert.Equal(0, preview.ConflictMovies);
        await ExecuteAsync(migration, libraryId);

        Assert.True(File.Exists(target));
        Assert.Contains("\nB\n", await File.ReadAllTextAsync(target));
        Assert.True(File.Exists(Path.Combine(libraryRoot, "IPX-658", "IPX-658.1.srt")));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public async Task LongUtf8NfoNameMigratesWithShortTempAndSafeTargetName()
    {
        string code = new string('あ', 80);
        (long movieId, long libraryId, string libraryRoot) = await SeedMovieAsync(code, "merge-long-nfo");
        string source = Path.Combine(MediaStorageRoot, code, code + ".nfo");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllTextAsync(source, "<movie><title>LONG</title></movie>");
        await AddNfoAsync(Database, movieId, source);
        string expectedName = FileMutationPaths.SafeFileName(code + ".nfo");
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(expectedName) <= FileMutationPaths.SafeNameBytes);
        var migration = new StorageLayoutMigrationService(Database, Resolver(), new TaskLogService(Database));
        StorageLayoutMigrationPreviewDto preview = await migration.PreviewAsync(new(libraryId, "per_movie_folder", true));
        Assert.Equal(0, preview.ConflictMovies);
        await ExecuteAsync(migration, libraryId);
        string target = Path.Combine(libraryRoot, code, expectedName);
        Assert.True(File.Exists(target), target);
        Assert.False(File.Exists(source));
        Assert.DoesNotContain("�", target, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DifferentTargetVideoStillBlocksOnlyThatMovie()
    {
        (long movieId, long libraryId, string libraryRoot) = await SeedMovieAsync("IPX-659", "merge-video");
        string targetDir = Path.Combine(libraryRoot, "IPX-659");
        Directory.CreateDirectory(targetDir);
        string targetVideo = Path.Combine(targetDir, "IPX-659.mp4");
        await File.WriteAllBytesAsync(targetVideo, [9, 9, 9, 9]);

        var migration = new StorageLayoutMigrationService(Database, Resolver(), new TaskLogService(Database));
        StorageLayoutMigrationPreviewDto preview = await migration.PreviewAsync(new(libraryId, "per_movie_folder", true));
        Assert.Equal(1, preview.ConflictMovies);
        StorageLayoutMigrationItemPreviewDto item = Assert.Single(preview.Items);
        Assert.True(item.HasConflict);
        Assert.Contains("视频", item.Conflict);
        StorageLayoutMigrationLaunchResult skipped = await migration.ExecuteConfirmedAsync(
            new(libraryId, "per_movie_folder", true, preview.ConfirmationToken, SkipConflicts: true));
        Assert.Equal(0, skipped.TotalMovies);
        Assert.True(File.Exists(targetVideo));
        Assert.True(File.Exists(Path.Combine(libraryRoot, "IPX-659.mp4")));
    }

    private static byte[] CreatePng(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(color);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
