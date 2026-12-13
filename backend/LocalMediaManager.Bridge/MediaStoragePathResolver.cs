using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record MediaStorageMovie(long Id, string Code, string? Title);
public sealed record MediaStorageResourcePath(string ResourceType, string Directory, string MovieFolder, string FileName, string FullPath);
public sealed record MediaStorageAvailability(string RootPath, bool Available, string? Error);
public sealed record MovieStorageContext(
    MediaStorageMovie Movie,
    string EffectiveLayoutMode,
    string? PrimaryVideoPath,
    string? DedicatedMovieDirectory,
    string? VideoFileStem,
    string? LibraryFolderRoot,
    long? LibraryId);

public static class LibraryStorageLayoutStore
{
    public const string OverridesAppSettingKey = "library.storageLayoutOverrides";

    public static string NormalizeOverride(string? value)
    {
        string clean = (value ?? string.Empty).Trim().ToLowerInvariant();
        return clean switch
        {
            "centralized" => "centralized",
            "per_movie_folder" => "per_movie_folder",
            _ => "inherit",
        };
    }

    public static string ResolveEffective(
        string? libraryType,
        bool isFolder,
        bool isReadOnlySidecar,
        string? libraryOverride,
        string? globalLayoutMode)
    {
        string effectiveType = MediaLibraryType.ResolveEffectiveTypeName(libraryType, isFolder, isReadOnlySidecar);
        if (!string.Equals(effectiveType, nameof(LibraryType.Standard), StringComparison.OrdinalIgnoreCase))
            return "centralized";
        string ov = NormalizeOverride(libraryOverride);
        if (ov is "centralized" or "per_movie_folder")
            return ov;
        return SettingsSaveCoordinator.NormalizeLayoutMode(globalLayoutMode);
    }

    public static async Task<Dictionary<long, string>> ReadOverridesAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction = null,
        CancellationToken token = default)
    {
        var map = new Dictionary<long, string>();
        if (!await SqlitePriority.TableExistsAsync(connection, "AppSettings", token, transaction as SqliteTransaction))
            return map;
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction as SqliteTransaction;
        cmd.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$key";
        cmd.Parameters.AddWithValueSafe("$key", OverridesAppSettingKey);
        string? raw = (await cmd.ExecuteScalarAsync(token))?.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return map;
        try
        {
            Dictionary<string, string>? parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
            if (parsed is null) return map;
            foreach (KeyValuePair<string, string> kv in parsed)
            {
                if (long.TryParse(kv.Key, out long id) && id > 0)
                {
                    string ov = NormalizeOverride(kv.Value);
                    if (ov is "centralized" or "per_movie_folder")
                        map[id] = ov;
                }
            }
        }
        catch (JsonException) { }
        return map;
    }

    public static async Task<string> ReadGlobalLayoutModeAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction = null,
        CancellationToken token = default)
    {
        if (!await SqlitePriority.TableExistsAsync(connection, "AppSettings", token, transaction as SqliteTransaction))
            return "centralized";
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction as SqliteTransaction;
        cmd.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key='mediaStorage.layoutMode'";
        string? raw = (await cmd.ExecuteScalarAsync(token))?.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return "centralized";
        try { return SettingsSaveCoordinator.NormalizeLayoutMode(JsonSerializer.Deserialize<string>(raw)); }
        catch (JsonException) { return SettingsSaveCoordinator.NormalizeLayoutMode(raw.Trim('"')); }
    }

    public static async Task SetOverrideAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        long libraryId,
        string? overrideMode,
        CancellationToken token = default)
    {
        if (libraryId <= 0) return;
        Dictionary<long, string> map = await ReadOverridesAsync(connection, transaction, token);
        string clean = NormalizeOverride(overrideMode);
        if (clean == "inherit") map.Remove(libraryId);
        else map[libraryId] = clean;
        await WriteOverridesAsync(connection, transaction, map, token);
    }

    public static async Task RemoveOverrideAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        long libraryId,
        CancellationToken token = default)
    {
        if (libraryId <= 0) return;
        Dictionary<long, string> map = await ReadOverridesAsync(connection, transaction, token);
        if (map.Remove(libraryId))
            await WriteOverridesAsync(connection, transaction, map, token);
    }

    private static async Task WriteOverridesAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        Dictionary<long, string> map,
        CancellationToken token)
    {
        var serializable = map.ToDictionary(kv => kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), kv => kv.Value);
        string json = JsonSerializer.Serialize(serializable);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)transaction;
        cmd.CommandText = """
            INSERT INTO AppSettings(Key, ValueJson, ValueType, UpdatedAt)
            VALUES($key, $val, 'json', $at)
            ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson, ValueType='json', UpdatedAt=excluded.UpdatedAt
            """;
        cmd.Parameters.AddWithValueSafe("$key", OverridesAppSettingKey);
        cmd.Parameters.AddWithValueSafe("$val", json);
        cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(token);
    }
}

