using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record MovieMetadataEditorStateDto(
    long MovieId,
    string LibraryType,
    string? PrimaryFileName,
    string? PrimaryFilePath,
    string Code,
    string Title,
    string OriginalTitle,
    string ReleaseDate,
    int RuntimeMinutes,
    double ProviderRating,
    int UserRating,
    bool UserRatingSet,
    string Studio,
    string Director,
    string Series,
    string Publisher,
    string Description,
    IReadOnlyList<string> Actors,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> LockedFields,
    NfoEditorStatusDto Nfo);

public sealed record MovieMetadataEditorSaveCommand(
    string? Code,
    string? Title,
    string? OriginalTitle,
    string? ReleaseDate,
    int RuntimeMinutes,
    double? ProviderRating,
    int? UserRating,
    bool ClearUserRating,
    string? Studio,
    string? Director,
    string? Series,
    string? Publisher,
    string? Description,
    IReadOnlyList<string>? Actors,
    IReadOnlyList<string>? Genres,
    IReadOnlyList<string>? Tags,
    IReadOnlyList<string>? LockedFields,
    bool WriteNfo,
    string? NfoPolicy);

public sealed record MovieMetadataEditorSaveResult(
    bool Changed,
    string Message,
    IReadOnlyList<string> LockedFields,
    bool NfoWritten,
    string? NfoPath,
    string? NfoMessage);

public sealed record MovieMetadataFilenameParseResult(
    string Code,
    string Title,
    string ReleaseDate,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Tags);

public sealed record MovieMetadataNfoImportDraftDto(
    string Code,
    string Title,
    string OriginalTitle,
    string ReleaseDate,
    int RuntimeMinutes,
    double ProviderRating,
    string Studio,
    string Director,
    string Series,
    string Publisher,
    string Description,
    IReadOnlyList<string> Actors,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Tags);

public sealed record MovieMetadataNfoPreviewResult(string Xml, string? TargetPath);

