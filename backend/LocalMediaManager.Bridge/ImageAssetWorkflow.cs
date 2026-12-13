using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace LocalMediaManager.Bridge;

public sealed record ImageValidationResult(bool Valid, string Status, string? ContentType, int Width, int Height,
    long FileSize, string? Sha256, string? Error);

public sealed class ImageValidationMemo
{
    private readonly object gate = new();
    private readonly Dictionary<string,(ImageValidationResult Value,long Expires)> values = new(StringComparer.OrdinalIgnoreCase);
    private readonly int capacity; private readonly long lifetimeMs;
    public ImageValidationMemo(int capacity = 512, TimeSpan? lifetime = null) { this.capacity=Math.Max(1,capacity); lifetimeMs=(long)(lifetime??TimeSpan.FromSeconds(2)).TotalMilliseconds; }
    public bool TryGet(string path,string? declaredContentType,out ImageValidationResult result,bool verifyDecode=false) { var key=ImageFileValidator.Identity(path,declaredContentType,verifyDecode); lock(gate) { if(values.TryGetValue(key,out var item)&&item.Expires>Environment.TickCount64){result=item.Value;return true;} values.Remove(key); result=null!; return false; } }
    public void Set(string path,string? declaredContentType,ImageValidationResult result,bool verifyDecode=false) { if(!result.Valid)return; var key=ImageFileValidator.Identity(path,declaredContentType,verifyDecode); lock(gate){long now=Environment.TickCount64;if(!values.ContainsKey(key)&&values.Count>=capacity){foreach(var expired in values.Where(x=>x.Value.Expires<=now).Select(x=>x.Key).ToArray())values.Remove(expired);if(values.Count>=capacity)values.Remove(values.MinBy(x=>x.Value.Expires).Key);}values[key]=(result,now+lifetimeMs);} }
}

public sealed record ImageAssetDto(long Id, string Type, string? Url, string Ownership, bool Locked, bool Derived,
    bool Primary, string ValidationStatus, int Width, int Height, long FileSize, string? Provider, string? DownloadedAt, string? Directory,
    string? ThumbnailUrl = null, string? FileHash = null);

public sealed record ImageAssetContent(string Path, string ContentType);
public sealed record ImageAssetStatusDto(long Id, string Type, string Status, string CacheStatus, string? Url, string? Message);
public sealed record ImageCenterStatusDto(long MovieId, long TotalImages, long NormalImages, long MissingImages,
    long InvalidCacheEntries, long FailedImages, IReadOnlyList<ImageAssetStatusDto> Assets);
public sealed record ImageLockCommand(bool Locked);
public sealed record ImageMutationResult(bool Changed, string Message);
public sealed record ImageCachePreview(long Entries, long ExistingEntries, long MissingEntries, long Bytes,
    string ConfirmationToken, IReadOnlyList<string> Warnings);
public sealed record ImageCacheCleanupCommand(string ConfirmationToken);
public sealed record ImageCacheCleanupResult(long DeletedEntries, long DeletedBytes, long FailedEntries, string Message);
public sealed record ImageCacheRebuildLaunchResult(long TaskId, string Status, long TotalItems, string Message);

public static class ImageFileValidator
{
    private static long validationCount;
    private static long hashCount;
    private const long MaximumBytes = 64L * 1024 * 1024;
    private const long MaximumGifBytes = 128L * 1024 * 1024;
    private static readonly HashSet<string> AllowedDeclaredTypes = new(StringComparer.OrdinalIgnoreCase) {
        "image/jpeg", "image/png", "image/webp", "image/gif"
    };

    public static long ValidationCount => Interlocked.Read(ref validationCount);
    public static long HashCount => Interlocked.Read(ref hashCount);
    public static void ResetCounters() { Interlocked.Exchange(ref validationCount, 0); Interlocked.Exchange(ref hashCount, 0); }

    public static async Task<ImageValidationResult> ValidateAsync(string path, string? declaredContentType = null,
        CancellationToken cancellationToken = default, ImageValidationMemo? memo = null, string? precomputedSha256 = null,
        bool allowCdnImageMimeMismatch = false, bool verifyDecode = false)
    {
        if (memo is not null && memo.TryGet(path, declaredContentType, out ImageValidationResult cached, verifyDecode)) {
            PerformanceDiagnosticsRuntime.Service?.Record("Image", "Validate", "IMAGE_VALIDATION_MEMO_HIT", 0, "Reused");
            return cached;
        }
        Interlocked.Increment(ref validationCount);
        bool diagEnabled = PerformanceDiagnosticsRuntime.Service?.Enabled == true;
        long sourceBytes = 0;
        if (diagEnabled) { try { sourceBytes = new FileInfo(path).Length; } catch { } }
        using IDisposable? diagnostics = diagEnabled
            ? PerformanceDiagnosticsRuntime.BeginSpan("Image", "Validate", "IMAGE_FILE_CHECK", null,
                new Dictionary<string, object?> { ["pathKey"] = DiagnosticPathKey(path), ["sourceBytes"] = sourceBytes })
            : null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return Store(new(false, "Missing", null, 0, 0, 0, null, "图片文件不存在。"));

        var file = new FileInfo(path);
        if (file.Length < 32)
            return Store(new(false, "Corrupt", null, 0, 0, file.Length, null, "图片文件过小。"));
        bool maybeGif = path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
            || string.Equals(declaredContentType?.Split(';', 2)[0].Trim(), "image/gif", StringComparison.OrdinalIgnoreCase);
        long preCodecLimit = maybeGif ? MaximumGifBytes : MaximumBytes;
        if (file.Length > preCodecLimit)
            return Store(new(false, "Unsupported", null, 0, 0, file.Length, null,
                maybeGif ? "GIF 动图超过 128 MB 安全限制。" : "图片超过 64 MB 安全限制。"));

        string? normalizedDeclared = declaredContentType?.Split(';', 2)[0].Trim();
        if (allowCdnImageMimeMismatch && normalizedDeclared is not null
            && (normalizedDeclared.Equals("image/jpg", StringComparison.OrdinalIgnoreCase)
                || normalizedDeclared.Equals("image/pjpeg", StringComparison.OrdinalIgnoreCase))) {
            normalizedDeclared = "image/jpeg";
        }
        if (!string.IsNullOrWhiteSpace(normalizedDeclared) && !AllowedDeclaredTypes.Contains(normalizedDeclared))
            return Store(new(false, "Unsupported", normalizedDeclared, 0, 0, file.Length, null,
                $"服务器返回的 MIME 不是图片：{normalizedDeclared}"));

        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using SKCodec? codec = SKCodec.Create(stream);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            return Store(new(false, "Corrupt", normalizedDeclared, 0, 0, file.Length, null,
                "文件头无法识别为有效图片，可能是 HTML 错误页或损坏文件。"));

        string? detected = codec.EncodedFormat switch {
            SKEncodedImageFormat.Jpeg => "image/jpeg",
            SKEncodedImageFormat.Png => "image/png",
            SKEncodedImageFormat.Webp => "image/webp",
            SKEncodedImageFormat.Gif => "image/gif",
            _ => null,
        };
        if (detected is null)
            return Store(new(false, "Unsupported", normalizedDeclared, codec.Info.Width, codec.Info.Height, file.Length, null,
                $"不支持的图片格式：{codec.EncodedFormat}"));
        if (!string.Equals(detected, "image/gif", StringComparison.OrdinalIgnoreCase) && file.Length > MaximumBytes)
            return Store(new(false, "Unsupported", normalizedDeclared, codec.Info.Width, codec.Info.Height, file.Length, null,
                "图片超过 64 MB 安全限制。"));
        if (!string.IsNullOrWhiteSpace(normalizedDeclared) && !string.Equals(normalizedDeclared, detected, StringComparison.OrdinalIgnoreCase)
            && !(allowCdnImageMimeMismatch && AllowedDeclaredTypes.Contains(normalizedDeclared)))
            return Store(new(false, "Corrupt", normalizedDeclared, codec.Info.Width, codec.Info.Height, file.Length, null,
                $"MIME 与文件头不一致：{normalizedDeclared} / {detected}"));

        if (verifyDecode) {
            long pixels = (long)codec.Info.Width * codec.Info.Height;
            if (pixels > 64_000_000)
                return Store(new(false, "Unsupported", normalizedDeclared, codec.Info.Width, codec.Info.Height, file.Length, null,
                    "图片分辨率超过安全解码上限。"));
            var decodeInfo = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            if (pixels <= 25_000_000) {
                using var bitmap = new SKBitmap(decodeInfo);
                SKCodecResult decodeResult = codec.GetPixels(decodeInfo, bitmap.GetPixels());
                if (decodeResult != SKCodecResult.Success)
                    return Store(new(false, "Corrupt", normalizedDeclared, codec.Info.Width, codec.Info.Height, file.Length, null,
                        $"图片像素解码不完整或已损坏：{decodeResult}"));
            } else {
                SKCodecResult scanlineStart = codec.StartScanlineDecode(decodeInfo);
                if (scanlineStart == SKCodecResult.Unimplemented) {
                    using var bitmap = new SKBitmap(decodeInfo);
                    SKCodecResult decodeResult = codec.GetPixels(decodeInfo, bitmap.GetPixels());
                    if (decodeResult != SKCodecResult.Success)
                        return Store(new(false, "Corrupt", normalizedDeclared, codec.Info.Width, codec.Info.Height, file.Length, null,
                            $"图片像素解码不完整或已损坏：{decodeResult}"));
                } else if (scanlineStart != SKCodecResult.Success) {
                    return Store(new(false, "Corrupt", normalizedDeclared, codec.Info.Width, codec.Info.Height, file.Length, null,
                        $"图片像素解码不完整或已损坏：{scanlineStart}"));
                } else {
                    IntPtr row = Marshal.AllocHGlobal(decodeInfo.RowBytes);
                    try {
                        for (int y = 0; y < decodeInfo.Height; y++) {
                            int decodedLines = codec.GetScanlines(row, 1, decodeInfo.RowBytes);
                            if (decodedLines != 1)
                                return Store(new(false, "Corrupt", normalizedDeclared, codec.Info.Width, codec.Info.Height, file.Length, null,
                                    $"图片像素解码不完整或已损坏（第 {y + 1}/{decodeInfo.Height} 行失败）。"));
                        }
                    } finally { Marshal.FreeHGlobal(row); }
                }
            }
        }

        string hash;
        if (!string.IsNullOrWhiteSpace(precomputedSha256)) {
            hash = precomputedSha256;
        } else {
            stream.Position = 0;
            Interlocked.Increment(ref hashCount);
            hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
        }
        return Store(new(true, "Valid", detected, codec.Info.Width, codec.Info.Height, file.Length, hash, null));

        ImageValidationResult Store(ImageValidationResult value) { memo?.Set(path, declaredContentType, value, verifyDecode); return value; }
    }