public static class LibraryAutoSidecarStore
{
    public const string AppSettingKey = "library.autoLocalSidecarIds";

    public static async Task<HashSet<long>> ReadEnabledIdsAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction = null,
        CancellationToken token = default)
    {
        var ids = new HashSet<long>();
        if (!await SqlitePriority.TableExistsAsync(connection, "AppSettings", token, transaction as SqliteTransaction))
            return ids;
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction as SqliteTransaction;
        cmd.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$key";
        cmd.Parameters.AddWithValueSafe("$key", AppSettingKey);
        string? raw = (await cmd.ExecuteScalarAsync(token))?.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return ids;
        try
        {
            long[]? parsed = JsonSerializer.Deserialize<long[]>(raw);
            if (parsed is not null)
                foreach (long id in parsed)
                    if (id > 0) ids.Add(id);
        }
        catch (JsonException) { }
        return ids;
    }

    public static async Task<bool> IsEnabledAsync(
        SqliteConnection connection,
        long libraryId,
        System.Data.Common.DbTransaction? transaction = null,
        CancellationToken token = default)
    {
        if (libraryId <= 0) return false;
        HashSet<long> ids = await ReadEnabledIdsAsync(connection, transaction, token);
        return ids.Contains(libraryId);
    }

    public static async Task SetEnabledAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        long libraryId,
        bool enabled,
        CancellationToken token = default)
    {
        if (libraryId <= 0) return;
        if (!await SqlitePriority.TableExistsAsync(connection, "AppSettings", token, transaction as SqliteTransaction))
            return;
        HashSet<long> ids = await ReadEnabledIdsAsync(connection, transaction, token);
        bool changed = enabled ? ids.Add(libraryId) : ids.Remove(libraryId);
        if (!changed) return;
        await WriteIdsAsync(connection, transaction, ids, token);
    }

    public static async Task RemoveAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        long libraryId,
        CancellationToken token = default)
    {
        await SetEnabledAsync(connection, transaction, libraryId, false, token);
    }

    private static async Task WriteIdsAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        HashSet<long> ids,
        CancellationToken token)
    {
        string json = JsonSerializer.Serialize(ids.OrderBy(id => id).ToArray());
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)transaction;
        cmd.CommandText = """
            INSERT INTO AppSettings(Key, ValueJson, ValueType, UpdatedAt)
            VALUES($key, $val, 'json', $at)
            ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson, ValueType='json', UpdatedAt=excluded.UpdatedAt
            """;
        cmd.Parameters.AddWithValueSafe("$key", AppSettingKey);
        cmd.Parameters.AddWithValueSafe("$val", json);
        cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(token);
    }
}

public static class MetadataNamingPolicy
{
    public const string Current = UpperCaseMovieNumber;
    public const string UpperCaseMovieNumber = nameof(UpperCaseMovieNumber);

    public static string NormalizeMovieNumber(string? value, long movieId)
    {
        string number = string.IsNullOrWhiteSpace(value) ? $"movie-{movieId}" : value.Trim();
        return number.ToUpperInvariant();
    }

    public static string NormalizeMovieNumberOrEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : NormalizeMovieNumber(value, 0);
}

public sealed class MediaStoragePathResolver(string databasePath, string installRoot, string? runtimeRootOverride = null)
{
    internal string DatabasePath => databasePath;
    public async Task<MediaStorageResourcePath> ResolveForLocalMovieAsync(
        long movieId,
        string resourceType,
        string extension,
        int? index = null,
        CancellationToken cancellationToken = default)
    {
        string normalizedType = NormalizeResourceType(resourceType);
        if (normalizedType is not ("Poster" or "Screenshot"))
            throw new ArgumentException("Local media resources currently support Poster and Screenshot only.", nameof(resourceType));
        MediaStorageSettingsDto settings = await GetSettingsAsync(cancellationToken);
        string stableId = movieId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string normalizedExtension = NormalizeExtension(extension);
        string movieFolder = stableId;
        string fileName = ResourceFileName(normalizedType, stableId, normalizedExtension, index, null);
        string fullPath = Path.Combine(settings.RootPath, movieFolder, fileName);
        return new(normalizedType, movieFolder, movieFolder, fileName, fullPath);
    }

