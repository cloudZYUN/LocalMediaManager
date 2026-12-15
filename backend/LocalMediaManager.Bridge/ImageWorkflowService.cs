using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using SkiaSharp;

namespace LocalMediaManager.Bridge;

public sealed record ImageReplaceCommand(
    string Path,
    double? CropX = null,
    double? CropY = null,
    double? CropWidth = null,
    double? CropHeight = null);
public sealed record ActorAvatarFromMovieCommand(
    long MovieId,
    double? CropX = null,
    double? CropY = null,
    double? CropWidth = null,
    double? CropHeight = null);
public sealed record ImageCropCommand(long? SourceImageId, double AspectRatio, string? Anchor);
public sealed record ImageDisplaySelectionCommand(bool Confirmed = false, string Target = "both");
public sealed record ImageDisplaySelectionResult(bool Changed, bool RequiresConfirmation, string Message);
public sealed record ImageDeletePreview(long ImageId, string Type, string FileName, string? Path, bool FileWillBeDeleted,
    string ConfirmationToken, IReadOnlyList<string> Warnings);
public sealed record ImageDeleteCommand(string ConfirmationToken);
public sealed record ImageTaskLaunchResult(long TaskId, string Status, string Type, string Message);
public sealed record SmartScreenshotBackfillCommand(IReadOnlyList<long>? MovieIds = null, int? MaxCount = null);
public sealed record SmartScreenshotBackfillResult(int Created, int Skipped, IReadOnlyList<long> TaskIds, string Message, int SkippedCloudCount = 0);
public sealed record CloudLibraryScreenshotBatchCommand(string Mode = "cover", int MaxCount = 50);
public sealed record CloudLibraryScreenshotBatchResult(
    int Created, int Reused, int SkippedExisting, int RemainingUnqueued,
    string Mode, IReadOnlyList<long> TaskIds, string Message);
public sealed record VideoGifCaptureCommand(double StartSeconds, double DurationSeconds = 5.0);

public sealed partial class ImageWorkflowService(string databasePath, string imageRoot, MediaStoragePathResolver pathResolver, ResourceAccessTicketService? tickets = null)
{
    internal const string HighQualityGifFilter =
        "fps=12,scale='if(gte(iw,ih),min(1280,iw),min(720,iw))':-2:flags=lanczos+accurate_rnd+full_chroma_int,"
        + "split[s0][s1];"
        + "[s0]palettegen=max_colors=256:reserve_transparent=0:stats_mode=diff[p];"
        + "[s1][p]paletteuse=dither=floyd_steinberg:diff_mode=rectangle";
    private static readonly HashSet<string> SupportedTypes = new(StringComparer.OrdinalIgnoreCase)
        { "Poster", "Thumbnail", "Fanart", "Preview", "Screenshot", "GeneratedCard", "GIF" };
    private string CacheRoot => Path.GetFullPath(Path.Combine(imageRoot, ".lmm-cache", "thumbnails"));

    public async Task<ImageMutationResult> ReplaceAsync(long movieId, string type, string sourcePath,
        CancellationToken cancellationToken = default, bool allowOverwriteLocked = false)
    {
        using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [], cancellationToken);

        string normalized = NormalizeType(type);
        if (!SupportedTypes.Contains(normalized)) throw new ArgumentException("不支持的图片类型。");
        string fullSource = Path.GetFullPath(sourcePath ?? "");
        if (!File.Exists(fullSource)) throw new KeyNotFoundException($"图片文件不存在：{fullSource}");