    internal static string Identity(string path, string? declaredContentType, bool verifyDecode = false)
    {
        string full = Path.GetFullPath(path ?? string.Empty);
        string mode = verifyDecode ? "|decode" : string.Empty;
        try { FileInfo file = new(full); return $"{full}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{declaredContentType}{mode}"; }
        catch { return $"{full}|missing|{declaredContentType}{mode}"; }
    }

    internal static string DiagnosticPathKey(string path)
    {
        string full = Path.GetFullPath(path ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full))).ToLowerInvariant()[..16];
    }
}

public sealed class ImageAssetService(string databasePath, string imageRoot, CoverResolver? coverResolver = null, MainWriter? mainWriter = null) : IAsyncDisposable
{
    internal static int ComputeSkiaConcurrency(int processorCount) =>
        Math.Clamp(processorCount <= 4 ? processorCount : Math.Max(4, processorCount / 2), 2, 8);

    private static readonly SemaphoreSlim SkiaConcurrencyGate = new(ComputeSkiaConcurrency(Environment.ProcessorCount), ComputeSkiaConcurrency(Environment.ProcessorCount));
    private const int ReadOnlyOpenTimeoutSeconds = 2;
    private readonly ImageValidationMemo readValidationMemo = new(capacity: 4096, lifetime: TimeSpan.FromMinutes(5));

    private readonly CoverResolver coverResolver = coverResolver ?? new CoverResolver(databasePath);
    private readonly MainWriter mainWriter = mainWriter ?? new MainWriter();
    private readonly ConcurrentDictionary<string, ThumbnailFlight> thumbnailFlights = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (long RetryAfter, string Reason)> thumbnailFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> thumbnailIssueLogThrottle = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan ThumbnailFailureCooldown = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, Func<CancellationToken, Task>> pendingMetadataWrites = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<string> metadataWriteQueue = Channel.CreateBounded<string>(new BoundedChannelOptions(1024) {
        FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false,
    });
    private readonly object metadataWorkerGate = new();
    private Task? metadataWriteWorker;
    private readonly Channel<CacheRecord> cacheRecordQueue = Channel.CreateBounded<CacheRecord>(new BoundedChannelOptions(1024) {
        FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false,
    });
    private readonly ConcurrentDictionary<string, byte> pendingCacheRecords = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> cacheRecordAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object cacheWriterGate = new();
    private Task? cacheRecordWorker;
    private long cacheRecordTransactions;
    private long cacheRecordLost;
    private long cacheRecordErrors;
    private sealed record CacheRecord(long MovieId, string SourcePath, string Target, ImageValidationResult Result, IDisposable DeletePermit);
    private sealed class ThumbnailFlight(Func<CancellationToken, Task<ImageAssetContent>> factory)
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource cancellation = new();
        private Task<ImageAssetContent>? task;
        private int waiters;
        private bool retired;
        private bool cancellationDisposed;

