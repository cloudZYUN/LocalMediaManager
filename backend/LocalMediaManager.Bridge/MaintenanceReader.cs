using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Collections.Concurrent;

namespace LocalMediaManager.Bridge;

public sealed record MaintenanceStatsDto(long TotalMovies, long HealthyMovies, long ProblemMovies, long DuplicateMovies,
    long MissingImages, long MissingNfo, long MissingMetadata, long OrphanFiles, long EmptyDirectories, long CacheProblems);
public sealed record MaintenanceIssueDto(string Category, string Severity, string Title, string Detail, long? MovieId, string? Path, long? ActorId = null);
public sealed record MaintenancePathDto(string Kind, string Path, string Reason);
public sealed record MaintenanceReportDto(MaintenanceStatsDto Stats, IReadOnlyList<MaintenanceIssueDto> Issues,
    IReadOnlyList<MaintenancePathDto> OrphanFiles, IReadOnlyList<MaintenancePathDto> Directories, DuplicateResultsDto Duplicates,
    int Limit, int Offset);

public static class MaintenanceReader
{
    private static readonly HashSet<string> SidecarExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg",".jpeg",".png",".webp",".gif",".nfo",".srt",".ass",".ssa",".vtt" };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg",".jpeg",".png",".webp" };
    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase) { ".srt",".ass",".ssa",".vtt" };
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase) { ".lmm-cache", ".lmm-temp", "Actresses", "@eaDir", "#recycle", ".Trash", ".Trash-1000", "$RECYCLE.BIN", "System Volume Information" };
    private const int FileSystemScanBudgetMs = 3500;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);

    private sealed class CachedValue<T>
    {
        internal readonly object Gate = new();
        internal long Stamp;
        internal long MetadataVersion;
        internal DateTimeOffset BuiltAt;
        internal T? Value;
        internal Task<T>? InFlight;
    }

    private static readonly ConcurrentDictionary<string, CachedValue<IReadOnlyList<MaintenanceIssueDto>>> MovieIssuesCache = new(StringComparer.OrdinalIgnoreCase);

    private static string ActiveImageSql(string alias) => MetadataHealthDefinition.ActiveImageSql(alias);
    private static string ActiveMovieSql(string alias, bool excludeFolderLibraries = false) =>
        $"EXISTS(SELECT 1 FROM MediaFiles af {(excludeFolderLibraries ? "LEFT JOIN Libraries afl ON afl.Id=af.LibraryId" : "")} WHERE af.MovieId={alias}.Id AND af.IsPrimary=1 AND af.MediaType='Video' AND COALESCE(af.ExistsState,'')<>'Missing'{(excludeFolderLibraries ? " AND (af.LibraryId IS NULL OR COALESCE(afl.IsFolder,0)=0)" : "")})";

    public static async Task<MaintenanceReportDto> ReadAsync(string databasePath, string imageRoot, string bridgeUrl, int limit, int offset)
    {
        bool excludeFolders;
        bool hasNfoDocuments;
        long total;
        long missingMetadata;
        var issues = new List<MaintenanceIssueDto>();
        HashSet<long> activeMovieIds;
        HashSet<long> standardMovieIds;
        HashSet<long> localOrFolderMovieIds;
        HashSet<string> knownCodes;
        HashSet<string> knownPaths;
        List<string> candidateRoots;
        List<string> cachePaths;
        List<(long MovieId, string ImageType, string FilePath, string SourceProvider)> movieImagePaths;
        List<(long MovieId, string NfoPath)> movieNfoPaths;

        var fileSystemBudget = Stopwatch.StartNew();
        await using (var connection = await OpenAsync(databasePath)) {
            bool hasFolderColumn = await ColumnExistsAsync(connection, "Libraries", "IsFolder");
            bool hasStorageColumn = await ColumnExistsAsync(connection, "Libraries", "StorageType");
            excludeFolders = hasFolderColumn;
            hasNfoDocuments = await TableExistsAsync(connection, "NfoDocuments");
            string standardFilter = MetadataHealthDefinition.StandardMovie("m", hasFolderColumn);
            string localOrFolderFilter = MetadataHealthDefinition.LocalOrFolderOnlyMovie("m", hasFolderColumn);
            total = await ScalarAsync(connection, $"SELECT COUNT(*) FROM Movies m WHERE {ActiveMovieSql("m", excludeFolders)}");
            await AddMovieIssuesAsync(connection, issues, excludeFolders, hasFolderColumn);
            knownCodes = await ReadSetAsync(connection, "SELECT lower(Code) FROM Movies WHERE trim(COALESCE(Code,''))<>''");
            knownPaths = await ReadSetAsync(connection, "SELECT lower(FilePath) FROM MediaFiles");
            candidateRoots = CandidateRoots(connection, imageRoot, hasStorageColumn).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            cachePaths = await ReadCachePathsAsync(connection, Math.Max(200, limit));
            missingMetadata = await ScalarAsync(connection, $"SELECT COUNT(*) FROM Movies m WHERE {standardFilter} AND (COALESCE(IsScraped,0)=0 OR trim(COALESCE(Description,''))='')");
            activeMovieIds = await ReadLongSetAsync(connection, $"SELECT Id FROM Movies m WHERE {ActiveMovieSql("m", excludeFolders)}");
            standardMovieIds = await ReadLongSetAsync(connection, $"SELECT Id FROM Movies m WHERE {standardFilter}");
            localOrFolderMovieIds = await ReadLongSetAsync(connection, $"SELECT Id FROM Movies m WHERE {localOrFolderFilter}");
            movieImagePaths = await ReadMovieImagePathsAsync(connection, ActiveMovieSql("m", excludeFolders));
            movieNfoPaths = await ReadMovieNfoPathsAsync(connection, standardFilter, hasNfoDocuments);
        }

        // All SQLite readers and connections are closed before filesystem checks.
        var orphans = ReadOrphanFiles(candidateRoots, knownCodes, knownPaths, limit, offset, fileSystemBudget);
        var directories = ReadDirectoryIssues(candidateRoots, limit, offset, fileSystemBudget);
        var invalidCaches = CheckInvalidCaches(cachePaths, fileSystemBudget);
        long cacheProblems = invalidCaches.Count;
        foreach (string cache in invalidCaches.Take(limit))
            issues.Add(new("图片缓存失效", "warning", "图片缓存失效", "缓存记录对应的文件不存在或超出缓存目录。", null, cache));

        DuplicateResultsDto duplicates = await ProductReader.ReadDuplicateResultsAsync(databasePath, "all", 100);
        long duplicateMovies = duplicates.Groups.SelectMany(group => group.Items.Select(item => item.MovieId)).Distinct().LongCount();

        var allCheckPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((_, _, string path, _) in movieImagePaths) if (!string.IsNullOrWhiteSpace(path)) allCheckPaths.Add(path);
        foreach ((_, string path) in movieNfoPaths) if (MetadataHealthDefinition.ValidNfoPath(path)) allCheckPaths.Add(path);
        Dictionary<string, bool> existsMap = CheckPathsBatch(allCheckPaths, imageRoot, CancellationToken.None);

        var moviesWithPoster = new HashSet<long>();
        var moviesWithFanart = new HashSet<long>();
        var moviesWithAnyVisual = new HashSet<long>();
        foreach ((long movieId, string imageType, string path, string sourceProvider) in movieImagePaths) {
            if (!existsMap.GetValueOrDefault(path)) continue;
            if (imageType.Equals("GeneratedCard", StringComparison.OrdinalIgnoreCase)) {
                if (IsManualGeneratedCardProvider(sourceProvider)) {
                    moviesWithAnyVisual.Add(movieId);
                    moviesWithPoster.Add(movieId);
                }
                continue;
            }
            moviesWithAnyVisual.Add(movieId);
            if (imageType.Equals("Poster", StringComparison.OrdinalIgnoreCase)) moviesWithPoster.Add(movieId);
            else if (imageType.Equals("Fanart", StringComparison.OrdinalIgnoreCase)
                || imageType.Equals("BigPic", StringComparison.OrdinalIgnoreCase)
                || imageType.Equals("Thumbnail", StringComparison.OrdinalIgnoreCase)) moviesWithFanart.Add(movieId);
        }
        var moviesWithNfo = new HashSet<long>();
        foreach ((long movieId, string path) in movieNfoPaths) {
            if (MetadataHealthDefinition.ValidNfoPath(path) && existsMap.GetValueOrDefault(path))
                moviesWithNfo.Add(movieId);
        }

        long missingImages = activeMovieIds.LongCount(id => localOrFolderMovieIds.Contains(id)
            ? !moviesWithAnyVisual.Contains(id)
            : !moviesWithPoster.Contains(id) || !moviesWithFanart.Contains(id));
        long missingNfo = standardMovieIds.LongCount(id => !moviesWithNfo.Contains(id));
        long problemMovies = issues.Where(item => item.MovieId.HasValue && activeMovieIds.Contains(item.MovieId.Value)).Select(item => item.MovieId!.Value).Distinct().LongCount();
        var stats = new MaintenanceStatsDto(total, Math.Max(0, total - problemMovies), problemMovies, duplicateMovies,
            missingImages, missingNfo, missingMetadata, orphans.Count, directories.Count, cacheProblems);
        return new(stats, issues.Skip(offset).Take(limit).ToList(), orphans, directories, duplicates, limit, offset);
    }

    public static async Task<IReadOnlyList<MaintenanceIssueDto>> ReadActorProfileIssuesAsync(string databasePath)
    {
        await using var connection = await OpenAsync(databasePath);
        if (!await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson")) return [];
        return await ActorProfileIssuesAsync(connection);
    }

    public static Task<IReadOnlyList<MaintenanceIssueDto>> ReadMovieIssuesAsync(string databasePath, CancellationToken cancellationToken = default)
    {
        string key = Path.GetFullPath(databasePath);
        long stamp = DatabaseStamp(key);
        long metaVersion = LibraryCacheVersion.MetadataVersion;
        var entry = MovieIssuesCache.GetOrAdd(key, static _ => new CachedValue<IReadOnlyList<MaintenanceIssueDto>>());
        Task<IReadOnlyList<MaintenanceIssueDto>> inFlight;
        lock (entry.Gate) {
            if (entry.Value is not null
                && entry.Stamp == stamp
                && entry.MetadataVersion == metaVersion
                && DateTimeOffset.UtcNow - entry.BuiltAt < CacheLifetime)
                return Task.FromResult(entry.Value);

            if (entry.InFlight is null) {
                var completion = new TaskCompletionSource<IReadOnlyList<MaintenanceIssueDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
                entry.InFlight = completion.Task;
                entry.Stamp = stamp;
                entry.MetadataVersion = metaVersion;
                inFlight = completion.Task;
                _ = PopulateMovieIssuesAsync(key, entry, stamp, metaVersion, completion);
            } else {
                inFlight = entry.InFlight;
            }
        }
        return inFlight.WaitAsync(cancellationToken);
    }

    private static async Task PopulateMovieIssuesAsync(
        string databasePath,
        CachedValue<IReadOnlyList<MaintenanceIssueDto>> entry,
        long stamp,
        long metaVersion,
        TaskCompletionSource<IReadOnlyList<MaintenanceIssueDto>> completion)
    {
        try {
            IReadOnlyList<MaintenanceIssueDto> result = await ReadMovieIssuesCoreAsync(databasePath, CancellationToken.None);
            lock (entry.Gate) {
                if (entry.Stamp == stamp && entry.MetadataVersion == metaVersion) {
                    entry.Value = result;
                    entry.BuiltAt = DateTimeOffset.UtcNow;
                }
                if (ReferenceEquals(entry.InFlight, completion.Task)) entry.InFlight = null;
            }
            completion.TrySetResult(result);
        } catch (Exception error) {
            lock (entry.Gate) {
                if (ReferenceEquals(entry.InFlight, completion.Task)) entry.InFlight = null;
            }
            completion.TrySetException(error);
        }
    }

    private static async Task<IReadOnlyList<MaintenanceIssueDto>> ReadMovieIssuesCoreAsync(string databasePath, CancellationToken cancellationToken)
    {
        var movieRows = new List<(long Id, string Name, string VideoPath, bool[] DbFieldPresent)>();
        List<(long MovieId, string ImageType, string FilePath, bool IsActive, string SourceProvider)> imageRows;
        List<(long MovieId, string NfoPath)> nfoRows;
        (string Category, string Condition)[] dbFields;

        await using (var connection = await OpenAsync(databasePath)) {
            bool hasNfoDocuments = await TableExistsAsync(connection, "NfoDocuments");
            bool hasDirectors = await TableExistsAsync(connection, "Directors") && await TableExistsAsync(connection, "MovieDirectors");
            dbFields = [
                ("番号缺失或未规范", MetadataHealthDefinition.Number("m")),
                ("标题缺失", MetadataHealthDefinition.Title("m")),
                ("发行日期缺失", MetadataHealthDefinition.ReleaseDate("m")),
                ("厂商缺失", MetadataHealthDefinition.Studios("m")),
                ("演员缺失", MetadataHealthDefinition.Actors("m")),
                ("Provider 标签缺失", MetadataHealthDefinition.ProviderTags("m")),
                ("导演缺失", MetadataHealthDefinition.Directors("m", hasDirectors)),
                ("简介缺失", MetadataHealthDefinition.Description("m")),
                ("系列缺失", MetadataHealthDefinition.Series("m")),
            ];
            await using (var command = connection.CreateCommand()) {
                command.CommandText = $"""
                    SELECT m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''),
                           COALESCE((SELECT mf.FilePath FROM MediaFiles mf WHERE mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video' LIMIT 1),''),
                           {string.Join(",", dbFields.Select(field => $"CASE WHEN ({field.Condition}) THEN 1 ELSE 0 END"))}
                      FROM Movies m
                     WHERE {MetadataHealthDefinition.StandardMovie("m")}
                     ORDER BY m.Id
                    """;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) {
                    cancellationToken.ThrowIfCancellationRequested();
                    long id = reader.GetInt64(0);
                    string name = reader.GetString(1);
                    if (string.IsNullOrWhiteSpace(name)) name = reader.GetString(2);
                    string path = reader.GetString(3);
                    var present = new bool[dbFields.Length];
                    for (int i = 0; i < dbFields.Length; i++) present[i] = reader.GetInt64(i + 4) == 1;
                    movieRows.Add((id, name, path, present));
                }
            }
            imageRows = await ReadStandardMovieImagesAsync(connection, cancellationToken);
            nfoRows = await ReadMovieNfoPathsAsync(connection, MetadataHealthDefinition.StandardMovie("m"), hasNfoDocuments);
        }

        // Check all image & NFO files once per unique directory outside SQLite!
        var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((_, _, string path, _, _) in imageRows) if (!string.IsNullOrWhiteSpace(path)) uniquePaths.Add(path);
        foreach ((_, string path) in nfoRows) if (MetadataHealthDefinition.ValidNfoPath(path)) uniquePaths.Add(path);
        Dictionary<string, bool> existsMap = CheckPathsBatch(uniquePaths, null, cancellationToken);

        var hasPoster = new HashSet<long>();
        var hasFanart = new HashSet<long>();
        var hasPreview = new HashSet<long>();
        var hasScreenshot = new HashSet<long>();
        var hasGif = new HashSet<long>();
        var missingActiveImages = new List<(long MovieId, string FilePath)>();
        foreach ((long movieId, string imageType, string path, bool isActive, string sourceProvider) in imageRows) {
            bool exists = !string.IsNullOrWhiteSpace(path) && existsMap.GetValueOrDefault(path);
            if (exists) {
                if (imageType.Equals("Poster", StringComparison.OrdinalIgnoreCase)
                    || (imageType.Equals("GeneratedCard", StringComparison.OrdinalIgnoreCase)
                        && IsManualGeneratedCardProvider(sourceProvider)))
                    hasPoster.Add(movieId);
                else if (imageType.Equals("Fanart", StringComparison.OrdinalIgnoreCase)
                    || imageType.Equals("BigPic", StringComparison.OrdinalIgnoreCase)
                    || imageType.Equals("Thumbnail", StringComparison.OrdinalIgnoreCase)) hasFanart.Add(movieId);
                else if (imageType.Equals("Preview", StringComparison.OrdinalIgnoreCase)
                    || imageType.Equals("ExtraPic", StringComparison.OrdinalIgnoreCase)) hasPreview.Add(movieId);
                else if (imageType.Equals("Screenshot", StringComparison.OrdinalIgnoreCase)) hasScreenshot.Add(movieId);
                else if (imageType.Equals("GIF", StringComparison.OrdinalIgnoreCase)) hasGif.Add(movieId);
            } else if (isActive && !string.IsNullOrWhiteSpace(path)) {
                missingActiveImages.Add((movieId, path));
            }
        }
        var hasNfo = new HashSet<long>();
        foreach ((long movieId, string path) in nfoRows) {
            if (MetadataHealthDefinition.ValidNfoPath(path) && existsMap.GetValueOrDefault(path))
                hasNfo.Add(movieId);
        }

        var movieNameById = new Dictionary<long, string>(movieRows.Count);
        var issues = new List<MaintenanceIssueDto>();
        foreach ((long id, string name, string videoPath, bool[] present) in movieRows) {
            movieNameById[id] = name;
            string? path = videoPath.Length == 0 ? null : videoPath;
            for (int i = 0; i < 6; i++)
                if (!present[i]) issues.Add(new(dbFields[i].Category, "warning", dbFields[i].Category, name, id, path));
            if (!hasPoster.Contains(id)) issues.Add(new("封面缺失", "warning", "封面缺失", name, id, path));
            if (!hasFanart.Contains(id)) issues.Add(new("背景图缺失", "warning", "背景图缺失", name, id, path));
            if (!hasNfo.Contains(id)) issues.Add(new("NFO 缺失", "warning", "NFO 缺失", name, id, path));
            if (!hasPreview.Contains(id)) issues.Add(new("预览图缺失", "warning", "预览图缺失", name, id, path));
            if (!hasScreenshot.Contains(id)) issues.Add(new("截图缺失", "warning", "截图缺失", name, id, path));
            if (!hasGif.Contains(id)) issues.Add(new("GIF 缺失", "warning", "GIF 缺失", name, id, path));
            for (int i = 6; i < dbFields.Length; i++)
                if (!present[i]) issues.Add(new(dbFields[i].Category, "warning", dbFields[i].Category, name, id, path));
        }
        foreach ((long movieId, string filePath) in missingActiveImages) {
            string name = movieNameById.GetValueOrDefault(movieId) ?? string.Empty;
            issues.Add(new("图片文件不存在", "warning", "图片文件不存在", name, movieId, filePath));
        }
        return issues;
    }

    internal static Dictionary<string, bool> CheckPathsBatch(IEnumerable<string> paths, string? imageRoot, CancellationToken token)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var byDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var fallback = new List<string>();
        foreach (string raw in paths) {
            if (string.IsNullOrWhiteSpace(raw) || result.ContainsKey(raw)) continue;
            result[raw] = false;
            if (!OperatingSystem.IsWindows() && raw.Length >= 3 && char.IsAsciiLetter(raw[0]) && raw[1] == ':' && (raw[2] == '\\' || raw[2] == '/')) {
                if (raw.Replace('\\', '/').Contains("/MediaStorage/", StringComparison.OrdinalIgnoreCase))
                    fallback.Add(raw);
                continue;
            }
            try {
                string full = Path.GetFullPath(raw);
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrWhiteSpace(dir)) {
                    if (!byDir.TryGetValue(dir, out List<string>? list)) byDir[dir] = list = [];
                    list.Add(raw);
                } else fallback.Add(raw);
            } catch { fallback.Add(raw); }
        }
        var found = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(byDir, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 }, pair => {
            HashSet<string>? files = null;
            try {
                if (Directory.Exists(pair.Key))
                    files = Directory.EnumerateFiles(pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            } catch { files = null; }
            foreach (string raw in pair.Value) {
                bool exists = false;
                if (files is not null) {
                    try { exists = files.Contains(Path.GetFullPath(raw)); }
                    catch { exists = false; }
                }
                if (!exists && raw.Replace('\\', '/').Contains("/MediaStorage/", StringComparison.OrdinalIgnoreCase))
                    exists = MediaStoragePathCompatibility.Exists(raw, imageRoot);
                found[raw] = exists;
            }
        });
        foreach (string raw in fallback)
            found[raw] = MediaStoragePathCompatibility.Exists(raw, imageRoot);
        foreach (var pair in found) result[pair.Key] = pair.Value;
        return result;
    }

    private static bool IsManualGeneratedCardProvider(string sourceProvider) =>
        sourceProvider.Equals("ManualDisplay", StringComparison.OrdinalIgnoreCase)
        || sourceProvider.Equals("ManualCrop", StringComparison.OrdinalIgnoreCase)
        || sourceProvider.Equals("LocalReplace", StringComparison.OrdinalIgnoreCase);

    private static async Task<List<(long MovieId, string ImageType, string FilePath, string SourceProvider)>> ReadMovieImagePathsAsync(SqliteConnection connection, string movieFilterSql)
    {
        var rows = new List<(long, string, string, string)>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT i.MovieId, i.ImageType, i.FilePath, COALESCE(i.SourceProvider,'')
              FROM Images i JOIN Movies m ON m.Id=i.MovieId
             WHERE {movieFilterSql}
               AND trim(COALESCE(i.FilePath,''))<>''
               AND i.ImageType IN ('Poster','Fanart','BigPic','Thumbnail','Screenshot','GeneratedCard')
            """;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return rows;
    }

    private static async Task<List<(long MovieId, string ImageType, string FilePath, bool IsActive, string SourceProvider)>> ReadStandardMovieImagesAsync(SqliteConnection connection, CancellationToken token)
    {
        var rows = new List<(long, string, string, bool, string)>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT i.MovieId, i.ImageType, i.FilePath,
                   CASE WHEN {ActiveImageSql("i")} THEN 1 ELSE 0 END,
                   COALESCE(i.SourceProvider,'')
              FROM Images i JOIN Movies m ON m.Id=i.MovieId
             WHERE {MetadataHealthDefinition.StandardMovie("m")}
               AND trim(COALESCE(i.FilePath,''))<>''
             ORDER BY i.MovieId, i.Id
            """;
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3) == 1, reader.GetString(4)));
        return rows;
    }

    private static async Task<List<(long MovieId, string NfoPath)>> ReadMovieNfoPathsAsync(SqliteConnection connection, string movieFilterSql, bool hasNfoDocuments)
    {
        var rows = new List<(long, string)>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = $"""
                SELECT m.Id, m.NfoPath
                  FROM Movies m
                 WHERE {movieFilterSql}
                   AND trim(COALESCE(m.NfoPath,''))<>''
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) rows.Add((reader.GetInt64(0), reader.GetString(1)));
        }
        if (hasNfoDocuments) {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT d.MovieId, d.FilePath
                  FROM NfoDocuments d JOIN Movies m ON m.Id=d.MovieId
                 WHERE {movieFilterSql}
                   AND trim(COALESCE(d.FilePath,''))<>''
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) rows.Add((reader.GetInt64(0), reader.GetString(1)));
        }
        return rows;
    }

    private static async Task AddMovieIssuesAsync(SqliteConnection connection, List<MaintenanceIssueDto> issues, bool excludeFolderLibraries, bool hasFolderColumn = true, bool includeActorProfiles = true)
    {
        bool hasStorage = await ColumnExistsAsync(connection, "Libraries", "StorageType");
        string storageExpr = hasStorage ? "COALESCE(l.StorageType,'local')" : "'local'";
        string storageJoin = hasStorage ? " LEFT JOIN Libraries l ON l.Id=f.LibraryId" : "";
        string localOrFolderSql = MetadataHealthDefinition.LocalOrFolderOnlyMovie("m", hasFolderColumn);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT m.Id,COALESCE(m.Code,''),COALESCE(m.Title,''),COALESCE(f.FilePath,''),COALESCE(f.ExistsState,''),
                   COALESCE(m.NfoPath,''),COALESCE(m.IsScraped,0),COALESCE(m.Description,''),
                   EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND {ActiveImageSql("i")} AND i.ImageType IN ('Poster','GeneratedCard','Thumbnail')),
                   EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND {ActiveImageSql("i")} AND i.ImageType IN ('Fanart','BigPic')),
                   EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND {ActiveImageSql("i")} AND i.ImageType IN ('Preview','ExtraPic','Screenshot')),
                   EXISTS(SELECT 1 FROM MovieActors ma WHERE ma.MovieId=m.Id),
                   EXISTS(SELECT 1 FROM MovieTags mt WHERE mt.MovieId=m.Id),
                   CASE WHEN {localOrFolderSql} THEN 1 ELSE 0 END,
                   {storageExpr}
              FROM Movies m LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'{storageJoin}
             WHERE {ActiveMovieSql("m", excludeFolderLibraries)}
             ORDER BY m.Id
            """;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
            long id = reader.GetInt64(0);
            string name = reader.GetString(1); if (string.IsNullOrWhiteSpace(name)) name = reader.GetString(2);
            string path = reader.GetString(3);
            bool isLocalOrFolder = reader.GetInt64(13) == 1;
            bool isRemoteCloud = reader.GetString(14) is "cloud_mount" or "remote_cloud";
            if (path.Length == 0) issues.Add(new("数据库记录不存在", "error", "缺少主视频文件记录", name, id, null));
            else if (!isRemoteCloud && reader.GetString(4) == "Missing") issues.Add(new("视频文件不存在", "error", "视频文件不存在", name, id, path));
            if (isLocalOrFolder) {
                bool hasAnyVisual = reader.GetInt64(8) == 1 || reader.GetInt64(9) == 1 || reader.GetInt64(10) == 1;
                if (!hasAnyVisual) issues.Add(new("封面缺失", "warning", "缺少截图或封面", name, id, path));
                continue;
            }
            if (reader.GetString(5).Length == 0) issues.Add(new("NFO 缺失", "warning", "NFO 缺失", name, id, path));
            if (reader.GetInt64(6) == 0 || reader.GetString(7).Trim().Length == 0) issues.Add(new("Metadata 状态异常", "warning", "Metadata 状态异常", name, id, path));
            if (reader.GetInt64(8) == 0) issues.Add(new("封面缺失", "warning", "封面缺失", name, id, path));
            if (reader.GetInt64(9) == 0) issues.Add(new("背景图缺失", "warning", "背景图缺失", name, id, path));
            if (reader.GetInt64(10) == 0) issues.Add(new("预览图缺失", "warning", "预览图缺失", name, id, path));
            if (reader.GetInt64(11) == 0) issues.Add(new("演员缺失", "warning", "演员缺失", name, id, path));
            if (reader.GetInt64(12) == 0) issues.Add(new("标签缺失", "warning", "标签缺失", name, id, path));
        }
        await reader.DisposeAsync();
        if (includeActorProfiles && await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson"))
            foreach (var issue in await ActorProfileIssuesAsync(connection)) issues.Add(issue);
    }

    private static async Task<IReadOnlyList<MaintenanceIssueDto>> ActorProfileIssuesAsync(SqliteConnection connection)
    {
        // Keep the connection's memoized lmm_file_exists intact — never overwrite it with an unmemoized UDF.
        var result = new List<MaintenanceIssueDto>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT a.Id,a.Name FROM Actors a WHERE {ActorProfileProviderService.MissingActorPredicate} ORDER BY a.Name";
        command.Parameters.AddWithValueSafe("$search", "");
        command.Parameters.AddWithValueSafe("$like", "%");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(new("演员资料缺失", "info", "演员资料缺失", reader.GetString(1), null, null, reader.GetInt64(0)));
        return result;
    }

    private static IReadOnlyList<MaintenancePathDto> ReadOrphanFiles(
        IReadOnlyList<string> candidateRoots,
        HashSet<string> knownCodes,
        HashSet<string> knownPaths,
        int limit,
        int offset,
        Stopwatch budget)
    {
        // Build a 3-character prefix index so substring matching is exact and O(name.Length) instead of O(knownCodes.Count).
        var codesByPrefix = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var shortCodes = new List<string>();
        foreach (string rawCode in knownCodes) {
            string code = rawCode.ToLowerInvariant();
            if (code.Length < 3) { shortCodes.Add(code); continue; }
            string prefix = code[..3];
            if (!codesByPrefix.TryGetValue(prefix, out List<string>? list)) codesByPrefix[prefix] = list = [];
            list.Add(code);
        }

        bool MatchesAnyKnownCode(string lowerName)
        {
            if (knownCodes.Contains(lowerName)) return true;
            foreach (string shortCode in shortCodes)
                if (lowerName.Contains(shortCode, StringComparison.Ordinal)) return true;
            for (int i = 0; i <= lowerName.Length - 3; i++) {
                string key = lowerName.Substring(i, 3);
                if (!codesByPrefix.TryGetValue(key, out List<string>? bucket)) continue;
                foreach (string code in bucket)
                    if (lowerName.Contains(code, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        var result = new List<MaintenancePathDto>();
        foreach (string root in candidateRoots) {
            if (!Directory.Exists(root)) continue;
            foreach (string file in EnumerateFilesBounded(root, budget, maxDirectories: 400, maxFiles: 5000)) {
                string ext = Path.GetExtension(file);
                if (!SidecarExtensions.Contains(ext) || knownPaths.Contains(file)) continue;
                string name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                if (!MatchesAnyKnownCode(name)) result.Add(new("孤立文件", file, "没有匹配的影片番号或媒体记录"));
            }
        }
        return result.Skip(offset).Take(limit).ToList();
    }

    private static IReadOnlyList<MaintenancePathDto> ReadDirectoryIssues(IReadOnlyList<string> candidateRoots, int limit, int offset, Stopwatch budget)
    {
        var result = new List<MaintenancePathDto>();
        foreach (string root in candidateRoots) {
            if (!Directory.Exists(root)) continue;
            foreach (string directory in EnumerateDirectoriesBounded(root, budget, maxDirectories: 3000)) {
                string[] files;
                try { files = Directory.GetFiles(directory); } catch { continue; }
                if (files.Length == 0) result.Add(new("空目录", directory, "空目录"));
                else if (!files.Any(MediaFileExtensions.IsPlayableVideoFile)) {
                    bool image = files.Any(file => ImageExtensions.Contains(Path.GetExtension(file)));
                    bool nfo = files.Any(file => Path.GetExtension(file).Equals(".nfo", StringComparison.OrdinalIgnoreCase));
                    bool sub = files.Any(file => SubtitleExtensions.Contains(Path.GetExtension(file)));
                    result.Add(new("无视频目录", directory, image ? "只有图片或附属文件，没有视频" : nfo ? "只有 NFO，没有视频" : sub ? "只有字幕，没有视频" : "没有视频"));
                }
            }
        }
        return result.Skip(offset).Take(limit).ToList();
    }

    private static IEnumerable<string> EnumerateFilesBounded(string root, Stopwatch budget, int maxDirectories, int maxFiles)
    {
        int fileCount = 0;
        foreach (string directory in EnumerateDirectoriesBounded(root, budget, maxDirectories)) {
            if (budget.ElapsedMilliseconds > FileSystemScanBudgetMs || fileCount >= maxFiles) yield break;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(directory); } catch { continue; }
            foreach (string file in files) {
                if (budget.ElapsedMilliseconds > FileSystemScanBudgetMs || fileCount++ >= maxFiles) yield break;
                yield return file;
            }
        }
    }

    private static IEnumerable<string> EnumerateDirectoriesBounded(string root, Stopwatch budget, int maxDirectories)
    {
        var pending = new Queue<string>();
        pending.Enqueue(root);
        int visited = 0;
        while (pending.Count > 0 && visited < maxDirectories && budget.ElapsedMilliseconds <= FileSystemScanBudgetMs) {
            string directory = pending.Dequeue();
            visited++;
            yield return directory;
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(directory); } catch { continue; }
            foreach (string child in children) {
                if (visited + pending.Count >= maxDirectories || budget.ElapsedMilliseconds > FileSystemScanBudgetMs) break;
                string name = Path.GetFileName(child);
                if (SkippedDirectories.Contains(name) || name.StartsWith(".lmm-delete", StringComparison.OrdinalIgnoreCase)) continue;
                pending.Enqueue(child);
            }
        }
    }

    private static IEnumerable<string> CandidateRoots(SqliteConnection connection, string imageRoot, bool hasStorageColumn = false)
    {
        if (!string.IsNullOrWhiteSpace(imageRoot)) yield return imageRoot;
        using var command = connection.CreateCommand();
        command.CommandText = hasStorageColumn
            ? "SELECT lf.FolderPath FROM LibraryFolders lf JOIN Libraries l ON l.Id=lf.LibraryId WHERE lf.IsEnabled=1 AND COALESCE(l.StorageType,'local')='local' LIMIT 16"
            : "SELECT FolderPath FROM LibraryFolders WHERE IsEnabled=1 LIMIT 16";
        using var reader = command.ExecuteReader();
        while (reader.Read()) yield return reader.GetString(0);
    }

    private static async Task<List<string>> ReadCachePathsAsync(SqliteConnection connection, int limit)
    {
        var paths = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CachePath FROM ImageCacheEntries LIMIT $limit";
        command.Parameters.AddWithValueSafe("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) paths.Add(reader.GetString(0));
        return paths;
    }

    private static List<string> CheckInvalidCaches(IReadOnlyList<string> paths, Stopwatch budget)
    {
        var result = new List<string>();
        foreach (string path in paths) {
            if (budget.ElapsedMilliseconds > FileSystemScanBudgetMs) break;
            if (!File.Exists(path)) result.Add(path);
        }
        return result;
    }

    private static async Task<HashSet<string>> ReadSetAsync(SqliteConnection connection, string sql)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand(); command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) if (!reader.IsDBNull(0)) result.Add(reader.GetString(0));
        return result;
    }

    private static Task<bool> ColumnExistsAsync(SqliteConnection connection, string table, string column) =>
        SqlitePriority.ColumnExistsAsync(connection, table, column);

    private static async Task<HashSet<long>> ReadLongSetAsync(SqliteConnection connection, string sql)
    {
        var result = new HashSet<long>();
        await using var command = connection.CreateCommand(); command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) if (!reader.IsDBNull(0)) result.Add(reader.GetInt64(0));
        return result;
    }

    private static Task<bool> TableExistsAsync(SqliteConnection connection, string table) =>
        SqlitePriority.TableExistsAsync(connection, table);

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static long DatabaseStamp(string path) => SqlitePriority.ComputeDatabaseTicksStamp(path);

    private static async Task<SqliteConnection> OpenAsync(string path)
    {
        SqliteConnection connection = await SqlitePriority.OpenReadOnlyAsync(path);
        MetadataHealthDefinition.RegisterMemoizedFileFunctions(connection);
        return connection;
    }
}