        ImageValidationResult validation = await ImageFileValidator.ValidateAsync(fullSource, null, cancellationToken, verifyDecode: true);
        if (!validation.Valid) throw new InvalidDataException(validation.Error ?? "图片校验失败。");
        if (normalized == "GIF" && !string.Equals(validation.ContentType, "image/gif", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请上传有效的 GIF 动图文件。");

        bool multiAssetType = normalized is "Preview" or "Screenshot" or "GIF";
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        if (await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Movies WHERE Id=$movie", cancellationToken, ("$movie", movieId)) == 0)
            throw new KeyNotFoundException("影片不存在。");
        if (!multiAssetType && !allowOverwriteLocked
            && await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Images WHERE MovieId=$movie AND ImageType=$type AND IsLocked=1 AND COALESCE(SourceProvider,'')<>'ManualDisplay'",
                cancellationToken, ("$movie", movieId), ("$type", normalized)) > 0)
            throw new InvalidOperationException("该类型图片已锁定，请先解除锁定再替换。");

        MovieStorageContext movieCtx = await pathResolver.ResolveMovieContextAsync(movieId, cancellationToken);
        bool canonicalPerMovie = !multiAssetType
            && normalized is "Poster" or "Fanart" or "Thumbnail"
            && !string.IsNullOrWhiteSpace(movieCtx.DedicatedMovieDirectory);
        string? suffix = canonicalPerMovie ? null : $"user-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..4]}";
        MediaStorageSettingsDto storageSettings = await pathResolver.GetSettingsAsync(cancellationToken);
        string target = pathResolver.ResolveForMovie(storageSettings, movieCtx, normalized, Extension(validation.ContentType), null, suffix).FullPath;
        pathResolver.EnsureDirectoryForWrite(target);
        // Copy outside SQLite write transaction so slow NAS file I/O never holds the DB write lock.
        string? backupTargetPath = null;
        string stageTempPath = FileMutationPaths.TempPath(target);
        try {
            File.Copy(fullSource, stageTempPath, false);
            if (canonicalPerMovie && File.Exists(target)) {
                backupTargetPath = FileMutationPaths.BackupPath(target);
                File.Move(target, backupTargetPath);
            }
            File.Move(stageTempPath, target);
        } catch {
            TryDelete(stageTempPath);
            if (backupTargetPath is not null && File.Exists(backupTargetPath) && !File.Exists(target)) {
                try { File.Move(backupTargetPath, target); } catch { }
            }
            throw;
        }
        bool committed = false;
        List<string> oldManualDisplayPaths = [];
        List<string> supersededSameTypePaths = [];
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        using var diagnostics = SqliteLockDiagnostics.Begin("ImageWorkflow", nameof(ReplaceAsync), null, movieId, transaction);
        try {
            if (canonicalPerMovie) {
                await using (SqliteCommand oldQuery = connection.CreateCommand()) {
                    oldQuery.Transaction = transaction;
                    oldQuery.CommandText = "SELECT FilePath FROM Images WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type AND trim(COALESCE(FilePath,''))<>''";
                    oldQuery.Parameters.AddWithValueSafe("$movie", movieId);
                    oldQuery.Parameters.AddWithValueSafe("$type", normalized);
                    await using SqliteDataReader r = await oldQuery.ExecuteReaderAsync(cancellationToken);
                    while (await r.ReadAsync(cancellationToken))
                        supersededSameTypePaths.Add(r.GetString(0));
                }
                await ExecuteAsync(connection, transaction,
                    OperatingSystem.IsWindows()
                        ? "DELETE FROM Images WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type AND lower(FilePath)=lower($path)"
                        : "DELETE FROM Images WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type AND FilePath=$path",
                    cancellationToken, ("$movie", movieId), ("$type", normalized), ("$path", target));
            }
            if (normalized is "Poster" or "GeneratedCard") {
                oldManualDisplayPaths.AddRange(await RemovePreviousManualDisplayAsync(connection, transaction, movieId, removeWall: true, removeDetail: false, cancellationToken, includeManualCrop: normalized == "Poster"));
                await ClearAutoFaceCoverCropAsync(connection, transaction, movieId, cancellationToken);
            } else if (normalized == "Fanart")
                oldManualDisplayPaths.AddRange(await RemovePreviousManualDisplayAsync(connection, transaction, movieId, removeWall: false, removeDetail: true, cancellationToken));
            if ((allowOverwriteLocked || canonicalPerMovie) && !multiAssetType) {
                await ExecuteAsync(connection, transaction,
                    "UPDATE Images SET IsPrimary=0,UpdatedAt=$at WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type AND IsPrimary=1",
                    cancellationToken, ("$at", Now()), ("$movie", movieId), ("$type", normalized));
            }
            bool markPrimary = !multiAssetType && normalized is "Poster" or "Thumbnail" or "Fanart" or "GeneratedCard";
            await RegisterImageAsync(connection, movieId, normalized, target, validation, "User", false,
                markPrimary, "LocalReplace", cancellationToken, transaction);
            await transaction.CommitAsync(cancellationToken);
            committed = true;
            diagnostics?.Complete("commit");
            if (backupTargetPath is not null) TryDelete(backupTargetPath);
            foreach (string oldPath in oldManualDisplayPaths.Concat(supersededSameTypePaths).Distinct(StringComparer.OrdinalIgnoreCase)) {
                if (!string.Equals(oldPath, target, StringComparison.OrdinalIgnoreCase)
                    && await IsInsideControlledImageRootAsync(oldPath, cancellationToken, movieId))
                    TryDelete(oldPath);
            }
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
            await InvalidateMovieCacheAsync(connection, movieId, cancellationToken);
            string actionLabel = multiAssetType ? "已上传并锁定" : "已替换并锁定";
            return new(true, $"{Label(normalized)} {actionLabel}，缓存已刷新。");
        } catch {
            if (!committed) {
                try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
                diagnostics?.Complete("rollback");
                TryDelete(target);
                if (backupTargetPath is not null && File.Exists(backupTargetPath) && !File.Exists(target)) {
                    try { File.Move(backupTargetPath, target); } catch { }
                }
            }
            throw;
        }
    }

    public async Task<ImageMutationResult> ReplaceActorAvatarAsync(long actorId, string sourcePath,
        CancellationToken cancellationToken = default,
        double? cropX = null, double? cropY = null, double? cropWidth = null, double? cropHeight = null)
    {
        if (actorId <= 0) throw new ArgumentException("演员 ID 无效。", nameof(actorId));
        string fullSource = Path.GetFullPath(sourcePath ?? "");
        if (!File.Exists(fullSource)) throw new KeyNotFoundException($"图片文件不存在：{fullSource}");

        ImageValidationResult validation = await ImageFileValidator.ValidateAsync(fullSource, null, cancellationToken, verifyDecode: true);
        if (!validation.Valid) throw new InvalidDataException(validation.Error ?? "图片校验失败。");

        bool hasCrop = cropX.HasValue && cropY.HasValue && cropWidth.HasValue && cropHeight.HasValue
            && cropWidth.Value > 0.01 && cropHeight.Value > 0.01;
        if (hasCrop) {
            string croppedTempPath = Path.Combine(Path.GetTempPath(), $"lmm-actor-avatar-{actorId}-{Guid.NewGuid():N}.jpg");
            try {
                byte[] jpeg = CropImageNormalized(fullSource, cropX!.Value, cropY!.Value, cropWidth!.Value, cropHeight!.Value);
                await File.WriteAllBytesAsync(croppedTempPath, jpeg, cancellationToken);
                return await ReplaceActorAvatarAsync(actorId, croppedTempPath, cancellationToken);
            } finally {
                TryDelete(croppedTempPath);
            }
        }

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        string? actorName;
        await using (SqliteCommand nameQuery = connection.CreateCommand()) {
            nameQuery.CommandText = "SELECT Name FROM Actors WHERE Id=$id AND Id>0";
            nameQuery.Parameters.AddWithValueSafe("$id", actorId);
            actorName = Convert.ToString(await nameQuery.ExecuteScalarAsync(cancellationToken));
        }
        if (string.IsNullOrWhiteSpace(actorName))
            throw new KeyNotFoundException("演员不存在。");

        string suffix = $"user-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..6]}";
        string target = (await pathResolver.ResolveForActorAvatarAsync(
            actorId, actorName, Extension(validation.ContentType), suffix, cancellationToken)).FullPath;
        pathResolver.EnsureDirectoryForWrite(target);
        // Copy outside SQLite write transaction so slow storage I/O never holds the DB write lock.
        File.Copy(fullSource, target, false);

        bool committed = false;
        var oldUserAvatarPaths = new List<string>();
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        using var diagnostics = SqliteLockDiagnostics.Begin("ImageWorkflow", nameof(ReplaceActorAvatarAsync), null, null, transaction);
        try {
            await using (SqliteCommand oldQuery = connection.CreateCommand()) {
                oldQuery.Transaction = transaction;
                oldQuery.CommandText = "SELECT FilePath FROM Images WHERE MovieId IS NULL AND ActorId=$actor AND ImageType='ActorAvatar' AND Ownership='User' AND FilePath IS NOT NULL";
                oldQuery.Parameters.AddWithValueSafe("$actor", actorId);
                await using SqliteDataReader reader = await oldQuery.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    oldUserAvatarPaths.Add(reader.GetString(0));
            }
            string at = Now();
            await ExecuteAsync(connection, transaction,
                "UPDATE Images SET IsPrimary=0,IsLocked=0,UpdatedAt=$at WHERE MovieId IS NULL AND ActorId=$actor AND ImageType='ActorAvatar'",
                cancellationToken, ("$at", at), ("$actor", actorId));
            await ExecuteAsync(connection, transaction, """
                INSERT INTO Images(MovieId,ActorId,ImageType,FilePath,Width,Height,FileSize,FileHash,IsPrimary,SourceProvider,
                    DownloadedAt,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,ValidatedAt)
                VALUES(NULL,$actor,'ActorAvatar',$path,$width,$height,$size,$hash,1,'LocalReplace',
                    $at,$at,$at,'User',1,0,$content,'Valid',$at)
                """, cancellationToken, ("$actor", actorId), ("$path", target), ("$width", validation.Width),
                ("$height", validation.Height), ("$size", validation.FileSize), ("$hash", validation.Sha256),
                ("$at", at), ("$content", validation.ContentType));
            if (await SqlitePriority.ColumnExistsAsync(connection, "Actors", "AvatarFetchStatus", cancellationToken, transaction)) {
                await ExecuteAsync(connection, transaction,
                    "UPDATE Actors SET AvatarFetchStatus='Ready', AvatarFetchReason=NULL, AvatarCheckedAt=$at, UpdatedAt=$at WHERE Id=$actor",
                    cancellationToken, ("$actor", actorId), ("$at", at));
            }
            await transaction.CommitAsync(cancellationToken);
            committed = true;
            diagnostics?.Complete("commit");

            foreach (string oldPath in oldUserAvatarPaths.Distinct(StringComparer.OrdinalIgnoreCase)) {
                if (!string.Equals(oldPath, target, StringComparison.OrdinalIgnoreCase)
                    && await pathResolver.IsInsideMediaStorageAsync(oldPath, cancellationToken))
                    TryDelete(oldPath);
            }
            TryDeleteActorThumbnailCache(actorId);
            LibraryCacheVersion.BumpMetadata(databasePath);
            return new(true, "演员头像已更新并锁定。");
        } catch {
            if (!committed) {
                try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
                diagnostics?.Complete("rollback");
                TryDelete(target);
            }
            throw;
        }
    }

    public async Task<ImageMutationResult> SetActorAvatarFromMovieAsync(long actorId, long movieId,
        CancellationToken cancellationToken = default,
        double? cropX = null, double? cropY = null, double? cropWidth = null, double? cropHeight = null)
    {
        if (actorId <= 0) throw new ArgumentException("演员 ID 无效。", nameof(actorId));
        if (movieId <= 0) throw new ArgumentException("影片 ID 无效。", nameof(movieId));

        string? resolvedPath = null;
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken)) {
            if (await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Actors WHERE Id=$id AND Id>0", cancellationToken, ("$id", actorId)) == 0)
                throw new KeyNotFoundException("演员不存在。");
            if (await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Movies WHERE Id=$id", cancellationToken, ("$id", movieId)) == 0)
                throw new KeyNotFoundException("影片不存在。");

            var candidates = new List<string>();
            await using (SqliteCommand cmd = connection.CreateCommand()) {
                cmd.CommandText = """
                    SELECT FilePath
                      FROM Images
                     WHERE MovieId=$movie AND FilePath IS NOT NULL AND trim(FilePath)<>''
                     ORDER BY CASE ImageType
                                  WHEN 'GeneratedCard' THEN 0
                                  WHEN 'Poster' THEN 1
                                  WHEN 'Thumbnail' THEN 2
                                  WHEN 'Fanart' THEN 3
                                  WHEN 'Screenshot' THEN 4
                                  ELSE 5
                              END,
                              IsLocked DESC, IsPrimary DESC, Id DESC
                    """;
                cmd.Parameters.AddWithValueSafe("$movie", movieId);
                await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    candidates.Add(reader.GetString(0));
            }
            if (await SqlitePriority.TableExistsAsync(connection, "GeneratedCoverInfo", token: cancellationToken)) {
                await using SqliteCommand coverCmd = connection.CreateCommand();
                coverCmd.CommandText = "SELECT GeneratedCoverPath FROM GeneratedCoverInfo WHERE MovieId=$movie AND trim(COALESCE(GeneratedCoverPath,''))<>'' LIMIT 1";
                coverCmd.Parameters.AddWithValueSafe("$movie", movieId);
                string? gen = Convert.ToString(await coverCmd.ExecuteScalarAsync(cancellationToken));
                if (!string.IsNullOrWhiteSpace(gen)) candidates.Add(gen);
            }
            foreach (string rawPath in candidates) {
                string? existing = MediaStoragePathCompatibility.ResolveExistingPath(rawPath, imageRoot);
                if (!string.IsNullOrWhiteSpace(existing)) {
                    resolvedPath = existing;
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(resolvedPath))
            throw new KeyNotFoundException("该影片暂无可用封面或截图文件。");

        return await ReplaceActorAvatarAsync(actorId, resolvedPath, cancellationToken, cropX, cropY, cropWidth, cropHeight);
    }

    /// <summary>
    /// Crops a normalized rectangle (each value 0..1, origin top-left) from the
    /// source image (applying EXIF orientation first so portrait photos match the
    /// browser preview), clamps it inside the bitmap with a 16px minimum side,
    /// composites transparent pixels onto white, and returns a quality-92 JPEG.
    /// </summary>
    internal static byte[] CropImageNormalized(string sourcePath, double cropX, double cropY, double cropWidth, double cropHeight)
    {
        using SKBitmap bitmap = DecodeUprightBitmap(sourcePath);

        const int minimumSide = 16;
        int pixelX = (int)Math.Round(Math.Clamp(cropX, 0d, 1d) * bitmap.Width, MidpointRounding.AwayFromZero);
        int pixelY = (int)Math.Round(Math.Clamp(cropY, 0d, 1d) * bitmap.Height, MidpointRounding.AwayFromZero);
        int pixelWidth = (int)Math.Round(Math.Clamp(cropWidth, 0d, 1d) * bitmap.Width, MidpointRounding.AwayFromZero);
        int pixelHeight = (int)Math.Round(Math.Clamp(cropHeight, 0d, 1d) * bitmap.Height, MidpointRounding.AwayFromZero);
        int minWidth = Math.Min(minimumSide, bitmap.Width);
        int minHeight = Math.Min(minimumSide, bitmap.Height);
        pixelX = Math.Clamp(pixelX, 0, Math.Max(0, bitmap.Width - minWidth));
        pixelY = Math.Clamp(pixelY, 0, Math.Max(0, bitmap.Height - minHeight));
        pixelWidth = Math.Clamp(pixelWidth, minWidth, bitmap.Width - pixelX);
        pixelHeight = Math.Clamp(pixelHeight, minHeight, bitmap.Height - pixelY);

        using var cropped = new SKBitmap(pixelWidth, pixelHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (SKImage sourceImage = SKImage.FromBitmap(bitmap))
        using (var canvas = new SKCanvas(cropped)) {
            // Output is always JPEG (no alpha channel): composite transparent PNG/WebP pixels onto white instead of black.
            canvas.Clear(SKColors.White);
            canvas.DrawImage(sourceImage,
                new SKRect(pixelX, pixelY, pixelX + pixelWidth, pixelY + pixelHeight),
                new SKRect(0, 0, pixelWidth, pixelHeight),
                new SKSamplingOptions(SKFilterMode.Linear));
        }
        using SKImage image = SKImage.FromBitmap(cropped);
        using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 92);
        return data.ToArray();
    }

    private static SKBitmap DecodeUprightBitmap(string sourcePath)
    {
        SKEncodedOrigin origin = SKEncodedOrigin.TopLeft;
        SKBitmap? decoded = null;
        using (FileStream stream = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (SKCodec? codec = SKCodec.Create(stream)) {
            if (codec is not null) {
                origin = codec.EncodedOrigin;
                var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
                if (info.Width > 0 && info.Height > 0) {
                    var candidate = new SKBitmap(info);
                    if (codec.GetPixels(info, candidate.GetPixels()) == SKCodecResult.Success)
                        decoded = candidate;
                    else
                        candidate.Dispose();
                }
            }
        }
        decoded ??= SKBitmap.Decode(sourcePath);
        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0) {
            decoded?.Dispose();
            throw new InvalidDataException("源图片无法解码。");
        }
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
            return decoded;

        bool swapsAxes = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        int w = decoded.Width;
        int h = decoded.Height;
        int targetW = swapsAxes ? h : w;
        int targetH = swapsAxes ? w : h;
        var oriented = new SKBitmap(targetW, targetH, SKColorType.Rgba8888, SKAlphaType.Premul);
        try {
            using var canvas = new SKCanvas(oriented);
            canvas.Clear(SKColors.Transparent);
            switch (origin) {
                case SKEncodedOrigin.TopRight:
                    canvas.Scale(-1, 1);
                    canvas.Translate(-w, 0);
                    break;
                case SKEncodedOrigin.BottomRight:
                    canvas.RotateDegrees(180);
                    canvas.Translate(-w, -h);
                    break;
                case SKEncodedOrigin.BottomLeft:
                    canvas.Scale(1, -1);
                    canvas.Translate(0, -h);
                    break;
                case SKEncodedOrigin.LeftTop:
                    canvas.RotateDegrees(90);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.RightTop:
                    canvas.Translate(h, 0);
                    canvas.RotateDegrees(90);
                    break;
                case SKEncodedOrigin.RightBottom:
                    canvas.Translate(h, w);
                    canvas.RotateDegrees(90);
                    canvas.Scale(-1, 1);
                    break;
                case SKEncodedOrigin.LeftBottom:
                    canvas.Translate(0, w);
                    canvas.RotateDegrees(270);
                    break;
            }
            using SKImage decodedImage = SKImage.FromBitmap(decoded);
            canvas.DrawImage(decodedImage, 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
            return oriented;
        } catch {
            oriented.Dispose();
            throw;
        } finally {
            decoded.Dispose();
        }
    }

    private void TryDeleteActorThumbnailCache(long actorId)
    {
        try {
            string cacheDir = Path.GetFullPath(Path.Combine(imageRoot, ".lmm-cache", "actor-thumbnails"));
            if (!Directory.Exists(cacheDir)) return;
            foreach (string file in Directory.EnumerateFiles(cacheDir, $"actor-{actorId}-*", SearchOption.TopDirectoryOnly))
                TryDelete(file);
        } catch { }
    }

    public async Task<ImageMutationResult> CropCardAsync(long movieId, ImageCropCommand command,
        CancellationToken cancellationToken = default)
    {
        using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [], cancellationToken);

        double aspectRatio = command.AspectRatio is >= 0.55 and <= 2.4 ? command.AspectRatio : 16.0 / 9.0;
        string anchor = NormalizeAnchor(command.Anchor);

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        if (await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Movies WHERE Id=$movie", cancellationToken, ("$movie", movieId)) == 0)
            throw new KeyNotFoundException("影片不存在。");

        ImageRow source = await ReadCropSourceAsync(connection, movieId, command.SourceImageId, cancellationToken);
        if (string.IsNullOrWhiteSpace(source.Path) || !File.Exists(source.Path))
            throw new KeyNotFoundException("没有可裁切的图片文件。");

        ImageValidationResult sourceValidation = await ImageFileValidator.ValidateAsync(source.Path, null, cancellationToken);
        if (!sourceValidation.Valid) throw new InvalidDataException(sourceValidation.Error ?? "源图片不可用。");

        using SKBitmap? bitmap = SKBitmap.Decode(source.Path);
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) throw new InvalidDataException("源图片无法解码。");

        SKRectI rect = CropRect(bitmap.Width, bitmap.Height, aspectRatio, anchor);
        using var cropped = new SKBitmap(rect.Width, rect.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(cropped)) {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(bitmap, rect, new SKRect(0, 0, rect.Width, rect.Height), new SKSamplingOptions(SKFilterMode.Linear));
        }

        string suffix = $"crop-{anchor}-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        string target = (await pathResolver.ResolveForMovieAsync(movieId, "GeneratedCard", ".jpg", null, suffix, cancellationToken)).FullPath;
        pathResolver.EnsureDirectoryForWrite(target);
        string temporary = target + $".{Guid.NewGuid():N}.part";
        try {
            using SKImage image = SKImage.FromBitmap(cropped);
            using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 92);
            await using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                data.SaveTo(output);
                await output.FlushAsync(cancellationToken);
            }
            ImageValidationResult validation = await ImageFileValidator.ValidateAsync(temporary, "image/jpeg", cancellationToken);
            if (!validation.Valid) throw new InvalidDataException(validation.Error ?? "裁切图片校验失败。");
            File.Move(temporary, target, false);
            try {
                await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
                await RegisterImageAsync(connection, movieId, "GeneratedCard", target, validation, "Generated", true, true, "ManualCrop", cancellationToken, transaction);
                await ClearAutoFaceCoverCropAsync(connection, transaction, movieId, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            } catch {
                TryDelete(target);
                throw;
            }
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
            await InvalidateMovieCacheAsync(connection, movieId, cancellationToken);
            return new(true, "卡图已裁切并保存到 WallCrops，缓存已刷新。");
        } catch {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            throw;
        }
    }

    public async Task<ImageDisplaySelectionResult> SetDisplayFromScreenshotAsync(long movieId, long imageId,
        ImageDisplaySelectionCommand command, CancellationToken cancellationToken = default)
    {
        using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [], cancellationToken);

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        ImageRow source = await ReadImageRowAsync(connection, imageId, cancellationToken);
        bool isScreenshot = string.Equals(source.Type, "Screenshot", StringComparison.OrdinalIgnoreCase);
        bool isStill = string.Equals(source.Type, "Preview", StringComparison.OrdinalIgnoreCase)
            || string.Equals(source.Type, "ExtraPic", StringComparison.OrdinalIgnoreCase);
        if (source.MovieId != movieId || (!isScreenshot && !isStill))
            throw new ArgumentException("只能将当前影片的截图或剧照设为展示图。", nameof(imageId));
        string sourceKindLabel = isStill ? "剧照" : "截图";
        if (string.IsNullOrWhiteSpace(source.Path) || !File.Exists(source.Path))
            throw new KeyNotFoundException($"所选{sourceKindLabel}文件不存在。");

        string normalizedTarget = (command.Target ?? "both").Trim().ToLowerInvariant() switch {
            "still" or "preview" => "still",
            "wall" or "card" or "poster" => "wall",
            "detail" or "fanart" or "hero" => "detail",
            _ => "both",
        };
        if (normalizedTarget == "still") {
            if (!isScreenshot)
                throw new ArgumentException("只能将当前影片的截图加入剧照。", nameof(imageId));
            ImageValidationResult stillValidation = await ImageFileValidator.ValidateAsync(source.Path, null, cancellationToken);
            if (!stillValidation.Valid) throw new InvalidDataException(stillValidation.Error ?? "所选截图校验失败。");

            if (!string.IsNullOrWhiteSpace(stillValidation.Sha256)) {
                await using SqliteCommand dupCmd = connection.CreateCommand();
                dupCmd.CommandText = """
                    SELECT FilePath FROM Images
                     WHERE MovieId=$movie AND ActorId IS NULL AND ImageType='Preview'
                       AND lower(COALESCE(FileHash,''))=lower($hash) AND FilePath IS NOT NULL
                    """;
                dupCmd.Parameters.AddWithValueSafe("$movie", movieId);
                dupCmd.Parameters.AddWithValueSafe("$hash", stillValidation.Sha256);
                await using SqliteDataReader dupReader = await dupCmd.ExecuteReaderAsync(cancellationToken);
                while (await dupReader.ReadAsync(cancellationToken)) {
                    string existingPath = dupReader.GetString(0);
                    if (File.Exists(existingPath))
                        return new(false, false, "该截图已在剧照列表中，无需重复添加。");
                }
            }

            long existingPreviewCount = await ScalarLongAsync(connection,
                "SELECT COUNT(*) FROM Images WHERE MovieId=$movie AND ActorId IS NULL AND ImageType='Preview'",
                cancellationToken, ("$movie", movieId));
            int nextIndex = Math.Max(1, (int)existingPreviewCount + 1);
            string stillSuffix = $"still-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..4]}";
            string stillPath = (await pathResolver.ResolveForMovieAsync(
                movieId, "Preview", Extension(stillValidation.ContentType), nextIndex, stillSuffix, cancellationToken)).FullPath;
            pathResolver.EnsureDirectoryForWrite(stillPath);
            File.Copy(source.Path, stillPath, false);

            bool stillCommitted = false;
            await using SqliteTransaction stillTx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            try {
                await RegisterImageAsync(connection, movieId, "Preview", stillPath, stillValidation, "User", false, false, "ManualStill", cancellationToken, stillTx);
                await stillTx.CommitAsync(cancellationToken);
                stillCommitted = true;
                LibraryCacheVersion.BumpMetadata(databasePath);
                SmartOrganizationReader.Invalidate(databasePath);
                await InvalidateMovieCacheAsync(connection, movieId, cancellationToken);
                return new(true, false, "已将所选截图加入剧照，原截图保持不变。");
            } catch {
                if (!stillCommitted) {
                    try { await stillTx.RollbackAsync(CancellationToken.None); } catch { }
                    TryDelete(stillPath);
                }
                throw;
            }
        }
        bool setWall = normalizedTarget is "wall" or "both";
        bool setDetail = normalizedTarget is "detail" or "both";
        string targetLabel = normalizedTarget switch {
            "wall" => "影片墙封面",
            "detail" => "详情封面",
            _ => "影片墙和详情页展示图",
        };

        bool requiresConfirmation = await RequiresDisplaySelectionConfirmationAsync(connection, movieId, cancellationToken);
        if (requiresConfirmation && !command.Confirmed)
            return new(false, true, $"该影片已有同步图片，确认后将使用所选{sourceKindLabel}覆盖{targetLabel}。");

        ImageValidationResult validation = await ImageFileValidator.ValidateAsync(source.Path, null, cancellationToken);
        if (!validation.Valid) throw new InvalidDataException(validation.Error ?? $"所选{sourceKindLabel}校验失败。");

        string suffix = $"display-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        string? cardPath = null;
        string? detailPath = null;
        if (setWall) {
            cardPath = (await pathResolver.ResolveForMovieAsync(movieId, "GeneratedCard", Extension(validation.ContentType), null, suffix, cancellationToken)).FullPath;
            pathResolver.EnsureDirectoryForWrite(cardPath);
            File.Copy(source.Path, cardPath, false);
        }
        if (setDetail) {
            try {
                detailPath = (await pathResolver.ResolveForMovieAsync(movieId, "Fanart", Extension(validation.ContentType), null, suffix, cancellationToken)).FullPath;
                pathResolver.EnsureDirectoryForWrite(detailPath);
                File.Copy(source.Path, detailPath, false);
            } catch {
                if (cardPath is not null) TryDelete(cardPath);
                throw;
            }
        }

        bool committed = false;
        List<string> oldManualDisplayPaths = [];
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try {
            oldManualDisplayPaths = await RemovePreviousManualDisplayAsync(connection, transaction, movieId, setWall, setDetail, cancellationToken);
            if (setWall && cardPath is not null) {
                await RegisterImageAsync(connection, movieId, "GeneratedCard", cardPath, validation, "User", false, true, "ManualDisplay", cancellationToken, transaction);
                await ClearAutoFaceCoverCropAsync(connection, transaction, movieId, cancellationToken);
                await ExecuteAsync(connection, transaction, "UPDATE Movies SET CoverSource='Screenshot',UpdatedAt=$at WHERE Id=$movie",
                    cancellationToken, ("$at", Now()), ("$movie", movieId));
            }
            if (setDetail && detailPath is not null) {
                await RegisterImageAsync(connection, movieId, "Fanart", detailPath, validation, "User", false, true, "ManualDisplay", cancellationToken, transaction);
            }
            await transaction.CommitAsync(cancellationToken);
            committed = true;
            foreach (string oldPath in oldManualDisplayPaths.Distinct(StringComparer.OrdinalIgnoreCase)) {
                if (await IsInsideControlledImageRootAsync(oldPath, cancellationToken, movieId)) TryDelete(oldPath);
            }
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
            await InvalidateMovieCacheAsync(connection, movieId, cancellationToken);
            return new(true, false, $"已将所选{sourceKindLabel}设为{targetLabel}，原{sourceKindLabel}保持不变。");
        } catch {
            if (!committed) {
                try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
                if (cardPath is not null) TryDelete(cardPath);
                if (detailPath is not null) TryDelete(detailPath);
            }
            throw;
        }
    }

    public async Task<ImageDisplaySelectionResult?> SelectExistingScreenshotAsDisplayAsync(long movieId,
        CancellationToken cancellationToken = default)
    {
        long? selectedImageId = null;
        {
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT Id,FilePath
                  FROM Images
                 WHERE MovieId=$movie AND ImageType='Screenshot'
                   AND FilePath IS NOT NULL AND trim(FilePath)<>''
                 ORDER BY IsPrimary DESC,Id DESC
                """;
            command.Parameters.AddWithValueSafe("$movie", movieId);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                long imageId = reader.GetInt64(0);
                string path = reader.GetString(1);
                if (!File.Exists(path)) continue;
                selectedImageId = imageId;
                break;
            }
        }
        return selectedImageId.HasValue
            ? await SetDisplayFromScreenshotAsync(movieId, selectedImageId.Value,
                new ImageDisplaySelectionCommand(Confirmed: true), cancellationToken)
            : null;
    }

    public async Task<ImageDeletePreview> PreviewDeleteAsync(long imageId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        ImageRow row = await ReadImageRowAsync(connection, imageId, cancellationToken);
        string fileName = row.Path is null ? row.Type : Path.GetFileName(row.Path);
        bool fileWillBeDeleted = row.Path is not null && File.Exists(row.Path) && await IsInsideControlledImageRootAsync(row.Path, cancellationToken, row.MovieId);
        var warnings = new List<string> { "将删除图片登记并刷新缓存。" };
        warnings.Add(fileWillBeDeleted ? "图片文件位于受控图片目录内，会一并删除。" : "图片文件不在受控图片目录内或不存在，只会删除数据库登记。");
        if (row.Locked) warnings.Add("该图片处于锁定状态，本次确认后仍会删除。");
        return new(row.Id, row.Type, fileName, row.Path, fileWillBeDeleted, DeleteToken(row, fileWillBeDeleted), warnings);
    }

    public async Task<ImageMutationResult> DeleteAsync(long imageId, string confirmationToken,
        CancellationToken cancellationToken = default)
    {
        ImageDeletePreview preview = await PreviewDeleteAsync(imageId, cancellationToken);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(preview.ConfirmationToken),
                Encoding.UTF8.GetBytes(confirmationToken ?? "")))
            throw new UnauthorizedAccessException("图片内容已变化，请重新预览后确认。");

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        ImageRow row = await ReadImageRowAsync(connection, imageId, cancellationToken);
        using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, row.MovieId, [row.Path], cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try {
            await ExecuteAsync(connection, transaction, "DELETE FROM Images WHERE Id=$id", cancellationToken, ("$id", imageId));
            if (preview.FileWillBeDeleted && row.Path is not null && File.Exists(row.Path)) File.Delete(row.Path);
            await transaction.CommitAsync(cancellationToken);
        } catch {
            try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
            throw;
        }
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        if (row.MovieId.HasValue) await InvalidateMovieCacheAsync(connection, row.MovieId.Value, cancellationToken);
        return new(true, $"{Label(row.Type)} 已删除，缓存已刷新。");
    }

    public async Task<PlatformOpenResult> RevealAsync(long imageId, PlatformCommandService platform,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        ImageRow row = await ReadImageRowAsync(connection, imageId, cancellationToken);
        if (string.IsNullOrWhiteSpace(row.Path)) throw new KeyNotFoundException("图片文件不存在。");
        return platform.RevealFile(row.Path);
    }

    public async Task<PlatformOpenResult> OpenDirectoryAsync(long imageId, PlatformCommandService platform,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        ImageRow row = await ReadImageRowAsync(connection, imageId, cancellationToken);
        if (string.IsNullOrWhiteSpace(row.Path)) throw new KeyNotFoundException("图片目录不存在。");
        return platform.OpenDirectory(row.Path);
    }

    public async Task RegisterGeneratedAsync(long movieId, string type, string path, CancellationToken cancellationToken = default)
    {
        using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [], cancellationToken);

        string normalized = NormalizeType(type);
        ImageValidationResult validation = await ImageFileValidator.ValidateAsync(path, null, cancellationToken);
        if (!validation.Valid) throw new InvalidDataException(validation.Error ?? "生成图片校验失败。");
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await RegisterImageAsync(connection, movieId, normalized, path, validation, "Generated", true,
            normalized is "Poster" or "Preview" or "GeneratedCard", "FFmpeg", cancellationToken);
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        await InvalidateMovieCacheAsync(connection, movieId, cancellationToken);
    }

    public async Task RegisterGeneratedBatchAsync(long movieId, string type, IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0) return;
        using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [], cancellationToken);
        string normalized = NormalizeType(type);
        var validated = new List<(string Path, ImageValidationResult Validation)>(paths.Count);
        foreach (string path in paths) {
            ImageValidationResult validation = await ImageFileValidator.ValidateAsync(path, null, cancellationToken);
            if (!validation.Valid) throw new InvalidDataException(validation.Error ?? "生成图片校验失败。");
            validated.Add((path, validation));
        }
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach ((string path, ImageValidationResult validation) in validated) {
            await RegisterImageAsync(connection, movieId, normalized, path, validation, "Generated", true,
                normalized is "Poster" or "Preview" or "GeneratedCard", "FFmpeg", cancellationToken, transaction);
        }
        await transaction.CommitAsync(cancellationToken);
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        await InvalidateMovieCacheAsync(connection, movieId, cancellationToken);
    }

    public async Task ReplaceGeneratedScreenshotsAsync(long movieId, IReadOnlyList<string> paths, string primaryPath,
        CancellationToken cancellationToken = default)
    {
        using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [], cancellationToken);

        if (paths.Count == 0) throw new ArgumentException("至少需要一张截图。", nameof(paths));
        var validated = new List<(string Path, ImageValidationResult Validation)>();
        foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ImageValidationResult validation = await ImageFileValidator.ValidateAsync(path, null, cancellationToken);
            if (!validation.Valid) throw new InvalidDataException(validation.Error ?? "生成截图校验失败。");
            validated.Add((path, validation));
        }

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var incomingPathSet = new HashSet<string>(validated.Select(v => v.Path), pathComparer);
        var replacedRows = new List<(string Path, string? Hash, long Size)>();
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (SqliteCommand oldQuery = connection.CreateCommand())
        {
            oldQuery.Transaction = transaction;
            oldQuery.CommandText = "SELECT FilePath,FileHash,COALESCE(FileSize,0) FROM Images WHERE MovieId=$movie AND ImageType='Screenshot' AND SourceProvider='GeneratedCover' AND IsLocked=0 AND COALESCE(Ownership,'')<>'User' AND FilePath IS NOT NULL";
            oldQuery.Parameters.AddWithValueSafe("$movie", movieId);
            await using SqliteDataReader reader = await oldQuery.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string oldPath = reader.GetString(0);
                if (!incomingPathSet.Contains(oldPath))
                    replacedRows.Add((oldPath, reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt64(2)));
            }
        }
        await ExecuteAsync(connection, transaction,
            "DELETE FROM Images WHERE MovieId=$movie AND ImageType='Screenshot' AND SourceProvider='GeneratedCover' AND IsLocked=0 AND COALESCE(Ownership,'')<>'User'",
            cancellationToken, ("$movie", movieId));
        foreach ((string path, ImageValidationResult validation) in validated)
        {
            bool primary = string.Equals(path, primaryPath, StringComparison.OrdinalIgnoreCase);
            await RegisterImageAsync(connection, movieId, "Screenshot", path, validation, "Generated", true, primary,
                "GeneratedCover", cancellationToken, transaction);
        }
        await transaction.CommitAsync(cancellationToken);
        foreach ((string oldPath, string? oldHash, long oldSize) in replacedRows.DistinctBy(r => r.Path, pathComparer))
        {
            long refCount = await ScalarLongAsync(connection, null,
                OperatingSystem.IsWindows()
                    ? "SELECT COUNT(*) FROM Images WHERE lower(FilePath)=lower($path)"
                    : "SELECT COUNT(*) FROM Images WHERE FilePath=$path",
                cancellationToken, ("$path", oldPath));
            if (refCount > 0) continue;
            if (await IsInsideControlledImageRootAsync(oldPath, cancellationToken, movieId))
            {
                TryDelete(oldPath);
                if (File.Exists(oldPath))
                {
                    await SafeDeleteWorkflowService.RetainFileResourceAsync(connection, null, movieId, "Screenshot", oldPath, oldHash, oldSize, cancellationToken);
                    await SafeDeleteWorkflowService.MarkOrphanScanStaleAsync(connection, null, cancellationToken);
                }
            }
        }
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        await InvalidateMovieCacheAsync(connection, movieId, cancellationToken);
    }

    public async Task InvalidateMovieCacheAsync(long movieId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await InvalidateMovieCacheAsync(connection, movieId, cancellationToken);
    }

    private async Task RegisterImageAsync(SqliteConnection connection, long movieId, string type, string path,
        ImageValidationResult validation, string ownership, bool derived, bool primary, string provider,
        CancellationToken cancellationToken, SqliteTransaction? transaction = null)
    {
        string at = Now();
        bool effectivePrimary = primary;
        bool isUser = string.Equals(ownership, "User", StringComparison.OrdinalIgnoreCase);
        if (effectivePrimary && !isUser) {
            long protectedPrimaryCount = await ScalarLongAsync(connection, transaction,
                "SELECT COUNT(*) FROM Images WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type AND IsPrimary=1 AND (IsLocked=1 OR Ownership='User')",
                cancellationToken, ("$movie", movieId), ("$type", type));
            if (protectedPrimaryCount > 0)
                effectivePrimary = false;
        }
        if (effectivePrimary) await ExecuteAsync(connection, transaction, "UPDATE Images SET IsPrimary=0,UpdatedAt=$at WHERE MovieId=$movie AND ImageType=$type AND IsLocked=0 AND COALESCE(Ownership,'')<>'User'",
            cancellationToken, ("$at", at), ("$movie", movieId), ("$type", type));
        await ExecuteAsync(connection, transaction, """
            INSERT INTO Images(MovieId,ActorId,ImageType,FilePath,Width,Height,FileSize,FileHash,IsPrimary,SourceProvider,
                DownloadedAt,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,ValidatedAt)
            VALUES($movie,NULL,$type,$path,$width,$height,$size,$hash,$primary,$provider,$at,$at,$at,$ownership,
                CASE WHEN $ownership='User' THEN 1 ELSE 0 END,$derived,$content,'Valid',$at)
            """, cancellationToken, ("$movie", movieId), ("$type", type), ("$path", path), ("$width", validation.Width),
            ("$height", validation.Height), ("$size", validation.FileSize), ("$hash", validation.Sha256),
            ("$primary", effectivePrimary ? 1 : 0), ("$provider", provider), ("$at", at), ("$ownership", ownership),
            ("$derived", derived ? 1 : 0), ("$content", validation.ContentType));
    }

    private static async Task<bool> RequiresDisplaySelectionConfirmationAsync(SqliteConnection connection, long movieId,
        CancellationToken cancellationToken)
    {
        long standardWithCode = await ScalarLongAsync(connection, """
            SELECT COUNT(*)
              FROM Movies m
             WHERE m.Id=$movie
               AND trim(COALESCE(m.Code,''))<>''
               AND EXISTS(
                   SELECT 1 FROM MediaFiles f
                   JOIN Libraries l ON l.Id=f.LibraryId
                  WHERE f.MovieId=m.Id AND l.LibraryType='Standard')
            """, cancellationToken, ("$movie", movieId));
        if (standardWithCode == 0) return false;
        return await ScalarLongAsync(connection, """
            SELECT COUNT(*) FROM Images
             WHERE MovieId=$movie
               AND (Ownership IN ('Provider','User') OR IsLocked=1)
               AND FilePath IS NOT NULL
            """, cancellationToken, ("$movie", movieId)) > 0;
    }

    private static async Task<List<string>> RemovePreviousManualDisplayAsync(SqliteConnection connection, SqliteTransaction transaction, long movieId,
        bool removeWall, bool removeDetail, CancellationToken cancellationToken, bool includeManualCrop = false)
    {
        var types = new List<string>(3);
        if (removeWall) types.Add("'GeneratedCard'");
        if (removeDetail) { types.Add("'Fanart'"); types.Add("'Preview'"); }
        if (types.Count == 0) return [];
        string typeClause = $"ImageType IN ({string.Join(",", types)})";
        string providerClause = includeManualCrop ? "SourceProvider IN ('ManualDisplay','ManualCrop')" : "SourceProvider='ManualDisplay'";
        var paths = new List<string>();
        await using (SqliteCommand query = connection.CreateCommand()) {
            query.Transaction = transaction;
            query.CommandText = $"SELECT FilePath FROM Images WHERE MovieId=$movie AND {providerClause} AND {typeClause}";
            query.Parameters.AddWithValueSafe("$movie", movieId);
            await using SqliteDataReader reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) if (!reader.IsDBNull(0)) paths.Add(reader.GetString(0));
        }
        await ExecuteAsync(connection, transaction, $"DELETE FROM Images WHERE MovieId=$movie AND {providerClause} AND {typeClause}", cancellationToken, ("$movie", movieId));
        return paths;
    }

    private static async Task ClearAutoFaceCoverCropAsync(SqliteConnection connection, SqliteTransaction? transaction, long movieId, CancellationToken cancellationToken)
    {
        if (!await SqlitePriority.TableExistsAsync(connection, "MovieCoverCropSettings", cancellationToken, transaction)) return;
        await ExecuteAsync(connection, transaction, "DELETE FROM MovieCoverCropSettings WHERE MovieId=$movie AND CoverCropMode='AutoFace'",
            cancellationToken, ("$movie", movieId));
    }

    private async Task InvalidateMovieCacheAsync(SqliteConnection connection, long movieId, CancellationToken cancellationToken)
    {
        tickets?.InvalidateImage("movie", movieId);
        var rows = new List<(long Id, string Path)>();
        await using (SqliteCommand query = connection.CreateCommand()) {
            query.CommandText = "SELECT Id,CachePath FROM ImageCacheEntries WHERE MovieId=$movie";
            query.Parameters.AddWithValueSafe("$movie", movieId);
            await using SqliteDataReader reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) rows.Add((reader.GetInt64(0), reader.GetString(1)));
        }
        foreach ((long id, string path) in rows) {
            using var cacheDeletePermit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [path], cancellationToken);
            if (IsInsideCache(path) && File.Exists(path)) { try { File.Delete(path); } catch { } }
            await ExecuteAsync(connection, "DELETE FROM ImageCacheEntries WHERE Id=$id", cancellationToken, ("$id", id));
        }
    }

    private async Task<ImageRow> ReadImageRowAsync(SqliteConnection connection, long imageId, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Id,MovieId,ImageType,FilePath,IsLocked,COALESCE(UpdatedAt,''),COALESCE(FileSize,0) FROM Images WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", imageId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new KeyNotFoundException("图片不存在。");
        return new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), NormalizeType(reader.GetString(2)),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4) == 1, reader.GetString(5), reader.GetInt64(6));
    }

    private async Task<ImageRow> ReadCropSourceAsync(SqliteConnection connection, long movieId, long? sourceImageId,
        CancellationToken cancellationToken)
    {
        if (sourceImageId is > 0) {
            ImageRow row = await ReadImageRowAsync(connection, sourceImageId.Value, cancellationToken);
            if (row.MovieId != movieId) throw new ArgumentException("裁切源图片不属于当前影片。");
            return row;
        }

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,MovieId,ImageType,FilePath,IsLocked,COALESCE(UpdatedAt,''),COALESCE(FileSize,0)
              FROM Images
             WHERE MovieId=$movie AND FilePath IS NOT NULL AND IsDerived=0
             ORDER BY IsLocked DESC,IsPrimary DESC,
               CASE ImageType WHEN 'Fanart' THEN 0 WHEN 'Poster' THEN 1 WHEN 'Thumbnail' THEN 2 WHEN 'Preview' THEN 3 ELSE 9 END,
               Id
             LIMIT 1
            """;
        command.Parameters.AddWithValueSafe("$movie", movieId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new KeyNotFoundException("没有可裁切的图片。");
        return new(reader.GetInt64(0), reader.GetInt64(1), NormalizeType(reader.GetString(2)),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4) == 1, reader.GetString(5), reader.GetInt64(6));
    }

    private static SKRectI CropRect(int width, int height, double aspectRatio, string anchor)
    {
        double current = width / (double)height;
        if (current > aspectRatio) {
            int cropWidth = Math.Max(1, (int)Math.Round(height * aspectRatio));
            int left = anchor switch {
                "left" => 0,
                "right" => width - cropWidth,
                _ => (width - cropWidth) / 2,
            };
            return new(Math.Clamp(left, 0, width - cropWidth), 0, Math.Clamp(left, 0, width - cropWidth) + cropWidth, height);
        }

        int cropHeight = Math.Max(1, (int)Math.Round(width / aspectRatio));
        int top = (height - cropHeight) / 2;
        return new(0, Math.Clamp(top, 0, height - cropHeight), width, Math.Clamp(top, 0, height - cropHeight) + cropHeight);
    }

    private static string NormalizeAnchor(string? anchor) => anchor?.Trim().ToLowerInvariant() switch {
        "left" => "left",
        "right" => "right",
        _ => "center",
    };

    private async Task<bool> IsInsideControlledImageRootAsync(string path, CancellationToken cancellationToken, long? movieId = null)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetFullPath(imageRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || await pathResolver.IsInsideMediaStorageAsync(path, cancellationToken))
            return true;
        return movieId is > 0
            && await pathResolver.IsInsideMovieManagedDirectoryAsync(movieId.Value, path, cancellationToken);
    }

    private bool IsInsideCache(string path)
    {
        string full = Path.GetFullPath(path);
        string cache = Path.GetFullPath(CacheRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full.StartsWith(cache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string DeleteToken(ImageRow row, bool fileWillBeDeleted)
    {
        string normalizedPath = string.IsNullOrWhiteSpace(row.Path) ? "" : Path.GetFullPath(row.Path);
        string state = $"{row.Id}|{row.Type}|{normalizedPath}|{row.UpdatedAt}|{row.FileSize}|{row.Locked}|{fileWillBeDeleted}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("lmm-image-delete|" + state))).ToLowerInvariant();
    }

    internal static string NormalizeType(string type) => type.Trim().ToLowerInvariant() switch {
        "thumb" or "thumbnail" or "smallpic" => "Thumbnail",
        "bigpic" or "fanart" or "background" => "Fanart",
        "extrapic" or "preview" => "Preview",
        "generatedcard" or "cardcover" or "cardcovers" or "wallcrop" or "wallcrops" => "GeneratedCard",
        "gif" => "GIF",
        "screenshot" or "screen" => "Screenshot",
        _ => "Poster",
    };

    internal static string Label(string type) => NormalizeType(type) switch {
        "Thumbnail" => "缩略图",
        "Fanart" => "背景图",
        "Preview" => "预览图",
        "Screenshot" => "截图",
        "GeneratedCard" => "Wall crop",
        "GIF" => "GIF",
        _ => "封面",
    };

    private static string Extension(string? contentType) => contentType switch {
        "image/png" => ".png",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        _ => ".jpg",
    };

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(connection, mode, token);
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters)
        => await ExecuteAsync(connection, null, sql, token, parameters);

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters)
    {
        SqliteLockDiagnostics.ObserveSql(transaction, sql, "image");
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        try { await command.ExecuteNonQueryAsync(token); } catch (Exception error) { SqliteLockDiagnostics.ObserveException(error, "image"); throw; }
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters) =>
        await ScalarLongAsync(connection, null, sql, token, parameters);

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        CancellationToken token, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0L);
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
    private sealed record ImageRow(long Id, long? MovieId, string Type, string? Path, bool Locked, string UpdatedAt, long FileSize);
}

public sealed record MovieMediaFileDurationDto(long Id, long DurationSeconds);
public sealed record MovieMediaFileProbeResult(int Updated, IReadOnlyList<MovieMediaFileDurationDto> Files);

public sealed class ImageGenerationTaskService(
    string databasePath,
    MediaStoragePathResolver pathResolver,
    ImageWorkflowService images,
    TaskLogService logs,
    FfmpegLocator ffmpegLocator,
    FfmpegPluginSettingsService pluginSettings,
    IPersonDetectionService personDetection,
    IFaceDetectionService? faceDetection = null,
    RemoteMediaStreamService? remoteStreams = null) : BackgroundService
{
    private const int MaxConcurrentTasks = 5;
    public const int DefaultMissingScreenshotBatchLimit = 200;
    public const int MaxMissingScreenshotBatchLimit = 500;
    public const int DefaultCloudBatchLimit = 50;
    public const int MaxCloudBatchLimit = 100;
    public const int CloudCircuitBreakerFailureThreshold = 3;
    public static readonly TimeSpan FailedScreenshotCooldown = TimeSpan.FromDays(7);
    private static readonly TimeSpan CloudInterMovieCooldown = TimeSpan.FromSeconds(6);
    private const int CloudInterFrameDelayMs = 600;
    private static readonly string[] ImmediateCloudRateLimitMarkers =
        ["403", "429", "限流", "拒绝访问", "Server returned 403", "Server returned 429"];
    private static readonly string[] CloudRateLimitMarkers =
        ["403", "429", "503", "限流", "拒绝访问", "Input/output error", "Connection reset", "Server returned 4", "Server returned 5", "I/O error"];
    private static readonly HashSet<string> Types = new(StringComparer.OrdinalIgnoreCase) { "Poster", "Preview", "Screenshot", "GIF" };
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    private readonly SemaphoreSlim claimGate = new(1, 1);
    private readonly SemaphoreSlim cloudScreenshotGate = new(1, 1);
    private readonly WorkerErrorBackoff workerErrorBackoff = new("Image generation runner");
    private int activeTasks;
    private int activeCloudScreenshots;
    private long nextCloudAllowedTick;
    private int consecutiveCloudFailures;
    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out var source) ? source.CancelAsync() : Task.CompletedTask;

