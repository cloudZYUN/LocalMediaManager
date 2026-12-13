using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace LocalMediaManager.Bridge;

public sealed record SeekPreviewInfoDto(
    string Status,
    int IntervalSeconds,
    int Cols,
    int Rows,
    int TileWidth,
    int TileHeight,
    int Count,
    double DurationSeconds,
    string? ImageUrl = null);

public sealed record SeekPreviewSpriteFile(
    string Path,
    string ContentType);

public sealed class SeekPreviewService(
    string databasePath,
    MediaStoragePathResolver mediaStorage,
    FfmpegLocator ffmpegLocator,
    FfmpegPluginSettingsService ffmpegSettings,
    ResourceAccessTicketService tickets)
{
    public const int DefaultTileWidth = 160;
    public const int DefaultTileHeight = 90;
    public const long DefaultMaxCacheBytes = 300L * 1024 * 1024;
    public const int DefaultMaxCacheEntries = 2000;
    private const int MaxSpriteTiles = 36;
    private const int MaxSpriteCols = 6;

    private readonly SemaphoreSlim generateGate = new(2, 2);
    private readonly ConcurrentDictionary<string, byte> inFlight = new(StringComparer.Ordinal);

    internal static (int IntervalSeconds, int Cols, int Rows, int Count) ComputeGrid(
        double durationSeconds,
        int tileWidth = DefaultTileWidth,
        int tileHeight = DefaultTileHeight)
    {
        double safeDur = double.IsFinite(durationSeconds) && durationSeconds > 0 ? durationSeconds : 60d;
        int interval = safeDur < 30d
            ? Math.Max(1, (int)Math.Floor(safeDur / 10d))
            : Math.Max(5, (int)Math.Ceiling(safeDur / MaxSpriteTiles));
        int count = Math.Clamp((int)Math.Ceiling(safeDur / interval), 1, MaxSpriteTiles);
        int cols = Math.Min(MaxSpriteCols, count);
        int rows = Math.Max(1, (int)Math.Ceiling(count / (double)cols));
        _ = tileWidth;
        _ = tileHeight;
        return (interval, cols, rows, count);
    }

    internal static string[] BuildSingleFrameSeekArgs(
        string inputPath,
        double timestampSeconds,
        int tileWidth = DefaultTileWidth,
        int tileHeight = DefaultTileHeight)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
            throw new ArgumentException("视频文件路径不能为空。", nameof(inputPath));

        double safeTs = double.IsFinite(timestampSeconds) && timestampSeconds > 0 ? timestampSeconds : 0d;
        int safeW = Math.Clamp(tileWidth, 48, 480);
        int safeH = Math.Clamp(tileHeight, 28, 360);
        string filter = $"scale={safeW}:{safeH}:force_original_aspect_ratio=decrease,pad={safeW}:{safeH}:(ow-iw)/2:(oh-ih)/2:black";

        return
        [
            "-hide_banner",
            "-loglevel", "error",
            "-ss", safeTs.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", inputPath,
            "-frames:v", "1",
            "-vf", filter,
            "-f", "image2pipe",
            "-vcodec", "mjpeg",
            "pipe:1",
        ];
    }

    internal static string[] BuildSpriteFfmpegArgs(
        string inputPath,
        string outputPath,
        int intervalSeconds,
        int cols,
        int rows,
        int tileWidth = DefaultTileWidth,
        int tileHeight = DefaultTileHeight,
        bool keyframesOnly = true)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
            throw new ArgumentException("视频文件路径不能为空。", nameof(inputPath));
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("输出雪碧图路径不能为空。", nameof(outputPath));

        int safeInterval = Math.Max(1, intervalSeconds);
        int safeCols = Math.Clamp(cols, 1, 16);
        int safeRows = Math.Clamp(rows, 1, 16);
        int safeW = Math.Clamp(tileWidth, 48, 480);
        int safeH = Math.Clamp(tileHeight, 28, 360);

        string filter =
            $"fps=1/{safeInterval.ToString(CultureInfo.InvariantCulture)}," +
            $"scale={safeW}:{safeH}:force_original_aspect_ratio=decrease," +
            $"pad={safeW}:{safeH}:(ow-iw)/2:(oh-ih)/2:black," +
            $"tile={safeCols}x{safeRows}";

        var args = new List<string>(16) {
            "-hide_banner",
            "-loglevel", "error",
        };
        if (keyframesOnly) {
            args.Add("-skip_frame");
            args.Add("nokey");
        }
        args.AddRange([
            "-i", inputPath,
            "-vf", filter,
            "-frames:v", "1",
            "-c:v", "libwebp",
            "-quality", "68",
            "-y", outputPath,
        ]);
        return [.. args];
    }

    public async Task<SeekPreviewInfoDto> GetOrStartAsync(long movieId, long? mediaFileId, CancellationToken token, double? durationHint = null)
    {
        VideoTarget? target = await ResolveVideoTargetAsync(movieId, mediaFileId, token);
        if (target is null)
            return new("unavailable", 5, 1, 1, DefaultTileWidth, DefaultTileHeight, 0, 0);

        var fileInfo = new FileInfo(target.FilePath);
        if (!fileInfo.Exists || !MediaFileExtensions.IsPlayableVideoFile(target.FilePath))
            return new("unavailable", 5, 1, 1, DefaultTileWidth, DefaultTileHeight, 0, 0);

        double durationSeconds = target.DurationSeconds > 0
            ? target.DurationSeconds
            : (durationHint is > 0 && double.IsFinite(durationHint.Value) ? durationHint.Value : 0);
        if (durationSeconds <= 0)
            return new("unavailable", 5, 1, 1, DefaultTileWidth, DefaultTileHeight, 0, 0);

        string? ffmpegPath = await ResolveFfmpegPathAsync(token);
        string cacheDir = await mediaStorage.ResolveSeekPreviewCacheDirectoryAsync(token);
        string baseName = CacheFileStem(movieId, target.MediaFileId, fileInfo);
        string imagePath = Path.Combine(cacheDir, baseName + ".webp");
        string metaPath = Path.Combine(cacheDir, baseName + ".json");

        SeekPreviewMeta? existing = TryReadMeta(metaPath, imagePath);
        if (existing is not null) {
            TouchCacheTimestamp(imagePath);
            string imageUrl = IssueImageUrl(movieId, target.MediaFileId);
            return new(
                "ready",
                existing.IntervalSeconds,
                existing.Cols,
                existing.Rows,
                existing.TileWidth,
                existing.TileHeight,
                existing.Count,
                existing.DurationSeconds,
                imageUrl);
        }

        if (string.IsNullOrWhiteSpace(ffmpegPath))
            return new("unavailable", 5, 1, 1, DefaultTileWidth, DefaultTileHeight, 0, durationSeconds);

        var (interval, cols, rows, count) = ComputeGrid(durationSeconds);
        if (inFlight.TryAdd(baseName, 0)) {
            _ = Task.Run(() => GenerateInBackgroundAsync(
                baseName, target.FilePath, ffmpegPath!, cacheDir, imagePath, metaPath,
                interval, cols, rows, count, durationSeconds));
        }

        return new("generating", interval, cols, rows, DefaultTileWidth, DefaultTileHeight, count, durationSeconds);
    }

    public async Task<SeekPreviewSpriteFile?> ReadSpriteFileAsync(
        long movieId,
        long? mediaFileId,
        CancellationToken token)
    {
        VideoTarget? target = await ResolveVideoTargetAsync(movieId, mediaFileId, token);
        if (target is null) return null;
        var fileInfo = new FileInfo(target.FilePath);
        if (!fileInfo.Exists) return null;

        string cacheDir = await mediaStorage.ResolveSeekPreviewCacheDirectoryAsync(token);
        string imagePath = Path.Combine(cacheDir, CacheFileStem(movieId, target.MediaFileId, fileInfo) + ".webp");
        if (!File.Exists(imagePath)) return null;
        TouchCacheTimestamp(imagePath);
        return new(imagePath, "image/webp");
    }

    private string IssueImageUrl(long movieId, long mediaFileId)
    {
        var ticket = tickets.Issue(movieId, "image", ResourceAccessTicketService.DefaultImageLifetime, "seek-preview");
        return $"/api/videos/{movieId}/seek-preview/image?mediaFileId={mediaFileId}&ticket={Uri.EscapeDataString(ticket.Token)}";
    }

    private async Task GenerateInBackgroundAsync(
        string baseName,
        string videoPath,
        string ffmpegPath,
        string cacheDir,
        string imagePath,
        string metaPath,
        int interval,
        int cols,
        int rows,
        int count,
        double durationSeconds)
    {
        bool acquired = false;
        try {
            await generateGate.WaitAsync(CancellationToken.None);
            acquired = true;
            if (TryReadMeta(metaPath, imagePath) is not null)
                return;

            Directory.CreateDirectory(cacheDir);
            string tempWebp = Path.Combine(cacheDir, $"{baseName}.{Guid.NewGuid():N}.tmp.webp");
            try {
                bool builtFast = await GenerateFastSpriteAsync(
                    videoPath, ffmpegPath, tempWebp, interval, cols, rows, count, durationSeconds);
                if (!builtFast || !File.Exists(tempWebp) || new FileInfo(tempWebp).Length <= 0) {
                    TryDelete(tempWebp);
                    bool fallbackOk = await RunSpriteFfmpegAsync(ffmpegPath, BuildSpriteFfmpegArgs(
                        videoPath, tempWebp, interval, cols, rows, DefaultTileWidth, DefaultTileHeight, keyframesOnly: true));
                    if (!fallbackOk || !File.Exists(tempWebp) || new FileInfo(tempWebp).Length <= 0) {
                        TryDelete(tempWebp);
                        return;
                    }
                }

                File.Move(tempWebp, imagePath, overwrite: true);
                TouchCacheTimestamp(imagePath);
                var meta = new SeekPreviewMeta(interval, cols, rows, DefaultTileWidth, DefaultTileHeight, count, durationSeconds);
                string tempMeta = Path.Combine(cacheDir, $"{baseName}.{Guid.NewGuid():N}.tmp.json");
                await File.WriteAllTextAsync(tempMeta, JsonSerializer.Serialize(meta));
                File.Move(tempMeta, metaPath, overwrite: true);
                EnforceLruBudget(cacheDir);
            } catch {
                TryDelete(tempWebp);
            }
        } finally {
            if (acquired) generateGate.Release();
            inFlight.TryRemove(baseName, out _);
        }
    }

    private static async Task<bool> GenerateFastSpriteAsync(
        string videoPath,
        string ffmpegPath,
        string outputWebpPath,
        int interval,
        int cols,
        int rows,
        int count,
        double durationSeconds)
    {
        if (count <= 0) return false;
        byte[]?[] frames = new byte[]?[count];
        using var overallCts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        double maxTimestamp = Math.Max(0.2d, durationSeconds - 0.5d);

        try {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, count),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = overallCts.Token },
                async (index, ct) =>
                {
                    double targetSeconds = Math.Min(maxTimestamp, index * (double)interval + Math.Min(1.0d, interval * 0.25d));
                    string[] args = BuildSingleFrameSeekArgs(videoPath, targetSeconds, DefaultTileWidth, DefaultTileHeight);
                    frames[index] = await CaptureSingleFrameBytesAsync(ffmpegPath, args, ct);
                });
        } catch (OperationCanceledException) {
            // Fall through and stitch whatever frames succeeded if any.
        }

        byte[]? webpBytes = StitchFramesToWebp(frames, cols, rows, DefaultTileWidth, DefaultTileHeight);
        if (webpBytes is null || webpBytes.Length == 0)
            return false;

        await File.WriteAllBytesAsync(outputWebpPath, webpBytes);
        return true;
    }

    internal static byte[]? StitchFramesToWebp(
        IReadOnlyList<byte[]?> encodedFrames,
        int cols,
        int rows,
        int tileWidth = DefaultTileWidth,
        int tileHeight = DefaultTileHeight)
    {
        if (encodedFrames.Count == 0 || cols <= 0 || rows <= 0 || tileWidth <= 0 || tileHeight <= 0)
            return null;

        var decoded = new SKBitmap?[encodedFrames.Count];
        SKBitmap? firstValid = null;
        try {
            for (int i = 0; i < encodedFrames.Count; i++) {
                byte[]? bytes = encodedFrames[i];
                if (bytes is null || bytes.Length == 0) continue;
                try {
                    SKBitmap? bmp = SKBitmap.Decode(bytes);
                    if (bmp is not null && bmp.Width > 0 && bmp.Height > 0) {
                        decoded[i] = bmp;
                        firstValid ??= bmp;
                    } else {
                        bmp?.Dispose();
                    }
                } catch {
                    // Skip malformed frame bytes.
                }
            }

            if (firstValid is null)
                return null;

            using var sheet = new SKBitmap(cols * tileWidth, rows * tileHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(sheet);
            canvas.Clear(SKColors.Black);

            SKBitmap? lastSeen = firstValid;
            for (int i = 0; i < encodedFrames.Count; i++) {
                SKBitmap? tile = decoded[i];
                if (tile is not null) lastSeen = tile;
                else tile = lastSeen;
                if (tile is null) continue;

                int col = i % cols;
                int row = i / cols;
                var dest = SKRect.Create(col * tileWidth, row * tileHeight, tileWidth, tileHeight);
                using SKImage tileImg = SKImage.FromBitmap(tile);
                canvas.DrawImage(tileImg, dest, new SKSamplingOptions(SKFilterMode.Linear));
            }
            canvas.Flush();

            using SKImage image = SKImage.FromBitmap(sheet);
            using SKData? data = image.Encode(SKEncodedImageFormat.Webp, 68);
            return data?.ToArray();
        } finally {
            foreach (SKBitmap? bmp in decoded)
                bmp?.Dispose();
        }
    }

    private static async Task<byte[]?> CaptureSingleFrameBytesAsync(string ffmpegPath, string[] args, CancellationToken parentToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        cts.CancelAfter(TimeSpan.FromSeconds(6));

        var startInfo = new ProcessStartInfo {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args)
            startInfo.ArgumentList.Add(arg);

        using Process? process = Process.Start(startInfo);
        if (process is null) return null;
        try { process.StandardInput.Close(); } catch { }

        using var ms = new MemoryStream();
        Task copyTask = process.StandardOutput.BaseStream.CopyToAsync(ms, cts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
        try {
            await Task.WhenAll(copyTask, stderrTask);
            await process.WaitForExitAsync(cts.Token);
            if (process.ExitCode != 0 || ms.Length == 0)
                return null;
            return ms.ToArray();
        } catch {
            try { process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
    }

    internal static (int DeletedEntries, long FreedBytes) EnforceLruBudget(
        string cacheDir,
        long maxBytes = DefaultMaxCacheBytes,
        int maxEntries = DefaultMaxCacheEntries)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
            return (0, 0);

        List<FileInfo> files;
        try {
            files = new DirectoryInfo(cacheDir)
                .EnumerateFiles("*.webp", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f.LastWriteTimeUtc)
                .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        } catch {
            return (0, 0);
        }

        long totalBytes = files.Sum(f => f.Length);
        int count = files.Count;
        int deleted = 0;
        long freed = 0;

        foreach (FileInfo webp in files) {
            if (totalBytes <= maxBytes && count <= maxEntries)
                break;

            long fileSize = webp.Length;
            string metaPath = Path.ChangeExtension(webp.FullName, ".json");
            long metaSize = 0;
            try {
                if (File.Exists(metaPath))
                    metaSize = new FileInfo(metaPath).Length;
            } catch { }

            TryDelete(webp.FullName);
            TryDelete(metaPath);

            totalBytes -= fileSize;
            count--;
            deleted++;
            freed += fileSize + metaSize;
        }

        return (deleted, freed);
    }

    private static void TouchCacheTimestamp(string imagePath)
    {
        try {
            File.SetLastWriteTimeUtc(imagePath, DateTime.UtcNow);
        } catch {
            // Non-fatal on read-only mounts or concurrent moves.
        }
    }

    private static async Task<bool> RunSpriteFfmpegAsync(string ffmpegPath, string[] args)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var startInfo = new ProcessStartInfo {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args)
            startInfo.ArgumentList.Add(arg);

        using Process? process = Process.Start(startInfo);
        if (process is null) return false;
        try { process.StandardInput.Close(); } catch { }
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        try {
            await process.WaitForExitAsync(cts.Token);
            await Task.WhenAll(stderrTask, stdoutTask);
            return process.ExitCode == 0;
        } catch {
            try { process.Kill(entireProcessTree: true); } catch { }
            return false;
        }
    }

    private async Task<string?> ResolveFfmpegPathAsync(CancellationToken token)
    {
        string? configured = null;
        try {
            FfmpegPluginSettingsDto dto = await ffmpegSettings.ReadAsync(token);
            configured = dto.ExecutablePath;
        } catch (OperationCanceledException) {
            throw;
        } catch {
            // Fall back to default locator probes.
        }
        FfmpegLookupResult lookup = ffmpegLocator.Locate(configured);
        return lookup.Found && !string.IsNullOrWhiteSpace(lookup.Path) ? lookup.Path : null;
    }

    private async Task<VideoTarget?> ResolveVideoTargetAsync(long movieId, long? mediaFileId, CancellationToken token)
    {
        if (!File.Exists(databasePath)) return null;
        using (SqlitePriority.EnterForeground()) {
            await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, token);
            await using SqliteCommand command = connection.CreateCommand();
            if (mediaFileId is > 0) {
                command.CommandText = """
                    SELECT f.Id, COALESCE(f.FilePath,''), COALESCE(NULLIF(f.DurationSeconds,0), m.DurationSeconds, 0)
                      FROM MediaFiles f
                      JOIN Movies m ON m.Id=f.MovieId
                     WHERE f.Id=$fileId AND f.MovieId=$movieId AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                     LIMIT 1
                    """;
                command.Parameters.AddWithValueSafe("$fileId", mediaFileId.Value);
                command.Parameters.AddWithValueSafe("$movieId", movieId);
            } else {
                command.CommandText = """
                    SELECT f.Id, COALESCE(f.FilePath,''), COALESCE(NULLIF(f.DurationSeconds,0), m.DurationSeconds, 0)
                      FROM MediaFiles f
                      JOIN Movies m ON m.Id=f.MovieId
                     WHERE f.MovieId=$movieId AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                     ORDER BY f.IsPrimary DESC, f.Id
                     LIMIT 1
                    """;
                command.Parameters.AddWithValueSafe("$movieId", movieId);
            }
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            string path = reader.GetString(1);
            if (string.IsNullOrWhiteSpace(path)) return null;
            double duration = Convert.ToDouble(reader.GetValue(2), CultureInfo.InvariantCulture);
            return new(reader.GetInt64(0), path, duration);
        }
    }

    private static string CacheFileStem(long movieId, long mediaFileId, FileInfo fileInfo) =>
        $"movie-{movieId}-file-{mediaFileId}-{fileInfo.Length:x}-{fileInfo.LastWriteTimeUtc.Ticks:x}";

    private static SeekPreviewMeta? TryReadMeta(string metaPath, string imagePath)
    {
        try {
            if (!File.Exists(imagePath) || !File.Exists(metaPath) || new FileInfo(imagePath).Length <= 0)
                return null;
            return JsonSerializer.Deserialize<SeekPreviewMeta>(File.ReadAllText(metaPath));
        } catch {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try {
            if (File.Exists(path)) File.Delete(path);
        } catch {
            // ignore temp cleanup failure
        }
    }

    private sealed record VideoTarget(long MediaFileId, string FilePath, double DurationSeconds);

    private sealed record SeekPreviewMeta(
        int IntervalSeconds,
        int Cols,
        int Rows,
        int TileWidth,
        int TileHeight,
        int Count,
        double DurationSeconds);
}