    public async Task<MediaStorageAvailability> AvailabilityAsync(CancellationToken token = default)
    {
        MediaStorageSettingsDto settings = await GetSettingsAsync(token);
        try { string root = Path.GetFullPath(settings.RootPath); bool available = Directory.Exists(root); return new(root, available, available ? null : "Configured media storage directory is unavailable."); }
        catch (Exception error) { return new(settings.RootPath, false, error.Message); }
    }
    public async Task<MediaStorageResourcePath> ResolveForMovieAsync(
        long movieId,
        string resourceType,
        string extension,
        int? index = null,
        string? uniqueSuffix = null,
        CancellationToken cancellationToken = default)
    {
        MovieStorageContext ctx = await ResolveMovieContextAsync(movieId, cancellationToken);
        MediaStorageSettingsDto settings = await GetSettingsAsync(cancellationToken);
        return ResolveForMovie(settings, ctx, resourceType, extension, index, uniqueSuffix);
    }

    public async Task<MediaStorageResourcePath> ResolveForMovieAsync(
        MediaStorageMovie movie,
        string resourceType,
        string extension,
        int? index = null,
        string? uniqueSuffix = null,
        CancellationToken cancellationToken = default)
    {
        MediaStorageSettingsDto settings = await GetSettingsAsync(cancellationToken);
        if (movie.Id > 0)
        {
            try
            {
                MovieStorageContext ctx = await ResolveMovieContextAsync(movie.Id, cancellationToken, movieOverride: movie);
                return ResolveForMovie(settings, ctx, resourceType, extension, index, uniqueSuffix);
            }
            catch (KeyNotFoundException) { }
        }
        return ResolveForMovie(settings, movie, resourceType, extension, index, uniqueSuffix);
    }

    public MediaStorageResourcePath ResolveForMovie(
        MediaStorageSettingsDto settings,
        MediaStorageMovie movie,
        string resourceType,
        string extension,
        int? index = null,
        string? uniqueSuffix = null)
    {
        string normalizedType = NormalizeResourceType(resourceType);
        string movieNumber = SafePathSegment(MetadataNamingPolicy.NormalizeMovieNumber(movie.Code, movie.Id));
        string normalizedExtension = NormalizeExtension(extension);
        string movieFolder = movieNumber;
        (string subDir, string fileName) = ResolveEmbyFolderRelativePath(
            normalizedType, movieNumber, videoStem: null, normalizedExtension, index, uniqueSuffix);
        string directory = string.IsNullOrEmpty(subDir) ? movieFolder : Path.Combine(movieFolder, subDir);
        string fullPath = string.IsNullOrEmpty(subDir)
            ? Path.Combine(settings.RootPath, movieFolder, fileName)
            : Path.Combine(settings.RootPath, movieFolder, subDir, fileName);
        return new(normalizedType, directory, movieFolder, fileName, fullPath);
    }