    public ImageGenerationTaskService(string databasePath, MediaStoragePathResolver pathResolver, ImageWorkflowService images,
        TaskLogService logs, FfmpegLocator ffmpegLocator)
        : this(databasePath, pathResolver, images, logs, ffmpegLocator, new FfmpegPluginSettingsService(databasePath),
            new OnnxPersonDetectionService(Path.Combine(AppContext.BaseDirectory, "models", "ssd_mobilenet_v1_12-int8.onnx"))) { }

    public async Task<MovieMediaFileProbeResult> ProbeMovieMediaFilesAsync(long movieId, CancellationToken token = default)
    {
        if (movieId <= 0) return new(0, []);
        FfmpegPluginSettingsDto settings = await pluginSettings.ReadAsync(token);
        FfmpegLookupResult lookup = !string.IsNullOrWhiteSpace(settings.ExecutablePath) && File.Exists(settings.ExecutablePath)
            ? new(true, settings.ExecutablePath, "Configured", "使用插件设置中的 FFmpeg。")
            : ffmpegLocator.Locate();
        string? ffprobe = lookup.Found && !string.IsNullOrWhiteSpace(lookup.Path)
            ? LocateProbe(lookup.Path, ffmpegLocator.LocateProbe())
            : ffmpegLocator.LocateProbe();
        if (string.IsNullOrWhiteSpace(ffprobe) || !File.Exists(ffprobe))
            return new(0, []);

        var pending = new List<(long Id, string Path)>();
        await using (SqliteConnection read = await OpenAsync(SqliteOpenMode.ReadOnly, token)) {
            await using SqliteCommand cmd = read.CreateCommand();
            cmd.CommandText = """
                SELECT f.Id, f.FilePath FROM MediaFiles f LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE f.MovieId=$movie AND f.MediaType='Video'
                   AND COALESCE(f.ExistsState,'')<>'Missing'
                   AND COALESCE(l.StorageType,'local')='local'
                   AND COALESCE(f.DurationSeconds,0)<=0
                 ORDER BY f.IsPrimary DESC, f.Id LIMIT 12
                """;
            cmd.Parameters.AddWithValueSafe("$movie", movieId);
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) {
                string path = reader.IsDBNull(1) ? "" : reader.GetString(1);
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    pending.Add((reader.GetInt64(0), path));
            }
        }
        if (pending.Count == 0) return new(0, []);

