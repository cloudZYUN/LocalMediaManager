using System.Text.Json;
using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace LocalMediaManager.Bridge;

public sealed record CoverCropDto(string Mode, double FocusX, double FocusY, bool Manual);
public sealed record CoverCropUpdateCommand(string Mode);

public sealed class CoverCropService(string databasePath, IFaceDetectionService faces, int maxParallelism = 1, TimeSpan? faceDetectionTimeout = null)
{
    internal const string AlgorithmVersion = "v2";

    internal static bool IsCurrentAutoFaceVersion(string? version) =>
        !string.IsNullOrEmpty(version) && version.EndsWith($":{AlgorithmVersion}", StringComparison.Ordinal);
    private readonly ConcurrentDictionary<long, Lazy<Task<CoverCropDto>>> flights = new();
    private readonly int boundedParallelism = Math.Clamp(maxParallelism, 1, 8);
    private readonly TimeSpan boundedFaceDetectionTimeout = faceDetectionTimeout ?? TimeSpan.FromSeconds(3);

    public async Task<CoverCropDto> ResolveAsync(long movieId, CancellationToken token = default)
    {
        // Do not bind the shared flight to the first caller's CancellationToken;
        // otherwise one cancelled tab poisons concurrent waiters on the same movie.
        Lazy<Task<CoverCropDto>> candidate = new(() => ResolveCoreAsync(movieId, CancellationToken.None), LazyThreadSafetyMode.ExecutionAndPublication);
        Lazy<Task<CoverCropDto>> flight = flights.GetOrAdd(movieId, candidate);
        bool joined = !ReferenceEquals(candidate, flight);
        if (joined) PerformanceDiagnosticsRuntime.Service?.Record("Image", "CoverCrop", "COVERCROP_DEDUP_HIT", 0, "Joined", null,
            new Dictionary<string, object?> { ["movieId"] = movieId });
        _ = flight.Value.ContinueWith(_ => flights.TryRemove(new KeyValuePair<long, Lazy<Task<CoverCropDto>>>(movieId, flight)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return await flight.Value.WaitAsync(token);
    }

    private async Task<CoverCropDto> ResolveCoreAsync(long movieId, CancellationToken token)
    {
        using IDisposable total = PerformanceDiagnosticsRuntime.BeginSpan("Image", "CoverCrop", "COVERCROP_TOTAL", null,
            new Dictionary<string, object?> { ["movieId"] = movieId });
        PerformanceDiagnosticsRuntime.Service?.Record("Image", "CoverCrop", "COVERCROP_RESOLVE", 0, "Started",
            null, new Dictionary<string, object?> { ["movieId"] = movieId });
        (string? mode, double? focusX, double? focusY, string? version) state;
        (string? Path, string? ImageType) coverInfo;
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token)) {
            using (PerformanceDiagnosticsRuntime.BeginSpan("Image", "CoverCrop", "COVERCROP_DB_LOOKUP", null, new Dictionary<string, object?> { ["movieId"] = movieId }))
                state = await ReadAsync(connection, movieId, token);
            string globalMode = await GlobalModeAsync(connection, token);
            string effectiveMode = ResolveEffectiveMode(state.mode, globalMode);
            if (effectiveMode is "Left" or "Center" or "Right") return Manual(effectiveMode, isPerMovieOverride: state.mode is "Left" or "Center" or "Right");
            using (PerformanceDiagnosticsRuntime.BeginSpan("Image", "CoverCrop", "COVERCROP_SOURCE_RESOLVE", null, new Dictionary<string, object?> { ["movieId"] = movieId }))
                coverInfo = await CoverPathAsync(connection, movieId, token);
        }
        FileInfo file;
        string? resolvedPath;
        using (PerformanceDiagnosticsRuntime.BeginSpan("Image", "CoverCrop", "COVERCROP_FILE_CHECK", null, new Dictionary<string, object?> { ["movieId"] = movieId })) {
            resolvedPath = MediaStoragePathCompatibility.ResolveExistingPath(coverInfo.Path);
            if (string.IsNullOrWhiteSpace(resolvedPath)) return Fallback(movieId, "MissingSource");
            file = new(resolvedPath);
        }
        string nextVersion = $"{file.Length}:{file.LastWriteTimeUtc.Ticks}:{AiModelRegistry.YuNetFaceDetector.Version}:{AlgorithmVersion}";
        using (PerformanceDiagnosticsRuntime.BeginSpan("Image", "CoverCrop", "COVERCROP_CACHE_LOOKUP", null, new Dictionary<string, object?> { ["movieId"] = movieId }))
            if (state.version == nextVersion && state.focusX is >= 0 and <= 1) return new("AutoFace", state.focusX.Value, state.focusY ?? .5, false);
        FaceDetectionResult detection;
        try {
            using IDisposable yunet = PerformanceDiagnosticsRuntime.BeginSpan("Image", "CoverCrop", "COVERCROP_YUNET", null, new Dictionary<string, object?> { ["movieId"] = movieId });
            using var detectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            detectionCancellation.CancelAfter(boundedFaceDetectionTimeout);
            detection = await faces.DetectAsync(resolvedPath, detectionCancellation.Token).WaitAsync(boundedFaceDetectionTimeout, token);
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (OperationCanceledException) {
            return Fallback(movieId, "Timeout");
        } catch (TimeoutException) {
            return Fallback(movieId, "Timeout");
        } catch (Exception error) {
            return Fallback(movieId, "ExpectedDetectionFailure", error);
        }
        if (!detection.ModelAvailable) return Fallback(movieId, "ModelUnavailable");
        int imageWidth = 0;
        int imageHeight = 0;
        using (SKCodec? codec = SKCodec.Create(resolvedPath)) {
            if (codec is not null) {
                imageWidth = codec.Info.Width;
                imageHeight = codec.Info.Height;
            }
        }
        double x = ComputeObjectPositionX(detection.Faces, imageWidth, imageHeight, coverInfo.ImageType);
        using (PerformanceDiagnosticsRuntime.BeginSpan("Image", "CoverCrop", "COVERCROP_DB_SAVE", null, new Dictionary<string, object?> { ["movieId"] = movieId })) {
            await using SqliteConnection writeConnection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
            await StoreAsync(writeConnection, movieId, "AutoFace", x, .5, nextVersion, token);
        }
        return new("AutoFace", x, .5, false);
    }

    public async Task<CoverCropDto> SetAsync(long movieId, CoverCropUpdateCommand command, CancellationToken token = default)
    {
        flights.TryRemove(movieId, out _);
        string mode = NormalizeMode(command.Mode, "AutoFace");
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token)) {
            if (await ScalarAsync(connection, "SELECT COUNT(*) FROM Movies WHERE Id=$id", token, ("$id", movieId)) == 0) throw new KeyNotFoundException("影片不存在。");
            if (mode == "AutoFace") {
                await ExecuteAsync(connection, "DELETE FROM MovieCoverCropSettings WHERE MovieId=$id", token, ("$id", movieId));
            } else {
                CoverCropDto value = Manual(mode);
                await StoreAsync(connection, movieId, mode, value.FocusX, value.FocusY, null, token);
                return value;
            }
        }
        return await ResolveAsync(movieId, token);
    }

    public async Task<IReadOnlyDictionary<long, CoverCropDto>> ResolveManyAsync(IEnumerable<long> movieIds, CancellationToken token = default)
    {
        long[] ids = movieIds.Where(id => id > 0).Distinct().Take(200).ToArray();
        if (ids.Length == 0) return new Dictionary<long, CoverCropDto>();

        var result = new ConcurrentDictionary<long, CoverCropDto>();
        string globalMode;
        var savedByMovie = new Dictionary<long, (string Mode, double? X, double? Y, string? Version)>();
        var coverPathByMovie = new Dictionary<long, string>();

        // Batch-read settings and cover paths in a single SQLite open instead of N*3 queries.
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token)) {
            globalMode = await GlobalModeAsync(connection, token);
            string idsJson = JsonSerializer.Serialize(ids);
            await using (SqliteCommand cmd = connection.CreateCommand()) {
                cmd.CommandText = "SELECT MovieId,CoverCropMode,CoverFocusX,CoverFocusY,CoverVersion FROM MovieCoverCropSettings WHERE MovieId IN (SELECT value FROM json_each($ids))";
                cmd.Parameters.AddWithValueSafe("$ids", idsJson);
                await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) {
                    savedByMovie[reader.GetInt64(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDouble(2),
                        reader.IsDBNull(3) ? null : reader.GetDouble(3), reader.IsDBNull(4) ? null : reader.GetString(4));
                }
            }
            await using (SqliteCommand cmd = connection.CreateCommand()) {
                cmd.CommandText = """
                    SELECT MovieId, FilePath
                      FROM Images
                     WHERE MovieId IN (SELECT value FROM json_each($ids))
                       AND FilePath IS NOT NULL
                       AND (IsDerived=0 OR (ImageType='GeneratedCard' AND SourceProvider IN ('ManualDisplay','ManualCrop','LocalReplace')) OR ImageType='Screenshot')
                     ORDER BY MovieId,
                              CASE WHEN ImageType='GeneratedCard' AND SourceProvider='ManualDisplay' THEN 0
                                   WHEN ImageType='GeneratedCard' THEN 1
                                   WHEN ImageType='Poster' THEN 2
                                   WHEN ImageType='Thumbnail' THEN 3
                                   WHEN ImageType='Fanart' THEN 4
                                   WHEN ImageType='Screenshot' THEN 5
                                   ELSE 9 END,
                              IsPrimary DESC, Id DESC
                    """;
                cmd.Parameters.AddWithValueSafe("$ids", idsJson);
                await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) {
                    long movieId = reader.GetInt64(0);
                    if (!coverPathByMovie.ContainsKey(movieId)) coverPathByMovie[movieId] = reader.GetString(1);
                }
            }
        }

        var uncachedIds = new List<long>();
        foreach (long movieId in ids) {
            (string? Mode, double? X, double? Y, string? Version) state = savedByMovie.TryGetValue(movieId, out var existing) ? existing : (null, null, null, null);
            bool perMovieManual = state.Mode is "Left" or "Center" or "Right";
            string effectiveMode = ResolveEffectiveMode(state.Mode, globalMode);
            if (effectiveMode is "Left" or "Center" or "Right") {
                result[movieId] = Manual(effectiveMode, perMovieManual);
                continue;
            }
            string? resolvedPath = coverPathByMovie.TryGetValue(movieId, out string? rawPath)
                ? MediaStoragePathCompatibility.ResolveExistingPath(rawPath)
                : null;
            if (string.IsNullOrWhiteSpace(resolvedPath)) {
                result[movieId] = Fallback(movieId, "MissingSource");
                continue;
            }
            FileInfo file = new(resolvedPath);
            string nextVersion = $"{file.Length}:{file.LastWriteTimeUtc.Ticks}:{AiModelRegistry.YuNetFaceDetector.Version}:{AlgorithmVersion}";
            if (state.Version == nextVersion && state.X is >= 0 and <= 1) {
                result[movieId] = new("AutoFace", state.X.Value, state.Y ?? .5, false);
                continue;
            }
            uncachedIds.Add(movieId);
        }

        if (uncachedIds.Count > 0) {
            using SemaphoreSlim gate = new(boundedParallelism, boundedParallelism);
            Task[] work = uncachedIds.Select(async movieId => {
                await gate.WaitAsync(token);
                try { result[movieId] = await ResolveAsync(movieId, token); }
                finally { gate.Release(); }
            }).ToArray();
            await Task.WhenAll(work);
        }
        return new Dictionary<long, CoverCropDto>(result);
    }

    /// <summary>Maps detected face coordinates to CSS object-position X [0, 1] for object-fit: cover cards.</summary>
    internal static double ComputeObjectPositionX(
        IReadOnlyList<FaceRectangle> faces,
        int imageWidth,
        int imageHeight,
        string? imageType = null,
        double targetCardAspect = 2.0 / 3.0)
    {
        if (imageWidth <= 0 || imageHeight <= 0) {
            FaceRectangle? fallbackFace = faces.OrderByDescending(f => f.Area).FirstOrDefault();
            return fallbackFace is null ? .5 : Math.Round(Math.Clamp(fallbackFace.CenterX, 0.0, 1.0), 4);
        }

        double aspect = (double)imageWidth / imageHeight;
        if (aspect <= targetCardAspect + 0.02)
            return .5;

        double visibleFrac = targetCardAspect / aspect;
        double overflow = 1.0 - visibleFrac;
        if (overflow <= 1e-6)
            return .5;

        bool isDoubleSidedJacket = aspect >= 1.42 && aspect <= 1.58
            && !string.Equals(imageType, "Screenshot", StringComparison.OrdinalIgnoreCase);
        if (isDoubleSidedJacket) {
            FaceRectangle? rightFace = faces
                .Where(f => f.CenterX >= 0.52)
                .OrderByDescending(f => f.Area)
                .FirstOrDefault();
            if (rightFace is null)
                return 1.0;

            double rawX = (rightFace.CenterX - visibleFrac / 2.0) / overflow;
            double minFrontX = Math.Clamp(0.50 / overflow, 0.0, 1.0);
            return Math.Round(Math.Clamp(rawX, minFrontX, 1.0), 4);
        }

        FaceRectangle? face = faces.OrderByDescending(f => f.Area).FirstOrDefault();
        if (face is null)
            return .5;

        double mapped = (face.CenterX - visibleFrac / 2.0) / overflow;
        return Math.Round(Math.Clamp(mapped, 0.0, 1.0), 4);
    }

    private static CoverCropDto Manual(string mode, bool isPerMovieOverride = true) => new(mode, mode == "Left" ? 0 : mode == "Right" ? 1 : .5, .5, isPerMovieOverride);
    private static CoverCropDto Fallback(long movieId, string reason, Exception? error = null)
    {
        PerformanceDiagnosticsRuntime.Service?.Record("Image", "CoverCrop", "COVERCROP_FALLBACK", 0, "Fallback", null,
            new Dictionary<string, object?> { ["movieId"] = movieId, ["reason"] = reason, ["exceptionType"] = error?.GetType().FullName });
        return new("AutoFace", .5, .5, false);
    }
    private static string NormalizeMode(string? value, string fallback) => value is "AutoFace" or "Left" or "Center" or "Right" ? value : fallback;
    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = mode == SqliteOpenMode.ReadOnly ? 2 : 1
        }.ToString());
        try {
            await connection.OpenAsync(token);
            await SqlitePriority.ConfigureConnectionAsync(connection, mode, token);
            return connection;
        } catch {
            await connection.DisposeAsync();
            throw;
        }
    }
    private static async Task<(string? Mode, double? X, double? Y, string? Version)> ReadAsync(SqliteConnection c, long id, CancellationToken token)
    {
        await using SqliteCommand command = c.CreateCommand(); command.CommandText = "SELECT CoverCropMode,CoverFocusX,CoverFocusY,CoverVersion FROM MovieCoverCropSettings WHERE MovieId=$id"; command.Parameters.AddWithValueSafe("$id", id);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetDouble(1), reader.IsDBNull(2) ? null : reader.GetDouble(2), reader.IsDBNull(3) ? null : reader.GetString(3)) : (null, null, null, null);
    }
    internal static string ResolveEffectiveMode(string? perMovieMode, string globalMode) =>
        perMovieMode is "Left" or "Center" or "Right"
            ? perMovieMode
            : globalMode is "Left" or "Center" or "Right" ? globalMode : "AutoFace";

    private static Task<string> GlobalModeAsync(SqliteConnection c, CancellationToken token)
    {
        // Global crop is fixed to smart mode. Per-movie overrides are honored
        // by ResolveEffectiveMode and must not be overwritten by legacy settings.
        _ = c;
        _ = token;
        return Task.FromResult("AutoFace");
    }
    private static async Task<(string? Path, string? ImageType)> CoverPathAsync(SqliteConnection c, long id, CancellationToken token)
    {
        await using SqliteCommand command = c.CreateCommand();
        command.CommandText = """
            SELECT FilePath, ImageType FROM Images
             WHERE MovieId=$id AND FilePath IS NOT NULL
               AND (IsDerived=0 OR (ImageType='GeneratedCard' AND SourceProvider IN ('ManualDisplay','ManualCrop','LocalReplace')) OR ImageType='Screenshot')
             ORDER BY
               CASE WHEN ImageType='GeneratedCard' AND SourceProvider='ManualDisplay' THEN 0
                    WHEN ImageType='GeneratedCard' THEN 1
                    WHEN ImageType='Poster' THEN 2
                    WHEN ImageType='Thumbnail' THEN 3
                    WHEN ImageType='Fanart' THEN 4
                    WHEN ImageType='Screenshot' THEN 5
                    ELSE 9 END,
               IsPrimary DESC, Id DESC
             LIMIT 1
            """;
        command.Parameters.AddWithValueSafe("$id", id);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return (null, null);
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }
    private static async Task StoreAsync(SqliteConnection c, long id, string mode, double? x, double? y, string? version, CancellationToken token) => await ExecuteAsync(c, "INSERT INTO MovieCoverCropSettings(MovieId,CoverCropMode,CoverFocusX,CoverFocusY,CoverVersion,UpdatedAt) VALUES($id,$mode,$x,$y,$version,$at) ON CONFLICT(MovieId) DO UPDATE SET CoverCropMode=excluded.CoverCropMode,CoverFocusX=excluded.CoverFocusX,CoverFocusY=excluded.CoverFocusY,CoverVersion=excluded.CoverVersion,UpdatedAt=excluded.UpdatedAt", token, ("$id", id), ("$mode", mode), ("$x", (object?)x ?? DBNull.Value), ("$y", (object?)y ?? DBNull.Value), ("$version", (object?)version ?? DBNull.Value), ("$at", DateTimeOffset.UtcNow.ToString("O")));
    private static async Task<long> ScalarAsync(SqliteConnection c, string sql, CancellationToken token, params (string, object)[] values) { await using SqliteCommand command = c.CreateCommand(); command.CommandText = sql; foreach ((string key, object value) in values) command.Parameters.AddWithValueSafe(key, value); return Convert.ToInt64(await command.ExecuteScalarAsync(token)); }
    private static async Task ExecuteAsync(SqliteConnection c, string sql, CancellationToken token, params (string, object)[] values) { await using SqliteCommand command = c.CreateCommand(); command.CommandText = sql; foreach ((string key, object value) in values) command.Parameters.AddWithValueSafe(key, value); await command.ExecuteNonQueryAsync(token); }
}