        public bool TryAcquire() { lock (gate) { if (retired) return false; waiters++; return true; } }
        public Task<ImageAssetContent> GetTask() { lock (gate) return task ??= factory(cancellation.Token); }
        public bool Release() { lock (gate) { if (--waiters != 0) return false; retired = true; return true; } }
        public void CancelWhenUnobserved()
        {
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
            Task<ImageAssetContent>? current;
            lock (gate) current = task;
            if (current is null || current.IsCompleted) DisposeCancellation();
            else _ = current.ContinueWith(_ => cancellation.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        public void DisposeIfCompleted() { lock (gate) if (task?.IsCompleted == true) DisposeCancellation(); }

        private void DisposeCancellation()
        {
            lock (gate) {
                if (cancellationDisposed) return;
                cancellationDisposed = true;
            }
            cancellation.Dispose();
        }
    }
    private sealed class ImageSourceVersionChangedException : IOException { }
    private readonly ConcurrentDictionary<string, bool> columnCache = new(StringComparer.OrdinalIgnoreCase);
    private string CacheRoot => Path.GetFullPath(Path.Combine(imageRoot, ".lmm-cache", "thumbnails"));
    private string AssetThumbCacheRoot => Path.GetFullPath(Path.Combine(imageRoot, ".lmm-cache", "asset-thumbnails"));
    private string ActorThumbCacheRoot => Path.GetFullPath(Path.Combine(imageRoot, ".lmm-cache", "actor-thumbnails"));
    private string SeekPreviewCacheRoot => Path.GetFullPath(Path.Combine(imageRoot, ".lmm-cache", "seek-previews"));
    private const string CardThumbnailCacheKind = "CardThumbnailV6";
    private const int CardThumbnailPortraitWidth = 640;
    private const int CardThumbnailLandscapeMinHeight = 640;
    private const int CardThumbnailMaxWidth = 960;

    public static (int Width, int Height) ComputeCardThumbnailSize(int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return (1, 1);
        int targetWidth;
        if (sourceWidth > sourceHeight) {
            int widthForMinHeight = (int)Math.Round(CardThumbnailLandscapeMinHeight * (sourceWidth / (double)sourceHeight));
            targetWidth = Math.Clamp(widthForMinHeight, CardThumbnailPortraitWidth, CardThumbnailMaxWidth);
        } else {
            targetWidth = CardThumbnailPortraitWidth;
        }
        int width = Math.Min(targetWidth, sourceWidth);
        int height = Math.Max(1, (int)Math.Round(sourceHeight * (width / (double)sourceWidth)));
        return (width, height);
    }
    private static readonly string ActiveImagePredicate = MetadataHealthDefinition.ActiveImageSql();
    // Historical image rows remain valid display sources when their files are
    // present. The active predicate is reserved for health/cleanup statistics.
    private const string DisplayImagePredicate = "FilePath IS NOT NULL AND trim(FilePath)<>''";
    private static readonly string ActiveActorImagePredicate = MetadataHealthDefinition.LegacyPathFilterSql("FilePath");
    private static readonly string ActiveCachePredicate = MetadataHealthDefinition.LegacyPathFilterSql("SourceImagePath");

    public async Task<IReadOnlyList<ImageAssetDto>> ReadMovieAssetsAsync(long movieId, string bridgeUrl,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Id,ImageType,Ownership,IsLocked,IsDerived,IsPrimary,ValidationStatus,
                   COALESCE(Width,0),COALESCE(Height,0),COALESCE(FileSize,0),SourceProvider,DownloadedAt
                   ,FilePath,FileHash
              FROM Images
             WHERE MovieId=$movie AND {DisplayImagePredicate}
             ORDER BY CASE WHEN ImageType='Screenshot' AND (IsLocked=1 OR Ownership='User') THEN 1 ELSE 0 END DESC,
                      IsLocked DESC,IsPrimary DESC,
                      CASE WHEN ImageType='Screenshot' AND (IsLocked=1 OR Ownership='User') THEN -Id ELSE Id END
            """;
        command.Parameters.AddWithValueSafe("$movie", movieId);
        var items = new List<ImageAssetDto>();
        var assetFiles = new List<(string Type, string? FilePath, string? Provider)>();
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken)) {
            while (await reader.ReadAsync(cancellationToken)) {
                long id = reader.GetInt64(0);
                string type = reader.GetString(1);
                string? filePath = reader.IsDBNull(12) ? null : reader.GetString(12);
                string? provider = reader.IsDBNull(10) ? null : reader.GetString(10);
                string? fileHash = reader.IsDBNull(13) ? null : reader.GetString(13);
                assetFiles.Add((type, filePath, provider));
                bool isGif = string.Equals(type, "Gif", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetExtension(filePath ?? string.Empty), ".gif", StringComparison.OrdinalIgnoreCase);
                items.Add(new(id, type, $"{bridgeUrl}/api/image-assets/{id}/content",
                    reader.GetString(2), reader.GetInt64(3) == 1, reader.GetInt64(4) == 1, reader.GetInt64(5) == 1,
                    reader.GetString(6), reader.GetInt32(7), reader.GetInt32(8), reader.GetInt64(9),
                    provider, reader.IsDBNull(11) ? null : reader.GetString(11),
                    filePath is null ? null : Path.GetDirectoryName(filePath),
                    isGif ? null : $"{bridgeUrl}/api/image-assets/{id}/content?variant=thumbnail",
                    fileHash));
            }
        }
        // Validate current files only after closing the reader: a NAS/bind
        // mount probe must not hold a SQLite read snapshot across file IO.
        var evaluated = new List<(ImageAssetDto Item, bool IsUsable, bool IsLegacy)>(items.Count);
        var usableCurrentTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usableLegacyTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var legacyTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < items.Count; i++) {
            ImageAssetDto item = items[i];
            string? filePath = assetFiles[i].FilePath;
            string? provider = assetFiles[i].Provider;
            bool isLegacy = string.Equals(provider, "LegacyFile", StringComparison.OrdinalIgnoreCase);
            bool fileExists = filePath is not null && MediaStoragePathCompatibility.Exists(filePath, imageRoot);
            // A row whose file disappeared must never keep claiming "Valid" to the UI.
            string effectiveStatus = !fileExists ? "Missing" : item.ValidationStatus;
            bool isUsable = fileExists
                && !effectiveStatus.Equals("Corrupt", StringComparison.OrdinalIgnoreCase)
                && !effectiveStatus.Equals("Unsupported", StringComparison.OrdinalIgnoreCase)
                && !effectiveStatus.Equals("Missing", StringComparison.OrdinalIgnoreCase);
            ImageAssetDto dto = item with { ValidationStatus = effectiveStatus };
            if (isLegacy) {
                legacyTypes.Add(dto.Type);
                if (isUsable) usableLegacyTypes.Add(dto.Type);
            } else if (isUsable) {
                usableCurrentTypes.Add(dto.Type);
            }
            evaluated.Add((dto, isUsable, isLegacy));
        }
        return evaluated.Where(entry => {
            if (entry.IsLegacy) return !usableCurrentTypes.Contains(entry.Item.Type);
            if (entry.IsUsable) return true;
            // A broken/missing current-provider row must not shadow a usable
            // current-provider row or a legacy fallback of the same type. Keep
            // it visible with its honest status only when nothing better exists.
            return !usableCurrentTypes.Contains(entry.Item.Type) && !legacyTypes.Contains(entry.Item.Type);
        }).Select(entry => entry.Item).ToArray();
    }

    public async Task<ImageCenterStatusDto> ReadMovieStatusAsync(long movieId, string bridgeUrl,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        var assets = new List<ImageAssetStatusDto>();
        await using (SqliteCommand command = connection.CreateCommand()) {
            command.CommandText = $"""
                SELECT Id,ImageType,FilePath,ValidationStatus
                  FROM Images
                 WHERE MovieId=$movie AND {ActiveImagePredicate}
                 ORDER BY CASE WHEN ImageType='Screenshot' AND (IsLocked=1 OR Ownership='User') THEN 1 ELSE 0 END DESC,
                          IsLocked DESC,IsPrimary DESC,
                          CASE WHEN ImageType='Screenshot' AND (IsLocked=1 OR Ownership='User') THEN -Id ELSE Id END
                """;
            command.Parameters.AddWithValueSafe("$movie", movieId);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                long id = reader.GetInt64(0);
                string type = reader.GetString(1);
                string? path = reader.IsDBNull(2) ? null : reader.GetString(2);
                string validation = reader.GetString(3);
                bool exists = MediaStoragePathCompatibility.Exists(path, imageRoot);
                string status = !exists ? "Missing" : validation is "Corrupt" or "Unsupported" ? "Failed" : "Normal";
                assets.Add(new(id, type, status, "Unknown", $"{bridgeUrl}/api/image-assets/{id}/content",
                    status == "Normal" ? null : exists ? validation : "图片文件缺失"));
            }
        }
        long invalidCache = 0;
        await using (SqliteCommand cache = connection.CreateCommand()) {
            cache.CommandText = $"SELECT CachePath FROM ImageCacheEntries WHERE MovieId=$movie AND {ActiveCachePredicate}";
            cache.Parameters.AddWithValueSafe("$movie", movieId);
            await using SqliteDataReader reader = await cache.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                string path = reader.GetString(0);
                if (!IsInsideCache(path) || !File.Exists(path)) invalidCache++;
            }
        }
        string cacheStatus = invalidCache > 0 ? "Invalid" : "Valid";
        assets = assets.Select(item => item with { CacheStatus = item.Type is "Poster" or "Thumbnail" or "GeneratedCard" ? cacheStatus : "NotCached" }).ToList();
        return new(movieId, assets.Count, assets.LongCount(item => item.Status == "Normal"),
            assets.LongCount(item => item.Status == "Missing"), invalidCache,
            assets.LongCount(item => item.Status == "Failed"), assets);
    }

    public Task<ImageAssetContent?> ResolveMovieAsync(long movieId, string variant, CancellationToken cancellationToken = default) =>
        ResolveMovieAsync(movieId, variant, null, cancellationToken);

    public async Task<ImageAssetContent?> ResolveMovieAsync(long movieId, string variant, string? source,
        CancellationToken cancellationToken = default)
    {
        ImageValidationMemo validationMemo = readValidationMemo;
        string normalized = variant.Equals("thumbnail", StringComparison.OrdinalIgnoreCase) ? "thumbnail" : "original";
        string normalizedSource = NormalizeSource(source);
        if (normalizedSource != "fanart") {
            ResolvedCover? resolved = await coverResolver.ResolveAsync(movieId, cancellationToken, validationMemo,
                includeThumbnailCache: normalized == "thumbnail");
            if (resolved is not null) {
                string? resolvedPath = MediaStoragePathCompatibility.ResolveExistingPath(resolved.Path, imageRoot);
                if (resolvedPath is null) return null;
                if (normalized == "original" || resolved.ImageId is null) return new(resolvedPath, resolved.ContentType!);
                string resolvedFingerprint = resolved.SourceFingerprint ?? string.Empty;
                if (resolvedFingerprint.Length == 0) {
                    ImageValidationResult resolvedValidation = await ImageFileValidator.ValidateAsync(resolvedPath, resolved.ContentType, cancellationToken, validationMemo);
                    if (!resolvedValidation.Valid) return null;
                    resolvedFingerprint = resolvedValidation.Sha256 ?? string.Empty;
                }
                ImageAssetContent? cached;
                try { cached = await ReadCachedAsync(movieId, resolved, cancellationToken, resolvedFingerprint); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is not OutOfMemoryException) {
                    RecordThumbnailIssue(movieId, error.GetType().Name, "source-fallback", "cache-lookup");
                    return await ResolveCurrentSourceFallbackAsync(resolvedPath, cancellationToken);
                }
                if (cached is not null) return cached;
                return await CreateThumbnailOrFallbackAsync(movieId, resolvedPath, resolvedFingerprint, cancellationToken);
            }
        }
        (long Id, string Path, string? ContentType, string ValidationStatus, long FileSize, string? FileHash)? image;
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken))
            image = await ReadBestSourceAsync(connection, movieId, normalized, normalizedSource, cancellationToken);
        if (image is null) return null;
        string? imagePath = MediaStoragePathCompatibility.ResolveExistingPath(image.Value.Path, imageRoot);
        if (imagePath is null) return null;
        bool dbAlreadyValid = string.Equals(image.Value.ValidationStatus, "Valid", StringComparison.OrdinalIgnoreCase)
            && image.Value.FileSize > 0
            && !string.IsNullOrWhiteSpace(image.Value.ContentType)
            && TryMatchFileSize(imagePath, image.Value.FileSize);
        if (normalized == "original" && dbAlreadyValid) return new(imagePath, image.Value.ContentType!);
        string sourceFingerprint;
        string contentType;
        if (dbAlreadyValid && !string.IsNullOrWhiteSpace(image.Value.FileHash)) {
            sourceFingerprint = image.Value.FileHash!;
            contentType = image.Value.ContentType!;
        } else {
            ImageValidationResult validation = await ImageFileValidator.ValidateAsync(imagePath, null, cancellationToken, validationMemo);
            if (!dbAlreadyValid || !validation.Valid || string.IsNullOrWhiteSpace(image.Value.FileHash))
                QueueValidationWrite(image.Value.Id, validation);
            if (!validation.Valid) return null;
            sourceFingerprint = validation.Sha256 ?? string.Empty;
            contentType = validation.ContentType!;
        }
        if (normalized == "original") return new(imagePath, contentType);
        if (!string.IsNullOrWhiteSpace(sourceFingerprint)) {
            ResolvedCover probe = new(image.Value.Path, contentType, normalizedSource, image.Value.Id) { SourceFingerprint = sourceFingerprint };
            try {
                ImageAssetContent? cached = await ReadCachedAsync(movieId, probe, cancellationToken, sourceFingerprint);
                if (cached is not null) return cached;
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException) {
                RecordThumbnailIssue(movieId, error.GetType().Name, "source-fallback", "cache-lookup");
                return new(imagePath, contentType);
            }
        }
        return await CreateThumbnailOrFallbackAsync(movieId, imagePath, sourceFingerprint, cancellationToken);
    }

    public Task<ImageAssetContent?> ResolveAssetAsync(long imageId, CancellationToken cancellationToken = default) =>
        ResolveAssetAsync(imageId, null, cancellationToken);

    public async Task<ImageAssetContent?> ResolveAssetAsync(long imageId, string? variant, CancellationToken cancellationToken = default)
    {
        string? path = null;
        string? provider = null;
        string? currentPaths = null;
        string validationStatus = string.Empty;
        long dbFileSize = 0;
        string? dbContentType = null;
        string currentPredicate = DisplayImagePredicate.Replace("FilePath", "current.FilePath", StringComparison.Ordinal);
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken))
        await using (SqliteCommand command = connection.CreateCommand()) {
            command.CommandText = $"""
                SELECT i.FilePath, COALESCE(i.SourceProvider,''),
                       (SELECT group_concat(current.FilePath, char(31))
                          FROM Images current
                         WHERE current.MovieId=i.MovieId AND current.ImageType=i.ImageType
                           AND COALESCE(current.SourceProvider,'')<>'LegacyFile'
                           AND {currentPredicate}) AS CurrentPaths,
                       COALESCE(i.ValidationStatus,''), COALESCE(i.FileSize,0), COALESCE(i.ContentType,'')
                  FROM Images i
                 WHERE i.Id=$id AND {DisplayImagePredicate}
                """;
            command.Parameters.AddWithValueSafe("$id", imageId);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) {
                path = reader.IsDBNull(0) ? null : reader.GetString(0);
                provider = reader.IsDBNull(1) ? null : reader.GetString(1);
                currentPaths = reader.IsDBNull(2) ? null : reader.GetString(2);
                validationStatus = reader.GetString(3);
                dbFileSize = reader.GetInt64(4);
                dbContentType = reader.GetString(5);
            }
        }
        // A historical row is only a display fallback when no current-provider
        // row has a usable file. The row alone is not enough: the current file
        // may have been deleted while the legacy file is still readable.
        if (string.Equals(provider, "LegacyFile", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(currentPaths)
            && currentPaths.Split((char)31, StringSplitOptions.RemoveEmptyEntries)
                .Any(current => MediaStoragePathCompatibility.ResolveExistingPath(current, imageRoot) is not null))
            return null;
        path = MediaStoragePathCompatibility.ResolveExistingPath(path, imageRoot);
        if (string.IsNullOrWhiteSpace(path)) return null;
        string contentType;
        bool fastValid = string.Equals(validationStatus, "Valid", StringComparison.OrdinalIgnoreCase)
            && dbFileSize > 0
            && !string.IsNullOrWhiteSpace(dbContentType)
            && TryMatchFileSize(path, dbFileSize);
        if (fastValid) {
            contentType = dbContentType!;
        } else {
            ImageValidationResult validation = await ImageFileValidator.ValidateAsync(path, null, cancellationToken, readValidationMemo);
            QueueValidationWrite(imageId, validation);
            if (!validation.Valid) return null;
            contentType = validation.ContentType!;
        }
        if (string.Equals(variant, "thumbnail", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(contentType, "image/gif", StringComparison.OrdinalIgnoreCase))
            return await CreateDerivedPreviewOrFallbackAsync(AssetThumbCacheRoot, $"asset-{imageId}", path, contentType, 640, 82, cancellationToken);
        return new(path, contentType);
    }

    public Task<ImageAssetContent?> ResolveActorAsync(long actorId, CancellationToken cancellationToken = default) =>
        ResolveActorAsync(actorId, null, cancellationToken);

    public async Task<ImageAssetContent?> ResolveActorAsync(long actorId, string? variant, CancellationToken cancellationToken = default)
    {
        // Retry only the database snapshot. Readers/connections are disposed before
        // backoff; filesystem validation and queued writes run once after recovery.
        var row = await SqliteBusyRetry.ExecuteAsync(async token => {
            using var diagnostics = SqliteLockDiagnostics.Begin("ImageAssetService", nameof(ResolveActorAsync), connectionRole: "read");
            try {
                await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
                await using SqliteCommand command = connection.CreateCommand();
                bool hasImageType = await HasColumnCachedAsync(connection, "Images", "ImageType", token);
                bool hasValidation = await HasColumnCachedAsync(connection, "Images", "ValidationStatus", token)
                    && await HasColumnCachedAsync(connection, "Images", "FileSize", token)
                    && await HasColumnCachedAsync(connection, "Images", "ContentType", token);
                string typePredicate = hasImageType ? "ImageType='ActorAvatar'" : "1=1";
                string extraCols = hasValidation ? ", COALESCE(ValidationStatus,''), COALESCE(FileSize,0), COALESCE(ContentType,'')" : ", '', 0, ''";
                command.CommandText = $"SELECT Id,FilePath{extraCols} FROM Images WHERE ActorId=$id AND {typePredicate} AND FilePath IS NOT NULL AND {ActiveActorImagePredicate} ORDER BY IsLocked DESC,IsPrimary DESC,Id LIMIT 1";
                command.Parameters.AddWithValueSafe("$id", actorId);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
                (long Id, string Path, string ValidationStatus, long FileSize, string ContentType)? result = await reader.ReadAsync(token)
                    ? (reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4))
                    : null;
                diagnostics?.Complete("success");
                return result;
            } catch (Exception error) {
                SqliteLockDiagnostics.ObserveException(error, "actor image query");
                diagnostics?.Complete(error is OperationCanceledException ? "cancelled" : "failed");
                throw;
            }
        }, cancellationToken);
        if (row is null) return null;
        (long imageId, string path, string validationStatus, long dbFileSize, string dbContentType) = row.Value;
        path = MediaStoragePathCompatibility.ResolveExistingPath(path, imageRoot) ?? string.Empty;
        if (path.Length == 0) return null;
        string contentType;
        bool fastValid = string.Equals(validationStatus, "Valid", StringComparison.OrdinalIgnoreCase)
            && dbFileSize > 0
            && !string.IsNullOrWhiteSpace(dbContentType)
            && TryMatchFileSize(path, dbFileSize);
        if (fastValid) {
            contentType = dbContentType;
        } else {
            ImageValidationResult validation = await ImageFileValidator.ValidateAsync(path, null, cancellationToken, readValidationMemo);
            QueueValidationWrite(imageId, validation);
            if (!validation.Valid) return null;
            contentType = validation.ContentType!;
        }
        if (string.Equals(variant, "thumbnail", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(contentType, "image/gif", StringComparison.OrdinalIgnoreCase))
            return await CreateDerivedPreviewOrFallbackAsync(ActorThumbCacheRoot, $"actor-{actorId}", path, contentType, 256, 85, cancellationToken);
        return new(path, contentType);
    }

    public async Task<bool> HasActorImageAsync(long actorId, CancellationToken cancellationToken = default)
    {
        HashSet<long> found = await FindActorIdsWithImagesAsync([actorId], cancellationToken);
        return found.Contains(actorId);
    }

    public async Task<HashSet<long>> FindActorIdsWithImagesAsync(IReadOnlyList<long> actorIds, CancellationToken cancellationToken = default)
    {
        var result = new HashSet<long>();
        long[] ids = actorIds.Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0) return result;
        var rows = await SqliteBusyRetry.ExecuteAsync(async token => {
            var list = new List<(long ActorId, string Path)>();
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
            bool hasImageType = await HasColumnCachedAsync(connection, "Images", "ImageType", token);
            string typePredicate = hasImageType ? "ImageType='ActorAvatar'" : "1=1";
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT ActorId, FilePath
                  FROM Images
                 WHERE ActorId IN (SELECT value FROM json_each($ids))
                   AND {typePredicate}
                   AND FilePath IS NOT NULL
                   AND {ActiveActorImagePredicate}
                 ORDER BY ActorId, IsLocked DESC, IsPrimary DESC, Id
                """;
            command.Parameters.AddWithValueSafe("$ids", System.Text.Json.JsonSerializer.Serialize(ids));
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) list.Add((reader.GetInt64(0), reader.GetString(1)));
            return list;
        }, cancellationToken);
        foreach ((long actorId, string filePath) in rows) {
            if (result.Contains(actorId)) continue;
            if (MediaStoragePathCompatibility.ResolveExistingPath(filePath, imageRoot) is not null)
                result.Add(actorId);
        }
        return result;
    }

    public async Task<ImageMutationResult> SetLockAsync(long imageId, bool locked, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "UPDATE Images SET IsLocked=$locked,Ownership=CASE WHEN $locked=1 THEN 'User' ELSE Ownership END,UpdatedAt=$at WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$locked", locked ? 1 : 0);
        command.Parameters.AddWithValueSafe("$at", Now());
        command.Parameters.AddWithValueSafe("$id", imageId);
        int changed = await command.ExecuteNonQueryAsync(cancellationToken);
        if (changed == 0) throw new KeyNotFoundException("图片不存在。");
        return new(true, locked ? "已锁定用户图片，自动同步和缓存重建不会覆盖。" : "已解除图片锁定。");
    }

    public async Task<ImageCachePreview> PreviewCacheCleanupAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        var rows = new List<(long Id, string Path, long Size)>();
        await using (SqliteCommand command = connection.CreateCommand()) {
            command.CommandText = "SELECT Id,CachePath,FileSize FROM ImageCacheEntries ORDER BY Id";
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2)));
        }
        var extraFiles = EnumerateUntrackedDerivedCacheFiles();
        long existing = rows.LongCount(row => IsInsideCache(row.Path) && File.Exists(row.Path)) + extraFiles.Count;
        long bytes = rows.Where(row => IsInsideCache(row.Path) && File.Exists(row.Path)).Sum(row => new FileInfo(row.Path).Length)
            + extraFiles.Sum(file => file.Length);
        string token = CacheToken(rows, extraFiles);
        return new(rows.Count + extraFiles.Count, existing, rows.Count - (existing - extraFiles.Count), bytes, token,
            ["仅删除 .lmm-cache 中可重建的缩略缓存与进度条预览雪碧图，不删除源图、用户图片或智能卡图。"]);
    }

    public async Task<ImageCacheCleanupResult> CleanupCacheAsync(string confirmationToken,
        CancellationToken cancellationToken = default)
    {
        ImageCachePreview preview = await PreviewCacheCleanupAsync(cancellationToken);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(preview.ConfirmationToken), Encoding.UTF8.GetBytes(confirmationToken ?? "")))
            throw new UnauthorizedAccessException("缓存内容已变化，请重新预览后确认。");

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        var rows = new List<(long Id, string Path)>();
        await using (SqliteCommand command = connection.CreateCommand()) {
            command.CommandText = "SELECT Id,CachePath FROM ImageCacheEntries ORDER BY Id";
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) rows.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        long deleted = 0, bytes = 0, failed = 0;
        var deletedIds = new System.Collections.Concurrent.ConcurrentBag<long>();
        if (rows.Count > 0) {
            using IDisposable admission = await MediaMutationGuard.AdmissionAsync(databasePath, false, cancellationToken);
            var protectedPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (await SqlitePriority.TableExistsAsync(connection, "DeleteProtectedPaths", cancellationToken)) {
                await using SqliteCommand pq = connection.CreateCommand();
                pq.CommandText = "SELECT Path FROM DeleteProtectedPaths";
                await using SqliteDataReader preader = await pq.ExecuteReaderAsync(cancellationToken);
                while (await preader.ReadAsync(cancellationToken)) {
                    if (!preader.IsDBNull(0)) protectedPaths.Add(preader.GetString(0));
                }
            }

            await Parallel.ForEachAsync(rows, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken }, async (row, ct) => {
                await Task.CompletedTask;
                try {
                    if (!IsInsideCache(row.Path)) throw new InvalidOperationException("缓存记录超出受控目录。");
                    if (protectedPaths.Count > 0 && MediaMutationGuard.Aliases(row.Path).Any(protectedPaths.Contains))
                        throw new MediaDeletionConflictException("文件受删除任务保护。");
                    if (File.Exists(row.Path)) {
                        long sz = new FileInfo(row.Path).Length;
                        File.Delete(row.Path);
                        Interlocked.Add(ref bytes, sz);
                    }
                    deletedIds.Add(row.Id);
                    Interlocked.Increment(ref deleted);
                } catch { Interlocked.Increment(ref failed); }
            });
        }

        long[] cleanedIds = deletedIds.ToArray();
        if (cleanedIds.Length > 0) {
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            foreach (long[] idChunk in cleanedIds.Chunk(500)) {
                await using SqliteCommand del = connection.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM ImageCacheEntries WHERE Id IN (SELECT value FROM json_each($ids))";
                del.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(idChunk));
                await del.ExecuteNonQueryAsync(cancellationToken);
            }
            await tx.CommitAsync(cancellationToken);
        }

        List<FileInfo> untracked = EnumerateUntrackedDerivedCacheFiles();
        if (untracked.Count > 0) {
            await Parallel.ForEachAsync(untracked, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken }, async (file, ct) => {
                await Task.CompletedTask;
                try {
                    if (!IsInsideAnyDerivedCache(file.FullName)) return;
                    long size = file.Length;
                    file.Delete();
                    Interlocked.Add(ref bytes, size);
                    Interlocked.Increment(ref deleted);
                } catch { Interlocked.Increment(ref failed); }
            });
        }
        return new(deleted, bytes, failed, failed == 0 ? "派生图片缓存已清理。" : "部分缓存未能清理，源图片未受影响。");
    }

    private List<FileInfo> EnumerateUntrackedDerivedCacheFiles()
    {
        var files = new List<FileInfo>();
        foreach (string dir in new[] { AssetThumbCacheRoot, ActorThumbCacheRoot, SeekPreviewCacheRoot }) {
            if (!Directory.Exists(dir)) continue;
            try {
                foreach (string path in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)) {
                    try { files.Add(new FileInfo(path)); } catch { }
                }
            } catch { }
        }
        files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FullName, b.FullName));
        return files;
    }

    private bool IsInsideAnyDerivedCache(string path)
    {
        string full = Path.GetFullPath(path);
        return full.StartsWith(CacheRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(AssetThumbCacheRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(ActorThumbCacheRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(SeekPreviewCacheRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<long>> ReadThumbnailCandidatesAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT DISTINCT MovieId FROM Images WHERE MovieId IS NOT NULL AND IsDerived=0 AND FilePath IS NOT NULL AND {ActiveImagePredicate} ORDER BY MovieId";
        var result = new List<long>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(reader.GetInt64(0));
        return result;
    }

    public async Task<bool> RebuildThumbnailAsync(long movieId, CancellationToken cancellationToken = default)
    {
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken)) {
            var rows = new List<(long Id, string Path)>();
            await using (SqliteCommand command = connection.CreateCommand()) {
                command.CommandText = "SELECT Id,CachePath FROM ImageCacheEntries WHERE MovieId=$movie AND CacheKind=$kind";
                command.Parameters.AddWithValueSafe("$movie", movieId);
                command.Parameters.AddWithValueSafe("$kind", CardThumbnailCacheKind);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) rows.Add((reader.GetInt64(0), reader.GetString(1)));
            }
            foreach ((long id, string path) in rows) {
                using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [path], cancellationToken);
                if (IsInsideCache(path) && File.Exists(path)) File.Delete(path);
                await DeleteCacheRowAsync(connection, id, cancellationToken);
            }
        }
        return await ResolveMovieAsync(movieId, "thumbnail", cancellationToken) is not null;
    }

    public async Task<long> ImportLegacyActorAssetsAsync(CancellationToken cancellationToken = default)
    {
        string folder = Path.Combine(imageRoot, "Actresses");
        if (!Directory.Exists(folder)) return 0;
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
            .Where(path => new[] { ".jpg", ".jpeg", ".png", ".webp", ".gif" }
                .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .ToDictionary(path => Path.GetFileNameWithoutExtension(path), path => path, StringComparer.OrdinalIgnoreCase);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await using SqliteCommand query = connection.CreateCommand();
        query.CommandText = "SELECT Id,Name,LegacyId FROM Actors ORDER BY Id";
        var actors = new List<(long Id, string Name, long? LegacyId)>();
        await using (SqliteDataReader reader = await query.ExecuteReaderAsync(cancellationToken)) {
            while (await reader.ReadAsync(cancellationToken))
                actors.Add((reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2)));
        }
        long imported = 0;
        foreach ((long actorId, string name, long? legacyId) in actors) {
            cancellationToken.ThrowIfCancellationRequested();
            string? path = null;
            if (legacyId.HasValue) files.TryGetValue($"{legacyId.Value}_{name}", out path);
            if (path is null) files.TryGetValue(name, out path);
            if (path is null) continue;
            ImageValidationResult validation = await ImageFileValidator.ValidateAsync(path, null, cancellationToken, readValidationMemo);
            if (!validation.Valid) continue;
            bool hasProtectedAvatar = await MovieManualEditLocks.HasProtectedActorAvatarAsync(connection, null, actorId, cancellationToken);
            await using SqliteCommand insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT OR IGNORE INTO Images(MovieId,ActorId,ImageType,FilePath,Width,Height,FileSize,FileHash,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,ValidatedAt,CreatedAt,UpdatedAt)
                VALUES(NULL,$actor,'ActorAvatar',$path,$width,$height,$size,$hash,$primary,'LegacyFile','Legacy',0,0,$content,'Valid',$at,$at,$at)
                """;
            insert.Parameters.AddWithValueSafe("$actor", actorId); insert.Parameters.AddWithValueSafe("$path", path);
            insert.Parameters.AddWithValueSafe("$width", validation.Width); insert.Parameters.AddWithValueSafe("$height", validation.Height);
            insert.Parameters.AddWithValueSafe("$size", validation.FileSize); insert.Parameters.AddWithValueSafe("$hash", validation.Sha256 ?? "");
            insert.Parameters.AddWithValueSafe("$primary", hasProtectedAvatar ? 0 : 1);
            insert.Parameters.AddWithValueSafe("$content", validation.ContentType ?? "application/octet-stream"); insert.Parameters.AddWithValueSafe("$at", Now());
            imported += await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        return imported;
    }

    internal Task<ImageAssetContent?> ReadCachedAsync(long movieId, ResolvedCover resolved, CancellationToken token = default,
        string? expectedSourceFingerprint = null) =>
        SqliteBusyRetry.ExecuteAsync(async retryToken => {
            using var scope = SqliteLockDiagnostics.Begin("ImageAssetService", nameof(ReadCachedAsync), movieId: movieId, connectionRole: "read");
            try { var result = await ReadCachedCoreAsync(movieId, resolved, retryToken, expectedSourceFingerprint); scope?.Complete("success"); return result; }
            catch (Exception error) { SqliteLockDiagnostics.ObserveException(error, "image cache query"); scope?.Complete(error is OperationCanceledException ? "cancelled" : "failed"); throw; }
        }, token);

    private async Task<ImageAssetContent?> ReadCachedCoreAsync(long movieId, ResolvedCover resolved, CancellationToken token,
        string? expectedSourceFingerprint)
    {
        long id;
        string path;
        bool diagEnabled = PerformanceDiagnosticsRuntime.Service?.Enabled == true;
        if (resolved.CacheLookupIncluded) {
            if (resolved.CachedThumbnail is not { } cache) return null;
            (id, path) = cache;
        } else {
            using (diagEnabled
                ? PerformanceDiagnosticsRuntime.BeginSpan("Image", "Database", "IMAGE_DB_READ", null,
                    new Dictionary<string, object?> { ["query"] = "cache-lookup" })
                : EmptyDisposable.Instance)
            await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token)) {
                await using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "SELECT Id,CachePath FROM ImageCacheEntries WHERE MovieId=$movie AND CacheKind=$kind AND SourceImagePath=$source ORDER BY Id DESC LIMIT 1";
                command.Parameters.AddWithValueSafe("$movie", movieId);
                command.Parameters.AddWithValueSafe("$kind", CardThumbnailCacheKind);
                command.Parameters.AddWithValueSafe("$source", resolved.Path);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token)) return null;
                id = reader.GetInt64(0); path = reader.GetString(1);
            }
        }

        using (diagEnabled
            ? PerformanceDiagnosticsRuntime.BeginSpan("Image", "Cache", "IMAGE_CACHE_LOOKUP", null,
                new Dictionary<string, object?> { ["pathKey"] = ImageFileValidator.DiagnosticPathKey(path) })
            : EmptyDisposable.Instance) {
            if (!string.IsNullOrWhiteSpace(expectedSourceFingerprint)
                && !IsThumbnailForSource(movieId, path, expectedSourceFingerprint)) {
                await RemoveCacheReferenceAsync(id, path, movieId, "source-version-mismatch", token);
                return null;
            }
            if (!IsInsideCache(path) || !File.Exists(path)) {
                await RemoveCacheReferenceAsync(id, path, movieId, File.Exists(path) ? "outside-cache-root" : "missing-file", token);
                return null;
            }
            string? quickContentType = TryProbeCachedImageHeader(path);
            if (quickContentType is null) {
                await RemoveCacheReferenceAsync(id, path, movieId, "invalid-image", token);
                return null;
            }
            // Access statistics are intentionally not updated on this hot path.
            // The cache file is already valid, so no write is required to serve it.
            if (diagEnabled)
                PerformanceDiagnosticsRuntime.Service!.Record("Image", "Cache", "IMAGE_ACCESS_TOUCH_QUEUE", 0,
                    "Skipped", null, new Dictionary<string, object?> { ["reason"] = "cache-hit-no-write", ["cacheStatus"] = "server-hit" });
            return new(path, quickContentType);
        }
    }

    private static async Task<(long Id, string Path, string? ContentType, string ValidationStatus, long FileSize, string? FileHash)?> ReadBestSourceAsync(SqliteConnection connection,
        long movieId, string variant, string source, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Id,FilePath,ContentType,COALESCE(ValidationStatus,''),COALESCE(FileSize,0),FileHash FROM Images
             WHERE MovieId=$movie AND FilePath IS NOT NULL
               AND {ActiveImagePredicate}
               AND (IsDerived=0 OR ($variant='thumbnail' AND ImageType='GeneratedCard')
                    OR (ImageType='GeneratedCard' AND SourceProvider IN ('ManualDisplay','ManualCrop','LocalReplace'))
                    OR ImageType='Screenshot')
               AND ($source<>'fanart' OR ImageType IN ('Fanart','BigPic','GeneratedCard','Poster','Screenshot'))
               AND ($source<>'poster' OR ImageType IN ('Poster','GeneratedCard','Thumbnail','Preview','Screenshot'))
             ORDER BY
               CASE WHEN $source='thumbnail' THEN
                  CASE WHEN ImageType='Screenshot' AND IsPrimary=1 AND (COALESCE(IsLocked,0)=1 OR COALESCE(Ownership,'')='User') THEN 0
                       WHEN ImageType='GeneratedCard' THEN 1
                       WHEN ImageType='Poster' THEN 2
                       WHEN ImageType='Thumbnail' THEN 3
                       WHEN ImageType='Fanart' THEN 4
                       WHEN ImageType='Screenshot' AND IsPrimary=1 THEN 5
                       WHEN ImageType='Screenshot' THEN 6
                       ELSE 9 END
               WHEN $source='fanart' THEN
                 CASE WHEN ImageType='Fanart' AND SourceProvider='ManualDisplay' THEN 0
                      WHEN ImageType='Fanart' THEN 1
                      WHEN ImageType='BigPic' THEN 2
                      WHEN ImageType='GeneratedCard' AND SourceProvider='ManualDisplay' THEN 3
                      WHEN ImageType='Screenshot' AND IsPrimary=1 THEN 4
                      WHEN ImageType='GeneratedCard' THEN 5
                      WHEN ImageType='Screenshot' THEN 6
                      WHEN ImageType='Poster' THEN 7
                      ELSE 9 END
               ELSE
                 CASE WHEN $variant='thumbnail' THEN
                   CASE ImageType WHEN 'GeneratedCard' THEN 0 WHEN 'Poster' THEN 1 WHEN 'Thumbnail' THEN 2 WHEN 'Preview' THEN 3 WHEN 'Screenshot' THEN 4 ELSE 9 END
                 ELSE
                   CASE WHEN ImageType='GeneratedCard' AND SourceProvider='ManualDisplay' THEN 0
                        WHEN ImageType='Poster' THEN 1
                        WHEN ImageType='GeneratedCard' THEN 2
                        WHEN ImageType='Thumbnail' THEN 3
                        WHEN ImageType='Preview' THEN 4
                        WHEN ImageType='Screenshot' THEN 5
                        ELSE 9 END
                 END
               END, IsLocked DESC, IsPrimary DESC, Id DESC LIMIT 1
            """;
        command.Parameters.AddWithValueSafe("$movie", movieId); command.Parameters.AddWithValueSafe("$variant", variant); command.Parameters.AddWithValueSafe("$source", source);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return (reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3), reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    private static string NormalizeSource(string? source) => source?.Trim().ToLowerInvariant() switch {
        "thumbnail" => "thumbnail",
        "fanart" or "background" or "backdrop" => "fanart",
        _ => "poster"
    };

    private async Task<ImageAssetContent> CreateThumbnailAsync(long movieId,
        string sourcePath, string sourceFingerprint, CancellationToken token)
    {
        Directory.CreateDirectory(CacheRoot);
        string target = ThumbnailPath(movieId, sourceFingerprint);
        if (File.Exists(target)) {
            ImageValidationResult existing = await ImageFileValidator.ValidateAsync(target, "image/jpeg", token, readValidationMemo);
            if (existing.Valid) return await RecordThumbnailAsync(movieId, sourcePath, target, sourceFingerprint, token, existing);
            // A damaged cache is never overwritten in place: readers may still
            // hold it and its database reference may belong to another request.
            target = ThumbnailRepairPath(movieId, sourceFingerprint);
            RecordThumbnailIssue(movieId, "invalid-unindexed-cache", "repair-scheduled", "thumbnail-target-check");
        } else if (Directory.Exists(target)) {
            target = ThumbnailRepairPath(movieId, sourceFingerprint);
            RecordThumbnailIssue(movieId, "cache-path-is-directory", "repair-scheduled", "thumbnail-target-check");
        }

        // Only cache misses enter this key-scoped flight. A slow encode for one
        // movie cannot serialize unrelated poster requests.
        ThumbnailFlight flight;
        bool joinedExistingFlight;
        while (true) {
            ThumbnailFlight candidate = new(sharedToken => GenerateThumbnailAsync(movieId, sourcePath, target, sourceFingerprint, sharedToken));
            flight = thumbnailFlights.GetOrAdd(target, candidate);
            joinedExistingFlight = !ReferenceEquals(flight, candidate);
            if (flight.TryAcquire()) break;
            thumbnailFlights.TryRemove(new KeyValuePair<string, ThumbnailFlight>(target, flight));
        }
        Task<ImageAssetContent> generation = flight.GetTask();
        bool diagEnabled = PerformanceDiagnosticsRuntime.Service?.Enabled == true;
        long waitStarted = joinedExistingFlight && diagEnabled ? Stopwatch.GetTimestamp() : 0;
        try {
            return await generation.WaitAsync(token);
        } finally {
            if (waitStarted != 0)
                PerformanceDiagnosticsRuntime.Service!.Record("Image", "Thumbnail", "IMAGE_THUMBNAIL_WAIT",
                    Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds, generation.IsCompletedSuccessfully ? "Success" : "Cancelled", null,
                    new Dictionary<string, object?> { ["pathKey"] = ImageFileValidator.DiagnosticPathKey(target), ["sharedFlight"] = true });
            if (flight.Release()) {
                thumbnailFlights.TryRemove(new KeyValuePair<string, ThumbnailFlight>(target, flight));
                flight.CancelWhenUnobserved();
            } else flight.DisposeIfCompleted();
        }
    }

    private async Task<ImageAssetContent?> CreateThumbnailOrFallbackAsync(long movieId,
        string sourcePath, string sourceFingerprint, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(sourceFingerprint))
            return await ResolveCurrentSourceFallbackAsync(sourcePath, token);

        string failureKey = ThumbnailPath(movieId, sourceFingerprint);
        long now = Environment.TickCount64;
        if (thumbnailFailures.TryGetValue(failureKey, out var failure)) {
            if (failure.RetryAfter > now) {
                RecordThumbnailIssue(movieId, failure.Reason, "retry-suppressed", "thumbnail-rebuild");
                return await ResolveCurrentSourceFallbackAsync(sourcePath, token);
            }
            thumbnailFailures.TryRemove(new KeyValuePair<string, (long RetryAfter, string Reason)>(failureKey, failure));
        }

        try {
            return await CreateThumbnailAsync(movieId, sourcePath, sourceFingerprint, token);
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            RecordThumbnailIssue(movieId, "request-cancelled", "cancelled", "thumbnail-rebuild");
            throw;
        } catch (ImageSourceVersionChangedException) {
            RecordThumbnailIssue(movieId, "source-version-changed", "re-resolve-source", "thumbnail-rebuild");
            return await ResolveCurrentSourceFallbackAsync(sourcePath, token);
        } catch (Exception error) when (error is not OutOfMemoryException) {
            RememberThumbnailFailure(failureKey, error.GetType().Name);
            RecordThumbnailIssue(movieId, error.GetType().Name, "source-fallback", "thumbnail-rebuild");
            return await ResolveCurrentSourceFallbackAsync(sourcePath, token);
        }
    }

    private static async Task<ImageAssetContent?> ResolveCurrentSourceFallbackAsync(string sourcePath, CancellationToken token)
    {
        try {
            ImageValidationResult current = await ImageFileValidator.ValidateAsync(sourcePath, cancellationToken: token);
            return current.Valid ? new(sourcePath, current.ContentType!) : null;
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    private string ThumbnailPath(long movieId, string sourceFingerprint) =>
        Path.Combine(CacheRoot, $"{movieId}-{sourceFingerprint[..Math.Min(sourceFingerprint.Length, 16)]}-card-v6-w{CardThumbnailPortraitWidth}.jpg");

    private string ThumbnailRepairPath(long movieId, string sourceFingerprint) =>
        Path.Combine(CacheRoot, $"{Path.GetFileNameWithoutExtension(ThumbnailPath(movieId, sourceFingerprint))}-repair-{Guid.NewGuid():N}.jpg");

    private bool IsThumbnailForSource(long movieId, string path, string sourceFingerprint)
    {
        string expected = Path.GetFileName(ThumbnailPath(movieId, sourceFingerprint));
        string actual = Path.GetFileName(path);
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
            || actual.StartsWith(Path.GetFileNameWithoutExtension(expected) + "-repair-", StringComparison.OrdinalIgnoreCase)
                && actual.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase);
    }

    private void RememberThumbnailFailure(string key, string reason)
    {
        if (thumbnailFailures.Count >= 256) {
            long now = Environment.TickCount64;
            foreach (var entry in thumbnailFailures)
                if (entry.Value.RetryAfter <= now) thumbnailFailures.TryRemove(entry.Key, out _);
            foreach (string stale in thumbnailFailures.Keys.Take(Math.Max(0, thumbnailFailures.Count - 255)))
                thumbnailFailures.TryRemove(stale, out _);
        }
        thumbnailFailures[key] = (Environment.TickCount64 + (long)ThumbnailFailureCooldown.TotalMilliseconds, reason);
    }

    private void RecordThumbnailIssue(long movieId, string reason, string fallback, string stage)
    {
        string key = $"{movieId}:{stage}:{reason}:{fallback}";
        long now = Environment.TickCount64;
        long until = now + 15_000;
        while (true) {
            if (thumbnailIssueLogThrottle.TryGetValue(key, out long existing)) {
                if (existing > now) return;
                if (thumbnailIssueLogThrottle.TryUpdate(key, until, existing)) break;
            } else if (thumbnailIssueLogThrottle.TryAdd(key, until)) break;
        }
        if (thumbnailIssueLogThrottle.Count > 512) {
            foreach (var entry in thumbnailIssueLogThrottle)
                if (entry.Value <= now) thumbnailIssueLogThrottle.TryRemove(entry.Key, out _);
        }
        if (PerformanceDiagnosticsRuntime.Service?.Enabled == true)
            PerformanceDiagnosticsRuntime.Service.Record("Image", "Thumbnail", "IMAGE_THUMBNAIL_RECOVERY", 0,
                fallback, null, new Dictionary<string, object?> {
                    ["movieId"] = movieId, ["cacheKind"] = CardThumbnailCacheKind,
                    ["stage"] = stage, ["reason"] = reason, ["fallback"] = fallback,
                    ["logCooldownMs"] = 15_000, ["affectsOtherRequests"] = false,
                });
    }

    private Task RemoveCacheReferenceAsync(long id, string path, long movieId, string reason, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string key = $"cache-invalidate:{id}:{ImageFileValidator.DiagnosticPathKey(path)}";
        QueueMetadataWrite(key, async workerToken => {
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, workerToken);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DELETE FROM ImageCacheEntries WHERE Id=$id AND MovieId=$movie AND CachePath=$path";
            command.Parameters.AddWithValueSafe("$id", id);
            command.Parameters.AddWithValueSafe("$movie", movieId);
            command.Parameters.AddWithValueSafe("$path", path);
            await command.ExecuteNonQueryAsync(workerToken);
        });
        RecordThumbnailIssue(movieId, reason, "cache-reference-invalidated-rebuild-scheduled", "cache-validation");
        // Keep the file until reference ownership is certain; the next generated
        // version uses a distinct immutable path and cannot publish over it.
        return Task.CompletedTask;
    }

    private async Task<ImageAssetContent> GenerateThumbnailAsync(long movieId, string sourcePath, string target,
        string sourceFingerprint, CancellationToken token)
    {
        using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [sourcePath, target], token);
        string temporary = target + $".{Guid.NewGuid():N}.part";
        using IDisposable diagnostics = PerformanceDiagnosticsRuntime.Service?.Enabled == true
            ? PerformanceDiagnosticsRuntime.BeginSpan("Image", "Thumbnail", "IMAGE_THUMBNAIL_GENERATE", null,
                new Dictionary<string, object?> { ["pathKey"] = ImageFileValidator.DiagnosticPathKey(target) })
            : EmptyDisposable.Instance;
        try {
            string sourceIdentityBefore = ImageFileValidator.Identity(sourcePath, null);
            ImageValidationResult before = await ImageFileValidator.ValidateAsync(sourcePath, cancellationToken: token, memo: readValidationMemo);
            if (!before.Valid) throw new InvalidDataException(before.Error ?? "源图不可用。");
            if (!string.Equals(before.Sha256, sourceFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new ImageSourceVersionChangedException();
            byte[] encodedBytes;
            int width;
            int height;
            await SkiaConcurrencyGate.WaitAsync(token);
            try {
                using SKBitmap? bitmap = DecodeScaledBitmap(sourcePath, CardThumbnailMaxWidth * 2);
                if (bitmap is null) throw new InvalidDataException("源图无法解码。");
                SKRectI sourceRect = TrimSolidBlackBottom(bitmap);
                (width, height) = ComputeCardThumbnailSize(sourceRect.Width, sourceRect.Height);
                using var resized = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
                using (var canvas = new SKCanvas(resized)) {
                    canvas.Clear(SKColors.Transparent);
                    canvas.DrawBitmap(bitmap, new SKRect(sourceRect.Left, sourceRect.Top, sourceRect.Right, sourceRect.Bottom), new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                }
                using SKImage image = SKImage.FromBitmap(resized);
                using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 84);
                encodedBytes = data.ToArray();
            } finally {
                SkiaConcurrencyGate.Release();
            }
            string encodedHash = Convert.ToHexString(SHA256.HashData(encodedBytes)).ToLowerInvariant();
            ImageValidationResult validation = new(true, "Valid", "image/jpeg", width, height, encodedBytes.Length, encodedHash, null);
            await using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                await output.WriteAsync(encodedBytes, token);
                await output.FlushAsync(token);
            }
            if (!string.Equals(ImageFileValidator.Identity(sourcePath, null), sourceIdentityBefore, StringComparison.Ordinal)) {
                ImageValidationResult currentSource = await ImageFileValidator.ValidateAsync(sourcePath, cancellationToken: token);
                if (!currentSource.Valid || !string.Equals(currentSource.Sha256, sourceFingerprint, StringComparison.OrdinalIgnoreCase))
                    throw new ImageSourceVersionChangedException();
            }
            bool movedOwnTarget = true;
            try {
                File.Move(temporary, target, false);
            } catch (IOException) when (File.Exists(target)) {
                // Another process may have completed the same cache key while
                // this worker was encoding. Its result is safe to reuse.
                movedOwnTarget = false;
                try { File.Delete(temporary); } catch { }
            }
            if (movedOwnTarget) {
                readValidationMemo.Set(target, null, validation);
                readValidationMemo.Set(target, "image/jpeg", validation);
            }
            return await RecordThumbnailAsync(movieId, sourcePath, target, sourceFingerprint, token, movedOwnTarget ? validation : null, sourceIdentityBefore, alreadyGuarded: true);
        } catch {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            throw;
        }
    }

    private async Task<ImageAssetContent> RecordThumbnailAsync(long movieId, string sourcePath, string target,
        string sourceFingerprint, CancellationToken token, ImageValidationResult? validatedTarget = null, string? verifiedSourceIdentity = null,
        bool alreadyGuarded = false)
    {
        using IDisposable? deletePermit = alreadyGuarded ? null : await MediaMutationGuard.EnterAsync(databasePath, movieId, [sourcePath, target], token);
        if (verifiedSourceIdentity is null || !string.Equals(ImageFileValidator.Identity(sourcePath, null), verifiedSourceIdentity, StringComparison.Ordinal)) {
            ImageValidationResult currentSource = await ImageFileValidator.ValidateAsync(sourcePath, cancellationToken: token, memo: readValidationMemo);
            if (!currentSource.Valid || !string.Equals(currentSource.Sha256, sourceFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new ImageSourceVersionChangedException();
        }
        ImageValidationResult result = validatedTarget ?? await ImageFileValidator.ValidateAsync(target, "image/jpeg", token, readValidationMemo);
        if (!result.Valid || !File.Exists(target)) throw new InvalidDataException(result.Error ?? "缩略图不可用。");
        readValidationMemo.Set(target, null, result);
        await QueueCacheRecordWriteAsync(movieId, sourcePath, target, result, token);
        return new(target, "image/jpeg");
    }

    private void QueueValidationWrite(long imageId, ImageValidationResult result)
    {
        string key = $"validation:{imageId}:{result.Sha256}:{result.Status}";
        QueueMetadataWrite(key, async token => {
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
            await UpdateValidationAsync(connection, imageId, result, token);
        });
    }

    private async Task QueueCacheRecordWriteAsync(long movieId, string sourcePath, string target, ImageValidationResult result, CancellationToken token)
    {
        // Transfer the shared permit to the background queue: the image keeps
        // its existing fast-return behavior, while deletion drains registration.
        var permit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [sourcePath, target], token);
        if (!pendingCacheRecords.TryAdd(target, 0)) { permit.Dispose(); return; }
        EnsureCacheRecordWorker();
        try { await cacheRecordQueue.Writer.WriteAsync(new CacheRecord(movieId, sourcePath, target, result, permit), token); }
        catch { permit.Dispose(); pendingCacheRecords.TryRemove(target, out _); Interlocked.Increment(ref cacheRecordLost); throw; }
        PerformanceDiagnosticsRuntime.Service?.Record("Image", "Database", "THUMBNAIL_CACHE_RECORD_QUEUE", cacheRecordQueue.Reader.Count, "Queued");
    }

    private void EnsureCacheRecordWorker() { lock (cacheWriterGate) cacheRecordWorker ??= Task.Run(ProcessCacheRecordsAsync); }

    private async Task ProcessCacheRecordsAsync()
    {
        await foreach (CacheRecord first in cacheRecordQueue.Reader.ReadAllAsync()) {
            var batch = new List<CacheRecord> { first };
            using CancellationTokenSource window = new(TimeSpan.FromMilliseconds(10));
            try {
                while (batch.Count < 16 && await cacheRecordQueue.Reader.WaitToReadAsync(window.Token))
                    while (batch.Count < 16 && cacheRecordQueue.Reader.TryRead(out CacheRecord? next)) batch.Add(next);
            } catch (OperationCanceledException) { }
            bool succeeded = false;
            try {
                await mainWriter.ExecuteBackgroundAsync(async token => {
                    await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
                    await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
                    using var lockDiagnostics = SqliteLockDiagnostics.Begin("ImageCache", "PersistBatch", transaction: transaction);
                    foreach (CacheRecord item in batch) {
                        await using SqliteCommand insert = connection.CreateCommand(); insert.Transaction = transaction;
                        insert.CommandText = """
                            INSERT INTO ImageCacheEntries(MovieId,ActorId,SourceImagePath,CachePath,CacheKind,Width,Height,FileSize,FileHash,CreatedAt,LastAccessedAt)
                            VALUES($movie,NULL,$source,$path,$kind,$width,$height,$size,$hash,$at,$at)
                            ON CONFLICT(CachePath) DO UPDATE SET LastAccessedAt=excluded.LastAccessedAt
                            """;
                        insert.Parameters.AddWithValueSafe("$movie", item.MovieId); insert.Parameters.AddWithValueSafe("$source", item.SourcePath);
                        insert.Parameters.AddWithValueSafe("$kind", CardThumbnailCacheKind); insert.Parameters.AddWithValueSafe("$path", item.Target);
                        insert.Parameters.AddWithValueSafe("$width", item.Result.Width); insert.Parameters.AddWithValueSafe("$height", item.Result.Height);
                        insert.Parameters.AddWithValueSafe("$size", item.Result.FileSize); insert.Parameters.AddWithValueSafe("$hash", item.Result.Sha256 ?? "");
                        insert.Parameters.AddWithValueSafe("$at", Now()); await insert.ExecuteNonQueryAsync(token);
                    }
                    await transaction.CommitAsync(token);
                    lockDiagnostics?.Complete("commit");
                }, CancellationToken.None);
                succeeded = true;
                Interlocked.Increment(ref cacheRecordTransactions);
                if (PerformanceDiagnosticsRuntime.Service?.Enabled == true)
                    PerformanceDiagnosticsRuntime.Service.Record("Image", "Database", "THUMBNAIL_CACHE_RECORD_BATCH_COMMIT", 0, "Success", null,
                        new Dictionary<string, object?> { ["batchSize"] = batch.Count, ["queueDepth"] = cacheRecordQueue.Reader.Count });
            } catch {
                Interlocked.Increment(ref cacheRecordErrors);
                int maxAttempt = 0;
                foreach (CacheRecord item in batch) {
                    int attempt = cacheRecordAttempts.AddOrUpdate(item.Target, 1, (_, value) => value + 1);
                    if (attempt <= 5 && cacheRecordQueue.Writer.TryWrite(item)) {
                        if (attempt > maxAttempt) maxAttempt = attempt;
                        continue;
                    }
                    cacheRecordAttempts.TryRemove(item.Target, out _);
                    Interlocked.Increment(ref cacheRecordLost);
                    pendingCacheRecords.TryRemove(item.Target, out _);
                    item.DeletePermit.Dispose();
                }
                if (maxAttempt > 0) {
                    try { await Task.Delay(Math.Min(1000, 150 * maxAttempt)); } catch { }
                }
                continue;
            }
            finally {
                if (succeeded) {
                    foreach (CacheRecord item in batch) {
                        cacheRecordAttempts.TryRemove(item.Target, out _);
                        pendingCacheRecords.TryRemove(item.Target, out _);
                        item.DeletePermit.Dispose();
                    }
                }
            }
        }
    }

    public (int QueueDepth, long Transactions, long Errors, long Lost, int Pending) GetCacheWriterDiagnostics() =>
        (cacheRecordQueue.Reader.Count, Interlocked.Read(ref cacheRecordTransactions), Interlocked.Read(ref cacheRecordErrors),
            Interlocked.Read(ref cacheRecordLost), pendingCacheRecords.Count);

    public async ValueTask DisposeAsync()
    {
        cacheRecordQueue.Writer.TryComplete();
        Task? worker = cacheRecordWorker;
        if (worker is not null) { try { await worker.ConfigureAwait(false); } catch { } }
        metadataWriteQueue.Writer.TryComplete();
        Task? metaWorker = metadataWriteWorker;
        if (metaWorker is not null) { try { await metaWorker.ConfigureAwait(false); } catch { } }
    }

    private void QueueMetadataWrite(string key, Func<CancellationToken, Task> operation)
    {
        if (!pendingMetadataWrites.TryAdd(key, operation)) return;
        lock (metadataWorkerGate) metadataWriteWorker ??= Task.Run(ProcessMetadataWritesAsync);
        if (!metadataWriteQueue.Writer.TryWrite(key)) pendingMetadataWrites.TryRemove(key, out _);
        bool cacheRecord = key.StartsWith("cache:", StringComparison.Ordinal);
        PerformanceDiagnosticsRuntime.Service?.Record("Image", "Database",
            cacheRecord ? "THUMBNAIL_CACHE_RECORD_QUEUE" : "ACTOR_IMAGE_DB_WRITE_QUEUE",
            metadataWriteQueue.Reader.Count, "Queued");
    }

    private async Task ProcessMetadataWritesAsync()
    {
        await foreach (string key in metadataWriteQueue.Reader.ReadAllAsync()) {
            if (!pendingMetadataWrites.TryGetValue(key, out Func<CancellationToken, Task>? operation)) continue;
            try {
                for (int attempt = 0; attempt < 3; attempt++) {
                    try {
                        await mainWriter.ExecuteBackgroundAsync(operation, CancellationToken.None);
                        if (key.StartsWith("cache:", StringComparison.Ordinal))
                            PerformanceDiagnosticsRuntime.Service?.Record("Image", "Database", "THUMBNAIL_CACHE_RECORD_WRITE", 0, "Success");
                        break;
                    } catch when (attempt < 2) { await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1))); }
                }
            } catch { }
            finally { pendingMetadataWrites.TryRemove(key, out _); }
        }
    }

    private static SKRectI TrimSolidBlackBottom(SKBitmap bitmap)
    {
        int bottom = bitmap.Height - 1;
        while (bottom >= 0 && IsNearlyBlackRow(bitmap, bottom)) bottom--;
        int removed = bitmap.Height - bottom - 1;
        return removed >= bitmap.Height / 8 && bottom >= bitmap.Height / 3
            ? new SKRectI(0, 0, bitmap.Width, bottom + 1)
            : new SKRectI(0, 0, bitmap.Width, bitmap.Height);
    }

    private static bool IsNearlyBlackRow(SKBitmap bitmap, int y)
    {
        int width = bitmap.Width;
        int step = Math.Max(1, width / 96);
        int samples = 0;
        int black = 0;
        SKColorType colorType = bitmap.ColorType;
        if (colorType is SKColorType.Rgba8888 or SKColorType.Bgra8888) {
            ReadOnlySpan<byte> pixels = bitmap.GetPixelSpan();
            int rowOffset = y * bitmap.RowBytes;
            if (rowOffset >= 0 && rowOffset + width * 4 <= pixels.Length) {
                for (int x = 0; x < width; x += step) {
                    int idx = rowOffset + x * 4;
                    byte c0 = pixels[idx];
                    byte c1 = pixels[idx + 1];
                    byte c2 = pixels[idx + 2];
                    samples++;
                    if (c0 <= 12 && c1 <= 12 && c2 <= 12) black++;
                }
                return samples > 0 && black >= samples * .98;
            }
        }
        for (int x = 0; x < width; x += step) {
            SKColor pixel = bitmap.GetPixel(x, y);
            samples++;
            if (pixel.Red <= 12 && pixel.Green <= 12 && pixel.Blue <= 12) black++;
        }
        return samples > 0 && black >= samples * .98;
    }

    private static SKBitmap? DecodeScaledBitmap(string sourcePath, int targetMaxSide)
    {
        try {
            using FileStream stream = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using SKCodec? codec = SKCodec.Create(stream);
            if (codec is not null && codec.Info.Width > 0 && codec.Info.Height > 0) {
                int maxSide = Math.Max(codec.Info.Width, codec.Info.Height);
                if (maxSide > targetMaxSide) {
                    float desiredScale = Math.Clamp((float)targetMaxSide / maxSide, 0.125f, 1.0f);
                    SKSizeI scaled = codec.GetScaledDimensions(desiredScale);
                    if (scaled.Width > 0 && scaled.Height > 0 && (scaled.Width < codec.Info.Width || scaled.Height < codec.Info.Height)) {
                        var targetInfo = new SKImageInfo(scaled.Width, scaled.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
                        var scaledBitmap = new SKBitmap(targetInfo);
                        SKCodecResult result = codec.GetPixels(targetInfo, scaledBitmap.GetPixels());
                        if (result is SKCodecResult.Success or SKCodecResult.IncompleteInput)
                            return scaledBitmap;
                        scaledBitmap.Dispose();
                    }
                }
            }
        } catch { /* fall through to standard full decode */ }
        return SKBitmap.Decode(sourcePath);
    }

    private static string? TryProbeCachedImageHeader(string path)
    {
        try {
            Span<byte> header = stackalloc byte[12];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64);
            if (stream.Length < 32) return null;
            int read = stream.Read(header);
            if (read < 12) return null;
            if (header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF) return "image/jpeg";
            if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
                && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A) return "image/png";
            if (header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
                && header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P') return "image/webp";
            if (header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'8'
                && (header[4] == (byte)'7' || header[4] == (byte)'9') && header[5] == (byte)'a') return "image/gif";
            return null;
        } catch {
            return null;
        }
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    private static async Task UpdateValidationAsync(SqliteConnection connection, long id, ImageValidationResult result, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Images SET Width=$width,Height=$height,FileSize=$size,FileHash=$hash,ContentType=$content,
                   ValidationStatus=$status,ValidatedAt=$at,LastAccessedAt=CASE WHEN $valid=1 THEN $at ELSE LastAccessedAt END,UpdatedAt=$at
             WHERE Id=$id
            """;
        command.Parameters.AddWithValueSafe("$width", result.Width); command.Parameters.AddWithValueSafe("$height", result.Height);
        command.Parameters.AddWithValueSafe("$size", result.FileSize); command.Parameters.AddWithValueSafe("$hash", (object?)result.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValueSafe("$content", (object?)result.ContentType ?? DBNull.Value); command.Parameters.AddWithValueSafe("$status", result.Status);
        command.Parameters.AddWithValueSafe("$valid", result.Valid ? 1 : 0); command.Parameters.AddWithValueSafe("$at", Now()); command.Parameters.AddWithValueSafe("$id", id);
        await command.ExecuteNonQueryAsync(token);
    }

    private bool IsInsideCache(string path) {
        string full = Path.GetFullPath(path);
        return full.StartsWith(CacheRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
    private static string CacheToken(IEnumerable<(long Id, string Path, long Size)> rows, IReadOnlyList<FileInfo> extraFiles)
    {
        string dbState = string.Join('|', rows.Select(row => {
            var file = new FileInfo(row.Path);
            return $"{row.Id}:{Path.GetFullPath(row.Path)}:{row.Size}:{file.Exists}:{(file.Exists ? file.Length : 0)}:{(file.Exists ? file.LastWriteTimeUtc.Ticks : 0)}";
        }));
        string extraState = string.Join('|', extraFiles.Select(file =>
            $"{file.FullName}:{file.Length}:{file.LastWriteTimeUtc.Ticks}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("lmm-image-cache|" + dbState + "||" + extraState))).ToLowerInvariant();
    }
    private static async Task DeleteCacheRowAsync(SqliteConnection connection, long id, CancellationToken token) { await using SqliteCommand command=connection.CreateCommand();command.CommandText="DELETE FROM ImageCacheEntries WHERE Id=$id";command.Parameters.AddWithValueSafe("$id",id);await command.ExecuteNonQueryAsync(token); }
    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token)
    {
        using IDisposable diagnostics = PerformanceDiagnosticsRuntime.Service?.Enabled == true
            ? PerformanceDiagnosticsRuntime.BeginSpan("Image", "Database", "IMAGE_DB_OPEN", null,
                new Dictionary<string, object?> { ["mode"] = mode.ToString() })
            : EmptyDisposable.Instance;
        var connection = new SqliteConnection(ConnectionStringFor(databasePath, mode));
        try {
            SqliteLockDiagnostics.AttachConnection(connection, "ImageAssetService", mode == SqliteOpenMode.ReadOnly ? "read" : "write");
            await connection.OpenAsync(token);
            await SqlitePriority.ConfigureConnectionAsync(connection, mode, token);
            return connection;
        } catch {
            await connection.DisposeAsync();
            throw;
        }
    }
    internal static string ConnectionStringFor(string path, SqliteOpenMode mode) => new SqliteConnectionStringBuilder {
        DataSource = path, Mode = mode, Cache = SqliteCacheMode.Private,
        DefaultTimeout = mode == SqliteOpenMode.ReadOnly ? ReadOnlyOpenTimeoutSeconds : 30
    }.ToString();
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    private async Task<bool> HasColumnCachedAsync(SqliteConnection connection, string table, string column, CancellationToken token)
    {
        string key = $"{table}.{column}";
        if (columnCache.TryGetValue(key, out bool cached)) return cached;
        bool exists = await HasColumnAsync(connection, table, column, token);
        columnCache[key] = exists;
        return exists;
    }

    private static bool TryMatchFileSize(string path, long expectedSize)
    {
        try {
            var info = new FileInfo(path);
            return info.Exists && info.Length == expectedSize;
        } catch { return false; }
    }

    private async Task<ImageAssetContent> CreateDerivedPreviewOrFallbackAsync(string cacheDirectory, string keyPrefix,
        string sourcePath, string sourceContentType, int maxDimension, int quality, CancellationToken token)
    {
        try {
            var file = new FileInfo(sourcePath);
            if (!file.Exists) return new(sourcePath, sourceContentType);
            string target = Path.Combine(cacheDirectory, $"{keyPrefix}-{file.Length:x}-{file.LastWriteTimeUtc.Ticks:x}-m{maxDimension}.jpg");
            if (File.Exists(target)) return new(target, "image/jpeg");
            Directory.CreateDirectory(cacheDirectory);
            ThumbnailFlight flight;
            while (true) {
                ThumbnailFlight candidate = new(sharedToken => EncodeDerivedPreviewAsync(sourcePath, sourceContentType, target, maxDimension, quality, sharedToken));
                flight = thumbnailFlights.GetOrAdd(target, candidate);
                if (flight.TryAcquire()) break;
                thumbnailFlights.TryRemove(new KeyValuePair<string, ThumbnailFlight>(target, flight));
            }
            Task<ImageAssetContent> generation = flight.GetTask();
            try { return await generation.WaitAsync(token); }
            finally {
                if (flight.Release()) {
                    thumbnailFlights.TryRemove(new KeyValuePair<string, ThumbnailFlight>(target, flight));
                    flight.CancelWhenUnobserved();
                } else flight.DisposeIfCompleted();
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException) {
            return new(sourcePath, sourceContentType);
        }
    }

    private static async Task<ImageAssetContent> EncodeDerivedPreviewAsync(string sourcePath, string sourceContentType,
        string target, int maxDimension, int quality, CancellationToken token)
    {
        if (File.Exists(target)) return new(target, "image/jpeg");
        string temporary = target + $".{Guid.NewGuid():N}.part";
        try {
            byte[]? encodedBytes = null;
            await SkiaConcurrencyGate.WaitAsync(token);
            try {
                using SKBitmap? bitmap = DecodeScaledBitmap(sourcePath, maxDimension * 2);
                if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
                    return new(sourcePath, sourceContentType);
                int maxSide = Math.Max(bitmap.Width, bitmap.Height);
                if (maxSide <= maxDimension && string.Equals(sourceContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
                    return new(sourcePath, sourceContentType);
                double scale = maxSide > maxDimension ? maxDimension / (double)maxSide : 1.0;
                int width = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
                int height = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
                using var resized = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
                using (var canvas = new SKCanvas(resized)) {
                    canvas.Clear(SKColors.Transparent);
                    canvas.DrawBitmap(bitmap, new SKRect(0, 0, bitmap.Width, bitmap.Height), new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear));
                }
                using SKImage image = SKImage.FromBitmap(resized);
                using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
                encodedBytes = data.ToArray();
            } finally {
                SkiaConcurrencyGate.Release();
            }
            await using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                await output.WriteAsync(encodedBytes, token);
                await output.FlushAsync(token);
            }
            try { File.Move(temporary, target, false); }
            catch (IOException) when (File.Exists(target)) { try { File.Delete(temporary); } catch { } }
            return new(target, "image/jpeg");
        } catch {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            return new(sourcePath, sourceContentType);
        }
    }

    private static async Task<bool> HasColumnAsync(SqliteConnection connection, string table, string column, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM pragma_table_info($table) WHERE name=$column LIMIT 1";
        command.Parameters.AddWithValueSafe("$table", table);
        command.Parameters.AddWithValueSafe("$column", column);
        return await command.ExecuteScalarAsync(token) is not null;
    }
}