        var probed = new List<MovieMediaFileDurationDto>(pending.Count);
        foreach ((long fileId, string path) in pending) {
            token.ThrowIfCancellationRequested();
            TimeSpan? duration = await ProbeDurationAsync(ffprobe, path, token);
            if (duration is { TotalSeconds: > 0 }) {
                probed.Add(new(fileId, Math.Max(1L, (long)Math.Round(duration.Value.TotalSeconds))));
            }
        }
        if (probed.Count > 0) {
            string at = Now();
            await using SqliteConnection write = await OpenAsync(SqliteOpenMode.ReadWrite, token);
            await using SqliteTransaction tx = (SqliteTransaction)await write.BeginTransactionAsync(token);
            foreach (MovieMediaFileDurationDto item in probed) {
                await using SqliteCommand cmd = write.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE MediaFiles SET DurationSeconds=$dur, UpdatedAt=$at WHERE Id=$id AND MovieId=$movie AND COALESCE(DurationSeconds,0)<=0";
                cmd.Parameters.AddWithValueSafe("$dur", item.DurationSeconds);
                cmd.Parameters.AddWithValueSafe("$at", at);
                cmd.Parameters.AddWithValueSafe("$id", item.Id);
                cmd.Parameters.AddWithValueSafe("$movie", movieId);
                await cmd.ExecuteNonQueryAsync(token);
            }
            long? primaryDur = probed.FirstOrDefault(p => p.Id > 0)?.DurationSeconds;
            if (primaryDur is > 0) {
                HashSet<string> locks = await MovieManualEditLocks.ReadLockedFieldsAsync(write, tx, movieId, token);
                if (!MovieManualEditLocks.IsLocked(locks, "DurationSeconds")) {
                    await using SqliteCommand movieCmd = write.CreateCommand();
                    movieCmd.Transaction = tx;
                    movieCmd.CommandText = "UPDATE Movies SET DurationSeconds=$dur, UpdatedAt=$at WHERE Id=$movie AND COALESCE(DurationSeconds,0)<=0";
                    movieCmd.Parameters.AddWithValueSafe("$dur", primaryDur.Value);
                    movieCmd.Parameters.AddWithValueSafe("$at", at);
                    movieCmd.Parameters.AddWithValueSafe("$movie", movieId);
                    await movieCmd.ExecuteNonQueryAsync(token);
                }
            }
            await tx.CommitAsync(token);
        }
        return new(probed.Count, probed);
    }

    public async Task<ImageTaskLaunchResult> EnqueueAsync(long movieId, string type, CancellationToken cancellationToken = default, bool force = false, bool automatic = false)
    {
        string normalized = ImageWorkflowService.NormalizeType(type);
        if (!Types.Contains(normalized)) throw new ArgumentException("该图片类型不支持生成任务。");
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        if (await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Movies WHERE Id=$movie", cancellationToken, ("$movie", movieId)) == 0)
            throw new KeyNotFoundException("影片不存在。");
        if (normalized == "Screenshot" && await IsRemoteCloudOnlyMovieAsync(connection, movieId, cancellationToken)) {
            // Automatic batches must never touch a cloud account, but a single
            // manual screenshot is an explicit user action and stays allowed.
            if (automatic)
                return new(0, "Skipped", normalized, "网盘影片不执行自动截图，避免触发网盘风控。");
        }
        long active = await ScalarLongAsync(connection,
            "SELECT COALESCE(MAX(Id),0) FROM Tasks WHERE TaskType=$type AND CurrentMovieId=$movie AND Status NOT IN ('Completed','Failed','Cancelled')",
            cancellationToken, ("$type", normalized), ("$movie", movieId));
        if (active > 0) return new(active, "Pending", normalized, $"{ImageWorkflowService.Label(normalized)} 生成任务已在队列中。");

        string payload = JsonSerializer.Serialize(new { MovieId = movieId, Type = normalized, Force = force, Automatic = automatic });
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId)
            VALUES($type,'Pending','Pending',0,1,0,$payload,$at,$at,$movie); SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValueSafe("$type", normalized);
        command.Parameters.AddWithValueSafe("$payload", payload);
        command.Parameters.AddWithValueSafe("$at", Now());
        command.Parameters.AddWithValueSafe("$movie", movieId);
        long id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        await logs.WriteAsync(id, "Info", $"{ImageWorkflowService.Label(normalized)} 生成任务已创建。", cancellationToken);
        TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
        return new(id, "Pending", normalized, $"{ImageWorkflowService.Label(normalized)} 任务已进入任务中心。");
    }

    public async Task<ImageMutationResult> CaptureGifClipAsync(
        long movieId,
        double startSeconds,
        double durationSeconds = 5.0,
        CancellationToken token = default)
    {
        if (movieId <= 0)
            throw new ArgumentException("无效的影片 ID。");

        double dur = Math.Clamp(double.IsFinite(durationSeconds) ? durationSeconds : 5.0, 1.0, 10.0);
        double start = Math.Max(0, double.IsFinite(startSeconds) ? startSeconds : 0);

        await using (SqliteConnection checkConn = await OpenAsync(SqliteOpenMode.ReadOnly, token)) {
            if (await ScalarLongAsync(checkConn, "SELECT COUNT(*) FROM Movies WHERE Id=$movie", token, ("$movie", movieId)) == 0)
                throw new KeyNotFoundException("影片不存在。");
        }

        ServerSideFfmpegInput videoInput = await ResolveVideoInputAsync(movieId, token);

        FfmpegPluginSettingsDto settings = await pluginSettings.ReadAsync(token);
        FfmpegLookupResult lookup = !string.IsNullOrWhiteSpace(settings.ExecutablePath) && File.Exists(settings.ExecutablePath)
            ? new(true, settings.ExecutablePath, "Configured", "使用插件设置中的 FFmpeg。")
            : ffmpegLocator.Locate();
        if (!lookup.Found || string.IsNullOrWhiteSpace(lookup.Path))
            throw new FileNotFoundException("未找到可用的 FFmpeg，请先到「设置 → 截图与媒体处理」配置或安装 FFmpeg。");

        string ffmpeg = lookup.Path;
        string? ffprobe = LocateProbe(ffmpeg, ffmpegLocator.LocateProbe());
        TimeSpan? duration = await ProbeDurationAsync(ffprobe, videoInput, token);
        if (duration is { TotalSeconds: > 0 } && start > Math.Max(0, duration.Value.TotalSeconds - 0.5)) {
            start = Math.Max(0, duration.Value.TotalSeconds - Math.Min(dur, duration.Value.TotalSeconds));
        }

        string stagedPath = Path.Combine(Path.GetTempPath(), $"lmm-player-gif-{movieId}-{Guid.NewGuid():N}.gif");
        try {
            string seekText = start.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            string durText = dur.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            string threads = settings.EffectiveThreadsPerProcess.ToString();
            var args = new List<string> {
                "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                "-threads", threads,
            };
            AppendRemoteInputArgs(args, videoInput);
            args.AddRange(new[] {
                "-ss", seekText,
                "-t", durText,
                "-i", videoInput.InputPathOrUrl,
                "-an", "-sn", "-dn",
                "-vf", ImageWorkflowService.HighQualityGifFilter,
                stagedPath,
            });
            // Render GIF to local temp storage before registering so NAS/SQLite never contend.
            await RunProcessAsync(ffmpeg, args, TimeSpan.FromSeconds(120), token);
            if (!File.Exists(stagedPath) || new FileInfo(stagedPath).Length == 0)
                throw new InvalidOperationException("FFmpeg 未能生成有效的 GIF 动图文件。");

            await images.ReplaceAsync(movieId, "GIF", stagedPath, token, allowOverwriteLocked: true);
            return new(true, $"已从当前位置制作 {dur:0.#} 秒 GIF 并加入详情页。");
        } finally {
            TryDelete(stagedPath);
        }
    }

    public async Task<FilteredMovieSyncResult> EnqueueFilteredScreenshotsAsync(FilteredMovieSyncCommand command, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<long> ids = await ProductReader.ReadAdvancedSearchMovieIdsAsync(databasePath, command.Query ?? "", command.ActorId,
            command.TagId, command.DirectorId, command.MovieTagId, command.CustomTagId, command.SeriesId, command.Favorite,
            command.Watched, Math.Clamp(command.RatingMin ?? 0, 0, 5), command.RatingFilter ?? "all", command.Metadata ?? "all",
            command.FileStatus ?? "all", command.MetadataStatus ?? "all", command.LibraryId, command.Sort ?? "newest",
            command.GenreId, command.StudioId, command.ImageStatus ?? "all", command.RecentDays);
        if (ids.Count == 0) return new(0, "当前筛选结果没有匹配影片，未创建截图任务。");

        // Admit the whole filtered batch in one short transaction.  The old
        // per-movie enqueue opened/configured/committed SQLite once per item,
        // so foreground load serialized the request behind TASK_QUEUE_WAIT and
        // made a 100-item batch trickle into the task center.
        int created = 0, reused = 0;
        int cloudCreated = 0, cloudCapped = 0;
        string cloudMode = string.Equals(command.CloudMode, "cover", StringComparison.OrdinalIgnoreCase) ? "cover" : "normal";
        var taskIds = new List<long>(ids.Count);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var existingByMovie = new Dictionary<long, long>(ids.Count);
        await using (SqliteCommand existing = connection.CreateCommand()) {
            existing.Transaction = transaction;
            existing.CommandText = """
                SELECT CurrentMovieId, MAX(Id) FROM Tasks
                 WHERE TaskType='Screenshot' AND CurrentMovieId IN (SELECT value FROM json_each($ids))
                   AND Status NOT IN ('Completed','Failed','Cancelled')
                 GROUP BY CurrentMovieId
                """;
            existing.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
            await using SqliteDataReader reader = await existing.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) existingByMovie[reader.GetInt64(0)] = reader.GetInt64(1);
        }
        foreach (long id in ids) {
            cancellationToken.ThrowIfCancellationRequested();
            if (existingByMovie.TryGetValue(id, out long existing)) { reused++; taskIds.Add(existing); continue; }
            bool isCloudMovie = await IsRemoteCloudOnlyMovieAsync(connection, id, cancellationToken, transaction);
            if (isCloudMovie) {
                if (!command.AllowCloud) continue;
                if (cloudCreated >= DefaultCloudBatchLimit) { cloudCapped++; continue; }
            }
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId) VALUES('Screenshot','Pending','Pending',0,1,0,$payload,$at,$at,$movie); SELECT last_insert_rowid();";
            insert.Parameters.AddWithValueSafe("$payload", isCloudMovie
                ? JsonSerializer.Serialize(new { MovieId = id, Type = "Screenshot", CloudMode = cloudMode })
                : JsonSerializer.Serialize(new { MovieId = id, Type = "Screenshot" }));
            insert.Parameters.AddWithValueSafe("$at", Now());
            insert.Parameters.AddWithValueSafe("$movie", id);
            long taskId = Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken));
            created++; taskIds.Add(taskId);
            if (isCloudMovie) cloudCreated++;
        }
        await transaction.CommitAsync(cancellationToken);
        if (created > 0) TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
        foreach (long taskId in taskIds)
            await logs.EnqueueDetachedAsync(taskId, "Info", "截图生成任务已创建（批量筛选）。", cancellationToken);
        string cloudSuffix = cloudCreated > 0 || cloudCapped > 0
            ? $"（含网盘低速任务 {cloudCreated} 项，单并发串行且部间冷却 6 秒{(cloudCapped > 0 ? $"；另有 {cloudCapped} 部超出单批 {DefaultCloudBatchLimit} 部上限请分批执行" : string.Empty)}）"
            : string.Empty;
        return new(created, $"筛选结果 {ids.Count} 部：新建 {created} 项，已有任务 {reused} 项。{cloudSuffix}",
            reused, 0, 0, taskIds.Distinct().ToArray(), []);
    }

    public async Task<CloudLibraryScreenshotBatchResult> EnqueueCloudLibraryScreenshotsAsync(
        long libraryId,
        CloudLibraryScreenshotBatchCommand? command = null,
        CancellationToken cancellationToken = default)
    {
        FfmpegPluginSettingsDto settings = await pluginSettings.ReadAsync(cancellationToken);
        if (!settings.Enabled)
            throw new InvalidOperationException("FFmpeg 截图功能未启用，请先到「设置 → 截图与媒体处理」开启 FFmpeg。");

        string mode = string.Equals(command?.Mode?.Trim(), "normal", StringComparison.OrdinalIgnoreCase) ? "normal" : "cover";
        int maxCount = Math.Clamp(command?.MaxCount ?? DefaultCloudBatchLimit, 1, MaxCloudBatchLimit);
        string modeLabel = mode == "cover" ? "截封面" : "截图";
        string imageRoot = (await pathResolver.GetSettingsAsync(cancellationToken)).RootPath;

        string libraryName;
        var candidateMovies = new List<long>();
        var activeByMovie = new Dictionary<long, long>();
        var screenshotsByMovie = new Dictionary<long, List<string>>();

        await using (SqliteConnection read = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken)) {
            bool hasStorageType = await SqlitePriority.ColumnExistsAsync(read, "Libraries", "StorageType", cancellationToken);
            await using (SqliteCommand libraryCommand = read.CreateCommand()) {
                libraryCommand.CommandText = hasStorageType
                    ? "SELECT COALESCE(Name,''), COALESCE(StorageType,'local') FROM Libraries WHERE Id=$id"
                    : "SELECT COALESCE(Name,''), 'local' FROM Libraries WHERE Id=$id";
                libraryCommand.Parameters.AddWithValueSafe("$id", libraryId);
                await using SqliteDataReader libraryReader = await libraryCommand.ExecuteReaderAsync(cancellationToken);
                if (!await libraryReader.ReadAsync(cancellationToken))
                    throw new KeyNotFoundException("媒体库不存在。");
                libraryName = libraryReader.IsDBNull(0) || string.IsNullOrWhiteSpace(libraryReader.GetString(0))
                    ? "媒体库" : libraryReader.GetString(0);
                string storageType = libraryReader.IsDBNull(1) ? "local" : libraryReader.GetString(1);
                if (!string.Equals(storageType, "remote_cloud", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(storageType, "cloud_mount", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("该功能仅适用于远程网盘或网盘挂载媒体库。");
            }

            await using (SqliteCommand movieCommand = read.CreateCommand()) {
                movieCommand.CommandText = """
                    SELECT m.Id
                      FROM Movies m
                     WHERE EXISTS (
                               SELECT 1 FROM MediaFiles f
                                WHERE f.MovieId=m.Id AND f.LibraryId=$library AND f.MediaType='Video'
                                  AND COALESCE(f.ExistsState,'Present')='Present')
                     ORDER BY COALESCE(NULLIF(m.ImportedAt,''), m.CreatedAt) DESC, m.Id DESC
                    """;
                movieCommand.Parameters.AddWithValueSafe("$library", libraryId);
                await using SqliteDataReader movieReader = await movieCommand.ExecuteReaderAsync(cancellationToken);
                while (await movieReader.ReadAsync(cancellationToken))
                    candidateMovies.Add(movieReader.GetInt64(0));
            }

            if (candidateMovies.Count > 0) {
                string movieIdsJson = JsonSerializer.Serialize(candidateMovies);
                await using (SqliteCommand activeCommand = read.CreateCommand()) {
                    activeCommand.CommandText = """
                        SELECT CurrentMovieId, MAX(Id)
                          FROM Tasks
                         WHERE TaskType='Screenshot'
                           AND CurrentMovieId IN (SELECT value FROM json_each($ids))
                           AND Status NOT IN ('Completed','Failed','Cancelled')
                         GROUP BY CurrentMovieId
                        """;
                    activeCommand.Parameters.AddWithValueSafe("$ids", movieIdsJson);
                    await using SqliteDataReader reader = await activeCommand.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        activeByMovie[reader.GetInt64(0)] = reader.GetInt64(1);
                }

                await using (SqliteCommand imageCommand = read.CreateCommand()) {
                    imageCommand.CommandText = """
                        SELECT MovieId, FilePath
                          FROM Images
                         WHERE MovieId IN (SELECT value FROM json_each($ids))
                           AND ImageType='Screenshot'
                           AND NULLIF(TRIM(COALESCE(FilePath,'')),'') IS NOT NULL
                        """;
                    imageCommand.Parameters.AddWithValueSafe("$ids", movieIdsJson);
                    await using SqliteDataReader reader = await imageCommand.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken)) {
                        long movieId = reader.GetInt64(0);
                        if (!screenshotsByMovie.TryGetValue(movieId, out List<string>? paths))
                            screenshotsByMovie[movieId] = paths = [];
                        paths.Add(reader.GetString(1));
                    }
                }
            }
        }

        int skippedExisting = 0, reused = 0;
        var reusedTaskIds = new List<long>();
        var toCreate = new List<long>(candidateMovies.Count);
        var perMovieDirCache = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.OrdinalIgnoreCase);
        foreach (long movieId in candidateMovies) {
            if (screenshotsByMovie.TryGetValue(movieId, out List<string>? paths)
                && HasPhysicalScreenshot(paths, imageRoot, perMovieDirCache)) {
                skippedExisting++;
                continue;
            }
            if (activeByMovie.TryGetValue(movieId, out long activeTaskId)) {
                reused++;
                reusedTaskIds.Add(activeTaskId);
                continue;
            }
            toCreate.Add(movieId);
        }
        int remainingUnqueued = Math.Max(0, toCreate.Count - maxCount);
        var selectedIds = toCreate.Take(maxCount).ToList();

        var taskIds = new List<long>(selectedIds.Count);
        if (selectedIds.Count > 0) {
            await using SqliteConnection write = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
            await using SqliteTransaction transaction = (SqliteTransaction)await write.BeginTransactionAsync(cancellationToken);
            string at = Now();
            foreach (long movieId in selectedIds) {
                cancellationToken.ThrowIfCancellationRequested();
                await using SqliteCommand insert = write.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId)
                    VALUES('Screenshot','Pending','Pending',0,1,0,$payload,$at,$at,$movie);
                    SELECT last_insert_rowid();
                    """;
                insert.Parameters.AddWithValueSafe("$payload",
                    JsonSerializer.Serialize(new { MovieId = movieId, Type = "Screenshot", Force = false, Automatic = false, CloudMode = mode }));
                insert.Parameters.AddWithValueSafe("$at", at);
                insert.Parameters.AddWithValueSafe("$movie", movieId);
                taskIds.Add(Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken)));
            }
            await transaction.CommitAsync(cancellationToken);
        }

        int created = taskIds.Count;
        if (created > 0) TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
        foreach (long taskId in taskIds)
            await logs.EnqueueDetachedAsync(taskId, "Info", "网盘低速批量" + modeLabel + "任务已创建（单并发串行 · 部间冷却 6 秒）。", cancellationToken);

        string message = created > 0
            ? $"「{libraryName}」已创建 {created} 项网盘低速{modeLabel}任务{(reused > 0 ? $"（复用 {reused} 项排队中任务）" : string.Empty)}{(skippedExisting > 0 ? $"（跳过 {skippedExisting} 部已有截图）" : string.Empty)}{(remainingUnqueued > 0 ? $"；单批上限 {maxCount} 部，仍有 {remainingUnqueued} 部待下次入队" : string.Empty)}。任务将全局单并发串行执行、部间冷却 6 秒；如遇限流或连续读取失败会自动熔断暂停以保护网盘账号。"
            : $"「{libraryName}」暂无可入队的{modeLabel}任务{(reused > 0 ? $"；{reused} 部影片已有排队中的截图任务" : string.Empty)}{(skippedExisting > 0 ? $"；{skippedExisting} 部影片已有截图文件" : string.Empty)}。";
        return new(created, reused, skippedExisting, remainingUnqueued, mode, reusedTaskIds.Concat(taskIds).ToArray(), message);
    }

    public async Task<IReadOnlyDictionary<long, ImageTaskLaunchResult>> EnqueueScreenshotBatchAsync(
        IReadOnlyList<long> movieIds,
        bool automatic = false,
        CancellationToken cancellationToken = default)
    {
        long[] distinctIds = (movieIds ?? []).Where(id => id > 0).Distinct().ToArray();
        var results = new Dictionary<long, ImageTaskLaunchResult>(distinctIds.Length);
        if (distinctIds.Length == 0) return results;

        int created = 0;
        var createdTaskIds = new List<long>();
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var existingMovies = new HashSet<long>();
        await using (SqliteCommand checkMovies = connection.CreateCommand()) {
            checkMovies.Transaction = transaction;
            checkMovies.CommandText = "SELECT Id FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))";
            checkMovies.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(distinctIds));
            await using SqliteDataReader reader = await checkMovies.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) existingMovies.Add(reader.GetInt64(0));
        }

        var existingByMovie = new Dictionary<long, long>(distinctIds.Length);
        await using (SqliteCommand existing = connection.CreateCommand()) {
            existing.Transaction = transaction;
            existing.CommandText = """
                SELECT CurrentMovieId, MAX(Id) FROM Tasks
                 WHERE TaskType='Screenshot' AND CurrentMovieId IN (SELECT value FROM json_each($ids))
                   AND Status NOT IN ('Completed','Failed','Cancelled')
                 GROUP BY CurrentMovieId
                """;
            existing.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(distinctIds));
            await using SqliteDataReader reader = await existing.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) existingByMovie[reader.GetInt64(0)] = reader.GetInt64(1);
        }

        string label = ImageWorkflowService.Label("Screenshot");
        foreach (long id in distinctIds) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!existingMovies.Contains(id)) {
                results[id] = new(0, "Failed", "Screenshot", "影片不存在。");
                continue;
            }
            if (await IsRemoteCloudOnlyMovieAsync(connection, id, cancellationToken, transaction)) {
                results[id] = new(0, "Failed", "Screenshot", "远程云影片不支持本地截图。");
                continue;
            }
            if (existingByMovie.TryGetValue(id, out long existingTaskId)) {
                results[id] = new(existingTaskId, "Pending", "Screenshot", $"{label} 生成任务已在队列中。");
                continue;
            }
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId) VALUES('Screenshot','Pending','Pending',0,1,0,$payload,$at,$at,$movie); SELECT last_insert_rowid();";
            insert.Parameters.AddWithValueSafe("$payload", JsonSerializer.Serialize(new { MovieId = id, Type = "Screenshot", Force = false, Automatic = automatic }));
            insert.Parameters.AddWithValueSafe("$at", Now());
            insert.Parameters.AddWithValueSafe("$movie", id);
            long taskId = Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken));
            created++;
            createdTaskIds.Add(taskId);
            results[id] = new(taskId, "Pending", "Screenshot", $"{label} 任务已进入任务中心。");
        }
        await transaction.CommitAsync(cancellationToken);
        if (created > 0) TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
        foreach (long taskId in createdTaskIds)
            await logs.EnqueueDetachedAsync(taskId, "Info", $"{label} 生成任务已创建。", cancellationToken);
        return results;
    }

    public async Task<IReadOnlyList<long>> EnqueueMissingScreenshotsBatchAsync(
        int batchLimit = DefaultMissingScreenshotBatchLimit,
        CancellationToken cancellationToken = default,
        TimeSpan? failedCooldown = null)
    {
        await SqlitePriority.WaitForBackgroundTurnAsync(cancellationToken);
        FfmpegPluginSettingsDto settings = await pluginSettings.ReadAsync(cancellationToken);
        if (!settings.Enabled) return [];

        int take = Math.Clamp(batchLimit, 1, MaxMissingScreenshotBatchLimit);
        string imageRoot = (await pathResolver.GetSettingsAsync(cancellationToken)).RootPath;
        DateTimeOffset cooldownCutoff = DateTimeOffset.UtcNow - (failedCooldown ?? FailedScreenshotCooldown);

        var activeMovies = new HashSet<long>();
        var latestFailedByMovie = new Dictionary<long, DateTimeOffset>();
        var screenshotsByMovie = new Dictionary<long, List<string>>();
        var eligibleMovies = new List<long>();

        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken)) {
            await using (SqliteCommand taskCmd = connection.CreateCommand()) {
                taskCmd.CommandText = """
                    SELECT CurrentMovieId, Status, COALESCE(NULLIF(CompletedAt,''), NULLIF(UpdatedAt,''), CreatedAt)
                      FROM Tasks
                     WHERE TaskType='Screenshot' AND CurrentMovieId IS NOT NULL
                    """;
                await using SqliteDataReader reader = await taskCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) {
                    long movieId = reader.GetInt64(0);
                    string status = reader.GetString(1);
                    if (status is not ("Completed" or "Failed" or "Cancelled")) {
                        activeMovies.Add(movieId);
                        continue;
                    }
                    if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase)
                        && !reader.IsDBNull(2)
                        && DateTimeOffset.TryParse(reader.GetString(2), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                            out DateTimeOffset failedAt)) {
                        if (!latestFailedByMovie.TryGetValue(movieId, out DateTimeOffset existing) || failedAt > existing)
                            latestFailedByMovie[movieId] = failedAt;
                    }
                }
            }

            int remainingCapacity = Math.Max(0, MaxMissingScreenshotBatchLimit - activeMovies.Count);
            take = Math.Min(take, remainingCapacity);
            if (take == 0) return [];

            await using (SqliteCommand imageCmd = connection.CreateCommand()) {
                imageCmd.CommandText = """
                    SELECT MovieId, FilePath
                      FROM Images
                     WHERE MovieId IS NOT NULL AND ImageType='Screenshot' AND NULLIF(TRIM(COALESCE(FilePath,'')),'') IS NOT NULL
                    """;
                await using SqliteDataReader reader = await imageCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) {
                    long movieId = reader.GetInt64(0);
                    if (!screenshotsByMovie.TryGetValue(movieId, out List<string>? list))
                        screenshotsByMovie[movieId] = list = [];
                    list.Add(reader.GetString(1));
                }
            }

            bool hasAvailability = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "AvailabilityStatus", cancellationToken);
            bool hasReadOnlySidecar = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", cancellationToken);
            string onlineFilter = hasAvailability ? " AND COALESCE(l.AvailabilityStatus,'Online')='Online'" : string.Empty;
            string readOnlyFilter = hasReadOnlySidecar ? " AND COALESCE(l.IsReadOnlySidecar,0)=0" : string.Empty;
            bool hasStorage = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "StorageType", cancellationToken);
            string storageFilter = hasStorage ? " AND COALESCE(l.StorageType,'local') NOT IN ('remote_cloud','cloud_mount')" : string.Empty;
            await using SqliteCommand find = connection.CreateCommand();
            find.CommandText = $"""
                SELECT DISTINCT m.Id
                  FROM Movies m
                  JOIN MediaFiles f ON f.MovieId=m.Id AND f.MediaType='Video' AND f.IsPrimary=1 AND COALESCE(f.ExistsState,'')<>'Missing'
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE COALESCE(l.IsEnabled,1)=1{onlineFilter}{readOnlyFilter}{storageFilter}
                 ORDER BY COALESCE(NULLIF(m.ImportedAt,''), m.CreatedAt) DESC, m.Id DESC
                """;
            await using SqliteDataReader movieReader = await find.ExecuteReaderAsync(cancellationToken);
            while (await movieReader.ReadAsync(cancellationToken))
                eligibleMovies.Add(movieReader.GetInt64(0));
        }

        // Partition candidates before filesystem probes: never-failed movies always come first,
        // recently failed movies wait out the cooldown, and expired failures retry oldest-first.
        var neverFailed = new List<long>(eligibleMovies.Count);
        var cooldownExpired = new List<(long MovieId, DateTimeOffset LastFailed)>();
        foreach (long movieId in eligibleMovies) {
            if (activeMovies.Contains(movieId)) continue;
            if (latestFailedByMovie.TryGetValue(movieId, out DateTimeOffset lastFailed)) {
                if (lastFailed < cooldownCutoff)
                    cooldownExpired.Add((movieId, lastFailed));
                continue;
            }
            neverFailed.Add(movieId);
        }

        var candidateIds = new List<long>(take);
        var perMovieDirCache = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<long> prioritized = neverFailed.Concat(
            cooldownExpired.OrderBy(entry => entry.LastFailed).ThenByDescending(entry => entry.MovieId).Select(entry => entry.MovieId));
        foreach (long movieId in prioritized) {
            if (candidateIds.Count >= take) break;
            if (screenshotsByMovie.TryGetValue(movieId, out List<string>? paths)
                && HasPhysicalScreenshot(paths, imageRoot, perMovieDirCache)) {
                continue;
            }
            candidateIds.Add(movieId);
        }
        if (candidateIds.Count == 0) return [];

        await SqlitePriority.WaitForBackgroundTurnAsync(cancellationToken);
        await using SqliteConnection writeConnection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        var createdTaskIds = new List<long>(candidateIds.Count);
        string at = Now();
        await using SqliteTransaction tx = (SqliteTransaction)await writeConnection.BeginTransactionAsync(cancellationToken);
        foreach (long movieId in candidateIds) {
            cancellationToken.ThrowIfCancellationRequested();
            await using SqliteCommand insert = writeConnection.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId)
                VALUES('Screenshot','Pending','Pending',0,1,0,$payload,$at,$at,$movie);
                SELECT last_insert_rowid();
                """;
            insert.Parameters.AddWithValueSafe("$payload", JsonSerializer.Serialize(new { MovieId = movieId, Type = "Screenshot", Trigger = "Automation" }));
            insert.Parameters.AddWithValueSafe("$at", at);
            insert.Parameters.AddWithValueSafe("$movie", movieId);
            createdTaskIds.Add(Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken)));
        }
        await tx.CommitAsync(cancellationToken);
        if (createdTaskIds.Count > 0)
            TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
        foreach (long taskId in createdTaskIds)
            await logs.EnqueueDetachedAsync(taskId, "Info", "截图自动补全任务已创建（自动化计划）。", cancellationToken);
        return createdTaskIds;
    }

    public async Task<SmartScreenshotBackfillResult> EnqueueSmartMissingScreenshotsAsync(
        IReadOnlyList<long>? movieIds,
        int maxCount = DefaultMissingScreenshotBatchLimit,
        CancellationToken cancellationToken = default)
    {
        FfmpegPluginSettingsDto settings = await pluginSettings.ReadAsync(cancellationToken);
        if (!settings.Enabled) {
            throw new InvalidOperationException("FFmpeg 截图功能未启用，请先在「设置 → 截图与媒体处理」开启 FFmpeg。");
        }

        if (movieIds is { Count: > 0 }) {
            long[] targets = movieIds.Where(id => id > 0).Distinct().Take(200).ToArray();
            if (targets.Length == 0) {
                return new(0, 0, [], "当前没有需要补抽截图的影片。");
            }
            var activeByMovie = new Dictionary<long, long>(targets.Length);
            await using (SqliteConnection read = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken)) {
                await using SqliteCommand activeCmd = read.CreateCommand();
                activeCmd.CommandText = """
                    SELECT CurrentMovieId, MAX(Id)
                      FROM Tasks
                     WHERE TaskType='Screenshot'
                       AND CurrentMovieId IN (SELECT value FROM json_each($ids))
                       AND Status NOT IN ('Completed','Failed','Cancelled')
                     GROUP BY CurrentMovieId
                    """;
                activeCmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(targets));
                await using SqliteDataReader reader = await activeCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) {
                    activeByMovie[reader.GetInt64(0)] = reader.GetInt64(1);
                }
            }

            int created = 0, skipped = 0, skippedCloud = 0;
            var taskIds = new List<long>(targets.Length);
            foreach (long movieId in targets) {
                cancellationToken.ThrowIfCancellationRequested();
                if (await IsCloudMovieAsync(movieId, cancellationToken)) {
                    skippedCloud++;
                    continue;
                }
                if (activeByMovie.TryGetValue(movieId, out long existingTaskId)) {
                    skipped++;
                    taskIds.Add(existingTaskId);
                    continue;
                }
                try {
                    ImageTaskLaunchResult launched = await EnqueueAsync(movieId, "Screenshot", cancellationToken, force: true);
                    created++;
                    taskIds.Add(launched.TaskId);
                } catch (KeyNotFoundException) {
                    skipped++;
                }
            }
            string msg = created > 0
                ? $"已为 {created} 部缺少截图的影片创建截图生成任务{(skipped > 0 ? $"（{skipped} 部已有排队任务）" : "")}，可在任务中心查看进度。"
                : $"所选 {skipped} 部影片均已有排队中的截图任务。";
            if (skippedCloud > 0) msg += $"\n已跳过 {skippedCloud} 部网盘影片（防风控）";
            return new(created, skipped, taskIds.Distinct().ToArray(), msg, skippedCloud);
        }

        IReadOnlyList<long> batchIds = await EnqueueMissingScreenshotsBatchAsync(
            Math.Clamp(maxCount, 1, MaxMissingScreenshotBatchLimit),
            cancellationToken);
        string batchMsg = batchIds.Count > 0
            ? $"已为 {batchIds.Count} 部缺少截图的影片创建截图生成任务，可在任务中心查看进度。"
            : "当前没有需要补抽截图的影片（或均在排队/冷却期内）。";
        return new(batchIds.Count, 0, batchIds, batchMsg);
    }

    public Task<TaskMutationResult> PauseAsync(long id) => UpdateCommandAsync(id, "Paused", "Paused", "图片生成任务已暂停。", false);
    public async Task<TaskMutationResult> ResumeAsync(long id)
    {
        Interlocked.Exchange(ref consecutiveCloudFailures, 0);
        TaskMutationResult result = await UpdateCommandAsync(id, "Pending", "Pending", "图片生成任务已继续。", false);
        TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
        return result;
    }

    public async Task<TaskMutationResult> CancelAsync(long id)
    {
        if (cancellations.TryGetValue(id, out CancellationTokenSource? source)) source.Cancel();
        return await UpdateCommandAsync(id, "Cancelled", "Cancelled", "图片生成任务已取消。", true);
    }

    public async Task<ImageTaskLaunchResult> RetryAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        string? type = await ScalarTextAsync(connection, "SELECT TaskType FROM Tasks WHERE Id=$id", CancellationToken.None, ("$id", id));
        string? status = await ScalarTextAsync(connection, "SELECT Status FROM Tasks WHERE Id=$id", CancellationToken.None, ("$id", id));
        if (type is null || !Types.Contains(type)) throw new KeyNotFoundException("图片生成任务不存在。");
        if (status is not ("Failed" or "Cancelled")) throw new InvalidOperationException("只有失败或已取消的图片生成任务可以重试。");
        await ExecuteAsync(connection,
            "UPDATE Tasks SET Status='Pending',Stage='Pending',Progress=0,CompletedItems=0,ErrorMessage=NULL,CompletedAt=NULL,CancellationRequested=0,RetryCount=RetryCount+1,UpdatedAt=$at WHERE Id=$id",
            CancellationToken.None, ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, "Info", "图片生成任务已重试。");
        TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
        return new(id, "Pending", type, "图片生成任务已重试。");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await RecoverInterruptedAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"Image generation recovery skipped: {error}"); }
        Task[] workers = Enumerable.Range(0, MaxConcurrentTasks).Select(index => RunWorkerAsync(index, stoppingToken)).ToArray();
        await Task.WhenAll(workers);
    }

    private async Task RunWorkerAsync(int workerIndex, CancellationToken stoppingToken)
    {
        TimeSpan idleFallback = workerIndex == 0 ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(15);
        while (!stoppingToken.IsCancellationRequested) {
            try {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.ImageGeneration);
                long? taskId = await SqliteBusyRetry.ExecuteAsync(ClaimExclusiveAsync, stoppingToken);
                workerErrorBackoff.Reset();
                if (taskId is null) {
                    TimeSpan wait = idleFallback;
                    long cooldownRemaining = Volatile.Read(ref nextCloudAllowedTick) - Environment.TickCount64;
                    if (cooldownRemaining > 0) {
                        long clamped = Math.Min((long)idleFallback.TotalMilliseconds, Math.Max(200L, cooldownRemaining + 50L));
                        wait = TimeSpan.FromMilliseconds(clamped);
                    }
                    await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.ImageGeneration, wakeVersion, wait, stoppingToken);
                    continue;
                }
                TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cancellations[taskId.Value] = linked;
                try { await RunAsync(taskId.Value, linked.Token, stoppingToken); }
                finally {
                    cancellations.TryRemove(taskId.Value, out _);
                    Interlocked.Decrement(ref activeTasks);
                    TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { SqliteLockDiagnostics.ObserveException(error, "image generation worker", worker: "ImageGenerationTaskService"); await workerErrorBackoff.DelayAfterFailureAsync(error, stoppingToken); }
        }
    }

    private async Task<long?> ClaimExclusiveAsync(CancellationToken token)
    {
        await claimGate.WaitAsync(token);
        try {
            int active = Volatile.Read(ref activeTasks);
            if (active > 0) {
                FfmpegPluginSettingsDto settings = await pluginSettings.ReadAsync(token);
                if (active >= settings.ParallelCount) return null;
            }
            long? taskId = await ClaimAsync(token);
            if (taskId is not null) Interlocked.Increment(ref activeTasks);
            return taskId;
        }
        finally { claimGate.Release(); }
    }

    private async Task RunAsync(long taskId, CancellationToken token, CancellationToken stoppingToken)
    {
        try {
            TaskInput input = await ReadInputAsync(taskId, token);
            using var taskDeletePermit = await MediaMutationGuard.EnterAsync(databasePath, input.MovieId, [], token);
            await EnsureRunnableAsync(taskId, token);
            if (input.Type.Equals("Screenshot", StringComparison.OrdinalIgnoreCase) && input.Automatic) {
                await using SqliteConnection cloudCheck = await OpenAsync(SqliteOpenMode.ReadOnly, token);
                if (await IsRemoteCloudOnlyMovieAsync(cloudCheck, input.MovieId, token)) {
                    await logs.WriteAsync(taskId, "Info", "网盘影片不执行自动截图，任务已跳过。", token);
                    await CompleteAsync(taskId, input, token, "网盘影片不执行自动截图，任务已跳过。");
                    return;
                }
            }
            bool isCloudScreenshot = input.Type.Equals("Screenshot", StringComparison.OrdinalIgnoreCase)
                && await IsCloudMovieAsync(input.MovieId, token);
            FfmpegPluginSettingsDto settings = await pluginSettings.ReadAsync(token);
            if (!settings.Enabled)
            {
                if (input.Force)
                    throw new InvalidOperationException("FFmpeg 截图工具尚未启用，请先到「设置 → 插件 → FFmpeg」启用后再生成截图。");
                await logs.WriteAsync(taskId, "Info", "FFmpeg 截图工具已关闭，跳过图片生成。", token);
                await CompleteAsync(taskId, input, token, "FFmpeg 截图工具已关闭，跳过图片生成。");
                return;
            }
            if (input.Type.Equals("Screenshot", StringComparison.OrdinalIgnoreCase) && !input.Force && settings.SkipWhenScreenshotsExist
                && await HasGeneratedScreenshotsAsync(input.MovieId, token))
            {
                await logs.WriteAsync(taskId, "Info", "已有截图，按 FFmpeg 插件设置跳过生成。", token);
                await CompleteAsync(taskId, input, token, "已有截图，按 FFmpeg 插件设置跳过生成。");
                return;
            }
            FfmpegLookupResult lookup = !string.IsNullOrWhiteSpace(settings.ExecutablePath) && File.Exists(settings.ExecutablePath)
                ? new(true, settings.ExecutablePath, "Configured", "使用插件设置中的 FFmpeg。")
                : ffmpegLocator.Locate();
            if (!lookup.Found || string.IsNullOrWhiteSpace(lookup.Path))
                throw new FileNotFoundException(lookup.Message);
            string ffmpeg = lookup.Path;
            string? ffprobe = LocateProbe(ffmpeg, ffmpegLocator.LocateProbe());
            await logs.WriteAsync(taskId, "Info", $"使用 FFmpeg 生成 {ImageWorkflowService.Label(input.Type)}（{lookup.Source}）。", token);
            await using (SqliteConnection statusConnection = await OpenAsync(SqliteOpenMode.ReadWrite, token)) {
                await ExecuteAsync(statusConnection,
                    "UPDATE Tasks SET Status='Running',Stage='Running',Progress=25,StartedAt=COALESCE(StartedAt,$at),UpdatedAt=$at WHERE Id=$id",
                    token, ("$at", Now()), ("$id", taskId));
            }
            async Task ExecuteMediaWorkAsync()
            {
                ServerSideFfmpegInput videoInput = await ResolveVideoInputAsync(input.MovieId, token);
                ProbeDurationResult probe = await ProbeDurationDetailedAsync(ffprobe, videoInput, token);
                if (videoInput.IsRemoteCloud && probe.TimedOut) {
                    const string slowCloudMsg = "网盘读取过慢或影片头部索引过大（30 秒内未能读完影片头部，请检查网盘是否限速），已跳过本次截帧以避免长时间卡顿。";
                    RuntimeLogHub.WriteCloud("WARN", "CloudScreenshot", $"ffprobe 30s 超时跳过截帧 (movieId={input.MovieId})：{slowCloudMsg}");
                    await logs.WriteAsync(taskId, "Warning", slowCloudMsg, token);
                    throw new TimeoutException(slowCloudMsg);
                }
                TimeSpan? duration = probe.Duration;
                if (duration is { TotalSeconds: > 0 }) {
                    long durationSeconds = Math.Max(1L, (long)Math.Round(duration.Value.TotalSeconds));
                    string at = Now();
                    await using SqliteConnection durConn = await OpenAsync(SqliteOpenMode.ReadWrite, token);
                    if (videoInput.MediaFileId > 0) {
                        await ExecuteAsync(durConn,
                            "UPDATE MediaFiles SET DurationSeconds=$dur,UpdatedAt=$at WHERE Id=$fileId AND COALESCE(DurationSeconds,0)<=0",
                            token, ("$dur", durationSeconds), ("$at", at), ("$fileId", videoInput.MediaFileId));
                    } else {
                        await ExecuteAsync(durConn,
                            "UPDATE MediaFiles SET DurationSeconds=$dur,UpdatedAt=$at WHERE MovieId=$movie AND FilePath=$path AND COALESCE(DurationSeconds,0)<=0",
                            token, ("$dur", durationSeconds), ("$at", at), ("$movie", input.MovieId), ("$path", videoInput.OriginalFilePath));
                    }
                    HashSet<string> locks = await MovieManualEditLocks.ReadLockedFieldsAsync(durConn, null, input.MovieId, token);
                    if (!MovieManualEditLocks.IsLocked(locks, "DurationSeconds")) {
                        await ExecuteAsync(durConn,
                            "UPDATE Movies SET DurationSeconds=$dur,UpdatedAt=$at WHERE Id=$movie AND COALESCE(DurationSeconds,0)<=0",
                            token, ("$dur", durationSeconds), ("$at", at), ("$movie", input.MovieId));
                    }
                }
                if (input.Type.Equals("Screenshot", StringComparison.OrdinalIgnoreCase)) {
                    await GenerateScreenshotsAsync(taskId, input.MovieId, ffmpeg, videoInput, duration, settings, token, input.CloudMode);
                } else {
                    string target = await TargetPathAsync(input.MovieId, input.Type, null, token);
                    pathResolver.EnsureDirectoryForWrite(target);
                    await RunFfmpegAsync(ffmpeg, videoInput, target, input.Type, duration, settings, token);
                    await images.RegisterGeneratedAsync(input.MovieId, input.Type, target, token);
                }
            }
            if (isCloudScreenshot) {
                await cloudScreenshotGate.WaitAsync(token);
                Interlocked.Increment(ref activeCloudScreenshots);
                try {
                    long remainingMs = Volatile.Read(ref nextCloudAllowedTick) - Environment.TickCount64;
                    if (remainingMs > 0) await Task.Delay((int)Math.Min(remainingMs, 10_000), token);
                    try {
                        await ExecuteMediaWorkAsync();
                        Interlocked.Exchange(ref consecutiveCloudFailures, 0);
                        Volatile.Write(ref nextCloudAllowedTick, Environment.TickCount64 + (long)CloudInterMovieCooldown.TotalMilliseconds);
                    } catch (OperationCanceledException) {
                        throw;
                    } catch (Exception cloudError) {
                        Volatile.Write(ref nextCloudAllowedTick, Environment.TickCount64 + (long)CloudInterMovieCooldown.TotalMilliseconds);
                        await HandleCloudScreenshotFailureAsync(taskId, cloudError);
                        throw;
                    }
                } finally {
                    Interlocked.Decrement(ref activeCloudScreenshots);
                    cloudScreenshotGate.Release();
                }
            } else {
                await ExecuteMediaWorkAsync();
            }
            await CompleteAsync(taskId, input, token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // Host shutdown: leave task Running/Preparing so RecoverInterruptedAsync resumes it on restart.
        }
        catch (OperationCanceledException) {
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
            await ExecuteAsync(connection, "UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
                CancellationToken.None, ("$at", Now()), ("$id", taskId));
        }
        catch (Exception error) {
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
            await ExecuteAsync(connection,
                "UPDATE Tasks SET Status='Failed',Stage='Failed',ErrorMessage=$error,ResultSummary=$summary,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
                CancellationToken.None, ("$error", error.Message), ("$summary", $"图片生成失败：{error.Message}"), ("$at", Now()), ("$id", taskId));
            await logs.WriteAsync(taskId, "Error", error.Message);
        }
    }

    private async Task<TaskInput> ReadInputAsync(long taskId, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT TaskType,CurrentMovieId,PayloadJson FROM Tasks WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", taskId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new KeyNotFoundException("图片生成任务不存在。");
        bool force = false;
        bool automatic = false;
        string cloudMode = "normal";
        if (!reader.IsDBNull(2)) {
            string rawPayload = reader.GetString(2);
            if (!string.IsNullOrWhiteSpace(rawPayload)) {
                try {
                    using JsonDocument doc = JsonDocument.Parse(rawPayload);
                    if (doc.RootElement.TryGetProperty("Force", out JsonElement forceEl)
                        && forceEl.ValueKind is JsonValueKind.True or JsonValueKind.False) {
                        force = forceEl.GetBoolean();
                    }
                    if (doc.RootElement.TryGetProperty("Automatic", out JsonElement automaticEl)
                        && automaticEl.ValueKind is JsonValueKind.True or JsonValueKind.False) {
                        automatic = automaticEl.GetBoolean();
                    }
                    if (doc.RootElement.TryGetProperty("CloudMode", out JsonElement cloudModeEl)
                        && cloudModeEl.ValueKind == JsonValueKind.String) {
                        cloudMode = string.Equals(cloudModeEl.GetString()?.Trim(), "cover", StringComparison.OrdinalIgnoreCase)
                            ? "cover" : "normal";
                    }
                } catch (JsonException) { }
            }
        }
        return new(reader.GetInt64(1), reader.GetString(0), force, automatic, cloudMode);
    }

    private async Task<string?> ReadPrimaryVideoAsync(long movieId, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        return await ScalarTextAsync(connection,
            "SELECT FilePath FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing' ORDER BY IsPrimary DESC,Id LIMIT 1",
            token, ("$movie", movieId));
    }

    private async Task<ServerSideFfmpegInput> ResolveVideoInputAsync(long movieId, CancellationToken token)
    {
        if (remoteStreams is not null) {
            ServerSideFfmpegInput resolved = await remoteStreams.ResolveMoviePrimaryFfmpegInputAsync(movieId, token);
            if (!resolved.IsRemoteCloud && !File.Exists(resolved.InputPathOrUrl))
                throw new FileNotFoundException("影片文件不存在，无法生成图片。", resolved.InputPathOrUrl);
            return resolved;
        }
        string? path = await ReadPrimaryVideoAsync(movieId, token);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("影片文件不存在，无法生成图片。", path);
        return new(path, new Dictionary<string, string>(), null, IsRemoteCloud: false, MediaFileId: 0, OriginalFilePath: path);
    }

    private async Task<string> TargetPathAsync(long movieId, string type, int? index, CancellationToken token)
    {
        string extension = type.Equals("GIF", StringComparison.OrdinalIgnoreCase) ? ".gif" : ".jpg";
        string suffix = $"generated-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        return (await pathResolver.ResolveForMovieAsync(movieId, type, extension, index, suffix, token)).FullPath;
    }

    private async Task GenerateScreenshotsAsync(long taskId, long movieId, string ffmpeg, ServerSideFfmpegInput videoInput, TimeSpan? duration,
        FfmpegPluginSettingsDto settings, CancellationToken token, string cloudMode = "normal")
    {
        double totalSeconds = Math.Max(1, duration?.TotalSeconds ?? 5);
        SafeIntervalResult interval = SafeInterval(totalSeconds, duration.HasValue, settings);
        double start = interval.Start;
        double end = interval.End;
        double span = Math.Max(0, end - start);
        int desired = Math.Min(settings.RetainedCount, settings.CandidateCount);
        int attempts = settings.CandidateCount;
        bool conservativeCloud = videoInput.IsRemoteCloud || videoInput.IsCloudStorage;
        bool coverMode = conservativeCloud && string.Equals(cloudMode, "cover", StringComparison.OrdinalIgnoreCase);
        if (conservativeCloud) {
            attempts = Math.Min(settings.CandidateCount, 4);
            desired = Math.Min(settings.RetainedCount, attempts);
        }
        if (coverMode) {
            attempts = 1;
            desired = 1;
        }
        var retained = new List<ScreenshotCandidate>();
        var candidates = new List<ScreenshotCandidate>();
        bool detectorWarningLogged = false;
        int actualAttempts = 0;
        Exception? lastCaptureError = null;
        // FFmpeg already owns the thread pool for each capture. Starting several
        // FFmpeg processes per task multiplies CPU and memory usage on NAS.
        int parallelism = 1;
        await logs.WriteAsync(taskId, "Info",
            $"截图取样范围：影片时长={TimeSpan.FromSeconds(totalSeconds):hh\\:mm\\:ss}；开始位置={TimeSpan.FromSeconds(start):hh\\:mm\\:ss}；结束位置={TimeSpan.FromSeconds(end):hh\\:mm\\:ss}；计算依据={interval.Reason}；并行度={parallelism}", token);
        if (coverMode)
            await logs.WriteAsync(taskId, "Info",
                "网盘影片启用防风控低速截封面模式：每部仅抽 1 帧（若黑屏最多补抽 1 次），部间冷却 6 秒。", token);
        else if (conservativeCloud)
            await logs.WriteAsync(taskId, "Info",
                "网盘影片启用防风控保守截图模式：最多 4 次顺序 seek、每次间隔 600ms，且不做回填。", token);
        // Stage candidates on local temp storage so discarded frames never touch NAS storage.
        string stageRoot = Path.Combine(Path.GetTempPath(), $"lmm-shots-{taskId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageRoot);
        try {
        using var limiter = new SemaphoreSlim(parallelism, parallelism);
        async Task CaptureAtAsync(int index, double captureAt, bool isRetry)
        {
            await limiter.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (SqlitePriority.ForegroundActive) await SqlitePriority.WaitForBackgroundTurnAsync(token);
                actualAttempts++;
                string staged = Path.Combine(stageRoot, $"shot-{index:D3}.jpg");
                try
                {
                    await CaptureFrameAsync(ffmpeg, videoInput, staged, captureAt, settings.EffectiveThreadsPerProcess, token);
                    ScreenshotQuality quality = ScreenshotQualityAnalyzer.Analyze(staged);
                    bool qualityOk = QualityOnlyRejectReason(quality, settings) is null;
                    PersonDetectionResult person = qualityOk
                        ? await personDetection.DetectAsync(staged, TimeSpan.FromSeconds(5), token)
                        : new(false, false, 0, 0, 0, 1, "quality-prefilter");
                    candidates.Add(new ScreenshotCandidate(index, staged, captureAt, quality, person,
                        Score(quality, person, null), false, null, isRetry, 64, null));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error)
                {
                    TryDelete(staged);
                    lastCaptureError = error;
                    string safeReason = RuntimeLogService.RedactText(error.Message, hideMediaFileNames: false);
                    await logs.EnqueueDetachedAsync(taskId, "Warning",
                        $"截图候选生成失败：序号={index}；时间点={TimeSpan.FromSeconds(captureAt):hh\\:mm\\:ss\\.fff}；影片时长={TimeSpan.FromSeconds(totalSeconds):hh\\:mm\\:ss\\.fff}；原因={safeReason}", token);
                    // On cloud storage, stop firing additional range requests immediately on rate-limit/I/O errors
                    // so the caller's circuit breaker trips on the very first 403/429/timeout.
                    if (conservativeCloud && IsCloudRateLimitOrIoError(error))
                        throw;
                }
            }
            finally { limiter.Release(); }
        }

        if (coverMode)
        {
            int beforeCover = candidates.Count;
            await CaptureAtAsync(1, start + (span * 0.35d), false);
            ScreenshotCandidate? coverCandidate = candidates.Count > beforeCover ? candidates[^1] : null;
            bool coverRejected = coverCandidate is null || QualityOnlyRejectReason(coverCandidate.Quality, settings) is not null;
            if (coverRejected && span > 2d)
            {
                await Task.Delay(CloudInterFrameDelayMs, token);
                await CaptureAtAsync(2, start + (span * 0.62d), true);
            }
        }
        else
        {
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (conservativeCloud && attempt > 0) await Task.Delay(CloudInterFrameDelayMs, token);
                // Stratified midpoint + golden-ratio intra-stratum offset avoids landing on identical GOP/chapter boundaries.
                double jitter = (((attempt * 0.61803398875) % 1d) - 0.5d) * 0.36d;
                double fraction = Math.Clamp((attempt + 0.5d + jitter) / attempts, 0.01d, 0.99d);
                double captureAt = start + (span * fraction);
                await CaptureAtAsync(attempt + 1, captureAt, false);
                await Task.Yield();
            }
        }

        // Backfill largest time gaps if initial captures lost candidates to black/dark/blur/no-person filters.
        int preSurviving = candidates.Count(c =>
            QualityOnlyRejectReason(c.Quality, settings) is null
            && !(settings.FilterNoPerson && c.Person.Available && !c.Person.HasPerson));
        if (!conservativeCloud && preSurviving < desired && span > 2d)
        {
            int backfillBudget = Math.Min(4, desired - preSurviving);
            for (int b = 0; b < backfillBudget; b++)
            {
                double[] ordered = candidates.Select(c => c.Seconds).Append(start).Append(end).OrderBy(s => s).ToArray();
                double bestGap = 0, bestMid = start + (span * 0.5);
                for (int g = 0; g < ordered.Length - 1; g++)
                {
                    double gap = ordered[g + 1] - ordered[g];
                    if (gap > bestGap) { bestGap = gap; bestMid = ordered[g] + (gap * 0.5); }
                }
                if (bestGap < 0.75) break;
                await CaptureAtAsync(attempts + b + 1, bestMid, true);
            }
        }

        var survivorIndices = new List<int>();
        var noPersonIndices = new List<int>();
        for (int i = 0; i < candidates.Count; i++)
        {
            ScreenshotCandidate c = candidates[i];
            if (QualityOnlyRejectReason(c.Quality, settings) is { } qualityReject)
            {
                TryDelete(c.Path);
                candidates[i] = c with { Filtered = true, FilterReason = qualityReject };
                continue;
            }
            if (!c.Person.Available && !detectorWarningLogged)
            {
                detectorWarningLogged = true;
                await logs.WriteAsync(taskId, "Warning", c.Person.UnavailableReason ?? "人物检测不可用，已降级为基础画质过滤。", token);
            }
            if (settings.FilterNoPerson && c.Person.Available && !c.Person.HasPerson)
            {
                noPersonIndices.Add(i);
                continue;
            }
            survivorIndices.Add(i);
        }

        // Quality-first deduplication: evaluate highest-scoring candidates first so crisp/well-framed shots win each scene cluster.
        survivorIndices.Sort((leftIdx, rightIdx) => candidates[rightIdx].Score.CompareTo(candidates[leftIdx].Score));
        foreach (int idx in survivorIndices)
        {
            ScreenshotCandidate candidate = candidates[idx];
            int minDist = retained.Count == 0 ? 64 : retained.Min(item => ScreenshotQualityAnalyzer.HashDistance(item.Quality.PerceptualHash, candidate.Quality.PerceptualHash));
            bool isDup = settings.FilterDuplicateFrames && retained.Any(item => ScreenshotQualityAnalyzer.IsNearDuplicate(item.Quality, candidate.Quality));
            if (isDup)
            {
                TryDelete(candidate.Path);
                candidates[idx] = candidate with { Filtered = true, FilterReason = "Duplicate", DuplicateDistance = minDist };
            }
            else
            {
                ScreenshotCandidate updated = candidate with { DuplicateDistance = minDist };
                candidates[idx] = updated;
                retained.Add(updated);
            }
        }

        // Post-dedup YuNet face analysis: dramatically reduces inference CPU while rescuing up to 4 close-ups if needed.
        bool faceModelAvailable = faceDetection is not null;
        var rescuedIndices = new HashSet<int>();
        if (faceModelAvailable && retained.Count < desired && noPersonIndices.Count > 0)
        {
            noPersonIndices.Sort((leftIdx, rightIdx) => candidates[rightIdx].Score.CompareTo(candidates[leftIdx].Score));
            int rescueBudget = Math.Min(4, desired - retained.Count);
            int rescueTested = 0;
            foreach (int idx in noPersonIndices)
            {
                if (rescueTested >= rescueBudget || !faceModelAvailable) break;
                rescueTested++;
                if (SqlitePriority.ForegroundActive) await SqlitePriority.WaitForBackgroundTurnAsync(token);
                ScreenshotCandidate c = candidates[idx];
                FaceDetectionResult? face = await DetectFaceSafeAsync(c.Path, token);
                if (face is { ModelAvailable: false })
                {
                    faceModelAvailable = false;
                    break;
                }
                if (face is { ModelAvailable: true, Faces.Count: > 0 }
                    && !(settings.FilterDuplicateFrames && retained.Any(item => ScreenshotQualityAnalyzer.IsNearDuplicate(item.Quality, c.Quality))))
                {
                    int minDist = retained.Count == 0 ? 64 : retained.Min(item => ScreenshotQualityAnalyzer.HashDistance(item.Quality.PerceptualHash, c.Quality.PerceptualHash));
                    ScreenshotCandidate updated = c with { Face = face, Score = Score(c.Quality, c.Person, face), DuplicateDistance = minDist };
                    candidates[idx] = updated;
                    retained.Add(updated);
                    rescuedIndices.Add(idx);
                }
            }
        }
        if (retained.Count == 0 && noPersonIndices.Count > 0)
        {
            noPersonIndices.Sort((leftIdx, rightIdx) => candidates[rightIdx].Score.CompareTo(candidates[leftIdx].Score));
            foreach (int idx in noPersonIndices)
            {
                if (retained.Count >= desired) break;
                ScreenshotCandidate c = candidates[idx];
                bool isDup = settings.FilterDuplicateFrames && retained.Any(item => ScreenshotQualityAnalyzer.IsNearDuplicate(item.Quality, c.Quality));
                if (isDup) continue;
                int minDist = retained.Count == 0 ? 64 : retained.Min(item => ScreenshotQualityAnalyzer.HashDistance(item.Quality.PerceptualHash, c.Quality.PerceptualHash));
                ScreenshotCandidate updated = c with { DuplicateDistance = minDist };
                candidates[idx] = updated;
                retained.Add(updated);
                rescuedIndices.Add(idx);
            }
            if (retained.Count > 0)
            {
                await logs.WriteAsync(taskId, "Warning", $"当前影片未检测到人物或人脸画面，已自动降级保留 {retained.Count} 张基础画质最佳截图。", token);
            }
        }
        foreach (int idx in noPersonIndices)
        {
            if (rescuedIndices.Contains(idx)) continue;
            ScreenshotCandidate c = candidates[idx];
            TryDelete(c.Path);
            candidates[idx] = c with { Filtered = true, FilterReason = "NoPerson" };
        }

        if (faceModelAvailable && retained.Count > 0)
        {
            int faceBudget = Math.Min(12, Math.Max(desired, 8));
            int tested = 0;
            var indexLookup = new Dictionary<int, int>(candidates.Count);
            for (int ci = 0; ci < candidates.Count; ci++) indexLookup[candidates[ci].Index] = ci;

            foreach (int rIdx in Enumerable.Range(0, retained.Count).OrderByDescending(i => retained[i].Score).ToArray())
            {
                if (tested >= faceBudget || !faceModelAvailable) break;
                ScreenshotCandidate item = retained[rIdx];
                if (item.Face is not null) continue;
                tested++;
                if (SqlitePriority.ForegroundActive) await SqlitePriority.WaitForBackgroundTurnAsync(token);
                FaceDetectionResult? face = await DetectFaceSafeAsync(item.Path, token);
                if (face is { ModelAvailable: false })
                {
                    faceModelAvailable = false;
                    break;
                }
                if (face is not null)
                {
                    ScreenshotCandidate updated = item with { Face = face, Score = Score(item.Quality, item.Person, face) };
                    retained[rIdx] = updated;
                    if (indexLookup.TryGetValue(updated.Index, out int ci)) candidates[ci] = updated;
                }
            }
        }

        candidates.Sort((left, right) => left.Index.CompareTo(right.Index));
        if (retained.Count == 0) {
            if (candidates.Count == 0 && lastCaptureError is not null)
                throw new InvalidOperationException($"所有候选截图均生成失败：{lastCaptureError.Message}", lastCaptureError);
            throw new InvalidOperationException("所有候选截图均生成失败或被质量过滤。请调整 FFmpeg 插件截图设置。");
        }
        IReadOnlyList<ScreenshotCandidate> selectedStaged = SelectDiverseCandidates(retained, desired, span);
        foreach (ScreenshotCandidate discarded in retained.Except(selectedStaged)) TryDelete(discarded.Path);
        var selected = new List<ScreenshotCandidate>(selectedStaged.Count);
        var movedMap = new Dictionary<int, string>();
        foreach (ScreenshotCandidate winner in selectedStaged)
        {
            string finalTarget = await TargetPathAsync(movieId, "Screenshot", winner.Index, token);
            pathResolver.EnsureDirectoryForWrite(finalTarget);
            File.Move(winner.Path, finalTarget, overwrite: false);
            ScreenshotCandidate moved = winner with { Path = finalTarget };
            selected.Add(moved);
            movedMap[winner.Index] = finalTarget;
        }
        ScreenshotCandidate recommended = selected[0];
        foreach (ScreenshotCandidate candidate in candidates)
        {
            bool isRetained = movedMap.ContainsKey(candidate.Index);
            await logs.EnqueueDetachedAsync(taskId, "Info",
                $"截图候选：序号={candidate.Index}；时间点={TimeSpan.FromSeconds(candidate.Seconds):hh\\:mm\\:ss\\.fff}；影片时长={TimeSpan.FromSeconds(totalSeconds):hh\\:mm\\:ss\\.fff}；检测到人物={(candidate.Person.Available ? candidate.Person.HasPerson.ToString() : "不可用")}；人物数量={(candidate.Person.Available ? candidate.Person.PersonCount.ToString() : "不可用")}；最大人物面积占比={(candidate.Person.Available ? candidate.Person.LargestPersonAreaRatio.ToString("0.000") : "不可用")}；置信度={(candidate.Person.Available ? candidate.Person.Confidence.ToString("0.000") : "不可用")}；亮度评分={BrightnessScore(candidate.Quality):0.0}；清晰度评分={BlurScore(candidate.Quality):0.0}；重复度评分={candidate.DuplicateDistance}/64；最终评分={candidate.Score:0.0}；已过滤={candidate.Filtered}；过滤原因={candidate.FilterReason ?? "无"}；已保留={isRetained}；推荐={candidate.Index == recommended.Index}；是否重试={candidate.IsRetry}", token);
        }
        await images.RegisterGeneratedBatchAsync(movieId, "Screenshot", selected.Select(item => item.Path).ToArray(), token);
        foreach (ScreenshotCandidate candidate in selected)
        {
            await logs.EnqueueDetachedAsync(taskId, "Info",
                $"截图结果：时间点={TimeSpan.FromSeconds(candidate.Seconds):hh\\:mm\\:ss}；评分={candidate.Score:0.0}；推荐={candidate == recommended}；文件路径={candidate.Path}", token);
        }
        bool appliedCover = await ApplyRecommendedCoverAsync(movieId, recommended.Path, token);
        string coverNote = appliedCover ? "推荐截图已设为影片墙展示图，原海报未覆盖。" : "已有正式封面，已保留原封面。";
        await logs.WriteAsync(taskId, "Info", $"截图完成：实际尝试 {actualAttempts} 次，保留 {selected.Count} 张，推荐 {Path.GetFileName(recommended.Path)}。{coverNote}", token);
        } finally {
            try { if (Directory.Exists(stageRoot)) Directory.Delete(stageRoot, recursive: true); } catch { }
        }
    }

    private async Task<bool> ApplyRecommendedCoverAsync(long movieId, string recommendedPath, CancellationToken token)
    {
        // Automatic screenshots are a fallback only. A manual or formal
        // poster must remain the effective cover and must not be demoted.
        HashSet<string> protectedTypes = await MovieManualEditLocks.ReadProtectedMovieImageTypesAsync(databasePath, movieId, token);
        if (protectedTypes.Contains("Poster") || protectedTypes.Contains("GeneratedCard") || protectedTypes.Contains("Screenshot"))
            return false;
        ResolvedCover? existing = await new CoverResolver(databasePath).ResolveAsync(movieId, token);
        if (existing is not null && existing.Source is "Manual" or "Provider" or "NFO")
            return false;
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection,
            "UPDATE Images SET IsPrimary=CASE WHEN lower(FilePath)=lower($path) THEN 1 ELSE 0 END,UpdatedAt=$at WHERE MovieId=$movie AND ImageType='Screenshot' AND IsLocked=0 AND COALESCE(Ownership,'')<>'User'",
            token, ("$path", recommendedPath), ("$at", Now()), ("$movie", movieId));
        await ExecuteAsync(connection,
            "UPDATE Movies SET CoverSource='Screenshot',ScreenshotStatus='Completed',UpdatedAt=$at WHERE Id=$movie",
            token, ("$at", Now()), ("$movie", movieId));
        await images.InvalidateMovieCacheAsync(movieId, token);
        return true;
    }

    private static SafeIntervalResult SafeInterval(double duration, bool hasDuration, FfmpegPluginSettingsDto settings)
    {
        if (!hasDuration) return new(Math.Min(5, duration), Math.Min(5, duration), "ffprobe 未返回时长，回退到不超过视频边界的 5 秒位置");
        double start = settings.SkipStartUnit == "Minutes" ? settings.SkipStartValue * 60 : duration * settings.SkipStartValue / 100;
        double endSkip = settings.SkipEndUnit == "Minutes" ? settings.SkipEndValue * 60 : duration * settings.SkipEndValue / 100;
        start = Math.Clamp(start, 0, Math.Max(0, duration - 0.5));
        double end = Math.Clamp(duration - endSkip, start, Math.Max(start, duration - 0.25));
        string reason = "按配置跳过开头和结尾";
        if (end - start < 1) { start = Math.Min(0.25, duration * 0.1); end = Math.Max(start, duration - 0.25); reason = "视频过短或安全区间不足 1 秒，缩小为 10%/末尾 0.25 秒安全边界"; }
        return new(start, end, reason);
    }

    private static string? QualityOnlyRejectReason(ScreenshotQuality quality, FfmpegPluginSettingsDto settings)
    {
        if (settings.FilterBlackFrames && quality.BlackRatio > 0.85) return "Black";
        if (settings.FilterDarkFrames && quality.Brightness < 0.10) return "Dark";
        if (settings.FilterBlurredFrames && quality.Sharpness < 0.018) return "Blurred";
        return null;
    }

    private static string? PreFilterRejectReason(ScreenshotQuality quality, PersonDetectionResult person, FaceDetectionResult? face,
        FfmpegPluginSettingsDto settings)
    {
        if (QualityOnlyRejectReason(quality, settings) is { } qualityReason) return qualityReason;
        bool hasFace = face is { ModelAvailable: true, Faces.Count: > 0 };
        if (settings.FilterNoPerson && person.Available && !person.HasPerson && !hasFace) return "NoPerson";
        return null;
    }

    public static double Score(ScreenshotQuality quality, PersonDetectionResult person) =>
        Score(quality, person, null);

    public static double Score(ScreenshotQuality quality, PersonDetectionResult person, FaceDetectionResult? face)
    {
        double visual = (Math.Clamp(quality.Brightness, 0, 0.65) / 0.65 * 25) + Math.Clamp(quality.Sharpness / 0.10, 0, 1) * 20;
        if (quality.Contrast > 0) visual += Math.Clamp(quality.Contrast / 0.22, 0, 1) * 5;
        if (quality.Saturation > 0) visual += Math.Clamp(quality.Saturation / 0.45, 0, 1) * 3;
        if (quality.CenterBrightness > 0) visual += (1d - Math.Clamp(Math.Abs(quality.CenterBrightness - 0.45) / 0.45, 0, 1)) * 4;
        if (quality.OverexposedRatio > 0.12) visual -= Math.Clamp((quality.OverexposedRatio - 0.12) / 0.35, 0, 1) * 14;

        double subjectScore = 0;
        if (person.Available && person.HasPerson)
        {
            double size = person.LargestPersonAreaRatio switch { < 0.02 => 2, <= 0.45 => 30, <= 0.7 => 22, _ => 12 };
            double center = (1 - person.LargestPersonCenterDistance) * 15;
            subjectScore = size + center + Math.Clamp(person.Confidence, 0, 1) * 10 + Math.Min(person.PersonCount - 1, 3) * 2;
        }

        double faceScore = 0;
        if (face is { ModelAvailable: true, Faces.Count: > 0 })
        {
            FaceRectangle bestFace = face.Faces.OrderByDescending(f => f.Area * f.Confidence).First();
            double area = bestFace.Area;
            double faceSize = area switch
            {
                < 0.008 => 5,
                <= 0.03 => 13,
                <= 0.26 => 18,
                <= 0.40 => 13,
                _ => 8,
            };
            double dx = Math.Abs(bestFace.CenterX - 0.5) * 2d;
            double dy = Math.Abs(bestFace.CenterY - 0.36) / 0.64;
            double framing = Math.Clamp(1d - ((dx * 0.6) + (dy * 0.4)), 0, 1) * 10;
            double clarity = Math.Clamp(bestFace.Confidence, 0, 1) * 6;
            int crispFaces = face.Faces.Count(f => f.Confidence >= 0.78);
            double groupBonus = crispFaces > 1 ? Math.Min(crispFaces - 1, 2) : 0;
            faceScore = faceSize + framing + clarity + groupBonus;
        }

        return visual + subjectScore + faceScore;
    }

    private async Task<FaceDetectionResult?> DetectFaceSafeAsync(string imagePath, CancellationToken token)
    {
        if (faceDetection is null) return null;
        try
        {
            using var faceCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            faceCts.CancelAfter(TimeSpan.FromSeconds(4));
            return await faceDetection.DetectTransientAsync(imagePath, faceCts.Token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private static IReadOnlyList<ScreenshotCandidate> SelectDiverseCandidates(IReadOnlyList<ScreenshotCandidate> pool, int desired, double span)
    {
        if (pool.Count <= desired)
            return pool.OrderByDescending(item => item.Score).ToArray();
        var remaining = pool.OrderByDescending(item => item.Score).ToList();
        var selected = new List<ScreenshotCandidate>(desired) { remaining[0] };
        remaining.RemoveAt(0);
        double minScore = pool.Min(item => item.Score);
        double scoreRange = Math.Max(1d, pool.Max(item => item.Score) - minScore);
        double minGap = span > 1d ? span * 0.08d : 0d;

        while (selected.Count < desired && remaining.Count > 0)
        {
            int bestIndex = 0;
            double bestUtility = double.NegativeInfinity;
            for (int i = 0; i < remaining.Count; i++)
            {
                ScreenshotCandidate candidate = remaining[i];
                double normScore = (candidate.Score - minScore) / scoreRange;
                double maxSim = selected.Max(s => ScreenshotQualityAnalyzer.VisualSimilarity(s.Quality, candidate.Quality));
                double temporalBonus = (minGap > 0 && selected.All(s => Math.Abs(s.Seconds - candidate.Seconds) >= minGap)) ? 0.08 : 0d;
                double utility = (0.68 * normScore) + (0.32 * (1d - maxSim)) + temporalBonus;
                if (utility > bestUtility) { bestUtility = utility; bestIndex = i; }
            }
            selected.Add(remaining[bestIndex]);
            remaining.RemoveAt(bestIndex);
        }
        return selected;
    }

    private static double BrightnessScore(ScreenshotQuality quality) => Math.Clamp(quality.Brightness, 0, 0.65) / 0.65 * 25;
    private static double BlurScore(ScreenshotQuality quality) => Math.Clamp(quality.Sharpness / 0.10, 0, 1) * 20;

    private static async Task CaptureFrameAsync(string ffmpeg, ServerSideFfmpegInput videoInput, string target, double seconds, int threads, CancellationToken token)
    {
        string seek = seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-threads", threads.ToString() };
        AppendRemoteInputArgs(args, videoInput);
        args.AddRange(new[] { "-ss", seek, "-i", videoInput.InputPathOrUrl, "-an", "-sn", "-dn", "-frames:v", "1", "-q:v", "2", target });
        await RunProcessAsync(ffmpeg, args, TimeSpan.FromSeconds(60), token);
        if (!File.Exists(target)) throw new InvalidOperationException("FFmpeg 未生成候选截图文件。");
    }

    internal async Task<bool> HasGeneratedScreenshotsAsync(long movieId, CancellationToken token)
    {
        var paths = new List<string>();
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token)) {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT FilePath
                  FROM Images
                 WHERE MovieId=$movie AND ImageType='Screenshot' AND NULLIF(TRIM(COALESCE(FilePath,'')),'') IS NOT NULL
                """;
            cmd.Parameters.AddWithValueSafe("$movie", movieId);
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                paths.Add(reader.GetString(0));
        }
        if (paths.Count == 0) return false;
        string imageRoot = (await pathResolver.GetSettingsAsync(token)).RootPath;
        return HasPhysicalScreenshot(paths, imageRoot);
    }

    private static bool HasPhysicalScreenshot(
        IEnumerable<string> paths,
        string? imageRoot,
        Dictionary<string, IReadOnlyList<string>?>? perMovieDirCache = null)
    {
        Func<string, IReadOnlyList<string>?>? dirLookup = perMovieDirCache is null
            ? null
            : dir => {
                if (perMovieDirCache.TryGetValue(dir, out IReadOnlyList<string>? cached)) return cached;
                IReadOnlyList<string>? files = null;
                try {
                    if (Directory.Exists(dir)) files = Directory.GetFiles(dir);
                } catch { files = null; }
                perMovieDirCache[dir] = files;
                return files;
            };
        foreach (string path in paths) {
            if (MediaStoragePathCompatibility.ResolveExistingPath(path, imageRoot, perMovieDirectoryFiles: dirLookup) is not null)
                return true;
        }
        return false;
    }

    private static string? LocateProbe(string ffmpeg, string? fallback)
    {
        string probeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        string beside = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", probeName);
        return File.Exists(beside) ? beside : fallback;
    }

    private readonly record struct ProbeDurationResult(TimeSpan? Duration, bool TimedOut);

    private static Task<TimeSpan?> ProbeDurationAsync(string? ffprobe, string videoPath, CancellationToken token) =>
        ProbeDurationAsync(ffprobe,
            new ServerSideFfmpegInput(videoPath, new Dictionary<string, string>(), null, IsRemoteCloud: false, MediaFileId: 0, OriginalFilePath: videoPath),
            token);

    private static async Task<TimeSpan?> ProbeDurationAsync(string? ffprobe, ServerSideFfmpegInput videoInput, CancellationToken token) =>
        (await ProbeDurationDetailedAsync(ffprobe, videoInput, token)).Duration;

    private static async Task<ProbeDurationResult> ProbeDurationDetailedAsync(string? ffprobe, ServerSideFfmpegInput videoInput, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(ffprobe)) return new(null, false);
        try {
            using Process process = new() {
                StartInfo = new ProcessStartInfo {
                    FileName = ffprobe,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            };
            var args = new List<string> { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1" };
            AppendRemoteHttpOptions(args, videoInput, forProbe: true);
            args.Add(videoInput.InputPathOrUrl);
            foreach (string argument in args)
                process.StartInfo.ArgumentList.Add(argument);
            process.Start();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            try {
                await process.WaitForExitAsync(timeoutCts.Token);
            } catch (OperationCanceledException) {
                TryKillProcessTree(process);
                if (token.IsCancellationRequested) throw;
                return new(null, TimedOut: true);
            }
            string output = await stdoutTask;
            _ = await stderrTask;
            return process.ExitCode == 0 && double.TryParse(output.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double seconds) && seconds > 0
                ? new(TimeSpan.FromSeconds(seconds), false) : new(null, false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return new(null, false); }
    }

    private static void AppendRemoteInputArgs(List<string> args, ServerSideFfmpegInput input) =>
        AppendRemoteHttpOptions(args, input, forProbe: false);

    /// <summary>
    /// Network hardening for remote (115/OpenList/WebDAV) inputs. A 15s socket
    /// timeout turns hung CDN connections into a real error instead of a 60s
    /// stall. User-Agent is passed via FFmpeg's dedicated <c>-user_agent</c>
    /// option so it survives 302 redirects; all other headers go to
    /// <c>-headers</c> without duplicating the UA.
    /// </summary>
    internal static void AppendRemoteHttpOptions(List<string> args, ServerSideFfmpegInput input, bool forProbe)
    {
        if (!input.IsRemoteCloud) return;
        args.AddRange(["-rw_timeout", "15000000"]);
        if (forProbe) {
            args.AddRange(["-analyzeduration", "2000000", "-probesize", "2000000"]);
        } else {
            args.AddRange([
                "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "2",
                "-analyzeduration", "2000000", "-probesize", "2000000",
            ]);
        }
        if (!string.IsNullOrWhiteSpace(input.HttpProxyUrl))
            args.AddRange(["-http_proxy", input.HttpProxyUrl]);

        string? userAgent = null;
        foreach (var header in input.Headers) {
            if (header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(header.Value)) {
                userAgent = header.Value.Trim();
                break;
            }
        }
        if (!string.IsNullOrWhiteSpace(userAgent))
            args.AddRange(["-user_agent", userAgent]);

        var otherHeaders = input.Headers
            .Where(header => !header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (otherHeaders.Length > 0)
            args.AddRange(["-headers",
                string.Join("\r\n", otherHeaders.Select(header => $"{header.Key}: {header.Value}")) + "\r\n"]);
    }

    private static async Task RunFfmpegAsync(string ffmpeg, ServerSideFfmpegInput videoInput, string target, string type, TimeSpan? duration, FfmpegPluginSettingsDto settings, CancellationToken token)
    {
        double totalSeconds = Math.Max(1, duration?.TotalSeconds ?? 5);
        SafeIntervalResult interval = SafeInterval(totalSeconds, duration.HasValue, settings);
        double captureAt = duration.HasValue ? interval.Start + ((interval.End - interval.Start) * 0.5) : interval.Start;
        string seek = captureAt.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        bool isGif = type.Equals("GIF", StringComparison.OrdinalIgnoreCase);
        string threads = settings.EffectiveThreadsPerProcess.ToString();
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-threads", threads };
        AppendRemoteInputArgs(args, videoInput);
        if (isGif)
            args.AddRange(new[] { "-ss", seek, "-t", "5", "-i", videoInput.InputPathOrUrl, "-an", "-sn", "-dn", "-vf", ImageWorkflowService.HighQualityGifFilter, target });
        else
            args.AddRange(new[] { "-noaccurate_seek", "-ss", seek, "-i", videoInput.InputPathOrUrl, "-an", "-sn", "-dn", "-frames:v", "1", target });
        await RunProcessAsync(ffmpeg, args, isGif ? TimeSpan.FromSeconds(180) : TimeSpan.FromSeconds(60), token);
    }

    private static async Task RunProcessAsync(string executable, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken token)
    {
        using Process process = new() {
            StartInfo = new ProcessStartInfo {
                FileName = executable,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
            EnableRaisingEvents = true,
        };
        foreach (string arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(timeout);
        // Read without the timeout token: when the kill closes the pipes we still
        // want whatever FFmpeg already wrote to stderr for the failure message.
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        try {
            await process.WaitForExitAsync(timeoutCts.Token);
        } catch (OperationCanceledException) {
            TryKillProcessTree(process);
            if (token.IsCancellationRequested) throw;
            string? lastError = await ReadLastStderrLineAsync(stderrTask);
            string detail = string.IsNullOrWhiteSpace(lastError) ? "" : $" 最近错误：{lastError}";
            throw new TimeoutException($"FFmpeg 执行超时（超过 {(int)timeout.TotalSeconds} 秒），已终止子进程。{detail}");
        }
        _ = await stdoutTask;
        string stderr = await stderrTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? "FFmpeg 生成失败。" : stderr.Trim().Split('\n').Last().Trim());
    }

    private static void TryKillProcessTree(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

    private static async Task<string?> ReadLastStderrLineAsync(Task<string> stderrTask)
    {
        try {
            // Killing the tree closes stderr; give the reader a brief moment to
            // drain the final line so the timeout explains WHY it hung.
            Task completed = await Task.WhenAny(stderrTask, Task.Delay(300));
            if (!ReferenceEquals(completed, stderrTask)) return null;
            string stderr = await stderrTask;
            string? line = stderr
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault(item => item.Length > 0);
            return string.IsNullOrWhiteSpace(line) ? null : RemoteConnectionService.RedactSignedUrls(line);
        } catch {
            return null;
        }
    }

    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    private async Task CompleteAsync(long taskId, TaskInput input, CancellationToken token, string? customSummary = null)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        string summary = string.IsNullOrWhiteSpace(customSummary)
            ? $"{ImageWorkflowService.Label(input.Type)} 已生成，详情页图片缓存已刷新。"
            : customSummary;
        await ExecuteAsync(connection,
            "UPDATE Tasks SET Status='Completed',Stage='Completed',Progress=100,CompletedItems=1,ResultSummary=$summary,ErrorMessage=NULL,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
            token, ("$summary", summary), ("$at", Now()), ("$id", taskId));
        await logs.WriteAsync(taskId, "Info", summary, token);
    }

    internal async Task<long?> ClaimAsync(CancellationToken token)
    {
        const string isAutomaticExpr =
            "CASE WHEN PayloadJson IS NOT NULL AND json_valid(PayloadJson) THEN COALESCE(json_extract(PayloadJson, '$.Automatic'), 0) ELSE 0 END";
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        string placeholders = string.Join(",", Types.Select((_, index) => $"$t{index}"));
        var parameters = Types.Select((value, index) => ($"$t{index}", (object?)value)).ToList();
        // While a cloud screenshot is claimed/running (or cooling down) keep local batches
        // moving at full speed: cloud Screenshot rows are excluded from claiming.
        bool hasStorageType = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "StorageType", token);
        bool cloudBusy = Volatile.Read(ref activeCloudScreenshots) > 0
            || Environment.TickCount64 < Volatile.Read(ref nextCloudAllowedTick);
        if (!cloudBusy && hasStorageType) {
            cloudBusy = await ScalarLongAsync(connection, """
                SELECT EXISTS(
                    SELECT 1 FROM Tasks t
                     WHERE t.TaskType='Screenshot' AND t.Status IN ('Preparing','Running')
                       AND EXISTS (SELECT 1 FROM MediaFiles mf JOIN Libraries ml ON ml.Id=mf.LibraryId
                                    WHERE mf.MovieId=t.CurrentMovieId AND mf.MediaType='Video'
                                      AND COALESCE(mf.ExistsState,'')<>'Missing'
                                      AND COALESCE(ml.StorageType,'local') IN ('remote_cloud','cloud_mount'))
                )
                """, token) != 0;
        }
        string cloudExclusion = cloudBusy && hasStorageType
            ? " AND NOT (TaskType='Screenshot' AND EXISTS (SELECT 1 FROM MediaFiles mf JOIN Libraries ml ON ml.Id=mf.LibraryId WHERE mf.MovieId=Tasks.CurrentMovieId AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing' AND COALESCE(ml.StorageType,'local') IN ('remote_cloud','cloud_mount')))"
            : string.Empty;

        // Manual image/screenshot tasks run in FIFO order and never wait behind
        // bulk Scan / SidecarImport / Sync queues.
        long id = await ScalarLongAsync(connection,
            $"SELECT COALESCE(MIN(Id),0) FROM Tasks WHERE TaskType IN ({placeholders}) AND Status='Pending' AND {isAutomaticExpr} = 0{cloudExclusion}",
            token, parameters.ToArray());
        if (id == 0) {
            long higherPriorityActive = await ScalarLongAsync(connection, """
                SELECT EXISTS(
                    SELECT 1 FROM Tasks
                     WHERE (TaskType='Scan' AND Status IN ('Pending','Preparing','Running','Cancelling'))
                        OR (TaskType='SidecarImport' AND Status IN ('Pending','Preparing','Running','Retrying'))
                        OR (TaskType='Sync' AND Status IN ('Pending','Retrying','Preparing','FetchingMetadata','DownloadingImages','WritingMetadata','WritingNfo','Running'))
                )
                """, token);
            if (higherPriorityActive == 1) return null;
            id = await ScalarLongAsync(connection,
                $"SELECT COALESCE(MAX(Id),0) FROM Tasks WHERE TaskType IN ({placeholders}) AND Status='Pending' AND {isAutomaticExpr} = 1{cloudExclusion}",
                token, parameters.ToArray());
        }
        if (id == 0) return null;
        await ExecuteAsync(connection, "UPDATE Tasks SET Status='Preparing',Stage='Preparing',UpdatedAt=$at WHERE Id=$id AND Status='Pending'",
            token, ("$at", Now()), ("$id", id));
        return id;
    }

    private async Task HandleCloudScreenshotFailureAsync(long taskId, Exception error)
    {
        bool immediateRateLimit = IsImmediateCloudRateLimitError(error);
        int streak = Interlocked.Increment(ref consecutiveCloudFailures);
        if (!immediateRateLimit && streak < CloudCircuitBreakerFailureThreshold) {
            await logs.WriteAsync(taskId, "Warning",
                $"网盘单部截图失败或读取超时（连续失败 {streak}/{CloudCircuitBreakerFailureThreshold} 次，暂不暂停后续排队影片）：{RuntimeLogService.RedactText(error.Message, hideMediaFileNames: false)}",
                CancellationToken.None);
            return;
        }

        string reason = $"检测到网盘限流或连续读取失败（已触发熔断）：{RuntimeLogService.RedactText(error.Message, hideMediaFileNames: false)}";
        int paused = await PausePendingCloudScreenshotsAsync(reason);
        string message = paused > 0
            ? $"检测到网盘限流或连续 {streak} 次读取失败（已触发熔断），已自动暂停其余 {paused} 项网盘截图任务以保护账号；请稍后在任务中心手动恢复。"
            : "检测到网盘限流或连续读取超时，已终止当前网盘截图任务以保护账号（当前无其余排队中的网盘截图任务）。";
        await logs.WriteAsync(taskId, "Warning", message, CancellationToken.None);
    }

    private async Task<int> PausePendingCloudScreenshotsAsync(string reason)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, CancellationToken.None);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Tasks
               SET Status='Paused', Stage='Paused', ErrorMessage=$reason, ResultSummary=$reason, UpdatedAt=$at
             WHERE TaskType='Screenshot' AND Status='Pending'
               AND EXISTS (SELECT 1 FROM MediaFiles mf JOIN Libraries ml ON ml.Id=mf.LibraryId
                            WHERE mf.MovieId=Tasks.CurrentMovieId AND mf.MediaType='Video'
                              AND COALESCE(ml.StorageType,'local') IN ('remote_cloud','cloud_mount'))
            """;
        command.Parameters.AddWithValueSafe("$reason", reason);
        command.Parameters.AddWithValueSafe("$at", Now());
        return await command.ExecuteNonQueryAsync();
    }

    internal static bool IsImmediateCloudRateLimitError(Exception error)
    {
        if (error is RemoteRateLimitException) return true;
        string message = error.Message ?? string.Empty;
        foreach (string marker in ImmediateCloudRateLimitMarkers)
            if (message.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool IsCloudRateLimitOrIoError(Exception error)
    {
        if (error is RemoteRateLimitException or TimeoutException) return true;
        string message = error.Message ?? string.Empty;
        foreach (string marker in CloudRateLimitMarkers)
            if (message.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private async Task RecoverInterruptedAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        string placeholders = string.Join(",", Types.Select((_, index) => $"$t{index}"));
        var parameters = Types.Select((value, index) => ($"$t{index}", (object?)value)).ToList();
        parameters.Add(("$at", Now()));
        await ExecuteAsync(connection, $"UPDATE Tasks SET Status='Pending',Stage='Pending',ErrorMessage='上次运行异常中断，已恢复到队列。',UpdatedAt=$at WHERE TaskType IN ({placeholders}) AND Status IN ('Preparing','Running')",
            token, parameters.ToArray());
    }

    private async Task EnsureRunnableAsync(long id, CancellationToken token)
    {
        while (true) {
            token.ThrowIfCancellationRequested();
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
            string? status = await ScalarTextAsync(connection, "SELECT Status FROM Tasks WHERE Id=$id", token, ("$id", id));
            if (status == "Cancelled") throw new OperationCanceledException(token);
            if (status != "Paused") return;
            await Task.Delay(250, token);
        }
    }

    private async Task<TaskMutationResult> UpdateCommandAsync(long id, string status, string stage, string message, bool cancel)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        string? type = await ScalarTextAsync(connection, "SELECT TaskType FROM Tasks WHERE Id=$id", CancellationToken.None, ("$id", id));
        if (type is null || !Types.Contains(type)) throw new KeyNotFoundException("图片生成任务不存在。");
        await ExecuteAsync(connection,
            "UPDATE Tasks SET Status=$status,Stage=$stage,CancellationRequested=$cancel,CompletedAt=CASE WHEN $status='Cancelled' THEN $at ELSE CompletedAt END,UpdatedAt=$at WHERE Id=$id",
            CancellationToken.None, ("$status", status), ("$stage", stage), ("$cancel", cancel ? 1 : 0), ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, status == "Cancelled" ? "Warning" : "Info", message);
        return new(id, status, message);
    }

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token = default)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(connection, mode, token);
        return connection;
    }

    private static async Task<bool> IsRemoteCloudOnlyMovieAsync(SqliteConnection connection, long movieId,
        CancellationToken cancellationToken, SqliteTransaction? transaction = null)
    {
        if (!await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "StorageType", cancellationToken, transaction))
            return false;
        long total = await ScalarLongAsync(connection, transaction,
            "SELECT COUNT(*) FROM MediaFiles f WHERE f.MovieId=$movie AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'",
            cancellationToken, ("$movie", movieId));
        if (total == 0) return false;
        long local = await ScalarLongAsync(connection, transaction,
            "SELECT COUNT(*) FROM MediaFiles f LEFT JOIN Libraries l ON l.Id=f.LibraryId " +
            "WHERE f.MovieId=$movie AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing' " +
            "AND COALESCE(l.StorageType,'local') NOT IN ('remote_cloud','cloud_mount')",
            cancellationToken, ("$movie", movieId));
        return local == 0;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters) =>
        await ScalarLongAsync(connection, null, sql, token, parameters);

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        CancellationToken token, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0L);
    }

    private static async Task<string?> ScalarTextAsync(SqliteConnection connection, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return (await command.ExecuteScalarAsync(token))?.ToString();
    }

    private async Task<bool> IsCloudMovieAsync(long movieId, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        await using (var columns = connection.CreateCommand()) {
            columns.CommandText = "PRAGMA table_info(Libraries)";
            await using var reader = await columns.ExecuteReaderAsync(token);
            bool hasStorageType = false;
            while (await reader.ReadAsync(token))
                if (string.Equals(reader.GetString(1), "StorageType", StringComparison.OrdinalIgnoreCase)) hasStorageType = true;
            if (!hasStorageType) return false;
        }
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM MediaFiles f JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE f.MovieId=$id AND f.MediaType='Video'
                   AND COALESCE(l.StorageType,'local') IN ('cloud_mount','remote_cloud'))
            """;
        command.Parameters.AddWithValueSafe("$id", movieId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0) != 0;
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private sealed record TaskInput(long MovieId, string Type, bool Force = false, bool Automatic = false, string CloudMode = "normal");
    private sealed record ScreenshotCandidateResult(ScreenshotCandidate? Candidate, string? Error);
    private sealed record ScreenshotCandidate(int Index, string Path, double Seconds, ScreenshotQuality Quality,
        PersonDetectionResult Person, double Score, bool Filtered, string? FilterReason, bool IsRetry, int DuplicateDistance,
        FaceDetectionResult? Face = null);
    private sealed record SafeIntervalResult(double Start, double End, string Reason);
}
