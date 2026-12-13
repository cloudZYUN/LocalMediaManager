using System.Diagnostics;
using System.Net;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class ImageAssetWorkflowTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-image-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "test.db");
    private string ImageRoot => Path.Combine(root, "images");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in new[] { "0001_InitialSchema.sql", "0003_UserStateAuditAndRatingMemory.sql", "0004_LibraryScanWorkflow.sql", "0005_MetadataSyncWorkflow.sql", "0006_ImageAssetWorkflow.sql", "0007_NfoWorkflow.sql", "0008_FileOrganizerWorkflow.sql", "0009_PlaybackSettings.sql", "0012_MediaStorageSettings.sql", "0015_LibraryTypesAndLocalMedia.sql", "0016_MovieCoverCropSettings.sql", "0017_GeneratedCoverFallback.sql" }) {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }
        await Execute(connection, "UPDATE AppSettings SET ValueJson=$root WHERE Key='mediaStorage.rootPath'", ("$root", System.Text.Json.JsonSerializer.Serialize(Path.Combine(root, "MediaStorage"))));
    }

    [Fact]
    public async Task ValidatorRejectsHtmlEvenWhenServerClaimsJpeg()
    {
        string path = Path.Combine(root, "error.jpg");
        await File.WriteAllTextAsync(path, "<html><body>upstream error</body></html>");

        ImageValidationResult result = await ImageFileValidator.ValidateAsync(path, "image/jpeg");

        Assert.False(result.Valid);
        Assert.Equal("Corrupt", result.Status);
        Assert.Contains("HTML", result.Error);
    }

    [Fact]
    public async Task ValidationMemoReusesOnlyTheSameFileIdentity()
    {
        string path = Path.Combine(root, "memo.png");
        await File.WriteAllBytesAsync(path, CreatePng(32, 32, SKColors.Blue));
        var memo = new ImageValidationMemo();
        ImageValidationResult first = await ImageFileValidator.ValidateAsync(path, null, CancellationToken.None, memo);
        ImageValidationResult second = await ImageFileValidator.ValidateAsync(path, null, CancellationToken.None, memo);
        Assert.Equal(first.Sha256, second.Sha256);
        await using (FileStream append = new(path, FileMode.Append, FileAccess.Write, FileShare.Read)) await append.WriteAsync(new byte[] { 0 });
        ImageValidationResult changed = await ImageFileValidator.ValidateAsync(path, null, CancellationToken.None, memo);
        Assert.NotEqual(first.FileSize, changed.FileSize);
    }

    [Fact]
    public async Task CoverCropConcurrentRequestsShareOneResolveAndFaceDetection()
    {
        string source = Path.Combine(root, "crop-source.png");
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.Green));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 500, "CROP-500", "Crop");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(500,500,'Poster',$path,1,$at,$at,'Legacy',0,0,'Unknown')", ("$path", source), ("$at", at));
        }
        var faces = new CountingFaceDetection();
        var service = new CoverCropService(Database, faces);
        CoverCropDto[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.ResolveAsync(500)));
        Assert.Equal(8, results.Length);
        Assert.Equal(1, faces.Calls);
    }

    [Fact]
    public async Task CoverCropDetectionFailureReturnsFallbackWithoutFailingTheBatch()
    {
        string source = Path.Combine(root, "crop-fallback.png");
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.Green));
        await using (SqliteConnection connection = await Open()) {
            for (long id = 501; id <= 503; id++) {
                await InsertMovie(connection, id, $"CROP-{id}", "Crop");
                string at = DateTimeOffset.UtcNow.ToString("O");
                await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES($id,$id,'Poster',$path,1,$at,$at,'Legacy',0,0,'Unknown')", ("$id", id), ("$path", source), ("$at", at));
            }
        }

        var service = new CoverCropService(Database, new FailingFaceDetection());
        IReadOnlyDictionary<long, CoverCropDto> result = await service.ResolveManyAsync([501, 502, 503]);

        Assert.Equal(3, result.Count);
        Assert.All(result.Values, value => {
            Assert.Equal("AutoFace", value.Mode);
            Assert.Equal(.5, value.FocusX);
            Assert.Equal(.5, value.FocusY);
        });
    }

    [Fact]
    public async Task CoverCropCancellationStopsTheResolveInsteadOfTurningIntoFallback()
    {
        string source = Path.Combine(root, "crop-cancel.png");
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.Green));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 504, "CROP-504", "Crop");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(504,504,'Poster',$path,1,$at,$at,'Legacy',0,0,'Unknown')", ("$path", source), ("$at", at));
        }

        using var cancellation = new CancellationTokenSource();
        var service = new CoverCropService(Database, new BlockingFaceDetection());
        Task<CoverCropDto> pending = service.ResolveAsync(504, cancellation.Token);
        await Task.Delay(40);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
    }

    [Fact]
    public async Task CoverCropSingleDetectionTimeoutReturnsFallback()
    {
        string source = Path.Combine(root, "crop-timeout.png");
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.Green));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 505, "CROP-505", "Crop");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(505,505,'Poster',$path,1,$at,$at,'Legacy',0,0,'Unknown')", ("$path", source), ("$at", at));
        }

        var service = new CoverCropService(Database, new SlowFaceDetection(), faceDetectionTimeout: TimeSpan.FromMilliseconds(25));
        CoverCropDto result = await service.ResolveAsync(505);

        Assert.Equal("AutoFace", result.Mode);
        Assert.Equal(.5, result.FocusX);
        Assert.Equal(.5, result.FocusY);
    }

    [Fact]
    public async Task DownloadValidatesAtomicallyAndPreservesExistingImage()
    {
        byte[] png = CreatePng(48, 72, SKColors.CornflowerBlue);
        var service = new ImageDownloadService(new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new ByteArrayContent(png) { Headers = { ContentType = new("image/png") } }
        }));
        await using (SqliteConnection connection = await Open())
            await InsertMovie(connection, 1, "TEST-001", "Test Title");

        IReadOnlyList<SavedImage> first = await service.DownloadAsync(Resolver(), new(1, "TEST-001", "Test Title"), [new("Poster", "https://img.example/poster")], 10, false, CancellationToken.None);
        IReadOnlyList<SavedImage> second = await service.DownloadAsync(Resolver(), new(1, "TEST-001", "Test Title"), [new("Poster", "https://img.example/poster")], 10, false, CancellationToken.None);

        Assert.Single(first); Assert.True(first[0].Created); Assert.Equal(48, first[0].Width); Assert.Equal(72, first[0].Height);
        Assert.EndsWith(Path.Combine("MediaStorage", "TEST-001", "poster.png"), first[0].Path, StringComparison.OrdinalIgnoreCase);
        Assert.Single(second); Assert.False(second[0].Created);
        string mediaRoot = Path.Combine(root, "MediaStorage");
        Assert.Empty(Directory.Exists(Path.Combine(mediaRoot, ".lmm-temp"))
            ? Directory.EnumerateFiles(Path.Combine(mediaRoot, ".lmm-temp"), "*", SearchOption.AllDirectories)
            : []);
    }

    [Fact]
    public async Task DownloadCanOverwriteExistingProviderImageForRescrape()
    {
        await using (SqliteConnection connection = await Open())
            await InsertMovie(connection, 9, "TEST-009", "Test Title");
        var firstService = new ImageDownloadService(new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new ByteArrayContent(CreatePng(48, 72, SKColors.CornflowerBlue)) { Headers = { ContentType = new("image/png") } }
        }));
        var secondService = new ImageDownloadService(new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new ByteArrayContent(CreatePng(64, 80, SKColors.IndianRed)) { Headers = { ContentType = new("image/png") } }
        }));

        IReadOnlyList<SavedImage> first = await firstService.DownloadAsync(Resolver(), new(9, "TEST-009", "Test Title"), [new("Poster", "https://img.example/old")], 10, false, CancellationToken.None);
        IReadOnlyList<SavedImage> second = await secondService.DownloadAsync(Resolver(), new(9, "TEST-009", "Test Title"), [new("Poster", "https://img.example/new")], 10, true, CancellationToken.None);

        Assert.True(first[0].Created);
        Assert.True(second[0].Created);
        Assert.Equal(first[0].Path, second[0].Path);
        Assert.Equal(64, second[0].Width);
        Assert.Equal(80, second[0].Height);
    }

    [Fact]
    public async Task BatchDownloadRetriesTransientConnectionFailures()
    {
        int attempts = 0;
        var service = new ImageDownloadService(new FakeHttpClientFactory(_ => {
            attempts++;
            if (attempts < 3) throw new HttpRequestException("temporary connection failure");
            return new(HttpStatusCode.OK) {
                Content = new ByteArrayContent(CreatePng(48, 72, SKColors.CornflowerBlue)) { Headers = { ContentType = new("image/png") } }
            };
        }));
        await using (SqliteConnection connection = await Open())
            await InsertMovie(connection, 12, "TEST-012", "Retry image");

        ImageDownloadBatchResult result = await service.DownloadBatchAsync(Resolver(), new(12, "TEST-012", "Retry image"),
            [new("Poster", "https://img.example/retry")], 10, false, CancellationToken.None);

        Assert.Single(result.Images);
        Assert.Empty(result.Failures);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task AmaneImageUsesLocalResourceProxyBeforeExternalUrl()
    {
        string sourceUrl = "https://images.example/amane/poster.jpg?size=large";
        var requests = new List<string>();
        var service = new ImageDownloadService(new FakeHttpClientFactory(request => {
            requests.Add(request.RequestUri!.ToString());
            return new(HttpStatusCode.OK) {
                Content = new ByteArrayContent(CreatePng(48, 72, SKColors.CornflowerBlue)) { Headers = { ContentType = new("image/png") } }
            };
        }));
        await using (SqliteConnection connection = await Open())
            await InsertMovie(connection, 13, "TEST-013", "Amane cache");

        ImageDownloadBatchResult result = await service.DownloadBatchAsync(Resolver(), new(13, "TEST-013", "Amane cache"),
            [new("Poster", sourceUrl, "Amane")], 10, false, CancellationToken.None,
            optionsForImage: _ => new(RestrictedHost: "amane.local", BearerToken: "token", AmaneCacheBaseUrl: "http://amane.local"));

        Assert.Single(result.Images);
        Assert.Equal($"http://amane.local/api/resources/proxy?url={Uri.EscapeDataString(sourceUrl)}", requests.Single());
    }

    [Fact]
    public async Task BatchDownloadReportsCompletedImagesAsTheyFinish()
    {
        byte[] png = CreatePng(48, 72, SKColors.CornflowerBlue);
        var service = new ImageDownloadService(new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new ByteArrayContent(png) { Headers = { ContentType = new("image/png") } }
        }));
        await using (SqliteConnection connection = await Open())
            await InsertMovie(connection, 14, "TEST-014", "Progress image");

        var progress = new System.Collections.Concurrent.ConcurrentBag<(int Completed, int Total)>();
        ImageDownloadBatchResult result = await service.DownloadBatchAsync(Resolver(), new(14, "TEST-014", "Progress image"),
            [new("Poster", "https://img.example/poster"), new("Fanart", "https://img.example/fanart")],
            10, false, CancellationToken.None, progress: (completed, total) => {
                progress.Add((completed, total));
                return Task.CompletedTask;
            });

        Assert.Equal(2, result.Images.Count);
        Assert.Empty(result.Failures);
        Assert.Equal([(1, 2), (2, 2)], progress.OrderBy(item => item.Completed).ToArray());
    }

    [Fact]
    public async Task FailedDownloadCleansOnlyTaskTemporaryFiles()
    {
        string protectedFile = Path.Combine(ImageRoot, "BigPic", "KEEP.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(protectedFile)!);
        await File.WriteAllBytesAsync(protectedFile, CreatePng(20, 30, SKColors.Green));
        var service = new ImageDownloadService(new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new StringContent("<html>blocked</html>") { Headers = { ContentType = new("image/jpeg") } }
        }));
        await using (SqliteConnection connection = await Open())
            await InsertMovie(connection, 2, "TEST-002", "Test Title");

        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(Resolver(), new(2, "TEST-002", "Test Title"), [new("Poster", "https://img.example/error")], 10, false, CancellationToken.None));

        Assert.True(File.Exists(protectedFile));
        Assert.Empty(Directory.Exists(Path.Combine(ImageRoot, ".lmm-temp"))
            ? Directory.EnumerateFiles(Path.Combine(ImageRoot, ".lmm-temp"), "*", SearchOption.AllDirectories)
            : []);
    }

    [Fact]
    public async Task BatchDownloadKeepsValidImagesWhenOneCandidateFails()
    {
        byte[] png = CreatePng(48, 72, SKColors.CornflowerBlue);
        var service = new ImageDownloadService(new FakeHttpClientFactory(request =>
            request.RequestUri!.AbsolutePath.EndsWith("blocked", StringComparison.Ordinal)
                ? new(HttpStatusCode.Forbidden)
                : new(HttpStatusCode.OK) {
                    Content = new ByteArrayContent(png) { Headers = { ContentType = new("image/png") } }
                }));
        await using (SqliteConnection connection = await Open())
            await InsertMovie(connection, 10, "TEST-010", "Test Title");

        ImageDownloadBatchResult result = await service.DownloadBatchAsync(Resolver(), new(10, "TEST-010", "Test Title"),
            [new("Poster", "https://img.example/blocked"), new("Poster", "https://fallback.example/poster")],
            10, false, CancellationToken.None);

        Assert.Single(result.Images);
        Assert.True(result.Images[0].Created);
        Assert.Equal("https://fallback.example/poster", result.Images[0].SourceUrl);
        Assert.Single(result.Failures);
        Assert.Equal("Poster", result.Failures[0].Type);
        Assert.IsType<HttpRequestException>(result.Failures[0].Error);
    }

    [Fact]
    public async Task MixedProviderBatchAppliesHeadersPerImageWithoutLeakingCookie()
    {
        byte[] png = CreatePng(48, 72, SKColors.CornflowerBlue);
        var headers = new System.Collections.Concurrent.ConcurrentDictionary<string, (string? Referer, string? Cookie)>(StringComparer.OrdinalIgnoreCase);
        var service = new ImageDownloadService(new FakeHttpClientFactory(request => {
            headers[request.RequestUri!.Host] = (request.Headers.Referrer?.ToString(),
                request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join("; ", cookies) : null);
            return new(HttpStatusCode.OK) {
                Content = new ByteArrayContent(png) { Headers = { ContentType = new("image/png") } }
            };
        }));
        await using (SqliteConnection connection = await Open())
            await InsertMovie(connection, 11, "TEST-011", "Mixed sources");

        ImageDownloadBatchResult result = await service.DownloadBatchAsync(Resolver(), new(11, "TEST-011", "Mixed sources"),
            [new("Poster", "https://imgs02.aventertainments.com/poster", "MetaTube"),
             new("Fanart", "https://cdn.javbus.example/fanart", "JavBus"),
             new("Preview", "https://www.javbus.com/preview", "JavBus")],
            10, false, CancellationToken.None,
            optionsForImage: image => image.Provider == "JavBus"
                ? new ImageDownloadOptions("session=secret", "https://www.javbus.com/", CookieRestrictedHost: "www.javbus.com")
                : null);

        Assert.Equal(3, result.Images.Count);
        Assert.Empty(result.Failures);
        Assert.Null(headers["imgs02.aventertainments.com"].Referer);
        Assert.Null(headers["imgs02.aventertainments.com"].Cookie);
        Assert.Equal("https://www.javbus.com/", headers["cdn.javbus.example"].Referer);
        Assert.Null(headers["cdn.javbus.example"].Cookie);
        Assert.Equal("session=secret", headers["www.javbus.com"].Cookie);
    }

    [Fact]
    public async Task GeneratedCardReplacementWritesToWallCropsDirectory()
    {
        string source = Path.Combine(root, "manual-crop.png");
        await File.WriteAllBytesAsync(source, CreatePng(64, 96, SKColors.Teal));
        await using (SqliteConnection connection = await Open())
            await InsertMovie(connection, 3, "WALL-001", "Wall Crop");
        var workflow = new ImageWorkflowService(Database, ImageRoot, Resolver());

        ImageMutationResult result = await workflow.ReplaceAsync(3, "GeneratedCard", source);

        Assert.True(result.Changed);
        await using SqliteConnection verify = await Open();
        string? savedPath = await Text(verify, "SELECT FilePath FROM Images WHERE MovieId=3 AND ImageType='GeneratedCard' ORDER BY Id DESC LIMIT 1");
        Assert.NotNull(savedPath);
        Assert.Contains(Path.Combine("MediaStorage", "WALL-001", "WALL-001-wallcrop"), savedPath!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(savedPath));
    }

    [Fact]
    public async Task CropCardCreatesGeneratedCardWithoutChangingSource()
    {
        string source = Path.Combine(root, "source-poster.png");
        await File.WriteAllBytesAsync(source, CreatePng(100, 100, SKColors.SteelBlue));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 4, "CROP-001", "Crop");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(44,4,'Poster',$path,1,$at,$at,'Legacy',0,0,'Unknown')", ("$path", source), ("$at", at));
        }
        var workflow = new ImageWorkflowService(Database, ImageRoot, Resolver());

        ImageMutationResult result = await workflow.CropCardAsync(4, new(44, 16.0 / 9.0, "center"));

        Assert.True(result.Changed);
        Assert.True(File.Exists(source));
        await using SqliteConnection verify = await Open();
        string? savedPath = await Text(verify, "SELECT FilePath FROM Images WHERE MovieId=4 AND ImageType='GeneratedCard' ORDER BY Id DESC LIMIT 1");
        Assert.NotNull(savedPath);
        Assert.Contains(Path.Combine("MediaStorage", "CROP-001", "CROP-001-wallcrop"), savedPath!, StringComparison.OrdinalIgnoreCase);
        ImageValidationResult validation = await ImageFileValidator.ValidateAsync(savedPath!);
        Assert.True(validation.Valid);
        Assert.Equal(100, validation.Width);
        Assert.Equal(56, validation.Height);

        var assets = new ImageAssetService(Database, ImageRoot);
        Assert.NotNull(await assets.ResolveMovieAsync(4, "thumbnail"));
        await WaitUntilAsync(async () => {
            await using SqliteConnection verify = await Open();
            return await Scalar(verify, "SELECT COUNT(*) FROM ImageCacheEntries WHERE MovieId=4 AND CacheKind='CardThumbnailV6'") == 1;
        });
        Assert.Contains(savedPath!, await Text(verify, "SELECT SourceImagePath FROM ImageCacheEntries WHERE MovieId=4 AND CacheKind='CardThumbnailV6' ORDER BY Id DESC LIMIT 1"));
    }

    [Fact]
    public async Task LockPersistsAndCacheCleanupNeverDeletesSource()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "LOCK-001", "LOCK-001.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.Orange));
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'LOCK-001','Locked',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(1,1,'Poster',$path,1,$at,$at,'Legacy',0,0,'Unknown')", ("$path", source), ("$at", at));
        }
        var service = new ImageAssetService(Database, ImageRoot);

        ImageMutationResult locked = await service.SetLockAsync(1, true);
        ImageAssetContent? thumbnail = await service.ResolveMovieAsync(1, "thumbnail");
        await WaitUntilAsync(async () => {
            await using SqliteConnection verify = await Open();
            return await Scalar(verify, "SELECT COUNT(*) FROM ImageCacheEntries WHERE MovieId=1 AND CacheKind='CardThumbnailV6'") == 1;
        });
        ImageCachePreview preview = await service.PreviewCacheCleanupAsync();
        ImageCacheCleanupResult cleanup = await service.CleanupCacheAsync(preview.ConfirmationToken);

        Assert.True(locked.Changed); Assert.NotNull(thumbnail); Assert.True(preview.Entries >= 1);
        Assert.True(cleanup.DeletedEntries >= 1); Assert.True(File.Exists(source));
        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT IsLocked FROM Images WHERE Id=1"));
        Assert.Equal("User", await Text(verify, "SELECT Ownership FROM Images WHERE Id=1"));
    }

    [Fact]
    public async Task ThumbnailV4DoesNotReuseSameNamedLegacyCacheFile()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "CACHE-001", "CACHE-001.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.CornflowerBlue));
        ImageValidationResult validation = await ImageFileValidator.ValidateAsync(source);
        Assert.True(validation.Valid);
        string hash = validation.Sha256!;
        string oldTarget = Path.Combine(ImageRoot, ".lmm-cache", "thumbnails", $"1-{hash[..16]}-w720.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(oldTarget)!);
        await File.WriteAllBytesAsync(oldTarget, CreatePng(80, 120, SKColors.Black));
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'CACHE-001','Cache',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(1,1,'Poster',$path,1,$at,$at,'Provider',0,0,'Unknown')", ("$path", source), ("$at", at));
        }

        ImageAssetContent? thumbnail = await new ImageAssetService(Database, ImageRoot).ResolveMovieAsync(1, "thumbnail");

        Assert.NotNull(thumbnail);
        Assert.False(string.Equals(oldTarget, thumbnail!.Path, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("-card-v6-w640.jpg", thumbnail.Path, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(oldTarget));
    }

    [Fact]
    public async Task ConcurrentExistingThumbnailRequestsReadTheSameCacheEntry()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "CONCURRENT-001", "CONCURRENT-001.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.CornflowerBlue));
        ImageValidationResult sourceValidation = await ImageFileValidator.ValidateAsync(source);
        string cache = Path.Combine(ImageRoot, ".lmm-cache", "thumbnails", $"1-{sourceValidation.Sha256![..16]}-card-v6-w640.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        await File.WriteAllBytesAsync(cache, CreatePng(72, 96, SKColors.DarkSlateBlue));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 1, "CONCURRENT-001", "Concurrent");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(1,1,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Valid')", ("$path", source), ("$at", at));
            await Execute(connection, "INSERT INTO ImageCacheEntries(MovieId,SourceImagePath,CachePath,CacheKind,Width,Height,FileSize,FileHash,CreatedAt,LastAccessedAt) VALUES(1,$source,$cache,'CardThumbnailV6',72,96,$size,$hash,$at,$at)",
                ("$source", source), ("$cache", cache), ("$size", new FileInfo(cache).Length), ("$hash", sourceValidation.Sha256 ?? ""), ("$at", at));
        }

        string? beforeAccess;
        await using (SqliteConnection before = await Open())
            beforeAccess = await Text(before, "SELECT LastAccessedAt FROM ImageCacheEntries WHERE MovieId=1");
        var service = new ImageAssetService(Database, ImageRoot);
        ImageAssetContent?[] results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => service.ResolveMovieAsync(1, "thumbnail")));

        Assert.All(results, result => Assert.NotNull(result));
        Assert.All(results, result => Assert.Equal(cache, result!.Path));
        Assert.True(File.Exists(cache));
        await using SqliteConnection verify = await Open();
        Assert.Equal(beforeAccess, await Text(verify, "SELECT LastAccessedAt FROM ImageCacheEntries WHERE MovieId=1"));
    }

    [Fact]
    public async Task PrefetchedMovieThumbnailSurvivesLockAfterCoverSnapshot()
    {
        string source = Path.Combine(root, "MediaStorage", "Posters", "LOCK-RACE.png");
        string cache = Path.Combine(ImageRoot, ".lmm-cache", "thumbnails", "1-existing.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.CornflowerBlue));
        await File.WriteAllBytesAsync(cache, CreatePng(72, 96, SKColors.DarkSlateBlue));
        await using (SqliteConnection setup = await Open()) {
            await InsertMovie(setup, 1, "LOCK-RACE", "Lock race");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(setup, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(1,1,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Valid')", ("$path", source), ("$at", at));
            await Execute(setup, "INSERT INTO ImageCacheEntries(MovieId,SourceImagePath,CachePath,CacheKind,Width,Height,FileSize,FileHash,CreatedAt,LastAccessedAt) VALUES(1,$source,$cache,'CardThumbnailV6',72,96,$size,'hash',$at,$at)",
                ("$source", source), ("$cache", cache), ("$size", new FileInfo(cache).Length), ("$at", at));
        }

        ResolvedCover resolved = (await new CoverResolver(Database).ResolveAsync(1,
            includeThumbnailCache: true))!;
        Assert.True(resolved.CacheLookupIncluded);
        Assert.Equal(cache, resolved.CachedThumbnail?.Path);
        await using SqliteConnection blocker = new($"Data Source={Database};Pooling=False");
        await blocker.OpenAsync();
        await Execute(blocker, "BEGIN EXCLUSIVE");
        try {
            await using var images = new ImageAssetService(Database, ImageRoot);
            ResolvedCover oldPath = resolved with { CacheLookupIncluded = false, CachedThumbnail = null };
            SqliteException blocked = await Assert.ThrowsAsync<SqliteException>(() => images.ReadCachedAsync(1, oldPath));
            Assert.Equal(5, blocked.SqliteErrorCode);

            Stopwatch timer = Stopwatch.StartNew();
            ImageAssetContent? result = await images.ReadCachedAsync(1, resolved).WaitAsync(TimeSpan.FromSeconds(1));
            timer.Stop();
            Assert.Equal(cache, result?.Path);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1));
        } finally {
            await Execute(blocker, "ROLLBACK");
        }
    }

    [Fact]
    public async Task ExistingThumbnailReadDoesNotWaitForUnrelatedWriteLock()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "LOCK-001", "LOCK-001.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.CornflowerBlue));
        ImageValidationResult sourceValidation = await ImageFileValidator.ValidateAsync(source);
        string cache = Path.Combine(ImageRoot, ".lmm-cache", "thumbnails", $"1-{sourceValidation.Sha256![..16]}-card-v6-w640.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        await File.WriteAllBytesAsync(cache, CreatePng(72, 96, SKColors.DarkSlateBlue));
        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, "PRAGMA journal_mode=WAL");
            await InsertMovie(connection, 1, "LOCK-001", "Lock");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(1,1,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Valid')", ("$path", source), ("$at", at));
            await Execute(connection, "INSERT INTO ImageCacheEntries(MovieId,SourceImagePath,CachePath,CacheKind,Width,Height,FileSize,FileHash,CreatedAt,LastAccessedAt) VALUES(1,$source,$cache,'CardThumbnailV6',72,96,$size,$hash,$at,$at)",
                ("$source", source), ("$cache", cache), ("$size", new FileInfo(cache).Length), ("$hash", sourceValidation.Sha256 ?? ""), ("$at", at));
        }

        await using SqliteConnection writer = await Open();
        await using SqliteTransaction transaction = (SqliteTransaction)await writer.BeginTransactionAsync();
        await using (SqliteCommand hold = writer.CreateCommand()) {
            hold.Transaction = transaction;
            hold.CommandText = "UPDATE AppSettings SET UpdatedAt=UpdatedAt WHERE Key='mediaStorage.rootPath'";
            await hold.ExecuteNonQueryAsync();
        }
        Stopwatch timer = Stopwatch.StartNew();
        ImageAssetContent? result = await new ImageAssetService(Database, ImageRoot).ResolveMovieAsync(1, "thumbnail")
            .WaitAsync(TimeSpan.FromSeconds(1));
        timer.Stop();

        Assert.NotNull(result);
        Assert.Equal(cache, result!.Path);
        Assert.True(timer.Elapsed < TimeSpan.FromMilliseconds(750));
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task ThumbnailReturnsWhileCacheRecordWaitsForDatabaseWriter()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "ASYNC-CACHE-001", "source.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(800, 1200, SKColors.CadetBlue));
        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, "PRAGMA journal_mode=WAL");
            await InsertMovie(connection, 41, "ASYNC-CACHE-001", "Async cache");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(41,41,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Valid')", ("$path", source), ("$at", at));
        }

        await using SqliteConnection blocker = await Open();
        await using SqliteTransaction transaction = (SqliteTransaction)await blocker.BeginTransactionAsync();
        await using (SqliteCommand hold = blocker.CreateCommand()) { hold.Transaction = transaction; hold.CommandText = "UPDATE AppSettings SET UpdatedAt=UpdatedAt WHERE Key='mediaStorage.rootPath'"; await hold.ExecuteNonQueryAsync(); }
        var service = new ImageAssetService(Database, ImageRoot, mainWriter: new MainWriter());
        Stopwatch timer = Stopwatch.StartNew();
        ImageAssetContent? result = await service.ResolveMovieAsync(41, "thumbnail").WaitAsync(TimeSpan.FromSeconds(2));
        timer.Stop();

        Assert.NotNull(result);
        Assert.True(File.Exists(result!.Path));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2));
        await Task.Delay(TimeSpan.FromSeconds(10));
        await using (SqliteConnection stillBlocked = await Open())
            Assert.Equal(0, await Scalar(stillBlocked, "SELECT COUNT(*) FROM ImageCacheEntries WHERE MovieId=41 AND CacheKind='CardThumbnailV6'"));
        await transaction.RollbackAsync();
        await WaitUntilAsync(async () => {
            await using SqliteConnection verify = await Open();
            return await Scalar(verify, "SELECT COUNT(*) FROM ImageCacheEntries WHERE MovieId=41 AND CacheKind='CardThumbnailV6'") == 1;
        });
    }

    [Fact]
    public async Task ActorImageReturnsWhileValidationWriteWaitsForDatabaseWriter()
    {
        string portrait = Path.Combine(ImageRoot, "Actresses", "BLOCKED-ACTOR.png");
        Directory.CreateDirectory(Path.GetDirectoryName(portrait)!);
        await File.WriteAllBytesAsync(portrait, CreatePng(80, 80, SKColors.MediumVioletRed));
        await using (SqliteConnection connection = await Open()) {
            await Execute(connection, "PRAGMA journal_mode=WAL");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Actors(Id,Name,NormalizedName,CreatedAt,UpdatedAt) VALUES(51,'Blocked actor','BLOCKED ACTOR',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Images(Id,ActorId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(51,51,'ActorAvatar',$path,1,$at,$at,'Provider',0,0,'Unknown')", ("$path", portrait), ("$at", at));
        }

        await using SqliteConnection blocker = await Open();
        await using SqliteTransaction transaction = (SqliteTransaction)await blocker.BeginTransactionAsync();
        await using (SqliteCommand hold = blocker.CreateCommand()) { hold.Transaction = transaction; hold.CommandText = "UPDATE AppSettings SET UpdatedAt=UpdatedAt WHERE Key='mediaStorage.rootPath'"; await hold.ExecuteNonQueryAsync(); }
        ImageAssetContent? result = await new ImageAssetService(Database, ImageRoot, mainWriter: new MainWriter())
            .ResolveActorAsync(51).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotNull(result);
        Assert.Equal(portrait, result!.Path);
        await transaction.RollbackAsync();
        await WaitUntilAsync(async () => {
            await using SqliteConnection verify = await Open();
            return await Text(verify, "SELECT ValidationStatus FROM Images WHERE Id=51") == "Valid";
        });
    }

    [Fact]
    public async Task ThumbnailCacheRecordFailureKeepsFileForReuse()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "CACHE-FAIL-001", "source.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(800, 1200, SKColors.SteelBlue));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 42, "CACHE-FAIL-001", "Cache failure");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(42,42,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Valid')", ("$path", source), ("$at", at));
            await Execute(connection, "CREATE TRIGGER reject_thumbnail_cache BEFORE INSERT ON ImageCacheEntries BEGIN SELECT RAISE(FAIL,'test write failure'); END");
        }

        ImageAssetService service = new(Database, ImageRoot, mainWriter: new MainWriter());
        ImageAssetContent? first = await service.ResolveMovieAsync(42, "thumbnail").WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(first);
        DateTime firstWrite = File.GetLastWriteTimeUtc(first!.Path);
        await Task.Delay(1200);
        await using (SqliteConnection verify = await Open())
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM ImageCacheEntries WHERE MovieId=42 AND CacheKind='CardThumbnailV6'"));

        ImageAssetContent? second = await service.ResolveMovieAsync(42, "thumbnail").WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(second);
        Assert.Equal(first.Path, second!.Path);
        Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(second.Path));
    }

    [Fact]
    public async Task ConcurrentMissingThumbnailRequestsGenerateOneCacheEntry()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "CONCURRENT-MISS", "CONCURRENT-MISS.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(800, 1200, SKColors.DarkSeaGreen));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 2, "CONCURRENT-MISS", "Concurrent miss");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(2,2,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Unknown')", ("$path", source), ("$at", at));
        }

        var service = new ImageAssetService(Database, ImageRoot);
        ImageAssetContent?[] results = await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(_ => service.ResolveMovieAsync(2, "thumbnail")));

        Assert.All(results, result => Assert.NotNull(result));
        Assert.Single(results.Select(result => result!.Path).Distinct(StringComparer.OrdinalIgnoreCase));
        await WaitUntilAsync(async () => {
            await using SqliteConnection verify = await Open();
            return await Scalar(verify, "SELECT COUNT(*) FROM ImageCacheEntries WHERE MovieId=2 AND CacheKind='CardThumbnailV6'") == 1;
        });
        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM ImageCacheEntries WHERE MovieId=2 AND CacheKind='CardThumbnailV6'"));
    }

    [Fact]
    public async Task CorruptUnindexedThumbnailIsRebuiltToNewPathAndThenReused()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "RETRY-001", "RETRY-001.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.MediumPurple));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 3, "RETRY-001", "Retry");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(3,3,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Unknown')", ("$path", source), ("$at", at));
        }

        ImageValidationResult validation = await ImageFileValidator.ValidateAsync(source);
        string hash = validation.Sha256!;
        string target = Path.Combine(ImageRoot, ".lmm-cache", "thumbnails", $"3-{hash[..16]}-card-v6-w640.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllBytesAsync(target, [1, 2, 3, 4, 5]);
        var service = new ImageAssetService(Database, ImageRoot);

        ImageAssetContent? result = await service.ResolveMovieAsync(3, "thumbnail");
        Assert.NotNull(result);
        Assert.NotEqual(target, result!.Path);
        Assert.True(File.Exists(target)); // A damaged old artifact is not overwritten in place.
        Assert.True(File.Exists(result.Path));
        await WaitUntilAsync(async () => {
            await using SqliteConnection verify = await Open();
            return await Text(verify, "SELECT CachePath FROM ImageCacheEntries WHERE MovieId=3 AND CacheKind='CardThumbnailV6' ORDER BY Id DESC LIMIT 1") == result.Path;
        });
        ImageAssetContent? reused = await service.ResolveMovieAsync(3, "thumbnail");
        Assert.Equal(result.Path, reused?.Path);
    }

    [Fact]
    public async Task ChangedSourceNeverServesOldThumbnailAndKeepsOldArtifactUnpublished()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "SOURCE-UPDATE", "cover.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(160, 240, SKColors.SteelBlue));
        ImageValidationResult oldSource = await ImageFileValidator.ValidateAsync(source);
        string oldTarget = Path.Combine(ImageRoot, ".lmm-cache", "thumbnails", $"44-{oldSource.Sha256![..16]}-card-v6-w640.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(oldTarget)!);
        await File.WriteAllBytesAsync(oldTarget, CreatePng(72, 108, SKColors.Black));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 44, "SOURCE-UPDATE", "Source update");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(44,44,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Valid')", ("$path", source), ("$at", at));
            await Execute(connection, "INSERT INTO ImageCacheEntries(MovieId,SourceImagePath,CachePath,CacheKind,Width,Height,FileSize,FileHash,CreatedAt,LastAccessedAt) VALUES(44,$source,$cache,'CardThumbnailV6',72,108,$size,$hash,$at,$at)",
                ("$source", source), ("$cache", oldTarget), ("$size", new FileInfo(oldTarget).Length), ("$hash", (await ImageFileValidator.ValidateAsync(oldTarget)).Sha256 ?? ""), ("$at", at));
        }
        await File.WriteAllBytesAsync(source, CreatePng(160, 240, SKColors.Goldenrod));
        ImageValidationResult newSource = await ImageFileValidator.ValidateAsync(source);

        ImageAssetContent? result = await new ImageAssetService(Database, ImageRoot).ResolveMovieAsync(44, "thumbnail");

        Assert.NotNull(result);
        Assert.NotEqual(oldTarget, result!.Path);
        Assert.Contains($"44-{newSource.Sha256![..16]}-card-v6-w640", result.Path, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(oldTarget));
        await WaitUntilAsync(async () => {
            await using SqliteConnection verify = await Open();
            return await Text(verify, "SELECT CachePath FROM ImageCacheEntries WHERE MovieId=44 AND CacheKind='CardThumbnailV6' ORDER BY Id DESC LIMIT 1") == result.Path;
        });
    }

    [Fact]
    public async Task ThumbnailWriteFailureFallsBackToValidSourceAndIsRateLimited()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "WRITE-FAIL", "cover.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(160, 240, SKColors.CadetBlue));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 46, "WRITE-FAIL", "Write failure");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(46,46,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Valid')", ("$path", source), ("$at", at));
        }
        string cacheParent = Path.Combine(ImageRoot, ".lmm-cache");
        Directory.CreateDirectory(ImageRoot);
        await File.WriteAllTextAsync(cacheParent, "isolated test blocker");
        await using var service = new ImageAssetService(Database, ImageRoot);

        ImageAssetContent? first = await service.ResolveMovieAsync(46, "thumbnail");
        ImageAssetContent? second = await service.ResolveMovieAsync(46, "thumbnail");

        Assert.Equal(source, first?.Path);
        Assert.Equal(source, second?.Path);
        Assert.True(File.Exists(source));
        Assert.False(Directory.Exists(Path.Combine(cacheParent, "thumbnails")));
    }

    [Fact]
    public async Task CancellingOneThumbnailWaiterDoesNotCancelSharedGeneration()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "CANCEL-SHARED", "cover.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(1800, 2700, SKColors.DarkSeaGreen));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 45, "CANCEL-SHARED", "Cancel shared");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(45,45,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Valid')", ("$path", source), ("$at", at));
        }
        await using var service = new ImageAssetService(Database, ImageRoot);
        using CancellationTokenSource firstWaiter = new();
        Task<ImageAssetContent?> cancelled = service.ResolveMovieAsync(45, "thumbnail", firstWaiter.Token);
        Task<ImageAssetContent?> remaining = service.ResolveMovieAsync(45, "thumbnail");
        firstWaiter.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        ImageAssetContent? result = await remaining.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(result);
        Assert.True(File.Exists(result!.Path));
    }

    [Fact]
    public async Task RebuildTaskImportsLegacyActorPortraitAndCompletesThroughTaskCenter()
    {
        string source = Path.Combine(root, "MediaStorage", "Covers", "TASK-001", "TASK-001.png");
        string portrait = Path.Combine(ImageRoot, "Actresses", "7_Alice.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.GetDirectoryName(portrait)!);
        await File.WriteAllBytesAsync(source, CreatePng(80, 120, SKColors.Purple));
        await File.WriteAllBytesAsync(portrait, CreatePng(60, 60, SKColors.Pink));
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'TASK-001','Task',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Actors(Id,Name,NormalizedName,LegacySource,LegacyId,CreatedAt,UpdatedAt) VALUES(1,'Alice','ALICE','Jvedio5',7,$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(1,'Poster',$path,1,$at,$at,'Legacy',0,0,'Unknown')", ("$path", source), ("$at", at));
        }
        var assets = new ImageAssetService(Database, ImageRoot);
        var service = new ImageCacheTaskService(Database, assets, new TaskLogService(Database));

        ImageCacheRebuildLaunchResult launch = await service.EnqueueAsync();
        await service.StartAsync(CancellationToken.None);
        string? status = null;
        for (int attempt = 0; attempt < 50 && status != "Completed"; attempt++) {
            await Task.Delay(50);
            await using SqliteConnection check = await Open();
            status = await Text(check, $"SELECT Status FROM Tasks WHERE Id={launch.TaskId}");
        }
        await service.StopAsync(CancellationToken.None);
        // Task completion does not imply that ImageAssetService's bounded
        // cache-record writer has committed its queued database row. Dispose
        // the test-owned service to complete and drain that writer before the
        // assertions below; this is the observable queue completion signal.
        await assets.DisposeAsync();

        Assert.Equal("Completed", status);
        await using SqliteConnection verify = await Open();
        long actorCount = await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE ActorId=1 AND ImageType='ActorAvatar'");
        Assert.True(actorCount == 1, $"ActorAvatar count={actorCount}; summary={await Text(verify, $"SELECT ResultSummary FROM Tasks WHERE Id={launch.TaskId}")}; validation={(await ImageFileValidator.ValidateAsync(portrait)).Status}");
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM ImageCacheEntries WHERE MovieId=1 AND CacheKind='CardThumbnailV6'"));
        Assert.True(await Scalar(verify, $"SELECT COUNT(*) FROM TaskLogs WHERE TaskId={launch.TaskId}") >= 2);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(portrait));
    }

    [Fact]
    public async Task LegacyImageRecordsAreIgnoredForRuntimeDisplay()
    {
        string legacy = Path.Combine(ImageRoot, "BigPic", "OLD-001.png");
        string current = Path.Combine(root, "MediaStorage", "Covers", "OLD-001", "OLD-001.png");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        Directory.CreateDirectory(Path.GetDirectoryName(current)!);
        await File.WriteAllBytesAsync(legacy, CreatePng(80, 120, SKColors.Gray));
        await File.WriteAllBytesAsync(current, CreatePng(80, 120, SKColors.Goldenrod));
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(20,'OLD-001','Old',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(201,20,'Poster',$path,1,'LegacyFile',$at,$at,'Legacy',0,0,'Unknown')", ("$path", legacy), ("$at", at));
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(202,20,'Poster',$path,1,'MetaTube',$at,$at,'Provider',0,0,'Unknown')", ("$path", current), ("$at", at));
        }
        var service = new ImageAssetService(Database, ImageRoot);

        IReadOnlyList<ImageAssetDto> assets = await service.ReadMovieAssetsAsync(20, "http://localhost");
        ImageAssetContent? oldAsset = await service.ResolveAssetAsync(201);
        ImageAssetContent? currentAsset = await service.ResolveMovieAsync(20, "original");

        Assert.Single(assets);
        Assert.Equal(202, assets[0].Id);
        Assert.Null(oldAsset);
        Assert.NotNull(currentAsset);
        Assert.Equal(current, currentAsset!.Path);
    }

    [Fact]
    public async Task LegacyImageIsUsedWhenCurrentProviderFileIsMissing()
    {
        string legacy = Path.Combine(ImageRoot, "BigPic", "OLD-002.png");
        string missingCurrent = Path.Combine(root, "MediaStorage", "Covers", "OLD-002", "OLD-002.png");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        await File.WriteAllBytesAsync(legacy, CreatePng(80, 120, SKColors.Gray));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 21, "OLD-002", "Old fallback");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(211,21,'Poster',$path,1,'LegacyFile',$at,$at,'Legacy',0,0,'Unknown')", ("$path", legacy), ("$at", at));
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(212,21,'Poster',$path,1,'MetaTube',$at,$at,'Provider',0,0,'Unknown')", ("$path", missingCurrent), ("$at", at));
        }

        var service = new ImageAssetService(Database, ImageRoot);
        IReadOnlyList<ImageAssetDto> assets = await service.ReadMovieAssetsAsync(21, "http://localhost");
        ImageAssetContent? oldAsset = await service.ResolveAssetAsync(211);
        ResolvedCover? cover = await new CoverResolver(Database).ResolveAsync(21);

        Assert.Contains(assets, item => item.Id == 211);
        Assert.DoesNotContain(assets, item => item.Id == 212);
        Assert.NotNull(oldAsset);
        Assert.Equal(legacy, oldAsset!.Path);
        Assert.Equal(legacy, cover?.Path);
    }

    [Fact]
    public async Task CurrentProviderWinsWhenLegacyPosterIsPrimary()
    {
        string legacy = Path.Combine(ImageRoot, "BigPic", "OLD-003.png");
        string current = Path.Combine(root, "MediaStorage", "Covers", "OLD-003", "OLD-003.png");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        Directory.CreateDirectory(Path.GetDirectoryName(current)!);
        await File.WriteAllBytesAsync(legacy, CreatePng(80, 120, SKColors.Gray));
        await File.WriteAllBytesAsync(current, CreatePng(80, 120, SKColors.Goldenrod));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 22, "OLD-003", "Old priority");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(221,22,'Poster',$path,1,'LegacyFile',$at,$at,'Legacy',0,0,'Unknown')", ("$path", legacy), ("$at", at));
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(222,22,'Poster',$path,0,'MetaTube',$at,$at,'Provider',0,0,'Unknown')", ("$path", current), ("$at", at));
        }

        ResolvedCover? cover = await new CoverResolver(Database).ResolveAsync(22);

        Assert.Equal(current, cover?.Path);
    }

    [Fact]
    public async Task LocalReplaceLocksImageAndDeleteUsesPreviewToken()
    {
        string source = Path.Combine(root, "local.png");
        await File.WriteAllBytesAsync(source, CreatePng(64, 96, SKColors.DarkCyan));
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'IMG-001','Image',0,0,'pending','Test',$at,$at)", ("$at", at));
        }
        var service = new ImageWorkflowService(Database, ImageRoot, Resolver());

        ImageMutationResult replaced = await service.ReplaceAsync(1, "Poster", source);
        long imageId;
        string? copied;
        await using (SqliteConnection verifyReplace = await Open())
        {
            imageId = await Scalar(verifyReplace, "SELECT Id FROM Images WHERE MovieId=1 AND ImageType='Poster'");
            copied = await Text(verifyReplace, "SELECT FilePath FROM Images WHERE MovieId=1 AND ImageType='Poster'");
            Assert.True(replaced.Changed);
            Assert.Equal(1, await Scalar(verifyReplace, "SELECT IsLocked FROM Images WHERE Id=" + imageId));
            Assert.True(File.Exists(copied));
        }

        ImageDeletePreview preview = await service.PreviewDeleteAsync(imageId);
        ImageMutationResult deleted = await service.DeleteAsync(imageId, preview.ConfirmationToken);

        await using SqliteConnection verifyDelete = await Open();
        Assert.True(deleted.Changed);
        Assert.Equal(0, await Scalar(verifyDelete, "SELECT COUNT(*) FROM Images WHERE Id=" + imageId));
        Assert.False(File.Exists(copied));
    }

    [Fact]
    public async Task ReplaceRollsBackPrimaryAndRemovesNewFileWhenDatabaseInsertFails()
    {
        string oldPoster = Path.Combine(root, "old-poster.png");
        string replacement = Path.Combine(root, "replacement.png");
        await File.WriteAllBytesAsync(oldPoster, CreatePng(64, 96, SKColors.DarkGray));
        await File.WriteAllBytesAsync(replacement, CreatePng(64, 96, SKColors.Orange));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 33, "ROLLBACK-033", "Rollback");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(33,'Poster',$path,1,'Provider','Provider',0,0,'Valid',$at,$at)", ("$path", oldPoster), ("$at", at));
            await Execute(connection, "CREATE TRIGGER force_local_replace_failure BEFORE INSERT ON Images WHEN NEW.SourceProvider='LocalReplace' BEGIN SELECT RAISE(ABORT,'forced insert failure'); END;");
        }
        string mediaRoot = Path.Combine(root, "MediaStorage");
        int before = Directory.Exists(mediaRoot) ? Directory.EnumerateFiles(mediaRoot, "*", SearchOption.AllDirectories).Count() : 0;

        await Assert.ThrowsAsync<SqliteException>(() => new ImageWorkflowService(Database, ImageRoot, Resolver()).ReplaceAsync(33, "Poster", replacement));

        int after = Directory.Exists(mediaRoot) ? Directory.EnumerateFiles(mediaRoot, "*", SearchOption.AllDirectories).Count() : 0;
        Assert.Equal(before, after);
        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=33"));
        Assert.Equal(1, await Scalar(verify, "SELECT IsPrimary FROM Images WHERE MovieId=33"));
        Assert.Equal(oldPoster, await Text(verify, "SELECT FilePath FROM Images WHERE MovieId=33"));
    }

    [Fact]
    public async Task ImageGenerationEnqueuesTaskCenterItem()
    {
        string video = Path.Combine(root, "movie.mp4");
        await File.WriteAllBytesAsync(video, new byte[] { 0, 1, 2, 3, 4 });
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'GEN-001','Generate',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO MediaFiles(Id,MovieId,FilePath,NormalizedPath,FileName,Extension,MediaType,SourceType,FileSize,ExistsState,IsPrimary,CreatedAt,UpdatedAt) VALUES(1,1,$path,$path,'movie.mp4','.mp4','Video','Test',5,'Exists',1,$at,$at)", ("$path", video), ("$at", at));
        }
        var workflow = new ImageWorkflowService(Database, ImageRoot, Resolver());
        var generator = new ImageGenerationTaskService(Database, Resolver(), workflow, new TaskLogService(Database), new FfmpegLocator(Database, root));

        ImageTaskLaunchResult launch = await generator.EnqueueAsync(1, "Screenshot");

        Assert.Equal("Screenshot", launch.Type);
        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE Id=" + launch.TaskId + " AND TaskType='Screenshot' AND Status='Pending'"));
        Assert.True(await Scalar(verify, $"SELECT COUNT(*) FROM TaskLogs WHERE TaskId={launch.TaskId}") >= 1);
    }

    [Fact]
    public async Task ForcedScreenshotGenerationSurfacesDisabledFfmpegAndBypassesSkipExisting()
    {
        string video = Path.Combine(root, "force-shot.mp4");
        string existingShot = Path.Combine(root, "existing-shot.jpg");
        await File.WriteAllBytesAsync(video, [0, 1, 2, 3, 4]);
        await File.WriteAllBytesAsync(existingShot, CreatePng(320, 180, SKColors.SteelBlue));
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(11,'FRC-011','Force',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO MediaFiles(Id,MovieId,FilePath,NormalizedPath,FileName,Extension,MediaType,SourceType,FileSize,ExistsState,IsPrimary,CreatedAt,UpdatedAt) VALUES(11,11,$path,$path,'force.mp4','.mp4','Video','Test',5,'Exists',1,$at,$at)", ("$path", video), ("$at", at));
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(11,'Screenshot',$shot,1,'FFmpeg','Generated',1,'Valid',$at,$at)", ("$shot", existingShot), ("$at", at));
        }

        var pluginSettings = new FfmpegPluginSettingsService(Database);
        var workflow = new ImageWorkflowService(Database, ImageRoot, Resolver());
        var logs = new TaskLogService(Database);
        var personDetection = new OnnxPersonDetectionService(Path.Combine(root, "missing-person.onnx"));
        var generator = new ImageGenerationTaskService(Database, Resolver(), workflow, logs, new FfmpegLocator(Database, root), pluginSettings, personDetection);

        using var cts = new CancellationTokenSource();
        await generator.StartAsync(cts.Token);
        try {
            await pluginSettings.SaveAsync(FfmpegPluginSettingsService.Normalize((await pluginSettings.ReadAsync()) with { Enabled = false }));
            ImageTaskLaunchResult forcedDisabled = await generator.EnqueueAsync(11, "Screenshot", force: true);
            await WaitUntilAsync(async () => {
                await using SqliteConnection check = await Open();
                return await Scalar(check, $"SELECT COUNT(*) FROM Tasks WHERE Id={forcedDisabled.TaskId} AND Status IN ('Completed','Failed')") == 1;
            });

            ImageTaskLaunchResult batchDisabled = await generator.EnqueueAsync(11, "Screenshot", force: false);
            await WaitUntilAsync(async () => {
                await using SqliteConnection check = await Open();
                return await Scalar(check, $"SELECT COUNT(*) FROM Tasks WHERE Id={batchDisabled.TaskId} AND Status IN ('Completed','Failed')") == 1;
            });

            await using (SqliteConnection verify = await Open()) {
                Assert.Equal("Failed", await Text(verify, $"SELECT Status FROM Tasks WHERE Id={forcedDisabled.TaskId}"));
                Assert.Contains("FFmpeg 截图工具尚未启用", await Text(verify, $"SELECT ErrorMessage FROM Tasks WHERE Id={forcedDisabled.TaskId}") ?? "");
                Assert.Equal("Completed", await Text(verify, $"SELECT Status FROM Tasks WHERE Id={batchDisabled.TaskId}"));
                Assert.Contains("跳过", await Text(verify, $"SELECT ResultSummary FROM Tasks WHERE Id={batchDisabled.TaskId}") ?? "");
            }

            await pluginSettings.SaveAsync(FfmpegPluginSettingsService.Normalize((await pluginSettings.ReadAsync()) with { Enabled = true, SkipWhenScreenshotsExist = true }));
            ImageTaskLaunchResult batchSkipExisting = await generator.EnqueueAsync(11, "Screenshot", force: false);
            await WaitUntilAsync(async () => {
                await using SqliteConnection check = await Open();
                return await Scalar(check, $"SELECT COUNT(*) FROM Tasks WHERE Id={batchSkipExisting.TaskId} AND Status IN ('Completed','Failed')") == 1;
            });

            ImageTaskLaunchResult forcedBypassSkip = await generator.EnqueueAsync(11, "Screenshot", force: true);
            await WaitUntilAsync(async () => {
                await using SqliteConnection check = await Open();
                return await Scalar(check, $"SELECT COUNT(*) FROM Tasks WHERE Id={forcedBypassSkip.TaskId} AND Status IN ('Completed','Failed')") == 1;
            });

            await using (SqliteConnection verify2 = await Open()) {
                Assert.Equal("Completed", await Text(verify2, $"SELECT Status FROM Tasks WHERE Id={batchSkipExisting.TaskId}"));
                Assert.Contains("已有截图", await Text(verify2, $"SELECT ResultSummary FROM Tasks WHERE Id={batchSkipExisting.TaskId}") ?? "");
                // Forced task bypassed SkipWhenScreenshotsExist and proceeded to FFmpeg lookup (which fails here because test sandbox has no ffmpeg.exe).
                Assert.Equal("Failed", await Text(verify2, $"SELECT Status FROM Tasks WHERE Id={forcedBypassSkip.TaskId}"));
            }
        } finally {
            cts.Cancel();
            await generator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task LocalRecommendedScreenshotCanResolveAsPosterSource()
    {
        string screenshot = Path.Combine(root, "recommended.jpg");
        await File.WriteAllBytesAsync(screenshot, CreatePng(320, 180, SKColors.Teal));
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CoverSource,CreatedAt,UpdatedAt) VALUES(1,'','Local',0,0,'pending','Test','Screenshot',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(1,'Screenshot',$path,1,'FFmpeg','Generated',1,'Valid',$at,$at)", ("$path", screenshot), ("$at", at));
        }

        var assets = new ImageAssetService(Database, ImageRoot);
        ImageAssetContent? resolved = await assets.ResolveMovieAsync(1, "original", "poster");

        Assert.NotNull(resolved);
        Assert.Equal(screenshot, resolved!.Path);

        string preview = Path.Combine(root, "preview.jpg");
        await File.WriteAllBytesAsync(preview, CreatePng(320, 180, SKColors.Purple));
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(1,'Preview',$path,0,'Provider','Provider',0,'Valid',$at,$at)", ("$path", preview), ("$at", at));
        }
        resolved = await assets.ResolveMovieAsync(1, "original", "poster");
        Assert.NotNull(resolved);
        Assert.Equal(preview, resolved!.Path);
    }

    [Fact]
    public async Task GeneratedCoverIsFallbackToFormalPosterAndInvalidatesWhenVideoChanges()
    {
        string video = Path.Combine(root, "fallback.mp4");
        string generated = Path.Combine(ImageRoot, "Cache", "GeneratedCovers", "1", "cover.jpg");
        string poster = Path.Combine(root, "poster.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(generated)!);
        await File.WriteAllBytesAsync(video, [1, 2, 3, 4]);
        await File.WriteAllBytesAsync(generated, CreatePng(320, 180, SKColors.Teal));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 1, "FALLBACK-001", "Fallback");
            FileInfo info = new(video); string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO GeneratedCoverInfo(MovieId,SourceVideoPath,SourceVideoSize,SourceVideoModifiedTime,GeneratedCoverPath,FramePosition,Score,CreatedAt) VALUES(1,$video,$size,$modified,$cover,12.5,80,$at)",
                ("$video", video), ("$size", info.Length), ("$modified", info.LastWriteTimeUtc.Ticks.ToString()), ("$cover", generated), ("$at", at));
        }

        var resolver = new CoverResolver(Database);
        Assert.Equal(generated, (await resolver.ResolveAsync(1))!.Path);

        await File.WriteAllBytesAsync(poster, CreatePng(200, 300, SKColors.Orange));
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(1,'Poster',$path,1,'Provider','Provider',0,0,'Valid',$at,$at)", ("$path", poster), ("$at", at));
        }
        Assert.Equal(poster, (await resolver.ResolveAsync(1))!.Path);

        await using (SqliteConnection connection = await Open()) await Execute(connection, "DELETE FROM Images WHERE MovieId=1");
        await using (FileStream append = new(video, FileMode.Append, FileAccess.Write, FileShare.None)) await append.WriteAsync(new byte[] { 5 });
        Assert.Null(await new CoverResolver(Database).ResolveAsync(1));
    }

    [Fact]
    public async Task GeneratedCoverScreenshotPoolReplacesOnlyItsOwnDetailScreenshots()
    {
        await using (SqliteConnection connection = await Open()) await InsertMovie(connection, 1, "POOL-001", "Pool");
        string first = Path.Combine(root, "still-01.jpg");
        string second = Path.Combine(root, "still-02.jpg");
        string replacement = Path.Combine(root, "still-next.jpg");
        await File.WriteAllBytesAsync(first, CreatePng(320, 180, SKColors.Teal));
        await File.WriteAllBytesAsync(second, CreatePng(320, 180, SKColors.Purple));
        await File.WriteAllBytesAsync(replacement, CreatePng(320, 180, SKColors.Orange));

        var images = new ImageWorkflowService(Database, ImageRoot, Resolver());
        await images.ReplaceGeneratedScreenshotsAsync(1, [first, second], first);
        await images.ReplaceGeneratedScreenshotsAsync(1, [replacement], replacement);

        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=1 AND ImageType='Screenshot' AND SourceProvider='GeneratedCover'"));
        Assert.Equal(replacement, await Text(verify, "SELECT FilePath FROM Images WHERE MovieId=1 AND ImageType='Screenshot' AND SourceProvider='GeneratedCover' AND IsPrimary=1"));
    }

    [Fact]
    public async Task ScreenshotPoolSettingsMigrateLegacyDefaultsWithoutOverwritingNewCustomValues()
    {
        var settings = new FfmpegPluginSettingsService(Database);
        FfmpegPluginSettingsDto defaults = await settings.ReadAsync();
        Assert.Equal(30, defaults.CandidateCount);
        Assert.Equal(12, defaults.RetainedCount);
        Assert.Equal(1, defaults.ParallelCount);

        await using (SqliteConnection connection = await Open()) {
            string legacy = System.Text.Json.JsonSerializer.Serialize(new {
                ExecutablePath = "", ThreadCount = 1, ParallelCount = 0, AutoScreenshotAfterLocalImport = false, SkipWhenScreenshotsExist = true,
                CandidateCount = 12, RetainedCount = 8, MaximumAttempts = 30, SkipStartValue = 5, SkipStartUnit = "Percent",
                SkipEndValue = 10, SkipEndUnit = "Percent", FilterNoPerson = true, FilterBlackFrames = true,
                FilterDarkFrames = true, FilterBlurredFrames = true, FilterDuplicateFrames = true,
            });
            await Execute(connection, "INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES('plugins.ffmpeg.settings',$value,'json',$at)", ("$value", legacy), ("$at", DateTimeOffset.UtcNow.ToString("O")));
        }
        FfmpegPluginSettingsDto migrated = await settings.ReadAsync();
        Assert.Equal(30, migrated.CandidateCount);
        Assert.Equal(12, migrated.RetainedCount);
        Assert.Equal(1, migrated.ParallelCount);
        FfmpegPluginSettingsDto custom = await settings.SaveAsync(migrated with { CandidateCount = 20, RetainedCount = 6 });
        Assert.Equal(20, custom.CandidateCount);
        Assert.Equal(6, custom.RetainedCount);
        Assert.Equal(1, custom.ParallelCount);
        Assert.Equal(5, FfmpegPluginSettingsService.Normalize(custom with { ParallelCount = 99 }).ParallelCount);
        Assert.Equal(1, FfmpegPluginSettingsService.Normalize(custom with { ParallelCount = 0 }).ParallelCount);
    }

    [Fact]
    public async Task ScreenshotCanBecomePersistentWallAndDetailDisplayWithoutRemovingOriginal()
    {
        string source = Path.Combine(root, "selected-screenshot.png");
        await File.WriteAllBytesAsync(source, CreatePng(320, 180, SKColors.Orange));
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 8, "LOCAL-008", "Local");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(8,8,'Screenshot',$path,1,'GeneratedCover','Generated',0,1,'Valid',$at,$at)", ("$path", source), ("$at", at));
        }

        ImageWorkflowService service = new(Database, ImageRoot, Resolver());
        ImageDisplaySelectionResult result = await service.SetDisplayFromScreenshotAsync(8, 8, new());

        Assert.True(result.Changed);
        Assert.False(result.RequiresConfirmation);
        Assert.True(File.Exists(source));
        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=8 AND ImageType='Screenshot'"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=8 AND ImageType='GeneratedCard' AND SourceProvider='ManualDisplay' AND Ownership='User' AND IsLocked=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=8 AND ImageType='Fanart' AND SourceProvider='ManualDisplay' AND Ownership='User' AND IsLocked=1"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=8 AND ImageType='Preview'"));
        Assert.Equal("Manual", (await new CoverResolver(Database).ResolveAsync(8))?.Source);
    }

    [Fact]
    public async Task ScreenshotDisplaySelectionCanSetWallAndDetailCoversIndependently()
    {
        string shotWall = Path.Combine(root, "shot-wall.png");
        string shotDetail = Path.Combine(root, "shot-detail.png");
        await File.WriteAllBytesAsync(shotWall, CreatePng(320, 180, SKColors.Orange));
        await File.WriteAllBytesAsync(shotDetail, CreatePng(640, 360, SKColors.Teal));
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 88, "LOCAL-088", "Local");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(881,88,'Screenshot',$wall,1,'FFmpeg','Generated',0,1,'Valid',$at,$at),(882,88,'Screenshot',$detail,0,'FFmpeg','Generated',0,1,'Valid',$at,$at)", ("$wall", shotWall), ("$detail", shotDetail), ("$at", at));
        }

        ImageWorkflowService service = new(Database, ImageRoot, Resolver());
        ImageDisplaySelectionResult wallResult = await service.SetDisplayFromScreenshotAsync(88, 881, new(Confirmed: true, Target: "wall"));
        Assert.True(wallResult.Changed);
        await using (SqliteConnection verify = await Open()) {
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=88 AND ImageType='GeneratedCard' AND SourceProvider='ManualDisplay'"));
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=88 AND ImageType='Fanart' AND SourceProvider='ManualDisplay'"));
        }

        ImageDisplaySelectionResult detailResult = await service.SetDisplayFromScreenshotAsync(88, 882, new(Confirmed: true, Target: "detail"));
        Assert.True(detailResult.Changed);
        await using (SqliteConnection verify = await Open()) {
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=88 AND ImageType='GeneratedCard' AND SourceProvider='ManualDisplay'"));
            Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=88 AND ImageType='Fanart' AND SourceProvider='ManualDisplay'"));
            Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=88 AND ImageType='Preview'"));
        }
        await using ImageAssetService assets = new(Database, ImageRoot);
        ImageAssetContent? detailCover = await assets.ResolveMovieAsync(88, "original", "fanart");
        Assert.NotNull(detailCover);
        Assert.Contains("Fanart", detailCover!.Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExistingScreenshotSelectionSkipsMissingFilesAndDoesNotCreateTask()
    {
        string source = Path.Combine(root, "existing-screenshot.png");
        await File.WriteAllBytesAsync(source, CreatePng(320, 180, SKColors.Orange));
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 81, "LOCAL-081", "Local");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(810,81,'Screenshot',$missing,1,'FFmpeg','Generated',0,1,'Valid',$at,$at),(811,81,'Screenshot',$path,0,'FFmpeg','Generated',0,1,'Valid',$at,$at)", ("$missing", Path.Combine(root, "missing.png")), ("$path", source), ("$at", at));
        }

        ImageWorkflowService service = new(Database, ImageRoot, Resolver());
        ImageDisplaySelectionResult? result = await service.SelectExistingScreenshotAsDisplayAsync(81);

        Assert.NotNull(result);
        Assert.True(result!.Changed);
        await using SqliteConnection verify = await Open();
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE CurrentMovieId=81 AND TaskType IN ('Screenshot','GeneratedCover')"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=81 AND ImageType='GeneratedCard' AND SourceProvider='ManualDisplay'"));
    }

    [Fact]
    public async Task ExistingScreenshotSelectionReturnsNullWhenNoFileExists()
    {
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 82, "LOCAL-082", "Local");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(820,82,'Screenshot',$missing,1,'FFmpeg','Generated',0,1,'Valid',$at,$at)", ("$missing", Path.Combine(root, "missing-only.png")), ("$at", at));
        }

        ImageWorkflowService service = new(Database, ImageRoot, Resolver());
        Assert.Null(await service.SelectExistingScreenshotAsDisplayAsync(82));
    }

    [Fact]
    public async Task ProviderBackedStandardMovieRequiresConfirmationBeforeDisplayOverride()
    {
        string source = Path.Combine(root, "provider-screenshot.png");
        await File.WriteAllBytesAsync(source, CreatePng(320, 180, SKColors.CadetBlue));
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 9, "STD-009", "Standard");
            await Execute(connection, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType) VALUES(1,'Standard',1,0,$at,$at,'Standard')", ("$at", at));
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(9,1,$path,$path,'STD-009.mp4',1,'Video','Test',1,'Present',$at,$at)", ("$path", source), ("$at", at));
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(90,9,'Poster',$path,1,'MetaTube','Provider',0,0,'Valid',$at,$at),(91,9,'Screenshot',$path,1,'GeneratedCover','Generated',0,1,'Valid',$at,$at)", ("$path", source), ("$at", at));
        }

        ImageWorkflowService service = new(Database, ImageRoot, Resolver());
        ImageDisplaySelectionResult pending = await service.SetDisplayFromScreenshotAsync(9, 91, new());
        ImageDisplaySelectionResult applied = await service.SetDisplayFromScreenshotAsync(9, 91, new(true));

        Assert.True(pending.RequiresConfirmation);
        Assert.False(pending.Changed);
        Assert.True(applied.Changed);
    }

    [Fact]
    public async Task ScreenshotCanBePromotedToUserLockedStillWithoutConfirmationAndDeduplicatesByHash()
    {
        string source = Path.Combine(root, "still-source.png");
        await File.WriteAllBytesAsync(source, CreatePng(400, 225, SKColors.MediumPurple));
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 95, "STD-095", "Standard");
            await Execute(connection, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType) VALUES(1,'Standard',1,0,$at,$at,'Standard')", ("$at", at));
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(95,1,$path,$path,'STD-095.mp4',1,'Video','Test',1,'Present',$at,$at)", ("$path", source), ("$at", at));
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ValidationStatus,CreatedAt,UpdatedAt) VALUES(950,95,'Poster',$path,1,'MetaTube','Provider',0,0,'Valid',$at,$at),(951,95,'Screenshot',$path,1,'FFmpeg','Generated',0,1,'Valid',$at,$at)", ("$path", source), ("$at", at));
        }

        ImageWorkflowService service = new(Database, ImageRoot, Resolver());
        ImageDisplaySelectionResult first = await service.SetDisplayFromScreenshotAsync(95, 951, new(Confirmed: false, Target: "still"));
        ImageDisplaySelectionResult duplicate = await service.SetDisplayFromScreenshotAsync(95, 951, new(Confirmed: false, Target: "still"));

        Assert.True(first.Changed);
        Assert.False(first.RequiresConfirmation);
        Assert.False(duplicate.Changed);
        Assert.Contains("无需重复添加", duplicate.Message);
        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=95 AND ImageType='Preview' AND SourceProvider='ManualStill' AND Ownership='User' AND IsLocked=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=95 AND ImageType='Screenshot'"));
    }

    [Fact]
    public void GeneratedCoverScoreRewardsFacesButBlackFramesAreRejectedByThreshold()
    {
        var quality = new ScreenshotQuality(.50, .10, .10, 0);
        double withoutFace = GeneratedCoverTaskService.Score(quality, new([], "test"));
        double withFace = GeneratedCoverTaskService.Score(quality, new([new FaceRectangle(.25, .2, .35, .4, .95)], "test"));
        Assert.True(withFace > withoutFace);
        Assert.True(new ScreenshotQuality(.02, .90, .10, 0).BlackRatio >= .85);
    }

    [Fact]
    public async Task GeneratedCoverFallsBackWhenYuNetIsUnavailable()
    {
        var warnings = new List<string>();
        (FaceDetectionResult first, bool available) = await GeneratedCoverTaskService.DetectFacesOrFallbackAsync(
            new UnavailableFaceDetection(), "candidate.jpg", true,
            (warning, _) => { warnings.Add(warning); return Task.CompletedTask; }, CancellationToken.None);
        (FaceDetectionResult second, bool stillAvailable) = await GeneratedCoverTaskService.DetectFacesOrFallbackAsync(
            new UnavailableFaceDetection(), "candidate-2.jpg", available,
            (warning, _) => { warnings.Add(warning); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Empty(first.Faces);
        Assert.Empty(second.Faces);
        Assert.False(available);
        Assert.False(stillAvailable);
        Assert.Single(warnings);
        Assert.Contains("继续使用基础截图评分", warnings[0]);
        Assert.True(GeneratedCoverTaskService.Score(new ScreenshotQuality(.50, .10, .10, 0), first) > 0);
    }

    [Fact]
    public void GeneratedCoverCaptureDisablesInputAndLimitsDiagnosticOutput()
    {
        ProcessStartInfo startInfo = GeneratedCoverTaskService.CreateCaptureStartInfo("ffmpeg.exe", @"Z:\media\movie.mp4", @"D:\cache\candidate.jpg", 12.5);
        string[] arguments = startInfo.ArgumentList.ToArray();

        Assert.True(startInfo.RedirectStandardError);
        Assert.False(startInfo.UseShellExecute);
        Assert.Contains("-nostdin", arguments);
        Assert.Contains("-loglevel", arguments);
        Assert.Contains("error", arguments);
        Assert.True(Array.IndexOf(arguments, "-ss") < Array.IndexOf(arguments, "-i"));
    }

    [Fact]
    public void GeneratedCoverDiagnosticRemovesFullPathsAndBoundsLength()
    {
        string video = @"Z:\private\movie.mp4";
        string output = @"D:\cache\candidate.jpg";
        string result = GeneratedCoverTaskService.SummarizeFfmpegError($"{video} {output} {new string('x', 800)}", video, output);

        Assert.DoesNotContain(@"Z:\private", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"D:\cache", result, StringComparison.OrdinalIgnoreCase);
        Assert.True(result.Length <= 509);
    }

    [Fact]
    public async Task GeneratedCoverQueuesOneHundredMoviesWithoutDuplicateTasks()
    {
        string video = Path.Combine(root, "queue.mp4");
        await File.WriteAllBytesAsync(video, [1, 2, 3, 4]);
        await using (SqliteConnection connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            for (int id = 1; id <= 100; id++) {
                await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES($id,$code,$code,0,0,'pending','Test',$at,$at)", ("$id", id), ("$code", $"QUEUE-{id:000}"), ("$at", at));
                await Execute(connection, "INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,Extension,MediaType,SourceType,FileSize,ExistsState,IsPrimary,CreatedAt,UpdatedAt) VALUES($movie,$path,$path,'queue.mp4','.mp4','Video','Test',4,'Exists',1,$at,$at)", ("$movie", id), ("$path", video), ("$at", at));
            }
        }
        var service = new GeneratedCoverTaskService(Database, ImageRoot, new CoverResolver(Database), new GeneratedCoverSettingsService(Database), new FfmpegLocator(Database, root), new TaskLogService(Database), new FakeFaceDetection());
        Assert.Equal(100, await service.EnqueueEligibleAsync(new(true, false, true, "All")));
        Assert.Equal(0, await service.EnqueueEligibleAsync(new(true, false, true, "All")));
        await using SqliteConnection verify = await Open();
        Assert.Equal(100, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='GeneratedCover' AND Status='Pending'"));
    }

    [Fact]
    public async Task GeneratedCoverCancellationMarksTheTaskTerminal()
    {
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 1, "CANCEL-001", "Cancel");
            await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CurrentMovieId,CreatedAt,UpdatedAt) VALUES(1,'GeneratedCover','Running','Running',20,1,0,'{}',1,$at,$at)", ("$at", at));
        }
        var service = new GeneratedCoverTaskService(Database, ImageRoot, new CoverResolver(Database), new GeneratedCoverSettingsService(Database), new FfmpegLocator(Database, root), new TaskLogService(Database), new FakeFaceDetection());

        TaskMutationResult result = await service.CancelAsync(1);

        Assert.Equal("Cancelled", result.Status);
        await using SqliteConnection verify = await Open();
        Assert.Equal("Cancelled", await Text(verify, "SELECT Status FROM Tasks WHERE Id=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT CancellationRequested FROM Tasks WHERE Id=1"));
    }

    [Fact]
    public void ScreenshotQualityAnalyzerComputesMultiDimensionalSimilarityAndYuNetFaceBonus()
    {
        string sceneA1 = Path.Combine(root, "scene-a1.png");
        string sceneA2 = Path.Combine(root, "scene-a2.png");
        string sceneB = Path.Combine(root, "scene-b.png");
        using (var bmpA1 = new SKBitmap(160, 90)) {
            using var canvas = new SKCanvas(bmpA1);
            canvas.Clear(new SKColor(28, 74, 156));
            using var paint = new SKPaint { Color = new SKColor(232, 184, 110) };
            canvas.DrawRect(40, 20, 70, 50, paint);
            using var img = SKImage.FromBitmap(bmpA1);
            File.WriteAllBytes(sceneA1, img.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        }
        using (var bmpA2 = new SKBitmap(160, 90)) {
            using var canvas = new SKCanvas(bmpA2);
            canvas.Clear(new SKColor(32, 78, 160));
            using var paint = new SKPaint { Color = new SKColor(235, 188, 112) };
            canvas.DrawRect(42, 21, 70, 50, paint);
            using var img = SKImage.FromBitmap(bmpA2);
            File.WriteAllBytes(sceneA2, img.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        }
        using (var bmpB = new SKBitmap(160, 90)) {
            using var canvas = new SKCanvas(bmpB);
            canvas.Clear(new SKColor(18, 128, 48));
            using var paint = new SKPaint { Color = new SKColor(240, 240, 240) };
            canvas.DrawCircle(130, 68, 18, paint);
            using var img = SKImage.FromBitmap(bmpB);
            File.WriteAllBytes(sceneB, img.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        }

        ScreenshotQuality qA1 = ScreenshotQualityAnalyzer.Analyze(sceneA1);
        ScreenshotQuality qA2 = ScreenshotQualityAnalyzer.Analyze(sceneA2);
        ScreenshotQuality qB = ScreenshotQualityAnalyzer.Analyze(sceneB);

        Assert.NotNull(qA1.ColorHistogram);
        Assert.Equal(48, qA1.ColorHistogram!.Length);
        Assert.NotNull(qA1.StructureVector);
        Assert.Equal(256, qA1.StructureVector!.Length);
        Assert.True(ScreenshotQualityAnalyzer.IsNearDuplicate(qA1, qA2));
        Assert.False(ScreenshotQualityAnalyzer.IsNearDuplicate(qA1, qB));
        Assert.True(ScreenshotQualityAnalyzer.VisualSimilarity(qA1, qA2) > ScreenshotQualityAnalyzer.VisualSimilarity(qA1, qB));

        var person = new PersonDetectionResult(true, true, 1, 0.18, 0.1, 0.85, "yolo");
        var centeredFace = new FaceDetectionResult([new FaceRectangle(0.40, 0.22, 0.22, 0.28, 0.92)], "yunet");
        Assert.True(ImageGenerationTaskService.Score(qA1, person, centeredFace) > ImageGenerationTaskService.Score(qA1, person, null));
    }

    [Fact]
    public async Task ManualDisplayCoversBumpCoverVersionAndRespectDetailVsWallPriority()
    {
        string fanartPath = Path.Combine(ImageRoot, "fanart-77.jpg");
        string manualDetailPath = Path.Combine(ImageRoot, "detail-77.jpg");
        Directory.CreateDirectory(ImageRoot);
        await File.WriteAllBytesAsync(fanartPath, CreatePng(120, 80, SKColors.Blue));
        await File.WriteAllBytesAsync(manualDetailPath, CreatePng(120, 80, SKColors.Green));

        await using (SqliteConnection db = await Open()) {
            await InsertMovie(db, 77, "HERO-77", "Hero");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(db, "INSERT INTO Images(MovieId,ImageType,FilePath,SourceProvider,IsPrimary,FileSize,CreatedAt,UpdatedAt) VALUES(77,'Fanart',$f,'TMDb',1,10,$at,$at),(77,'Fanart',$d,'ManualDisplay',0,12,$at,$at)",
                ("$f", fanartPath), ("$d", manualDetailPath), ("$at", at));
        }

        ImageAssetContent? resolved = await new ImageAssetService(Database, ImageRoot).ResolveMovieAsync(77, "original", "fanart");
        Assert.NotNull(resolved);
        Assert.Equal(manualDetailPath, resolved!.Path);

        MovieDetailDto? detail = await ProductReader.ReadMovieAsync(Database, "http://localhost", 77);
        Assert.NotNull(detail);
        Assert.Contains("&v=", detail!.CoverUrl);
    }

    [Fact]
    public void FfmpegSettingsCapTotalThreadsAcrossParallelTasks()
    {
        for (int parallel = 1; parallel <= 5; parallel++)
        {
            var dto = FfmpegPluginSettingsDto.Default with { ParallelCount = parallel };
            Assert.True(dto.EffectiveThreadsPerProcess >= 1);
            Assert.True(dto.EffectiveThreadsPerProcess * dto.ParallelCount <= Math.Max(dto.ParallelCount, dto.ThreadCount));
        }
    }

    [Fact]
    public async Task CardThumbnailV6PreservesCrispLandscapeAndPortraitDimensionsWithoutUpscaling()
    {
        Assert.Equal((800, 538), ImageAssetService.ComputeCardThumbnailSize(800, 538));
        Assert.Equal((952, 640), ImageAssetService.ComputeCardThumbnailSize(1600, 1076));
        Assert.Equal((960, 540), ImageAssetService.ComputeCardThumbnailSize(1920, 1080));
        Assert.Equal((640, 960), ImageAssetService.ComputeCardThumbnailSize(1000, 1500));
        Assert.Equal((360, 540), ImageAssetService.ComputeCardThumbnailSize(360, 540));

        string source = Path.Combine(root, "MediaStorage", "Covers", "V6-CRISP", "cover.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, CreatePng(1600, 1076, SKColors.SteelBlue));
        await using (SqliteConnection connection = await Open()) {
            await InsertMovie(connection, 88, "V6-CRISP", "Crisp");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Images(Id,MovieId,ImageType,FilePath,ContentType,IsPrimary,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ValidationStatus) VALUES(88,88,'Poster',$path,'image/png',1,$at,$at,'Provider',0,0,'Valid')", ("$path", source), ("$at", at));
        }

        ImageAssetContent? thumbnail = await new ImageAssetService(Database, ImageRoot).ResolveMovieAsync(88, "thumbnail");
        Assert.NotNull(thumbnail);
        Assert.Contains("-card-v6-w640.jpg", thumbnail!.Path, StringComparison.OrdinalIgnoreCase);
        using SKBitmap? decoded = SKBitmap.Decode(thumbnail.Path);
        Assert.NotNull(decoded);
        Assert.Equal(952, decoded!.Width);
        Assert.Equal(640, decoded.Height);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    [InlineData(8, 4)]
    [InlineData(12, 6)]
    [InlineData(16, 8)]
    [InlineData(32, 8)]
    public void ComputeSkiaConcurrencyScalesWithCoresAndCapsAtEight(int processorCount, int expected)
    {
        Assert.Equal(expected, ImageAssetService.ComputeSkiaConcurrency(processorCount));
    }

    [Fact]
    public async Task UserUploadedScreenshotsArePinnedFirstAndProtectedFromGeneratedScreenshotReplacement()
    {
        await using (SqliteConnection connection = await Open()) await InsertMovie(connection, 95, "CAP-095", "Capture Pin Test");
        string gen1 = Path.Combine(root, "gen-01.jpg");
        string gen2 = Path.Combine(root, "gen-02.jpg");
        string genNext = Path.Combine(root, "gen-next.jpg");
        string manual1 = Path.Combine(root, "manual-01.jpg");
        string manual2 = Path.Combine(root, "manual-02.jpg");
        await File.WriteAllBytesAsync(gen1, CreatePng(320, 180, SKColors.Navy));
        await File.WriteAllBytesAsync(gen2, CreatePng(320, 180, SKColors.Teal));
        await File.WriteAllBytesAsync(genNext, CreatePng(320, 180, SKColors.Purple));
        await File.WriteAllBytesAsync(manual1, CreatePng(320, 180, SKColors.Orange));
        await File.WriteAllBytesAsync(manual2, CreatePng(320, 180, SKColors.Crimson));

        var workflow = new ImageWorkflowService(Database, ImageRoot, Resolver());
        await workflow.ReplaceGeneratedScreenshotsAsync(95, [gen1, gen2], gen1);
        await workflow.ReplaceAsync(95, "Screenshot", manual1);
        await workflow.ReplaceAsync(95, "Screenshot", manual2);

        // Even after regenerating automated screenshots, user-locked screenshots remain intact and pinned first.
        await workflow.ReplaceGeneratedScreenshotsAsync(95, [genNext], genNext);

        await using ImageAssetService assetService = new(Database, ImageRoot);
        ImageAssetDto[] shots = (await assetService.ReadMovieAssetsAsync(95, "http://localhost"))
            .Where(asset => asset.Type == "Screenshot")
            .ToArray();

        Assert.Equal(3, shots.Length);
        Assert.True(shots[0].Locked);
        Assert.Equal("User", shots[0].Ownership);
        Assert.True(shots[1].Locked);
        Assert.Equal("User", shots[1].Ownership);
        Assert.True(shots[0].Id > shots[1].Id);
        Assert.False(shots[2].Locked);
        Assert.Equal("GeneratedCover", shots[2].Provider);
        Assert.True(shots[2].Primary);
    }

    public Task DisposeAsync() { try { Directory.Delete(root, true); } catch { } return Task.CompletedTask; }
    private MediaStoragePathResolver Resolver() => new(Database, root);
    private async Task<SqliteConnection> Open() { var connection = new SqliteConnection($"Data Source={Database}"); await connection.OpenAsync(); return connection; }
    private static Task InsertMovie(SqliteConnection connection, long id, string code, string title)
    {
        string at = DateTimeOffset.UtcNow.ToString("O");
        return Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES($id,$code,$title,0,0,'pending','Test',$at,$at)", ("$id", id), ("$code", code), ("$title", title), ("$at", at));
    }
    private static async Task Execute(SqliteConnection connection, string sql, params (string, object?)[] values) { await using var command=connection.CreateCommand();command.CommandText=sql;foreach((string name,object? value) in values)command.Parameters.AddWithValue(name,value??DBNull.Value);await command.ExecuteNonQueryAsync(); }
    private static async Task<long> Scalar(SqliteConnection connection, string sql) { await using var command=connection.CreateCommand();command.CommandText=sql;return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L); }
    private static async Task<string?> Text(SqliteConnection connection, string sql) { await using var command=connection.CreateCommand();command.CommandText=sql;return (await command.ExecuteScalarAsync())?.ToString(); }
    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5)) {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("Background database write did not complete in time.");
    }
    private static byte[] CreatePng(int width, int height, SKColor color) { using var bitmap=new SKBitmap(width,height);using(var canvas=new SKCanvas(bitmap)){canvas.Clear(color);}using SKImage image=SKImage.FromBitmap(bitmap);using SKData data=image.Encode(SKEncodedImageFormat.Png,100);return data.ToArray(); }

    private sealed class FakeHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(response), disposeHandler: true);
        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response(request));
        }
    }
    private sealed class FakeFaceDetection : IFaceDetectionService { public Task<FaceDetectionResult> DetectAsync(string imagePath, CancellationToken token = default) => Task.FromResult(new FaceDetectionResult([], "test")); }
    private sealed class CountingFaceDetection : IFaceDetectionService
    {
        public int Calls;
        public async Task<FaceDetectionResult> DetectAsync(string imagePath, CancellationToken token = default)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(40, token);
            return new FaceDetectionResult([], "test");
        }
    }
    private sealed class UnavailableFaceDetection : IFaceDetectionService { public Task<FaceDetectionResult> DetectAsync(string imagePath, CancellationToken token = default) => throw new FileNotFoundException("AI model is unavailable: face-detection-yunet"); }
    private sealed class FailingFaceDetection : IFaceDetectionService { public Task<FaceDetectionResult> DetectAsync(string imagePath, CancellationToken token = default) => throw new InvalidDataException("test face decode failure"); }
    private sealed class BlockingFaceDetection : IFaceDetectionService
    {
        public async Task<FaceDetectionResult> DetectAsync(string imagePath, CancellationToken token = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new FaceDetectionResult([], "test");
        }
    }
    private sealed class SlowFaceDetection : IFaceDetectionService
    {
        public async Task<FaceDetectionResult> DetectAsync(string imagePath, CancellationToken token = default)
        {
            await Task.Delay(500, token);
            return new FaceDetectionResult([], "test");
        }
    }
}