public sealed class MovieMetadataEditorService(
    string databasePath,
    NfoService nfoService,
    IMovieNumberExtractor numberExtractor,
    AiMetadataService? aiService = null)
{
    private static readonly Regex IsoDatePattern = new(@"(?<!\d)((?:19|20)\d{2})[-_/.](0?[1-9]|1[0-2])[-_/.](0?[1-9]|[12]\d|3[01])(?!\d)", RegexOptions.Compiled);
    private static readonly Regex Resolution4KPattern = new(@"(?<![A-Za-z0-9])(4K|2160P|UHD)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VrPattern = new(@"(?<![A-Za-z0-9])(VR|3D)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static readonly HashSet<string> AllowedLockFields = new([
        "Code",
        "Title",
        "OriginalTitle",
        "Description",
        "ReleaseDate",
        "DurationSeconds",
        "ProviderRating",
        "Actors",
        "Genres",
        "Director",
        "Series",
        "Studio",
    ], StringComparer.OrdinalIgnoreCase);

    public async Task<MovieMetadataEditorStateDto> ReadStateAsync(long movieId, CancellationToken cancellationToken = default)
    {
        if (movieId <= 0) throw new ArgumentException("影片 ID 无效。", nameof(movieId));

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        MovieRow movie = await ReadMovieRowAsync(connection, movieId, cancellationToken)
            ?? throw new KeyNotFoundException("影片不存在。");

        (string libraryType, string? primaryFileName, string? primaryFilePath) = await ReadPrimaryFileInfoAsync(connection, movieId, cancellationToken);
        (int userRating, bool userRatingSet) = await ReadUserRatingAsync(connection, movieId, cancellationToken);

        string studio = await ReadStudioRelationAsync(connection, movieId, "Studio", cancellationToken)
            ?? await FirstNamedAsync(connection, "SELECT e.Name FROM Studios e JOIN MovieStudios r ON r.StudioId=e.Id WHERE r.MovieId=$id ORDER BY e.Name LIMIT 1", movieId, cancellationToken)
            ?? string.Empty;
        string publisher = await ReadStudioRelationAsync(connection, movieId, "Publisher", cancellationToken) ?? string.Empty;
        string director = await TableExistsAsync(connection, "Directors", cancellationToken) && await TableExistsAsync(connection, "MovieDirectors", cancellationToken)
            ? await FirstNamedAsync(connection, "SELECT e.Name FROM Directors e JOIN MovieDirectors r ON r.DirectorId=e.Id WHERE r.MovieId=$id ORDER BY e.Name LIMIT 1", movieId, cancellationToken) ?? string.Empty
            : string.Empty;
        string series = await FirstNamedAsync(connection, "SELECT e.Name FROM Series e JOIN MovieSeries r ON r.SeriesId=e.Id WHERE r.MovieId=$id ORDER BY r.SortOrder,e.Name LIMIT 1", movieId, cancellationToken) ?? string.Empty;

        IReadOnlyList<string> actors = await ReadNameListAsync(connection, "SELECT e.Name FROM Actors e JOIN MovieActors r ON r.ActorId=e.Id WHERE r.MovieId=$id ORDER BY r.SortOrder,e.Id", movieId, cancellationToken);
        IReadOnlyList<string> genres = await ReadNameListAsync(connection, "SELECT e.Name FROM Genres e JOIN MovieGenres r ON r.GenreId=e.Id WHERE r.MovieId=$id ORDER BY e.Name", movieId, cancellationToken);
        IReadOnlyList<string> tags = await ReadNameListAsync(connection, "SELECT e.Name FROM Tags e JOIN MovieTags r ON r.TagId=e.Id WHERE r.MovieId=$id AND e.Name NOT IN ('五星','四星','三星','二星','一星') ORDER BY e.Name", movieId, cancellationToken);
        HashSet<string> locked = await MovieManualEditLocks.ReadLockedFieldsAsync(connection, null, movieId, cancellationToken);
        NfoEditorStatusDto nfoStatus = await nfoService.ReadEditorStatusAsync(movieId, cancellationToken);

        return new(
            movieId,
            libraryType,
            primaryFileName,
            primaryFilePath,
            movie.Code ?? string.Empty,
            movie.Title ?? string.Empty,
            movie.OriginalTitle ?? string.Empty,
            movie.ReleaseDate ?? string.Empty,
            movie.DurationSeconds > 0 ? Math.Max(1, (int)Math.Round(movie.DurationSeconds / 60.0)) : 0,
            movie.ProviderRating ?? 0,
            userRating,
            userRatingSet,
            studio,
            director,
            series,
            publisher,
            movie.Description ?? string.Empty,
            actors,
            genres,
            tags,
            locked.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            nfoStatus);
    }

    public async Task<MovieMetadataFilenameParseResult> ParseFromFilenameAsync(long movieId, CancellationToken cancellationToken = default)
    {
        if (movieId <= 0) throw new ArgumentException("影片 ID 无效。", nameof(movieId));

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        if (!await MovieExistsAsync(connection, null, movieId, cancellationToken))
            throw new KeyNotFoundException("影片不存在。");

        (_, string? fileName, string? filePath) = await ReadPrimaryFileInfoAsync(connection, movieId, cancellationToken);
        string source = !string.IsNullOrWhiteSpace(fileName)
            ? fileName
            : Path.GetFileName(filePath ?? string.Empty);
        if (string.IsNullOrWhiteSpace(source))
            throw new InvalidOperationException("当前影片没有可解析的文件名。");

        string stem = Path.GetFileNameWithoutExtension(source);
        MovieNumberExtractionResult extracted = numberExtractor.Extract(source);
        string code = !string.IsNullOrWhiteSpace(extracted.NormalizedNumber)
            ? extracted.NormalizedNumber
            : string.Empty;

        string releaseDate = string.Empty;
        Match dateMatch = IsoDatePattern.Match(stem);
        if (dateMatch.Success) {
            if (int.TryParse(dateMatch.Groups[1].Value, out int y)
                && int.TryParse(dateMatch.Groups[2].Value, out int m)
                && int.TryParse(dateMatch.Groups[3].Value, out int d)
                && DateOnly.TryParse($"{y:0000}-{m:00}-{d:00}", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed))
                releaseDate = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        string? folderHint = FilenameSuffixTagService.ExtractDedicatedFolderHint(filePath);
        IReadOnlyList<(string Tag, string Category)> detected = FilenameSuffixTagService.DetectTags(filePath ?? source, folderHint);
        var genres = new List<string>();
        var tags = new List<string>();
        foreach ((string tag, _) in detected) {
            if (!genres.Contains(tag, StringComparer.OrdinalIgnoreCase)) genres.Add(tag);
            if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) tags.Add(tag);
        }
        if (Resolution4KPattern.IsMatch(stem) && !genres.Contains("4K", StringComparer.OrdinalIgnoreCase))
            genres.Add("4K");
        if (VrPattern.IsMatch(stem) && !genres.Contains("VR", StringComparer.OrdinalIgnoreCase))
            genres.Add("VR");

        string cleanedTitle = stem.Replace('_', ' ').Trim();
        if (cleanedTitle.Length == 0) cleanedTitle = stem;

        if (aiService is not null && (string.IsNullOrWhiteSpace(code) || extracted.Confidence < 0.75)) {
            string? folderName = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFileName(Path.GetDirectoryName(filePath));
            AiNumberGuessResult? guess = await aiService.TryGuessNumberFromFilenameAsync(source, folderName, 0, cancellationToken).ConfigureAwait(false);
            if (guess is not null) {
                if (!string.IsNullOrWhiteSpace(guess.Code) && (string.IsNullOrWhiteSpace(code) || guess.Confidence >= 0.7))
                    code = guess.Code;
                if (!string.IsNullOrWhiteSpace(guess.CleanTitle) && (string.IsNullOrWhiteSpace(cleanedTitle) || guess.Confidence >= 0.7))
                    cleanedTitle = guess.CleanTitle;
            }
        }

        return new(code, cleanedTitle, releaseDate, genres, tags);
    }

    public async Task<MovieMetadataNfoImportDraftDto> ReadFromNfoAsync(long movieId, CancellationToken cancellationToken = default)
    {
        if (movieId <= 0) throw new ArgumentException("影片 ID 无效。", nameof(movieId));

        NfoData? parsed = await nfoService.TryReadExistingNfoAsync(movieId, cancellationToken);
        if (parsed is null) throw new KeyNotFoundException("当前影片旁或数据库记录中没有可读取的 .nfo 文件。");

        return new(
            parsed.Code ?? string.Empty,
            parsed.Title ?? string.Empty,
            parsed.OriginalTitle ?? string.Empty,
            NormalizeOptionalDate(parsed.ReleaseDate, throwOnInvalid: false) ?? string.Empty,
            parsed.RuntimeMinutes is > 0 ? parsed.RuntimeMinutes.Value : 0,
            parsed.Rating is >= 0 and <= 10 ? Math.Round(parsed.Rating.Value, 1) : 0,
            parsed.Studio ?? string.Empty,
            parsed.Director ?? string.Empty,
            parsed.Series.FirstOrDefault() ?? string.Empty,
            parsed.Publisher ?? string.Empty,
            parsed.Plot ?? string.Empty,
            parsed.Actors.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            parsed.Genres.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            parsed.Tags.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public async Task<MovieMetadataNfoPreviewResult> RenderNfoPreviewAsync(
        long movieId,
        MovieMetadataEditorSaveCommand command,
        CancellationToken cancellationToken = default)
    {
        if (movieId <= 0) throw new ArgumentException("影片 ID 无效。", nameof(movieId));

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        NfoData currentDbNfo = await nfoService.ReadMovieNfoDataAsync(connection, movieId, cancellationToken);
        NfoEditorStatusDto status = await nfoService.ReadEditorStatusAsync(movieId, cancellationToken);
        NfoSettingsDto settings = await nfoService.ReadSettingsAsync(cancellationToken);

        string code = CleanText(command.Code) ?? string.Empty;
        string? title = CleanText(command.Title);
        string? originalTitle = CleanText(command.OriginalTitle);
        string? description = CleanText(command.Description);
        string? releaseDate = NormalizeOptionalDate(command.ReleaseDate, throwOnInvalid: false);
        int? runtime = command.RuntimeMinutes > 0 ? command.RuntimeMinutes : null;
        double? rating = command.ProviderRating is > 0 and <= 10 ? Math.Round(command.ProviderRating.Value, 1) : null;
        string? director = CleanText(command.Director);
        string? studio = CleanText(command.Studio);
        string? publisher = CleanText(command.Publisher);
        string? series = CleanText(command.Series);

        NfoData previewData = new(
            code,
            title,
            originalTitle,
            description,
            rating,
            releaseDate,
            runtime,
            director,
            studio,
            publisher,
            currentDbNfo.Country,
            CleanList(command.Actors),
            CleanList(command.Tags),
            CleanList(command.Genres),
            series is null ? [] : [series],
            [],
            "LocalMediaManager",
            movieId.ToString(CultureInfo.InvariantCulture)) {
            PosterPath = currentDbNfo.PosterPath,
            FanartPath = currentDbNfo.FanartPath,
            ActorImagePaths = currentDbNfo.ActorImagePaths,
        };

        string xml = nfoService.RenderPreviewXml(previewData, settings.IncludeImages);
        string? targetPath = status.TargetPath;
        if (!string.IsNullOrWhiteSpace(targetPath)) {
            string policy = (command.NfoPolicy ?? string.Empty).Trim().ToLowerInvariant();
            bool isProtectedUser = status.HasNfo && (status.Ownership != "LMM" || status.Locked);
            if (isProtectedUser && (policy == "separate" || (policy != "overwrite" && settings.ExportPolicy == "SeparateFile"))) {
                targetPath = Path.Combine(Path.GetDirectoryName(targetPath)!, Path.GetFileNameWithoutExtension(targetPath) + ".lmm.nfo");
            }
        }
        return new(xml, targetPath);
    }

    public async Task<MovieMetadataEditorSaveResult> SaveAsync(
        long movieId,
        MovieMetadataEditorSaveCommand command,
        CancellationToken cancellationToken = default)
    {
        if (movieId <= 0) throw new ArgumentException("影片 ID 无效。", nameof(movieId));
        ArgumentNullException.ThrowIfNull(command);

        string? code = CleanText(command.Code);
        string? title = CleanText(command.Title);
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(code))
            throw new ArgumentException("请至少填写影片标题或番号。");

        string? originalTitle = CleanText(command.OriginalTitle);
        string? releaseDate = NormalizeOptionalDate(command.ReleaseDate, throwOnInvalid: true);
        if (command.RuntimeMinutes < 0 || command.RuntimeMinutes > 1440)
            throw new ArgumentOutOfRangeException(nameof(command.RuntimeMinutes), "时长必须在 0 到 1440 分钟之间。");
        int durationSeconds = command.RuntimeMinutes > 0 ? command.RuntimeMinutes * 60 : 0;

        double? providerRating = command.ProviderRating is > 0
            ? (command.ProviderRating.Value <= 10 ? Math.Round(command.ProviderRating.Value, 1) : throw new ArgumentOutOfRangeException(nameof(command.ProviderRating), "来源评分必须在 0 到 10 之间。"))
            : null;
        if (command.UserRating is < 1 or > 5)
            throw new ArgumentOutOfRangeException(nameof(command.UserRating), "个人评分必须是 1 到 5 的整数星。");

        string? studio = CleanText(command.Studio);
        string? director = CleanText(command.Director);
        string? series = CleanText(command.Series);
        string? publisher = CleanText(command.Publisher);
        string? description = CleanText(command.Description);
        string[] actors = CleanList(command.Actors);
        string[] genres = CleanList(command.Genres);
        string[] tags = CleanList(command.Tags);
        string[] lockedFields = CleanLockedFields(command.LockedFields)
            .Where(field => field switch
            {
                "Code" => !string.IsNullOrWhiteSpace(code),
                "Title" => !string.IsNullOrWhiteSpace(title),
                "OriginalTitle" => !string.IsNullOrWhiteSpace(originalTitle),
                "ReleaseDate" => !string.IsNullOrWhiteSpace(releaseDate),
                "DurationSeconds" => durationSeconds > 0,
                "ProviderRating" => providerRating is > 0,
                "Studio" => !string.IsNullOrWhiteSpace(studio) || !string.IsNullOrWhiteSpace(publisher),
                "Director" => !string.IsNullOrWhiteSpace(director),
                "Series" => !string.IsNullOrWhiteSpace(series),
                "Description" => !string.IsNullOrWhiteSpace(description),
                "Actors" => actors.Length > 0,
                "Genres" => genres.Length > 0,
                _ => true,
            })
            .ToArray();

        using IDisposable foreground = SqlitePriority.EnterForeground();
        string[] savedLocks;
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken)) {
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            using var diagnostics = SqliteLockDiagnostics.Begin("MovieMetadataEditor", nameof(SaveAsync), null, movieId, transaction);

            MovieRow before = await ReadMovieRowAsync(connection, movieId, cancellationToken, transaction)
                ?? throw new KeyNotFoundException("影片不存在。");

            string at = Now();
            await ExecuteAsync(connection, transaction, """
                UPDATE Movies
                   SET Code=$code,
                       Title=$title,
                       OriginalTitle=$original,
                       ReleaseDate=$release,
                       DurationSeconds=$duration,
                       Description=$description,
                       ProviderRating=$rating,
                       UpdatedAt=$at
                 WHERE Id=$id
                """, cancellationToken,
                ("$code", code),
                ("$title", title),
                ("$original", originalTitle),
                ("$release", releaseDate),
                ("$duration", durationSeconds),
                ("$description", description),
                ("$rating", providerRating),
                ("$at", at),
                ("$id", movieId));

            await SyncTagsAsync(connection, transaction, movieId, tags, at, cancellationToken);

            if (command.ClearUserRating || command.UserRating.HasValue) {
                int? targetRating = command.ClearUserRating ? null : command.UserRating;
                await ProductWriter.UpdateRatingStateAsync(connection, transaction, movieId, targetRating);
                await ProductWriter.SyncRatingTagAsync(connection, transaction, movieId, targetRating);
            }

            await SyncSingleStudioAsync(connection, transaction, movieId, studio, "Studio", at, cancellationToken);
            await SyncSingleStudioAsync(connection, transaction, movieId, publisher, "Publisher", at, cancellationToken);
            if (await TableExistsAsync(connection, "Directors", cancellationToken, transaction)
                && await TableExistsAsync(connection, "MovieDirectors", cancellationToken, transaction)) {
                await ExecuteAsync(connection, transaction, "DELETE FROM MovieDirectors WHERE MovieId=$id", cancellationToken, ("$id", movieId));
                if (director is not null) {
                    long directorId = await EnsureNamedAsync(connection, transaction, "Directors", director, cancellationToken);
                    await ExecuteAsync(connection, transaction, "INSERT OR IGNORE INTO MovieDirectors(MovieId,DirectorId) VALUES($movie,$director)",
                        cancellationToken, ("$movie", movieId), ("$director", directorId));
                }
            }

            await ExecuteAsync(connection, transaction, "DELETE FROM MovieSeries WHERE MovieId=$id", cancellationToken, ("$id", movieId));
            if (series is not null) {
                long seriesId = await EnsureNamedAsync(connection, transaction, "Series", series, cancellationToken);
                await ExecuteAsync(connection, transaction, "INSERT OR IGNORE INTO MovieSeries(MovieId,SeriesId,SortOrder) VALUES($movie,$series,0)",
                    cancellationToken, ("$movie", movieId), ("$series", seriesId));
            }

            var existingMovieActorIds = new HashSet<long>();
            if (await TableExistsAsync(connection, "MovieActors", cancellationToken, transaction)) {
                await using SqliteCommand actorCmd = connection.CreateCommand();
                actorCmd.Transaction = transaction;
                actorCmd.CommandText = "SELECT ActorId FROM MovieActors WHERE MovieId=$id";
                actorCmd.Parameters.AddWithValueSafe("$id", movieId);
                await using SqliteDataReader actorReader = await actorCmd.ExecuteReaderAsync(cancellationToken);
                while (await actorReader.ReadAsync(cancellationToken))
                    existingMovieActorIds.Add(actorReader.GetInt64(0));
            }
            await ExecuteAsync(connection, transaction, "DELETE FROM MovieActors WHERE MovieId=$id", cancellationToken, ("$id", movieId));
            bool isNonStandardMovie = await IsNonStandardCustomMovieAsync(connection, transaction, movieId, code, cancellationToken);
            int sortOrder = 0;
            foreach (string actorName in actors) {
                long actorId = await EnsureActorAsync(connection, transaction, actorName, at, cancellationToken, existingMovieActorIds, isNonStandardMovie);
                await ExecuteAsync(connection, transaction,
                    "INSERT OR IGNORE INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES($movie,$actor,'',$order)",
                    cancellationToken, ("$movie", movieId), ("$actor", actorId), ("$order", sortOrder++));
            }

            await ExecuteAsync(connection, transaction, "DELETE FROM MovieGenres WHERE MovieId=$id", cancellationToken, ("$id", movieId));
            foreach (string genre in genres) {
                long genreId = await EnsureNamedAsync(connection, transaction, "Genres", genre, cancellationToken);
                await ExecuteAsync(connection, transaction, "INSERT OR IGNORE INTO MovieGenres(MovieId,GenreId) VALUES($movie,$genre)",
                    cancellationToken, ("$movie", movieId), ("$genre", genreId));
            }

            if (await TableExistsAsync(connection, "MovieManualEdits", cancellationToken, transaction)) {
                await ExecuteAsync(connection, transaction, "DELETE FROM MovieManualEdits WHERE MovieId=$id", cancellationToken, ("$id", movieId));
                foreach (string field in lockedFields) {
                    await ExecuteAsync(connection, transaction,
                        "INSERT OR REPLACE INTO MovieManualEdits(MovieId,FieldName,UpdatedAt) VALUES($movie,$field,$at)",
                        cancellationToken, ("$movie", movieId), ("$field", field), ("$at", at));
                }
            }

            object afterSnapshot = new {
                Code = code,
                Title = title,
                OriginalTitle = originalTitle,
                ReleaseDate = releaseDate,
                DurationSeconds = durationSeconds,
                ProviderRating = providerRating,
                Studio = studio,
                Publisher = publisher,
                Director = director,
                Series = series,
                Actors = actors,
                Genres = genres,
                Tags = tags,
                LockedFields = lockedFields,
            };
            await ExecuteAsync(connection, transaction,
                "INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt) VALUES('MetadataEditorSave','Movie',$id,$before,$after,$at)",
                cancellationToken,
                ("$id", movieId),
                ("$before", JsonSerializer.Serialize(before)),
                ("$after", JsonSerializer.Serialize(afterSnapshot)),
                ("$at", at));

            await transaction.CommitAsync(cancellationToken);
            diagnostics?.Complete("commit");
            savedLocks = lockedFields;
        }

        SmartOrganizationReader.Invalidate(databasePath);
        LibraryCacheVersion.BumpMetadata(databasePath);

        if (!command.WriteNfo || string.Equals(command.NfoPolicy, "none", StringComparison.OrdinalIgnoreCase)) {
            return new(true, "元数据已保存到数据库。", savedLocks, false, null, null);
        }

        string effectivePolicy = string.IsNullOrWhiteSpace(command.NfoPolicy) ? "auto" : command.NfoPolicy!;
        try {
            NfoMutationResult nfoResult = await nfoService.WriteFromEditorAsync(movieId, effectivePolicy, cancellationToken);
            string msg = nfoResult.Changed
                ? $"元数据已保存，并{nfoResult.Message}"
                : $"元数据已保存（{nfoResult.Message}）";
            return new(true, msg, savedLocks, nfoResult.Changed, nfoResult.Path, nfoResult.Message);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) {
            return new(true, $"元数据已保存到数据库，但写入 NFO 失败：{error.Message}", savedLocks, false, null, error.Message);
        }
    }

    private async Task SyncSingleStudioAsync(SqliteConnection connection, SqliteTransaction transaction, long movieId,
        string? name, string relationType, string at, CancellationToken token)
    {
        await ExecuteAsync(connection, transaction,
            "DELETE FROM MovieStudios WHERE MovieId=$id AND RelationType=$rel",
            token, ("$id", movieId), ("$rel", relationType));
        if (name is null) return;
        long studioId = await EnsureNamedAsync(connection, transaction, "Studios", name, token);
        await ExecuteAsync(connection, transaction,
            "INSERT OR IGNORE INTO MovieStudios(MovieId,StudioId,RelationType) VALUES($movie,$studio,$rel)",
            token, ("$movie", movieId), ("$studio", studioId), ("$rel", relationType));
        _ = at;
    }

    private async Task SyncTagsAsync(SqliteConnection connection, SqliteTransaction transaction, long movieId,
        IReadOnlyList<string> desiredTags, string at, CancellationToken token)
    {
        var previousTagIds = new HashSet<long>();
        await using (SqliteCommand q = connection.CreateCommand()) {
            q.Transaction = transaction;
            q.CommandText = "SELECT TagId FROM MovieTags WHERE MovieId=$id";
            q.Parameters.AddWithValueSafe("$id", movieId);
            await using SqliteDataReader r = await q.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) previousTagIds.Add(r.GetInt64(0));
        }

        var desiredTagIds = new HashSet<long>();
        bool hasCategoryId = await HasColumnAsync(connection, "Tags", "CategoryId", token, transaction);
        long defaultCategoryId = hasCategoryId
            ? await ScalarLongAsync(connection, transaction, "SELECT COALESCE((SELECT Id FROM TagCategories ORDER BY SortOrder,Id LIMIT 1), 0)", token)
            : 0;

        foreach (string tagName in desiredTags) {
            long tagId = await EnsureTagAsync(connection, transaction, tagName, hasCategoryId, defaultCategoryId, at, token);
            desiredTagIds.Add(tagId);
        }

        await ExecuteAsync(connection, transaction,
            "DELETE FROM MovieTags WHERE MovieId=$id AND TagId NOT IN (SELECT Id FROM Tags WHERE Name IN ('五星','四星','三星','二星','一星'))",
            token, ("$id", movieId));
        bool hasExclusions = await TableExistsAsync(connection, "MovieTagExclusions", token, transaction);

        foreach (long tagId in desiredTagIds) {
            await ExecuteAsync(connection, transaction,
                "INSERT OR IGNORE INTO MovieTags(MovieId,TagId,CreatedAt) VALUES($movie,$tag,$at)",
                token, ("$movie", movieId), ("$tag", tagId), ("$at", at));
            if (hasExclusions) {
                await ExecuteAsync(connection, transaction,
                    "DELETE FROM MovieTagExclusions WHERE MovieId=$movie AND TagId=$tag",
                    token, ("$movie", movieId), ("$tag", tagId));
            }
        }

        if (hasExclusions) {
            foreach (long removedId in previousTagIds.Where(id => !desiredTagIds.Contains(id))) {
                bool isRating = await ScalarLongAsync(connection, transaction,
                    "SELECT CASE WHEN Name IN ('五星','四星','三星','二星','一星') THEN 1 ELSE 0 END FROM Tags WHERE Id=$id",
                    token, ("$id", removedId)) == 1;
                if (!isRating) {
                    await ExecuteAsync(connection, transaction,
                        "INSERT OR REPLACE INTO MovieTagExclusions(MovieId,TagId,CreatedAt) VALUES($movie,$tag,$at)",
                        token, ("$movie", movieId), ("$tag", removedId), ("$at", at));
                }
            }
        }

        long[] touchedIds = previousTagIds.Union(desiredTagIds).ToArray();
        if (touchedIds.Length > 0 && await TableExistsAsync(connection, "TagSortCache", token, transaction)) {
            await ExecuteAsync(connection, transaction,
                "DELETE FROM TagSortCache WHERE TagId IN (SELECT value FROM json_each($ids))",
                token, ("$ids", JsonSerializer.Serialize(touchedIds)));
        }
    }

    private static async Task<long> EnsureTagAsync(SqliteConnection connection, SqliteTransaction transaction,
        string name, bool hasCategoryId, long defaultCategoryId, string at, CancellationToken token)
    {
        string normalized = Normalize(name);
        long existing = await ScalarLongAsync(connection, transaction,
            "SELECT COALESCE(MAX(Id),0) FROM Tags WHERE NormalizedName=$name", token, ("$name", normalized));
        if (existing > 0) return existing;

        if (hasCategoryId && defaultCategoryId > 0) {
            return await InsertIdAsync(connection, transaction, """
                INSERT INTO Tags(Name,NormalizedName,Source,CategoryId,CreatedAt,UpdatedAt)
                VALUES($name,$normalized,'User',$category,$at,$at); SELECT last_insert_rowid();
                """, token, ("$name", name), ("$normalized", normalized), ("$category", defaultCategoryId), ("$at", at));
        }
        return await InsertIdAsync(connection, transaction, """
            INSERT INTO Tags(Name,NormalizedName,Source,CreatedAt,UpdatedAt)
            VALUES($name,$normalized,'User',$at,$at); SELECT last_insert_rowid();
            """, token, ("$name", name), ("$normalized", normalized), ("$at", at));
    }

    private static async Task<bool> IsNonStandardCustomMovieAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long movieId,
        string? code,
        CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(code))
            return false;
        if (!await TableExistsAsync(connection, "MediaFiles", token, transaction)
            || !await TableExistsAsync(connection, "Libraries", token, transaction))
            return false;

        bool hasLibType = await HasColumnAsync(connection, "Libraries", "LibraryType", token, transaction);
        bool hasIsFolder = await HasColumnAsync(connection, "Libraries", "IsFolder", token, transaction);
        bool hasIsReadOnly = await HasColumnAsync(connection, "Libraries", "IsReadOnlySidecar", token, transaction);
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);

        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            SELECT {libTypeExpr}
              FROM MediaFiles mf
              JOIN Libraries l ON l.Id = mf.LibraryId
             WHERE mf.MovieId=$movie AND mf.IsPrimary=1 AND mf.MediaType='Video'
             LIMIT 1
            """;
        cmd.Parameters.AddWithValueSafe("$movie", movieId);
        string? libType = Convert.ToString(await cmd.ExecuteScalarAsync(token));
        return string.Equals(libType, "Local", StringComparison.OrdinalIgnoreCase)
            || string.Equals(libType, "Folder", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<long> EnsureActorAsync(SqliteConnection connection, SqliteTransaction transaction,
        string rawName, string at, CancellationToken token, IReadOnlyCollection<long>? preferredMovieActorIds = null,
        bool createAsCustomActor = false)
    {
        string name = rawName.Trim();
        string normalized = Normalize(name);
        bool hasSourceCol = await HasColumnAsync(connection, "Actors", "Source", token, transaction);
        bool hasCategoryCol = await HasColumnAsync(connection, "Actors", "CategoryId", token, transaction);
        long existingId = await ActorCatalogService.ResolveExistingActorForSyncAsync(
            connection, transaction, name, preferredMovieActorIds, token);
        if (existingId > 0) return existingId;

        if (createAsCustomActor && hasSourceCol && hasCategoryCol) {
            long catId = await ScalarLongAsync(connection, transaction,
                "SELECT COALESCE((SELECT Id FROM ActorCategories ORDER BY SortOrder,Id LIMIT 1), 0)", token);
            if (catId > 0) {
                return await InsertIdAsync(connection, transaction, """
                    INSERT INTO Actors(Name,NormalizedName,SortName,LegacySource,Source,CategoryId,CreatedAt,UpdatedAt)
                    VALUES($name,$normalized,$name,'Manual','User',$category,$at,$at); SELECT last_insert_rowid();
                    """, token, ("$name", name), ("$normalized", normalized), ("$category", catId), ("$at", at));
            }
        }
        if (hasSourceCol) {
            return await InsertIdAsync(connection, transaction, """
                INSERT INTO Actors(Name,NormalizedName,SortName,LegacySource,Source,CreatedAt,UpdatedAt)
                VALUES($name,$normalized,$name,'Manual','Scraper',$at,$at); SELECT last_insert_rowid();
                """, token, ("$name", name), ("$normalized", normalized), ("$at", at));
        }
        return await InsertIdAsync(connection, transaction, """
            INSERT INTO Actors(Name,NormalizedName,SortName,LegacySource,CreatedAt,UpdatedAt)
            VALUES($name,$normalized,$name,'Manual',$at,$at); SELECT last_insert_rowid();
            """, token, ("$name", name), ("$normalized", normalized), ("$at", at));
    }

    private static async Task<long> EnsureNamedAsync(SqliteConnection connection, SqliteTransaction transaction,
        string table, string value, CancellationToken token)
    {
        string name = value.Trim();
        string normalized = Normalize(name);
        long existing = await ScalarLongAsync(connection, transaction,
            $"SELECT COALESCE(MAX(Id),0) FROM {table} WHERE NormalizedName=$name", token, ("$name", normalized));
        if (existing > 0) return existing;

        (string columns, string values) = table switch {
            "Studios" => ("Name,NormalizedName,Description", "$name,$normalized,NULL"),
            "Series" => ("Name,NormalizedName,Description,ExternalId", "$name,$normalized,NULL,NULL"),
            _ => ("Name,NormalizedName", "$name,$normalized"),
        };
        return await InsertIdAsync(connection, transaction,
            $"INSERT INTO {table}({columns}) VALUES({values}); SELECT last_insert_rowid();",
            token, ("$name", name), ("$normalized", normalized));
    }

    private static string[] CleanLockedFields(IReadOnlyList<string>? fields)
    {
        if (fields is null || fields.Count == 0) return [];
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in fields) {
            string trimmed = raw?.Trim() ?? string.Empty;
            if (trimmed.Length == 0) continue;
            string canonical = trimmed switch {
                "Duration" or "DurationSeconds" => "DurationSeconds",
                "Rating" or "ProviderRating" => "ProviderRating",
                _ => trimmed,
            };
            if (!AllowedLockFields.Contains(canonical)) continue;
            string exact = AllowedLockFields.First(x => string.Equals(x, canonical, StringComparison.OrdinalIgnoreCase));
            if (seen.Add(exact)) result.Add(exact);
        }
        return result.ToArray();
    }

    private static string? CleanText(string? value)
    {
        string trimmed = value?.Trim() ?? string.Empty;
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string[] CleanList(IReadOnlyList<string>? items)
    {
        if (items is null || items.Count == 0) return [];
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in items) {
            string trimmed = raw?.Trim() ?? string.Empty;
            if (trimmed.Length > 0 && seen.Add(trimmed)) list.Add(trimmed);
        }
        return list.ToArray();
    }

    private static string? NormalizeOptionalDate(string? raw, bool throwOnInvalid)
    {
        string trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) return null;
        string normalized = trimmed.Replace('/', '-');
        if (DateOnly.TryParseExact(normalized, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly exact)
            || DateOnly.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.None, out exact))
            return exact.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (throwOnInvalid) throw new ArgumentException($"发行日期格式无效（需 YYYY-MM-DD）：{trimmed}");
        return null;
    }

    private static async Task<(string LibraryType, string? FileName, string? FilePath)> ReadPrimaryFileInfoAsync(
        SqliteConnection connection, long movieId, CancellationToken token)
    {
        bool hasLibraryType = await HasColumnAsync(connection, "Libraries", "LibraryType", token);
        bool hasIsFolder = await HasColumnAsync(connection, "Libraries", "IsFolder", token);
        bool hasIsReadOnlySidecar = await HasColumnAsync(connection, "Libraries", "IsReadOnlySidecar", token);
        string libCol = hasLibraryType ? ",l.LibraryType" : ",NULL";
        string folderCol = hasIsFolder ? ",COALESCE(l.IsFolder,0)" : ",0";
        string readOnlyCol = hasIsReadOnlySidecar ? ",COALESCE(l.IsReadOnlySidecar,0)" : ",0";
        string join = (hasLibraryType || hasIsFolder || hasIsReadOnlySidecar) ? " LEFT JOIN Libraries l ON l.Id=f.LibraryId" : string.Empty;

        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT f.FileName,f.FilePath{libCol}{folderCol}{readOnlyCol} FROM MediaFiles f{join} WHERE f.MovieId=$id ORDER BY f.IsPrimary DESC,f.Id LIMIT 1";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return ("Standard", null, null);
        string? fileName = reader.IsDBNull(0) ? null : reader.GetString(0);
        string? filePath = reader.IsDBNull(1) ? null : reader.GetString(1);
        string? libType = reader.IsDBNull(2) ? null : reader.GetString(2);
        bool isFolder = !reader.IsDBNull(3) && reader.GetInt64(3) == 1;
        bool isReadOnlySidecar = !reader.IsDBNull(4) && reader.GetInt64(4) == 1;
        string resolved = MediaLibraryType.ResolveEffectiveTypeName(libType, isFolder, isReadOnlySidecar);
        return (resolved, fileName, filePath);
    }

    private static async Task<(int UserRating, bool UserRatingSet)> ReadUserRatingAsync(
        SqliteConnection connection, long movieId, CancellationToken token)
    {
        bool hasCol = await HasColumnAsync(connection, "UserMovieState", "HasUserRating", token);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = hasCol
            ? "SELECT COALESCE(UserRating,0),COALESCE(HasUserRating,0) FROM UserMovieState WHERE MovieId=$id"
            : "SELECT COALESCE(UserRating,0),CASE WHEN COALESCE(UserRating,0)>0 THEN 1 ELSE 0 END FROM UserMovieState WHERE MovieId=$id";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return (0, false);
        double rating = reader.GetDouble(0);
        bool hasRating = reader.GetInt64(1) == 1 && rating is >= 1 and <= 5;
        return hasRating ? ((int)Math.Round(rating), true) : (0, false);
    }

    private static async Task<string?> ReadStudioRelationAsync(SqliteConnection connection, long movieId, string relationType, CancellationToken token)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT e.Name FROM Studios e JOIN MovieStudios r ON r.StudioId=e.Id WHERE r.MovieId=$id AND r.RelationType=$rel ORDER BY e.Name LIMIT 1";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        cmd.Parameters.AddWithValueSafe("$rel", relationType);
        return (await cmd.ExecuteScalarAsync(token))?.ToString();
    }

    private static async Task<MovieRow?> ReadMovieRowAsync(SqliteConnection connection, long movieId, CancellationToken token, SqliteTransaction? transaction = null)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT Code,Title,OriginalTitle,Description,ReleaseDate,DurationSeconds,ProviderRating FROM Movies WHERE Id=$id";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token)) return null;
        return new(
            r.IsDBNull(0) ? null : r.GetString(0),
            r.IsDBNull(1) ? null : r.GetString(1),
            r.IsDBNull(2) ? null : r.GetString(2),
            r.IsDBNull(3) ? null : r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4),
            r.GetInt32(5),
            r.IsDBNull(6) ? null : r.GetDouble(6));
    }

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath, Mode = mode, Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, mode, token);
        return connection;
    }

    private static async Task<bool> MovieExistsAsync(SqliteConnection c, SqliteTransaction? tx, long movieId, CancellationToken token) =>
        await ScalarLongAsync(c, tx, "SELECT COUNT(*) FROM Movies WHERE Id=$id", token, ("$id", movieId)) > 0;

    private static async Task<string?> FirstNamedAsync(SqliteConnection c, string sql, long movieId, CancellationToken token)
    {
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        return (await cmd.ExecuteScalarAsync(token))?.ToString();
    }

    private static async Task<IReadOnlyList<string>> ReadNameListAsync(SqliteConnection c, string sql, long movieId, CancellationToken token)
    {
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        var values = new List<string>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) values.Add(reader.GetString(0));
        return values;
    }

    private static Task<bool> TableExistsAsync(SqliteConnection c, string table, CancellationToken token, SqliteTransaction? tx = null) =>
        SqlitePriority.TableExistsAsync(c, table, token, tx);

    private static Task<bool> HasColumnAsync(SqliteConnection c, string table, string col, CancellationToken token, SqliteTransaction? tx = null) =>
        SqlitePriority.ColumnExistsAsync(c, table, col, token, tx);

    private static async Task ExecuteAsync(SqliteConnection c, SqliteTransaction tx, string sql, CancellationToken token, params (string, object?)[] p)
    {
        SqliteLockDiagnostics.ObserveSql(tx, sql, "metadata-editor");
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in p) cmd.Parameters.AddWithValueSafe(n, v ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static async Task<long> InsertIdAsync(SqliteConnection c, SqliteTransaction tx, string sql, CancellationToken token, params (string, object?)[] p)
    {
        SqliteLockDiagnostics.ObserveSql(tx, sql, "metadata-editor");
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in p) cmd.Parameters.AddWithValueSafe(n, v ?? DBNull.Value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token) ?? 0L);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection c, SqliteTransaction? tx, string sql, CancellationToken token, params (string, object?)[] p)
    {
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in p) cmd.Parameters.AddWithValueSafe(n, v ?? DBNull.Value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token) ?? 0L);
    }

    private static string Normalize(string value) => string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    private sealed record MovieRow(
        string? Code,
        string? Title,
        string? OriginalTitle,
        string? Description,
        string? ReleaseDate,
        int DurationSeconds,
        double? ProviderRating);
}