    public MediaStorageResourcePath ResolveForMovie(
        MediaStorageSettingsDto settings,
        MovieStorageContext ctx,
        string resourceType,
        string extension,
        int? index = null,
        string? uniqueSuffix = null)
    {
        string normalizedType = NormalizeResourceType(resourceType);
        string movieNumber = SafePathSegment(MetadataNamingPolicy.NormalizeMovieNumber(ctx.Movie.Code, ctx.Movie.Id));
        string normalizedExtension = NormalizeExtension(extension);

        // LMM-internal wallcrop cache and every centralized resource always live in
        // <MediaStorageRoot>/<movieNumber>/ using the Emby/Jellyfin/Kodi naming.
        if (normalizedType == "GeneratedCard"
            || !string.Equals(ctx.EffectiveLayoutMode, "per_movie_folder", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(ctx.PrimaryVideoPath))
        {
            (string subDir, string fileName) = ResolveEmbyFolderRelativePath(
                normalizedType, movieNumber, ctx.VideoFileStem, normalizedExtension, index, uniqueSuffix);
            string directory = string.IsNullOrEmpty(subDir) ? movieNumber : Path.Combine(movieNumber, subDir);
            string fullPath = string.IsNullOrEmpty(subDir)
                ? Path.Combine(settings.RootPath, movieNumber, fileName)
                : Path.Combine(settings.RootPath, movieNumber, subDir, fileName);
            return new(normalizedType, directory, movieNumber, fileName, fullPath);
        }

        if (!string.IsNullOrWhiteSpace(ctx.DedicatedMovieDirectory))
        {
            string baseDir = ctx.DedicatedMovieDirectory!;
            string folderName = Path.GetFileName(baseDir);
            (string subDir, string fileName) = ResolveEmbyFolderRelativePath(
                normalizedType, movieNumber, ctx.VideoFileStem, normalizedExtension, index, uniqueSuffix);
            string fullPath = string.IsNullOrEmpty(subDir)
                ? Path.Combine(baseDir, fileName)
                : Path.Combine(baseDir, subDir, fileName);
            return new(normalizedType, string.IsNullOrEmpty(subDir) ? folderName : Path.Combine(folderName, subDir), folderName, fileName, fullPath);
        }

        // Loose video inside a shared/flat folder (not yet migrated into <MovieCode>/):
        // Use movie-prefixed filenames beside the video so multiple movies never overwrite each other.
        string? looseDir = Path.GetDirectoryName(ctx.PrimaryVideoPath);
        if (string.IsNullOrWhiteSpace(looseDir))
            return ResolveForMovie(settings, ctx.Movie, resourceType, extension, index, uniqueSuffix);
        string looseFolder = Path.GetFileName(looseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string looseName = ResourceFileName(normalizedType, movieNumber, normalizedExtension, index, uniqueSuffix);
        return new(normalizedType, looseFolder, looseFolder, looseName, Path.Combine(looseDir, looseName));
    }

    public async Task<MediaStorageResourcePath> ResolveForActorAvatarAsync(
        long actorId,
        string actorName,
        string extension,
        string? uniqueSuffix = null,
        CancellationToken cancellationToken = default)
    {
        MediaStorageSettingsDto settings = await GetSettingsAsync(cancellationToken);
        string safeName = SafePathSegment(actorName);
        string suffix = string.IsNullOrWhiteSpace(uniqueSuffix) ? "" : "-" + SafePathSegment(uniqueSuffix);
        string fileName = $"{actorId}_{safeName}{suffix}{NormalizeExtension(extension)}";
        string fullPath = Path.Combine(settings.RootPath, "Actresses", fileName);
        return new("ActorAvatar", "Actresses", "Actresses", fileName, fullPath);
    }

    public void EnsureDirectoryForWrite(string resourcePath)
    {
        string? directory = Path.GetDirectoryName(resourcePath);
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("Media resource target directory is invalid.", nameof(resourcePath));
        Directory.CreateDirectory(directory);
    }

    public async Task<string> TemporaryRootAsync(CancellationToken cancellationToken = default)
    {
        MediaStorageSettingsDto settings = await GetSettingsAsync(cancellationToken);
        string path = Path.Combine(settings.RootPath, ".lmm-temp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public async Task<string> ResolveSeekPreviewCacheDirectoryAsync(CancellationToken cancellationToken = default)
    {
        MediaStorageSettingsDto settings = await GetSettingsAsync(cancellationToken);
        return Path.Combine(settings.RootPath, ".lmm-cache", "seek-previews");
    }

    public async Task<string> ResolveVisualFingerprintCacheDirectoryAsync(CancellationToken cancellationToken = default)
    {
        MediaStorageSettingsDto settings = await GetSettingsAsync(cancellationToken);
        return Path.Combine(settings.RootPath, ".lmm-cache", "visual-fingerprints");
    }

    public async Task<string> ResolveMovieSubtitleDirectoryAsync(long movieId, CancellationToken cancellationToken = default)
    {
        MovieStorageContext ctx = await ResolveMovieContextAsync(movieId, cancellationToken);
        if (string.Equals(ctx.EffectiveLayoutMode, "per_movie_folder", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(ctx.PrimaryVideoPath))
        {
            string? videoDir = Path.GetDirectoryName(ctx.PrimaryVideoPath);
            if (!string.IsNullOrWhiteSpace(videoDir))
                return videoDir;
        }
        MediaStorageSettingsDto settings = await GetSettingsAsync(cancellationToken);
        string movieFolder = SafePathSegment(MetadataNamingPolicy.NormalizeMovieNumber(ctx.Movie.Code, ctx.Movie.Id));
        // Emby-compatible: managed subtitles live beside the resources in <Root>/<编号>/, no "subtitles" subdir.
        return Path.Combine(settings.RootPath, movieFolder);
    }

    public async Task<IReadOnlyList<string>> ResolveMovieSubtitleDirectoriesAsync(long movieId, CancellationToken cancellationToken = default)
    {
        MovieStorageContext ctx = await ResolveMovieContextAsync(movieId, cancellationToken);
        MediaStorageSettingsDto settings = await GetSettingsAsync(cancellationToken);
        string primaryFolder = SafePathSegment(MetadataNamingPolicy.NormalizeMovieNumber(ctx.Movie.Code, ctx.Movie.Id));
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var dirs = new List<string>(5);
        if (string.Equals(ctx.EffectiveLayoutMode, "per_movie_folder", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(ctx.PrimaryVideoPath))
        {
            string? videoDir = Path.GetDirectoryName(ctx.PrimaryVideoPath);
            if (!string.IsNullOrWhiteSpace(videoDir) && seen.Add(Path.GetFullPath(videoDir)))
                dirs.Add(videoDir);
        }
        foreach (string candidate in new[]
        {
            Path.Combine(settings.RootPath, primaryFolder),
            Path.Combine(settings.RootPath, primaryFolder, "subtitles"),
            Path.Combine(settings.RootPath, $"MOVIE-{movieId}"),
            Path.Combine(settings.RootPath, $"MOVIE-{movieId}", "subtitles"),
        })
        {
            if (seen.Add(Path.GetFullPath(candidate))) dirs.Add(candidate);
        }
        return dirs;
    }

    private static readonly HashSet<string> ProtectedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".avi", ".wmv", ".mov", ".m4v", ".ts", ".m2ts", ".flv", ".webm", ".rmvb", ".iso", ".mpg", ".mpeg" };

    public async Task<bool> IsInsideMovieManagedDirectoryAsync(long movieId, string path, CancellationToken cancellationToken = default)
    {
        if (movieId <= 0 || string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        if (ProtectedVideoExtensions.Contains(ext)) return false;
        try
        {
            MovieStorageContext ctx = await ResolveMovieContextAsync(movieId, cancellationToken);
            if (!string.Equals(ctx.EffectiveLayoutMode, "per_movie_folder", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(ctx.DedicatedMovieDirectory))
                return false;
            string fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string movieDir = Path.GetFullPath(ctx.DedicatedMovieDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return fullPath.StartsWith(movieDir + Path.DirectorySeparatorChar, cmp);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> IsInsideMediaStorageAsync(string path, CancellationToken cancellationToken = default)
    {
        MediaStorageSettingsDto settings = await GetSettingsAsync(cancellationToken);
        string fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string root = Path.GetFullPath(settings.RootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return fullPath.Equals(root, StringComparison.OrdinalIgnoreCase)
            || fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<MovieStorageContext> ResolveMovieContextAsync(
        long movieId,
        CancellationToken token = default,
        MediaStorageMovie? movieOverride = null)
    {
        MediaStorageSettingsDto settings = await GetSettingsAsync(token);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        MediaStorageMovie movie = movieOverride ?? await ReadMovieWithConnectionAsync(connection, movieId, token);

        string? primaryVideoPath = null;
        long? libraryId = null;
        string? libraryType = null;
        bool isFolder = false;
        bool isReadOnlySidecar = false;

        if (await SqlitePriority.TableExistsAsync(connection, "MediaFiles", token)
            && await SqlitePriority.TableExistsAsync(connection, "Libraries", token))
        {
            bool hasLibraryTypeCol = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "LibraryType", token);
            bool hasFolderCol = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsFolder", token);
            bool hasReadOnlyCol = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", token);
            string typeExpr = hasLibraryTypeCol ? "COALESCE(l.LibraryType,'Standard')" : "'Standard'";
            string folderExpr = hasFolderCol ? "COALESCE(l.IsFolder,0)" : "0";
            string readOnlyExpr = hasReadOnlyCol ? "COALESCE(l.IsReadOnlySidecar,0)" : "0";

            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT f.FilePath, f.LibraryId, {typeExpr}, {folderExpr}, {readOnlyExpr}
                  FROM MediaFiles f
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE f.MovieId=$id AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                 ORDER BY f.IsPrimary DESC, f.Id ASC
                 LIMIT 1
                """;
            cmd.Parameters.AddWithValueSafe("$id", movieId);
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
            if (await r.ReadAsync(token))
            {
                primaryVideoPath = r.IsDBNull(0) ? null : r.GetString(0).Trim();
                libraryId = r.IsDBNull(1) ? null : r.GetInt64(1);
                libraryType = r.IsDBNull(2) ? "Standard" : r.GetString(2);
                isFolder = !r.IsDBNull(3) && r.GetInt64(3) == 1;
                isReadOnlySidecar = !r.IsDBNull(4) && r.GetInt64(4) == 1;
            }
        }

        string? libraryOverride = null;
        if (libraryId is > 0)
        {
            Dictionary<long, string> overrides = await LibraryStorageLayoutStore.ReadOverridesAsync(connection, null, token);
            overrides.TryGetValue(libraryId.Value, out libraryOverride);
        }

        string effectiveMode = libraryId is > 0
            ? LibraryStorageLayoutStore.ResolveEffective(libraryType, isFolder, isReadOnlySidecar, libraryOverride, settings.LayoutMode)
            : "centralized";

        string? matchedLibRoot = null;
        string? dedicatedDir = null;
        string? videoStem = null;

        // Extracted for every layout: centralized NFO/resources must align to the real video
        // stem (e.g. ABC-123-C.nfo) instead of only the movie number.
        if (!string.IsNullOrWhiteSpace(primaryVideoPath))
        {
            try { videoStem = Path.GetFileNameWithoutExtension(Path.GetFullPath(primaryVideoPath)); }
            catch { }
        }

        if (effectiveMode == "per_movie_folder" && !string.IsNullOrWhiteSpace(primaryVideoPath))
        {
            try
            {
                string fullVideo = Path.GetFullPath(primaryVideoPath);
                string? videoDirRaw = Path.GetDirectoryName(fullVideo);
                if (!string.IsNullOrWhiteSpace(videoDirRaw))
                {
                    string videoDir = videoDirRaw.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var libRoots = new List<string>();
                    if (libraryId is > 0 && await SqlitePriority.TableExistsAsync(connection, "LibraryFolders", token))
                    {
                        await using SqliteCommand lfCmd = connection.CreateCommand();
                        lfCmd.CommandText = "SELECT FolderPath FROM LibraryFolders WHERE LibraryId=$lib AND trim(COALESCE(FolderPath,''))<>''";
                        lfCmd.Parameters.AddWithValueSafe("$lib", libraryId.Value);
                        await using SqliteDataReader lfR = await lfCmd.ExecuteReaderAsync(token);
                        while (await lfR.ReadAsync(token))
                        {
                            try
                            {
                                string rootFull = Path.GetFullPath(lfR.GetString(0).Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                                libRoots.Add(rootFull);
                            }
                            catch { }
                        }
                    }

                    StringComparison pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    matchedLibRoot = libRoots
                        .Where(r => videoDir.Equals(r, pathCmp) || videoDir.StartsWith(r + Path.DirectorySeparatorChar, pathCmp))
                        .OrderByDescending(r => r.Length)
                        .FirstOrDefault();

                    bool isLibraryRootItself = libRoots.Any(r => videoDir.Equals(r, pathCmp));
                    if (!isLibraryRootItself)
                    {
                        bool sharedWithOtherMovie = false;
                        string prefixBack = videoDir.ToLowerInvariant().Replace('/', '\\') + "\\";
                        string prefixFwd = videoDir.ToLowerInvariant().Replace('\\', '/') + "/";
                        await using SqliteCommand otherCmd = connection.CreateCommand();
                        otherCmd.CommandText = """
                            SELECT FilePath FROM MediaFiles
                             WHERE MovieId<>$id AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing'
                               AND (lower(FilePath) LIKE $p1 ESCAPE '!' OR lower(FilePath) LIKE $p2 ESCAPE '!')
                            """;
                        otherCmd.Parameters.AddWithValueSafe("$id", movieId);
                        otherCmd.Parameters.AddWithValueSafe("$p1", EscapeLike(prefixBack) + "%");
                        otherCmd.Parameters.AddWithValueSafe("$p2", EscapeLike(prefixFwd) + "%");
                        await using SqliteDataReader otherR = await otherCmd.ExecuteReaderAsync(token);
                        while (await otherR.ReadAsync(token))
                        {
                            if (otherR.IsDBNull(0)) continue;
                            try
                            {
                                string? otherDir = Path.GetDirectoryName(Path.GetFullPath(otherR.GetString(0)))
                                    ?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                                if (string.Equals(otherDir, videoDir, pathCmp))
                                {
                                    sharedWithOtherMovie = true;
                                    break;
                                }
                            }
                            catch { }
                        }

                        if (!sharedWithOtherMovie)
                            dedicatedDir = videoDir;
                    }
                }
            }
            catch { }
        }

        return new(movie, effectiveMode, primaryVideoPath, dedicatedDir, videoStem, matchedLibRoot, libraryId);
    }

    private static string EscapeLike(string value) =>
        value.Replace("!", "!!", StringComparison.Ordinal)
             .Replace("%", "!%", StringComparison.Ordinal)
             .Replace("_", "!_", StringComparison.Ordinal);

    private static async Task<MediaStorageMovie> ReadMovieWithConnectionAsync(SqliteConnection connection, long movieId, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Id,COALESCE(Code,''),Title FROM Movies WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new KeyNotFoundException("Movie does not exist.");
        return new(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private readonly object settingsCacheLock = new();
    private string? cachedSettingsStamp;
    private MediaStorageSettingsDto? cachedSettings;

    public async Task<MediaStorageSettingsDto> GetSettingsAsync(CancellationToken token = default)
    {
        string stamp = SqlitePriority.ComputeDatabaseFileStamp(databasePath);
        lock (settingsCacheLock)
        {
            if (cachedSettings is not null && string.Equals(cachedSettingsStamp, stamp, StringComparison.Ordinal))
                return cachedSettings;
        }
        MediaStorageSettingsDto defaults = SettingsDefaults.MediaStorageForEnvironment(installRoot, databasePath);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Key,ValueJson FROM AppSettings WHERE Key LIKE 'mediaStorage.%'";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) values[reader.GetString(0)] = reader.GetString(1);
        string root = !string.IsNullOrWhiteSpace(runtimeRootOverride)
            ? Path.GetFullPath(runtimeRootOverride)
            : TextSetting(values, "mediaStorage.rootPath", "");
        if (string.IsNullOrWhiteSpace(root)) root = defaults.RootPath;
        var resolved = new MediaStorageSettingsDto(
            root,
            TextSetting(values, "mediaStorage.directory.posters", defaults.PostersDirectory),
            TextSetting(values, "mediaStorage.directory.thumbnails", defaults.ThumbnailsDirectory),
            TextSetting(values, "mediaStorage.directory.fanart", defaults.FanartDirectory),
            TextSetting(values, "mediaStorage.directory.previews", defaults.PreviewsDirectory),
            TextSetting(values, "mediaStorage.directory.screenshots", defaults.ScreenshotsDirectory),
            TextSetting(values, "mediaStorage.directory.wallCrops", defaults.WallCropsDirectory),
            TextSetting(values, "mediaStorage.directory.gif", defaults.GifDirectory),
            TextSetting(values, "mediaStorage.directory.nfo", defaults.NfoDirectory),
            TextSetting(values, "mediaStorage.template.movieFolder", defaults.MovieFolderTemplate),
            TextSetting(values, "mediaStorage.template.fileName", defaults.FileNameTemplate),
            SubtitleAutoManageEnabled: BoolSetting(values, "mediaStorage.subtitleAutoManage.enabled", false),
            SubtitleAutoManageMode: SettingsSaveCoordinator.NormalizeSubtitleAutoManageMode(TextSetting(values, "mediaStorage.subtitleAutoManage.mode", "copy")),
            LayoutMode: SettingsSaveCoordinator.NormalizeLayoutMode(TextSetting(values, "mediaStorage.layoutMode", "centralized")),
            LayoutChoiceConfirmed: BoolSetting(values, "mediaStorage.layoutChoiceConfirmed", false));
        string afterStamp = SqlitePriority.ComputeDatabaseFileStamp(databasePath);
        lock (settingsCacheLock)
        {
            cachedSettingsStamp = afterStamp;
            cachedSettings = resolved;
        }
        return resolved;
    }

    private static string ResourceDirectory(MediaStorageSettingsDto settings, string resourceType) => resourceType switch
    {
        "Thumbnail" => settings.ThumbnailsDirectory,
        "Fanart" => settings.FanartDirectory,
        "Preview" => settings.PreviewsDirectory,
        "Screenshot" => settings.ScreenshotsDirectory,
        "GeneratedCard" => settings.WallCropsDirectory,
        "GIF" => settings.GifDirectory,
        "NFO" => settings.NfoDirectory,
        "Unknown" => settings.PostersDirectory,
        _ => settings.PostersDirectory,
    };

    public static string NormalizeResourceType(string type) => (type ?? "").Trim().ToLowerInvariant() switch
    {
        "poster" or "cover" => "Poster",
        "thumb" or "thumbnail" or "smallpic" => "Thumbnail",
        "bigpic" or "fanart" or "background" => "Fanart",
        "extrapic" or "preview" => "Preview",
        "generatedcard" or "cardcover" or "cardcovers" or "wallcrop" or "wallcrops" => "GeneratedCard",
        "gif" => "GIF",
        "nfo" => "NFO",
        "screenshot" or "screen" => "Screenshot",
        _ => "Unknown",
    };

    /// <summary>
    /// Emby / Jellyfin / Kodi / 飞牛影视 canonical names for a single movie folder.
    /// Shared by the per-library context resolver and the plain movie resolver so both
    /// always agree. <c>ResourceFileName</c> stays in use for loose/shared directories
    /// where movie-number prefixes are required to avoid collisions.
    /// </summary>
    internal static (string SubDir, string FileName) ResolveEmbyFolderRelativePath(
        string normalizedType,
        string movieNumber,
        string? videoStem,
        string normalizedExtension,
        int? index,
        string? uniqueSuffix)
    {
        string suffix = string.IsNullOrWhiteSpace(uniqueSuffix) ? "" : "-" + SafePathSegment(uniqueSuffix);
        string stem = !string.IsNullOrWhiteSpace(videoStem) ? SafePathSegment(videoStem) : movieNumber;
        return normalizedType switch
        {
            "Poster" => ("", "poster" + suffix + normalizedExtension),
            "Fanart" => ("", "fanart" + suffix + normalizedExtension),
            "Thumbnail" => ("", "thumb" + suffix + normalizedExtension),
            "GeneratedCard" => ("", movieNumber + "-wallcrop" + suffix + normalizedExtension),
            "NFO" => ("", stem + ".nfo"),
            "Preview" => ("extrafanart", movieNumber + "-preview-" + Math.Max(1, index ?? 1).ToString("00") + suffix + normalizedExtension),
            "Screenshot" => ("extrafanart", movieNumber + "-screenshot-" + Math.Max(1, index ?? 1).ToString("00") + suffix + normalizedExtension),
            "GIF" => ("extrafanart", movieNumber + suffix + ".gif"),
            _ => ("", movieNumber + suffix + normalizedExtension),
        };
    }

    private static string ResourceFileName(
        string resourceType,
        string movieNumber,
        string extension,
        int? index,
        string? uniqueSuffix)
    {
        string suffix = string.IsNullOrWhiteSpace(uniqueSuffix) ? "" : "-" + SafePathSegment(uniqueSuffix);
        return resourceType switch
        {
            "Poster" => movieNumber + "-poster" + suffix + extension,
            "Thumbnail" => movieNumber + "-thumb" + suffix + extension,
            "Fanart" => movieNumber + "-fanart" + suffix + extension,
            "GeneratedCard" => movieNumber + "-wallcrop" + suffix + extension,
            "NFO" => movieNumber + ".nfo",
            "GIF" => movieNumber + suffix + ".gif",
            "Preview" => movieNumber + "-preview-" + Math.Max(1, index ?? 1).ToString("00") + suffix + extension,
            "Screenshot" => movieNumber + "-screenshot-" + Math.Max(1, index ?? 1).ToString("00") + suffix + extension,
            _ => movieNumber + suffix + extension,
        };
    }

    private static string SafePathSegment(string value)
    {
        string clean = string.Concat((value ?? "").Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).Trim();
        while (clean.EndsWith('.') || clean.EndsWith(' ')) clean = clean[..^1];
        return string.IsNullOrWhiteSpace(clean) ? "unknown" : clean;
    }

    private static string NormalizeExtension(string extension)
    {
        string clean = string.IsNullOrWhiteSpace(extension) ? ".jpg" : extension.Trim();
        return clean.StartsWith('.') ? clean : "." + clean;
    }

    private Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token) =>
        SqlitePriority.OpenAsync(databasePath, mode, token);

    private static string TextSetting(IReadOnlyDictionary<string, string> values, string key, string fallback)
    {
        if (!values.TryGetValue(key, out string? raw)) return fallback;
        try { return JsonSerializer.Deserialize<string>(raw) ?? fallback; }
        catch (JsonException) { return fallback; }
    }

    private static bool BoolSetting(IReadOnlyDictionary<string, string> values, string key, bool fallback)
    {
        if (!values.TryGetValue(key, out string? raw)) return fallback;
        try { return JsonSerializer.Deserialize<bool>(raw); }
        catch (JsonException) { return fallback; }
    }
}
