using System.Net;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class ImageDownloadIntegrityTests : IAsyncLifetime
{
    private static readonly byte[] OnePixelGif = [
        0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00,
        0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0x21, 0xF9, 0x04, 0x01, 0x00, 0x00, 0x00, 0x00,
        0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x02, 0x02, 0x44, 0x01, 0x00, 0x3B,
    ];

    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-image-integrity-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "test.db");
    private string ImageRoot => Path.Combine(root, "images");
    private string MediaRoot => Path.Combine(root, "MediaStorage");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in new[] { "0001_InitialSchema.sql", "0003_UserStateAuditAndRatingMemory.sql", "0004_LibraryScanWorkflow.sql", "0005_MetadataSyncWorkflow.sql", "0006_ImageAssetWorkflow.sql", "0007_NfoWorkflow.sql", "0008_FileOrganizerWorkflow.sql", "0009_PlaybackSettings.sql", "0012_MediaStorageSettings.sql", "0013_DirectorMetadata.sql", "0015_LibraryTypesAndLocalMedia.sql", "0016_MovieCoverCropSettings.sql", "0017_GeneratedCoverFallback.sql" }) {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }
        await ExecuteAsync(connection, "UPDATE AppSettings SET ValueJson=$root WHERE Key='mediaStorage.rootPath'",
            ("$root", System.Text.Json.JsonSerializer.Serialize(MediaRoot)));
    }

    [Fact]
    public async Task ValidateAsync_VerifyDecode_RejectsTruncatedJpegAndPng_AcceptsValidJpegPngWebpGif()
    {
        string directory = Path.Combine(root, "validator");
        Directory.CreateDirectory(directory);
        byte[] jpeg = CreateImageBytes(SKEncodedImageFormat.Jpeg, 400, 300);
        byte[] png = CreateImageBytes(SKEncodedImageFormat.Png, 300, 400);
        byte[] webp = CreateImageBytes(SKEncodedImageFormat.Webp, 240, 320);

        string jpegPath = Path.Combine(directory, "valid.jpg");
        string pngPath = Path.Combine(directory, "valid.png");
        string webpPath = Path.Combine(directory, "valid.webp");
        string gifPath = Path.Combine(directory, "valid.gif");
        await File.WriteAllBytesAsync(jpegPath, jpeg);
        await File.WriteAllBytesAsync(pngPath, png);
        await File.WriteAllBytesAsync(webpPath, webp);
        await File.WriteAllBytesAsync(gifPath, OnePixelGif);

        Assert.True((await ImageFileValidator.ValidateAsync(jpegPath, "image/jpeg", CancellationToken.None, verifyDecode: true)).Valid);
        Assert.True((await ImageFileValidator.ValidateAsync(pngPath, "image/png", CancellationToken.None, verifyDecode: true)).Valid);
        Assert.True((await ImageFileValidator.ValidateAsync(webpPath, "image/webp", CancellationToken.None, verifyDecode: true)).Valid);
        Assert.True((await ImageFileValidator.ValidateAsync(gifPath, "image/gif", CancellationToken.None, verifyDecode: true)).Valid);

        // Keep enough header bytes for SKCodec.Create to identify dimensions while
        // cutting the pixel payload, so only a real pixel decode can detect this.
        byte[] truncatedJpeg = Truncate(jpeg, 0.45);
        byte[] truncatedPng = Truncate(png, 0.45);
        Assert.True(truncatedJpeg.Length < jpeg.Length);
        Assert.True(truncatedPng.Length < png.Length);

        string truncatedJpegPath = Path.Combine(directory, "truncated.jpg");
        string truncatedPngPath = Path.Combine(directory, "truncated.png");
        await File.WriteAllBytesAsync(truncatedJpegPath, truncatedJpeg);
        await File.WriteAllBytesAsync(truncatedPngPath, truncatedPng);

        ImageValidationResult jpegResult = await ImageFileValidator.ValidateAsync(truncatedJpegPath, "image/jpeg", CancellationToken.None, verifyDecode: true);
        Assert.False(jpegResult.Valid);
        Assert.Equal("Corrupt", jpegResult.Status);

        ImageValidationResult pngResult = await ImageFileValidator.ValidateAsync(truncatedPngPath, "image/png", CancellationToken.None, verifyDecode: true);
        Assert.False(pngResult.Valid);
        Assert.Equal("Corrupt", pngResult.Status);

        string htmlPath = Path.Combine(directory, "error.jpg");
        await File.WriteAllTextAsync(htmlPath, "<html><body>403 Forbidden</body></html>");
        ImageValidationResult htmlResult = await ImageFileValidator.ValidateAsync(htmlPath, "image/jpeg", CancellationToken.None, verifyDecode: true);
        Assert.False(htmlResult.Valid);
        Assert.Equal("Corrupt", htmlResult.Status);
    }

    [Fact]
    public async Task ValidateAsync_MemoDoesNotReuseHeaderOnlyResultWhenVerifyDecodeRequested()
    {
        string directory = Path.Combine(root, "memo");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "truncated.jpg");
        await File.WriteAllBytesAsync(path, Truncate(CreateImageBytes(SKEncodedImageFormat.Jpeg, 400, 300), 0.45));
        var memo = new ImageValidationMemo();

        ImageValidationResult headerOnly = await ImageFileValidator.ValidateAsync(path, "image/jpeg", CancellationToken.None, memo);
        Assert.True(headerOnly.Valid);

        ImageValidationResult decoded = await ImageFileValidator.ValidateAsync(path, "image/jpeg", CancellationToken.None, memo, verifyDecode: true);
        Assert.False(decoded.Valid);
        Assert.Equal("Corrupt", decoded.Status);
    }

    [Fact]
    public async Task DownloadBatchAsync_RejectsTruncatedContentLengthAndSelfHealsUnlockedCorruptExistingFile()
    {
        var resolver = new MediaStoragePathResolver(Database, root);
        MediaStorageSettingsDto settings = await resolver.GetSettingsAsync(CancellationToken.None);
        byte[] validJpeg = CreateImageBytes(SKEncodedImageFormat.Jpeg, 240, 320);

        // (a) The server advertises more bytes than it actually sends.
        await using (SqliteConnection connection = await OpenAsync())
            await InsertMovieAsync(connection, 301, "INTEG3A");
        var mismatchService = new ImageDownloadService(new FakeHttpClientFactory(_ => {
            var content = new ByteArrayContent(validJpeg) { Headers = { ContentType = new("image/jpeg") } };
            content.Headers.ContentLength = validJpeg.Length + 4096;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        ImageDownloadBatchResult mismatch = await mismatchService.DownloadBatchAsync(resolver,
            new MediaStorageMovie(301, "INTEG3A", "Integrity A"), [new MetadataImage("Poster", "https://img.example/mismatch.jpg", "Test")],
            10, false, CancellationToken.None);
        Assert.Empty(mismatch.Images);
        Assert.Single(mismatch.Failures);
        Assert.IsType<InvalidDataException>(mismatch.Failures[0].Error);
        string mismatchTarget = resolver.ResolveForMovie(settings, new MediaStorageMovie(301, "INTEG3A", "Integrity A"), "Poster", ".jpg").FullPath;
        Assert.False(File.Exists(mismatchTarget));

        // (b) An unlocked corrupt file must be replaced in place by a fresh download.
        await using (SqliteConnection connection = await OpenAsync())
            await InsertMovieAsync(connection, 302, "INTEG3B");
        string healTarget = resolver.ResolveForMovie(settings, new MediaStorageMovie(302, "INTEG3B", "Integrity B"), "Poster", ".jpg").FullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(healTarget)!);
        await File.WriteAllBytesAsync(healTarget, Truncate(validJpeg, 0.45));
        Assert.False((await ImageFileValidator.ValidateAsync(healTarget, null, CancellationToken.None, verifyDecode: true)).Valid);

        var healService = new ImageDownloadService(new FakeHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new ByteArrayContent(validJpeg) { Headers = { ContentType = new("image/jpeg") } },
        }));
        ImageDownloadBatchResult healed = await healService.DownloadBatchAsync(resolver,
            new MediaStorageMovie(302, "INTEG3B", "Integrity B"), [new MetadataImage("Poster", "https://img.example/heal.jpg", "Test")],
            10, false, CancellationToken.None);
        Assert.Single(healed.Images);
        Assert.True(healed.Images[0].Created);
        Assert.Equal(healTarget, healed.Images[0].Path);
        ImageValidationResult healedValidation = await ImageFileValidator.ValidateAsync(healTarget, null, CancellationToken.None, verifyDecode: true);
        Assert.True(healedValidation.Valid);

        // (c) Locked and User-owned images stay protected and are never requested.
        foreach ((long movieId, string code, bool userOwned) in new[] { (303L, "INTEG3C", false), (304L, "INTEG3D", true) }) {
            await using (SqliteConnection connection = await OpenAsync()) {
                await InsertMovieAsync(connection, movieId, code);
                string protectedPath = resolver.ResolveForMovie(settings, new MediaStorageMovie(movieId, code, code), "Poster", ".jpg").FullPath;
                Directory.CreateDirectory(Path.GetDirectoryName(protectedPath)!);
                byte[] protectedBytes = CreateImageBytes(SKEncodedImageFormat.Jpeg, 120, 160);
                await File.WriteAllBytesAsync(protectedPath, protectedBytes);
                string at = DateTimeOffset.UtcNow.ToString("O");
                await ExecuteAsync(connection, """
                    INSERT INTO Images(MovieId,ActorId,ImageType,FilePath,Width,Height,FileSize,IsPrimary,SourceProvider,
                        Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,ValidatedAt,CreatedAt,UpdatedAt)
                    VALUES($movie,NULL,'Poster',$path,120,160,$size,1,'Test',$owner,$locked,0,'image/jpeg','Valid',$at,$at,$at)
                    """, ("$movie", movieId), ("$path", protectedPath), ("$size", protectedBytes.Length),
                    ("$owner", userOwned ? "User" : "Provider"), ("$locked", userOwned ? 0 : 1), ("$at", at));
            }
            string target = resolver.ResolveForMovie(settings, new MediaStorageMovie(movieId, code, code), "Poster", ".jpg").FullPath;
            byte[] before = await File.ReadAllBytesAsync(target);
            int networkHits = 0;
            var protectedService = new ImageDownloadService(new FakeHttpClientFactory(_ => {
                Interlocked.Increment(ref networkHits);
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new ByteArrayContent(validJpeg) { Headers = { ContentType = new("image/jpeg") } },
                };
            }));
            ImageDownloadBatchResult protectedResult = await protectedService.DownloadBatchAsync(resolver,
                new MediaStorageMovie(movieId, code, code), [new MetadataImage("Poster", "https://img.example/protected.jpg", "Test")],
                10, false, CancellationToken.None);
            Assert.Empty(protectedResult.Images);
            Assert.Empty(protectedResult.Failures);
            Assert.Equal(0, networkHits);
            Assert.Equal(before, await File.ReadAllBytesAsync(target));
        }
    }

    [Fact]
    public async Task ReadMovieAssetsAsync_HidesBrokenDuplicateRowWhenValidCurrentExists_AndReportsMissingStatus()
    {
        string validPath = Path.Combine(MediaRoot, "ASSET20", "poster.jpg");
        string missingPath = Path.Combine(MediaRoot, "ASSET10", "poster.jpg");
        string onlyMissingPath = Path.Combine(MediaRoot, "ASSET30", "poster.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(validPath)!);
        await File.WriteAllBytesAsync(validPath, CreateImageBytes(SKEncodedImageFormat.Jpeg, 64, 96));

        await using (SqliteConnection connection = await OpenAsync()) {
            await InsertMovieAsync(connection, 410, "ASSET410");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await ExecuteAsync(connection, """
                INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus)
                VALUES(10,410,'Poster',$path,1,'MetaTube',$at,$at,'Provider',0,0,'Valid')
                """, ("$path", missingPath), ("$at", at));
            await ExecuteAsync(connection, """
                INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus)
                VALUES(20,410,'Poster',$path,1,'MetaTube',$at,$at,'Provider',0,0,'Valid')
                """, ("$path", validPath), ("$at", at));

            await InsertMovieAsync(connection, 411, "ASSET411");
            await ExecuteAsync(connection, """
                INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus)
                VALUES(30,411,'Poster',$path,1,'MetaTube',$at,$at,'Provider',0,0,'Valid')
                """, ("$path", onlyMissingPath), ("$at", at));
        }

        await using var service = new ImageAssetService(Database, MediaRoot);
        ImageAssetDto[] duplicateAssets = (await service.ReadMovieAssetsAsync(410, "http://localhost")).ToArray();
        Assert.Single(duplicateAssets);
        Assert.Equal(20, duplicateAssets[0].Id);
        Assert.Equal("Valid", duplicateAssets[0].ValidationStatus);

        ImageAssetDto[] missingAssets = (await service.ReadMovieAssetsAsync(411, "http://localhost")).ToArray();
        Assert.Single(missingAssets);
        Assert.Equal(30, missingAssets[0].Id);
        Assert.Equal("Missing", missingAssets[0].ValidationStatus);
    }

    [Fact]
    public async Task MetadataWriteService_RefreshesExistingRowWhenRepairedAtSamePath()
    {
        string path = Path.Combine(MediaRoot, "REPAIR500", "poster.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] repaired = CreateImageBytes(SKEncodedImageFormat.Jpeg, 320, 480);
        await File.WriteAllBytesAsync(path, repaired);
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection connection = await OpenAsync()) {
            await InsertMovieAsync(connection, 500, "REPAIR500");
            await ExecuteAsync(connection,
                "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,500)",
                ("$at", at));
            await ExecuteAsync(connection, """
                INSERT INTO Images(Id,MovieId,ActorId,ImageType,FilePath,FileSize,FileHash,IsPrimary,SourceProvider,
                    Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,CreatedAt,UpdatedAt)
                VALUES(50,500,NULL,'Poster',$path,100,'old',1,'OldProvider','Provider',0,0,'image/jpeg','Corrupt',$at,$at)
                """, ("$path", path), ("$at", at));
        }

        var movie = new SyncMovie(500, "REPAIR500", "Repair", null, null, 0, null, null);
        var metadata = new ProviderMetadata("MetaTube", "repair500", "REPAIR500", "Repair", null, null, null, null, null,
            null, null, null, [], [], []);
        var files = new PreparedFiles([
            new SavedImage("Poster", path, "https://img.example/repaired.jpg", repaired.Length, Created: true,
                Width: 320, Height: 480, ContentType: "image/jpeg", FileHash: "newhash", Ownership: "Provider",
                IsDerived: false, SourceProvider: "MetaTube"),
        ], null, [path]);
        await new MetadataWriteService(Database).ApplyAsync(1, movie, metadata, files, false, CancellationToken.None);

        await using SqliteConnection verify = await OpenAsync();
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=500 AND ImageType='Poster'"));
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM Images WHERE Id=50"));
        Assert.Equal("Valid", await TextAsync(verify, "SELECT ValidationStatus FROM Images WHERE Id=50"));
        Assert.Equal("newhash", await TextAsync(verify, "SELECT FileHash FROM Images WHERE Id=50"));
        Assert.Equal((long)repaired.Length, await ScalarAsync(verify, "SELECT FileSize FROM Images WHERE Id=50"));
        Assert.Equal("https://img.example/repaired.jpg", await TextAsync(verify, "SELECT SourceUrl FROM Images WHERE Id=50"));
        Assert.Equal("MetaTube", await TextAsync(verify, "SELECT SourceProvider FROM Images WHERE Id=50"));
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT IsPrimary FROM Images WHERE Id=50"));
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(root, true); } catch { }
        return Task.CompletedTask;
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        return connection;
    }

    private static Task InsertMovieAsync(SqliteConnection connection, long id, string code)
    {
        string at = DateTimeOffset.UtcNow.ToString("O");
        return ExecuteAsync(connection,
            "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES($id,$code,$title,0,0,'pending','Test',$at,$at)",
            ("$id", id), ("$code", code), ("$title", code), ("$at", at));
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<string?> TextAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static byte[] CreateImageBytes(SKEncodedImageFormat format, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        // Noise keeps compressed files large enough that 45% truncation keeps the
        // header but loses a meaningful part of the pixel payload.
        var random = new Random(8128 + width * 31 + height);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                bitmap.SetPixel(x, y, new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData? data = image.Encode(format, 92);
        Assert.NotNull(data);
        return data!.ToArray();
    }

    private static byte[] Truncate(byte[] data, double ratio)
    {
        int length = Math.Max(32, (int)(data.Length * ratio));
        return data[..Math.Min(length, data.Length)];
    }

    private sealed class FakeHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(response), disposeHandler: true);

        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(response(request));
        }
    }
}
