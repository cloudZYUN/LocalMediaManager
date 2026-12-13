using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LocalMediaManager.Bridge;

public sealed record ResolvedCover(string Path, string? ContentType, string Source, long? ImageId)
{
    internal bool CacheLookupIncluded { get; init; }
    internal (long Id, string Path)? CachedThumbnail { get; init; }
    internal string? SourceFingerprint { get; init; }
}

// Keeps the display-only fallback separate from every formal poster workflow.
public sealed class CoverResolver(string databasePath)
{
    private const int ReadOnlyOpenTimeoutSeconds = 2;
    private const string ConnectionMode = "ReadOnly";
    private const string CacheMode = "Private";
    private const bool Pooling = true;
    private static readonly ConcurrentDictionary<string, bool> GeneratedCoverTableExistsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> ImagesValidationColumnsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly string fullDatabasePath = Path.GetFullPath(databasePath);
    private readonly string databasePathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(databasePath)))).ToLowerInvariant();

    private Dictionary<string, object?> OpenMetadata() => new() {
        ["connectionMode"] = ConnectionMode, ["pooling"] = Pooling, ["cacheMode"] = CacheMode,
        ["databasePathHash"] = databasePathHash, ["threadId"] = Environment.CurrentManagedThreadId,
        ["source"] = "cover-resolver"
    };

    private void RecordOpenStage(string stage, long started, string result = "Success")
    {
        if (PerformanceDiagnosticsRuntime.Service?.Enabled != true) return;
        PerformanceDiagnosticsRuntime.Service.Record("Image", "Database", stage,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds, result, null, OpenMetadata());
    }

    public Task<ResolvedCover?> ResolveAsync(long movieId, CancellationToken token = default,
        ImageValidationMemo? validationMemo = null, bool includeThumbnailCache = false) =>
        SqliteBusyRetry.ExecuteAsync(async retryToken => {
            using var scope = SqliteLockDiagnostics.Begin("CoverResolver", nameof(ResolveAsync), movieId: movieId, connectionRole: "read");
            try { var result = await ResolveCoreAsync(movieId, retryToken, validationMemo, includeThumbnailCache); scope?.Complete("success"); return result; }
            catch (Exception error) { SqliteLockDiagnostics.ObserveException(error, "cover query"); scope?.Complete(error is OperationCanceledException ? "cancelled" : "failed"); throw; }
        }, token);

    private async Task<ResolvedCover?> ResolveCoreAsync(long movieId, CancellationToken token,
        ImageValidationMemo? validationMemo, bool includeThumbnailCache)
    {
        bool diagEnabled = PerformanceDiagnosticsRuntime.Service?.Enabled == true;
        var candidates = new List<(long Id, string Path, string? ContentType, string Source, string? ValidationStatus, long FileSize, string? FileHash, string? UpdatedAt)>();
        var cachedThumbnails = new Dictionary<string, (long Id, string Path)>(StringComparer.Ordinal);
        (string Video, long Size, string Modified, string Cover)? generatedCandidate = null;
        // Read all database state before touching the filesystem. Keeping a reader
        // open while validating a remote/NAS image can hold a SQLite read snapshot
        // across slow file IO and delay unrelated writers.
        await using (SqliteConnection connection = await OpenAsync(token)) {
            bool hasValidationColumns = await HasValidationColumnsAsync(connection, token);
            await using (SqliteCommand images = connection.CreateCommand()) {
                string validationCols = hasValidationColumns
                    ? ",ValidationStatus,COALESCE(FileSize,0),FileHash,UpdatedAt"
                    : ",NULL,0,NULL,NULL";
                images.CommandText = $"""
                    SELECT Id,FilePath,ContentType,COALESCE(Ownership,''),COALESCE(SourceProvider,''),ImageType,COALESCE(IsLocked,0){validationCols}
                      FROM Images
                     WHERE MovieId=$movie AND FilePath IS NOT NULL
                       AND ((ImageType='GeneratedCard' AND SourceProvider IN ('ManualCrop','ManualDisplay','LocalReplace'))
                            OR ImageType='Poster')
                     ORDER BY
                       CASE WHEN ImageType='GeneratedCard' THEN 0 ELSE 1 END,
                       CASE WHEN ImageType='GeneratedCard' THEN CASE SourceProvider WHEN 'ManualDisplay' THEN 0 ELSE 1 END
                            WHEN IsLocked=1 OR Ownership='User' THEN 0
                            WHEN upper(COALESCE(SourceProvider,''))='NFO' THEN 2 ELSE 1 END,
                       CASE WHEN ImageType='Poster' AND COALESCE(SourceProvider,'')='LegacyFile' THEN 1 ELSE 0 END,
                       CASE WHEN ImageType='Poster' THEN IsLocked ELSE 0 END DESC,
                       IsPrimary DESC, Id DESC
                    """;
                images.Parameters.AddWithValueSafe("$movie", movieId);
                if (diagEnabled)
                    PerformanceDiagnosticsRuntime.Service!.Record("Image", "Database", "SQLITE_FIRST_COMMAND_START", 0,
                        "Started", null, OpenMetadata());
                using IDisposable sqlStage = diagEnabled
                    ? PerformanceDiagnosticsRuntime.BeginSpan("Image", "Database", "IMAGE_SQL_QUERY", null, new Dictionary<string, object?> { ["query"] = "posters" })
                    : EmptyDisposable.Instance;
                await using SqliteDataReader reader = await images.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) {
                    string imageType = reader.GetString(5);
                    string sourceLabel;
                    if (string.Equals(imageType, "GeneratedCard", StringComparison.OrdinalIgnoreCase)) {
                        sourceLabel = "Manual";
                    } else {
                        string ownership = reader.GetString(3);
                        string provider = reader.GetString(4);
                        bool isLocked = reader.GetInt64(6) == 1;
                        sourceLabel = isLocked || string.Equals(ownership, "User", StringComparison.OrdinalIgnoreCase)
                            ? "Manual"
                            : string.Equals(provider, "NFO", StringComparison.OrdinalIgnoreCase) ? "NFO" : "Provider";
                    }
                    candidates.Add((
                        reader.GetInt64(0),
                        reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        sourceLabel,
                        reader.IsDBNull(7) ? null : reader.GetString(7),
                        reader.IsDBNull(8) ? 0L : reader.GetInt64(8),
                        reader.IsDBNull(9) ? null : reader.GetString(9),
                        reader.IsDBNull(10) ? null : reader.GetString(10)));
                }
            }
            bool hasGeneratedCoverInfo;
            if (GeneratedCoverTableExistsCache.TryGetValue(fullDatabasePath, out bool cachedHasTable) && cachedHasTable) {
                hasGeneratedCoverInfo = true;
            } else {
                await using SqliteCommand table = connection.CreateCommand();
                table.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='GeneratedCoverInfo'";
                using (diagEnabled
                    ? PerformanceDiagnosticsRuntime.BeginSpan("Image", "Database", "IMAGE_SQL_QUERY", null,
                        new Dictionary<string, object?> { ["query"] = "generatedTableExists" })
                    : EmptyDisposable.Instance)
                    hasGeneratedCoverInfo = Convert.ToInt64(await table.ExecuteScalarAsync(token) ?? 0L) > 0;
                if (hasGeneratedCoverInfo) GeneratedCoverTableExistsCache[fullDatabasePath] = true;
            }
            if (hasGeneratedCoverInfo) {
                await using SqliteCommand generated = connection.CreateCommand();
                generated.CommandText = "SELECT SourceVideoPath,SourceVideoSize,SourceVideoModifiedTime,GeneratedCoverPath FROM GeneratedCoverInfo WHERE MovieId=$movie";
                generated.Parameters.AddWithValueSafe("$movie", movieId);
                using IDisposable sqlStage = diagEnabled
                    ? PerformanceDiagnosticsRuntime.BeginSpan("Image", "Database", "IMAGE_SQL_QUERY", null, new Dictionary<string, object?> { ["query"] = "generated" })
                    : EmptyDisposable.Instance;
                await using SqliteDataReader generatedReader = await generated.ExecuteReaderAsync(token);
                if (await generatedReader.ReadAsync(token))
                    generatedCandidate = (generatedReader.GetString(0), generatedReader.GetInt64(1), generatedReader.GetString(2), generatedReader.GetString(3));
            }
            // The selected poster is validated after closing this connection. Read
            // its cache record now so a writer cannot block a second read after NAS file IO.
            if (includeThumbnailCache && candidates.Count > 0) {
                await using SqliteCommand cached = connection.CreateCommand();
                cached.CommandText = "SELECT Id,SourceImagePath,CachePath FROM ImageCacheEntries WHERE MovieId=$movie AND CacheKind='CardThumbnailV6' ORDER BY Id DESC";
                cached.Parameters.AddWithValueSafe("$movie", movieId);
                using IDisposable sqlStage = diagEnabled
                    ? PerformanceDiagnosticsRuntime.BeginSpan("Image", "Database", "IMAGE_SQL_QUERY", null, new Dictionary<string, object?> { ["query"] = "cached" })
                    : EmptyDisposable.Instance;
                await using SqliteDataReader cacheReader = await cached.ExecuteReaderAsync(token);
                while (await cacheReader.ReadAsync(token)) {
                    if (!cacheReader.IsDBNull(1))
                        cachedThumbnails.TryAdd(cacheReader.GetString(1), (cacheReader.GetInt64(0), cacheReader.GetString(2)));
                }
            }
        }

        foreach (var candidate in candidates) {
            string? resolvedPath = MediaStoragePathCompatibility.ResolveExistingPath(candidate.Path);
            if (string.IsNullOrWhiteSpace(resolvedPath)) continue;
            var resolvedCandidate = string.Equals(resolvedPath, candidate.Path, StringComparison.Ordinal)
                ? candidate
                : candidate with { Path = resolvedPath };
            if (TryResolveUnchangedValid(resolvedCandidate, out ResolvedCover? fastCover, includeThumbnailCache, cachedThumbnails, candidate.Path))
                return fastCover;
            ImageValidationResult validation = await ImageFileValidator.ValidateAsync(resolvedPath, candidate.ContentType, token, validationMemo);
            if (validation.Valid) return new ResolvedCover(resolvedPath, validation.ContentType, candidate.Source, candidate.Id) {
                CacheLookupIncluded = includeThumbnailCache,
                CachedThumbnail = cachedThumbnails.TryGetValue(resolvedPath, out var cache)
                    ? cache
                    : (cachedThumbnails.TryGetValue(candidate.Path, out var legacyCache) ? legacyCache : null),
                SourceFingerprint = validation.Sha256,
            };
        }
        if (generatedCandidate is not { } generatedRow) return null;
        FileInfo videoInfo = new(generatedRow.Video);
        if (!videoInfo.Exists || videoInfo.Length != generatedRow.Size
            || videoInfo.LastWriteTimeUtc.Ticks.ToString() != generatedRow.Modified) return null;
        string? resolvedGenerated = MediaStoragePathCompatibility.ResolveExistingPath(generatedRow.Cover) ?? generatedRow.Cover;
        ImageValidationResult generatedValidation = await ImageFileValidator.ValidateAsync(resolvedGenerated, null, token, validationMemo);
        return generatedValidation.Valid ? new(resolvedGenerated, generatedValidation.ContentType, "Generated", null) : null;
    }

    private static bool TryResolveUnchangedValid(
        (long Id, string Path, string? ContentType, string Source, string? ValidationStatus, long FileSize, string? FileHash, string? UpdatedAt) candidate,
        out ResolvedCover? resolved,
        bool includeThumbnailCache,
        Dictionary<string, (long Id, string Path)> cachedThumbnails,
        string? originalPath = null)
    {
        resolved = null;
        // Cold-hit fast path: when the database already recorded a Valid status,
        // non-empty SHA-256 fingerprint, known ContentType, exact FileSize, and
        // UpdatedAt >= file mtime, verify via a single stat() instead of reading
        // the full high-resolution source poster for SKCodec + SHA-256.
        if (!string.Equals(candidate.ValidationStatus, "Valid", StringComparison.OrdinalIgnoreCase)
            || candidate.FileSize <= 0
            || string.IsNullOrWhiteSpace(candidate.FileHash)
            || candidate.FileHash.Length < 16
            || string.IsNullOrWhiteSpace(candidate.ContentType)
            || string.IsNullOrWhiteSpace(candidate.UpdatedAt)
            || !DateTimeOffset.TryParse(candidate.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dbUpdatedAt))
            return false;
        try {
            var info = new FileInfo(candidate.Path);
            if (!info.Exists || info.Length != candidate.FileSize || info.LastWriteTimeUtc > dbUpdatedAt.UtcDateTime.AddSeconds(2))
                return false;
            (long Id, string Path)? cachedThumb = cachedThumbnails.TryGetValue(candidate.Path, out var cache)
                ? cache
                : (originalPath is not null && cachedThumbnails.TryGetValue(originalPath, out var legacyCache) ? legacyCache : null);
            resolved = new ResolvedCover(candidate.Path, candidate.ContentType, candidate.Source, candidate.Id) {
                CacheLookupIncluded = includeThumbnailCache,
                CachedThumbnail = cachedThumb,
                SourceFingerprint = candidate.FileHash,
            };
            return true;
        } catch {
            return false;
        }
    }

    private async Task<bool> HasValidationColumnsAsync(SqliteConnection connection, CancellationToken token)
    {
        if (ImagesValidationColumnsCache.TryGetValue(fullDatabasePath, out bool cached)) return cached;
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Images') WHERE name IN ('ValidationStatus','FileSize','FileHash','UpdatedAt')";
        bool hasAll = Convert.ToInt64(await cmd.ExecuteScalarAsync(token) ?? 0L) == 4;
        ImagesValidationColumnsCache[fullDatabasePath] = hasAll;
        return hasAll;
    }

    public async Task<bool> HasFormalPosterAsync(long movieId, CancellationToken token = default)
    {
        var paths = new List<string>();
        await using (SqliteConnection connection = await OpenAsync(token))
        await using (SqliteCommand command = connection.CreateCommand()) {
            command.CommandText = "SELECT FilePath FROM Images WHERE MovieId=$movie AND ImageType='Poster' AND FilePath IS NOT NULL AND COALESCE(SourceProvider,'')<>'LegacyFile'";
            command.Parameters.AddWithValueSafe("$movie", movieId);
            if (PerformanceDiagnosticsRuntime.Service?.Enabled == true)
                PerformanceDiagnosticsRuntime.Service.Record("Image", "Database", "SQLITE_FIRST_COMMAND_START", 0,
                    "Started", null, OpenMetadata());
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) paths.Add(reader.GetString(0));
        }
        return paths.Any(File.Exists);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken token)
    {
        bool diagEnabled = PerformanceDiagnosticsRuntime.Service?.Enabled == true;
        using IDisposable diagnostics = diagEnabled
            ? PerformanceDiagnosticsRuntime.BeginSpan("Image", "Database", "IMAGE_DB_OPEN", null,
                new Dictionary<string, object?> { ["mode"] = SqliteOpenMode.ReadOnly.ToString(), ["source"] = "cover-resolver" })
            : EmptyDisposable.Instance;
        long started = diagEnabled ? Stopwatch.GetTimestamp() : 0;
        var connection = new SqliteConnection(ConnectionStringFor(databasePath));
        RecordOpenStage("SQLITE_CONNECTION_CREATE", started);
        try {
            started = diagEnabled ? Stopwatch.GetTimestamp() : 0;
            if (diagEnabled)
                PerformanceDiagnosticsRuntime.Service!.Record("Image", "Database", "SQLITE_PHYSICAL_OPEN_START", 0,
                    "Started", null, OpenMetadata());
            SqliteLockDiagnostics.AttachConnection(connection, "CoverResolver", "read");
            await connection.OpenAsync(token);
            RecordOpenStage("SQLITE_PHYSICAL_OPEN_END", started);
            started = diagEnabled ? Stopwatch.GetTimestamp() : 0;
            if (diagEnabled)
                PerformanceDiagnosticsRuntime.Service!.Record("Image", "Database", "SQLITE_CONFIGURE_START", 0,
                    "Started", null, OpenMetadata());
            await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadOnly, token, diagEnabled ? OpenMetadata() : null);
            RecordOpenStage("SQLITE_CONFIGURE_END", started);
            return connection;
        } catch {
            RecordOpenStage("SQLITE_OPEN_ERROR", started, "Error");
            await connection.DisposeAsync();
            throw;
        }
    }

    internal static string ConnectionStringFor(string path) => new SqliteConnectionStringBuilder {
        // Each cover request gets an isolated SQLite read cache. The shared
        // cache made the first wall load fan out into competing PRAGMA/open
        // waits when many cards requested images concurrently.
        DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private,
        DefaultTimeout = ReadOnlyOpenTimeoutSeconds
    }.ToString();

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }
}
