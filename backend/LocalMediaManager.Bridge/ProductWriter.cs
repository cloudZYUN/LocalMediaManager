using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record UserStateCommand(bool? Favorite, double? Rating, bool ClearRating = false);
public sealed record EntityFavoriteCommand(bool Favorite);
public sealed record EntityFavoriteResultDto(string EntityType, long EntityId, bool Favorite, bool Changed, string Message);
public sealed record RenameKeptDuplicateCommand(long MovieId, long? MediaFileId = null, string? NewTitle = null, string? NewFileName = null);
public sealed record RenameKeptDuplicateResultDto(bool Changed, string Title, string? FileName, string? FilePath, string Message);
public sealed record BatchFavoriteCommand(IReadOnlyList<long> MovieIds, bool Favorite);
public sealed record BatchRatingCommand(IReadOnlyList<long> MovieIds, double? Rating, bool ClearRating = false);
public sealed record TagCommand(string Name, string? Description, string? Color, long? CategoryId = null);
public sealed record MovieTagsCommand(IReadOnlyList<long>? AddTagIds = null, IReadOnlyList<long>? RemoveTagIds = null);
public sealed record BatchTagsCommand(IReadOnlyList<long> MovieIds, IReadOnlyList<long>? AddTagIds = null, IReadOnlyList<long>? RemoveTagIds = null);
public sealed record ActorCommand(string Name, string? Alias, int? Gender, string? BirthDate, string? Description,
    int? HeightCm = null, string? Cup = null, string? BirthPlace = null, string? ActivityPeriod = null,
    string? Measurements = null, string? BloodType = null, string? DebutDate = null, string? SourceUrl = null,
    IReadOnlyList<string>? UnlockedFields = null, IReadOnlyList<string>? LockedFields = null,
    bool ClearGender = false, bool ClearHeightCm = false);
public sealed record MovieActorsCommand(IReadOnlyList<long> ActorIds);
public sealed record ConfirmCommand(string ConfirmationToken);
public sealed record MutationResult(bool Changed, long AuditId, string Message);
public sealed record ImpactPreview(string Operation, long EntityId, string Name, long AffectedMovies, string ConfirmationToken, IReadOnlyList<string> Warnings);
public sealed record ActorRepairPreview(long CandidateActors, long AffectedRelations, string ConfirmationToken, IReadOnlyList<string> Warnings);
public sealed record MovieDeletePreview(long MovieId, string Code, string FileName, bool RatingWillBeRemembered, string ConfirmationToken, IReadOnlyList<string> Warnings);

public sealed class ProductWriter(string databasePath)
{
    private readonly ConcurrentDictionary<string, PreviewGrant> grants = new(StringComparer.Ordinal);
    private static readonly HashSet<string> ProtectedTagNames = new(["已收藏", "我的收藏", "新加入", "五星", "四星", "三星", "二星", "一星"], StringComparer.Ordinal);
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    public async Task<MutationResult> SetUserStateAsync(long movieId, UserStateCommand input)
    {
        if (input.Rating.HasValue && (input.Rating.Value is < 1 or > 5 || input.Rating.Value % 1 != 0)) throw new ArgumentOutOfRangeException(nameof(input.Rating), "个人评分必须是 1 到 5 的整数星；清除评分请使用未评分操作。");
        await using var connection = await OpenAsync();
        await EnsureMovieAsync(connection, movieId);
        await using var transaction = await connection.BeginTransactionAsync();
        var before = await ReadStateAsync(connection, transaction, movieId);
        bool favorite = input.Favorite ?? before.Favorite;
        double rating = input.ClearRating ? 0 : input.Rating ?? before.Rating;
        bool hasRating = input.ClearRating ? false : input.Rating.HasValue || before.HasRating;
        await ExecuteAsync(connection, transaction, """
            INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating)
            VALUES($id,$favorite,$rating,0,0,$at,$hasRating)
            ON CONFLICT(MovieId) DO UPDATE SET
                IsFavorite=excluded.IsFavorite, UserRating=excluded.UserRating,
                HasUserRating=excluded.HasUserRating, UpdatedAt=excluded.UpdatedAt
            """, ("$id", movieId), ("$favorite", favorite ? 1 : 0), ("$rating", rating),
            ("$hasRating", hasRating ? 1 : 0), ("$at", Now()));
        if (input.Favorite.HasValue) await SyncLegacyFavoriteTagAsync(connection, transaction, movieId, favorite);
        if (input.Rating.HasValue || input.ClearRating) await SyncRatingTagAsync(connection, transaction, movieId, input.ClearRating ? null : (int)rating);
        long audit = await AuditAsync(connection, transaction, "UserState", "Movie", movieId, before,
            new { Favorite = favorite, Rating = rating, HasRating = hasRating });
        await transaction.CommitAsync();
        LibraryCacheVersion.RecordUserStateOnlyWrite(databasePath, affectsDashboardCounts: true);
        return new(true, audit, "用户状态已保存。");
    }

    public async Task<MovieDeletePreview> PreviewDeleteMovieAsync(long movieId)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(NULLIF(m.Code,''),NULLIF(m.Title,''),CAST(m.Id AS TEXT)),COALESCE(f.FileName,'')
            FROM Movies m LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
            WHERE m.Id=$id LIMIT 1
            """;
        command.Parameters.AddWithValueSafe("$id", movieId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new KeyNotFoundException("影片不存在。");
        string code = reader.GetString(0); string fileName = reader.GetString(1);
        string token = Grant("MovieDelete", movieId);
        return new(movieId, code, fileName, false, token, [
            "只从 Local Media Manager 数据库移除记录，不删除媒体文件。",
            "确认后立即移除影片记录；媒体文件不会删除。"
        ]);
    }

    public Task<MutationResult> DeleteMovieAsync(long movieId, ConfirmCommand input) =>
        DeleteMovieAsync(movieId, input, null);

    internal async Task<MutationResult> DeleteMovieAsync(long movieId, ConfirmCommand input, string? existingBackupPath, Action<long, long>? backupObserver = null,
        SqliteConnection? deletionConnection = null, SqliteTransaction? deletionTransaction = null)
    {
        Consume(input.ConfirmationToken, "MovieDelete", movieId);
        // Borrowed transactions belong to the durable DeleteMedia workflow:
        // never copy a database (or perform other file IO) inside its write lock.
        await using var ownedConnection = deletionConnection is null ? await OpenAsync() : null;
        var connection = deletionConnection ?? ownedConnection!;
        await using var ownedTransaction = deletionTransaction is null ? await connection.BeginTransactionAsync() : null;
        var transaction = (SqliteTransaction)(deletionTransaction ?? ownedTransaction!);
        MutationResult result = await DeleteMovieInTransactionAsync(movieId, existingBackupPath, connection, transaction);
        if (deletionTransaction is null) {
            await transaction.CommitAsync();
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
        }
        return result;
    }

    internal async Task<MutationResult> DeleteMovieInTransactionAsync(long movieId, string? backupPath, SqliteConnection connection, SqliteTransaction transaction)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            SELECT COALESCE(NULLIF(m.Code,''),NULLIF(m.Title,''),CAST(m.Id AS TEXT)),COALESCE(f.FileName,''),COALESCE(s.UserRating,0),COALESCE(s.HasUserRating,0)
            FROM Movies m LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
            LEFT JOIN UserMovieState s ON s.MovieId=m.Id WHERE m.Id=$id LIMIT 1
            """; command.Parameters.AddWithValueSafe("$id", movieId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new KeyNotFoundException("影片不存在。");
        string code = reader.GetString(0); string fileName = reader.GetString(1); double rating = reader.GetDouble(2); bool hasRating = reader.GetInt64(3) == 1;
        await reader.DisposeAsync();
        var formerActorIds = new List<long>();
        if (await TableExistsAsync(connection, transaction, "MovieActors")) {
            await using var aq = connection.CreateCommand();
            aq.Transaction = transaction;
            aq.CommandText = "SELECT DISTINCT ActorId FROM MovieActors WHERE MovieId=$id AND ActorId>0";
            aq.Parameters.AddWithValueSafe("$id", movieId);
            await using var ar = await aq.ExecuteReaderAsync();
            while (await ar.ReadAsync()) formerActorIds.Add(ar.GetInt64(0));
        }
        await DetachMovieFromGroupsAsync(connection, transaction, movieId);
        await SafeDeleteWorkflowService.RetainMovieResourcesAsync(
            connection, transaction, null, movieId, CancellationToken.None, includeMetadataSnapshot: false);
        await ExecuteAsync(connection, transaction, "DELETE FROM Movies WHERE Id=$id", ("$id", movieId));
        if (formerActorIds.Count > 0) {
            await ActorCatalogService.CleanupOrphanedSystemActorsInTransactionAsync(
                connection, transaction, formerActorIds, CancellationToken.None);
        }
        await SafeDeleteWorkflowService.MarkOrphanScanStaleAsync(connection, transaction, CancellationToken.None);
        long audit = await AuditAsync(connection, transaction, "MovieDelete", "Movie", movieId,
            new { Code = code, FileName = fileName, Rating = hasRating ? rating : (double?)null }, new { BackupPath = backupPath });
        return new(true, audit, "影片记录已移除。媒体文件未删除。");
    }

    public async Task<MutationResult> SetFavoritesAsync(BatchFavoriteCommand input)
    {
        long[] ids = input.MovieIds.Distinct().Where(id => id > 0).ToArray();
        if (ids.Length is 0 or > 10000) throw new ArgumentException("请选择 1 到 10000 部影片。");
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var legacyFavoriteTagIds = await ReadIdsAsync(connection, transaction,
            "SELECT Id FROM Tags WHERE lower(trim(Name)) IN ('已收藏','我的收藏') OR lower(trim(NormalizedName)) IN ('已收藏','我的收藏')",
            Array.Empty<(string, object?)>());
        string at = Now();
        foreach (long id in ids) {
            await EnsureMovieAsync(connection, id, transaction);
            await ExecuteAsync(connection, transaction, """
                INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating)
                VALUES($id,$favorite,0,0,0,$at,0)
                ON CONFLICT(MovieId) DO UPDATE SET IsFavorite=excluded.IsFavorite,UpdatedAt=excluded.UpdatedAt
                """, ("$id", id), ("$favorite", input.Favorite ? 1 : 0), ("$at", at));
            foreach (long tagId in legacyFavoriteTagIds) {
                if (input.Favorite) await ExecuteAsync(connection, transaction, "INSERT OR IGNORE INTO MovieTags(MovieId,TagId,CreatedAt) VALUES($movie,$tag,$at)", ("$movie", id), ("$tag", tagId), ("$at", at));
                else await ExecuteAsync(connection, transaction, "DELETE FROM MovieTags WHERE MovieId=$movie AND TagId=$tag", ("$movie", id), ("$tag", tagId));
            }
        }
        long audit = await AuditAsync(connection, transaction, "BatchFavorite", "Movie", null,
            null, new { MovieIds = ids, input.Favorite });
        await transaction.CommitAsync();
        LibraryCacheVersion.RecordUserStateOnlyWrite(databasePath, affectsDashboardCounts: true);
        return new(true, audit, $"已更新 {ids.Length} 部影片的收藏状态。");
    }

    public async Task<MutationResult> SetRatingsAsync(BatchRatingCommand input)
    {
        long[] ids = input.MovieIds.Distinct().Where(id => id > 0).ToArray();
        if (ids.Length is 0 or > 10000 || (!input.ClearRating && (input.Rating is null or < 1 or > 5 || input.Rating.Value % 1 != 0))) throw new ArgumentException("Select 1 to 10000 movies and an integer rating from 1 to 5.");
        await using var connection = await OpenAsync(); await using var transaction = await connection.BeginTransactionAsync();
        string at = Now();
        foreach (long id in ids) {
            await EnsureMovieAsync(connection, id, transaction);
            await ExecuteAsync(connection, transaction, "INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating) VALUES($id,0,$rating,0,0,$at,$has) ON CONFLICT(MovieId) DO UPDATE SET UserRating=excluded.UserRating,HasUserRating=excluded.HasUserRating,UpdatedAt=excluded.UpdatedAt", ("$id", id), ("$rating", input.ClearRating ? 0 : input.Rating), ("$has", input.ClearRating ? 0 : 1), ("$at", at));
            await SyncRatingTagAsync(connection, transaction, id, input.ClearRating ? null : (int)input.Rating!.Value);
        }
        long audit = await AuditAsync(connection, transaction, "BatchRating", "Movie", null, null, new { MovieIds = ids, input.Rating, input.ClearRating });
        await transaction.CommitAsync();
        LibraryCacheVersion.RecordUserStateOnlyWrite(databasePath, affectsDashboardCounts: true);
        return new(true, audit, $"Updated ratings for {ids.Length} movies.");
    }

    public async Task<(long Id, MutationResult Result)> CreateTagAsync(TagCommand input)
    {
        string name = ValidateName(input.Name, "标签");
        string normalized = Normalize(name);
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "INSERT INTO Tags(Name,NormalizedName,Description,Color,Source,CategoryId,CreatedAt,UpdatedAt) VALUES($name,$normalized,$description,$color,'User',$category,$at,$at); SELECT last_insert_rowid();";
        command.Parameters.AddWithValueSafe("$name", name); command.Parameters.AddWithValueSafe("$normalized", normalized);
        command.Parameters.AddWithValueSafe("$description", (object?)input.Description?.Trim() ?? DBNull.Value);
        command.Parameters.AddWithValueSafe("$color", (object?)input.Color?.Trim() ?? DBNull.Value); command.Parameters.AddWithValueSafe("$at", Now());
        command.Parameters.AddWithValueSafe("$category", (object?)input.CategoryId ?? DBNull.Value);
        long id;
        try { id = Convert.ToInt64(await command.ExecuteScalarAsync()); }
        catch (SqliteException error) when (error.SqliteErrorCode == 1 && error.Message.Contains("CategoryId", StringComparison.OrdinalIgnoreCase))
        {
            command.Parameters.Clear();
            command.CommandText = "INSERT INTO Tags(Name,NormalizedName,Description,Color,Source,CreatedAt,UpdatedAt) VALUES($name,$normalized,$description,$color,'User',$at,$at); SELECT last_insert_rowid();";
            command.Parameters.AddWithValueSafe("$name", name); command.Parameters.AddWithValueSafe("$normalized", normalized); command.Parameters.AddWithValueSafe("$description", (object?)input.Description?.Trim() ?? DBNull.Value); command.Parameters.AddWithValueSafe("$color", (object?)input.Color?.Trim() ?? DBNull.Value); command.Parameters.AddWithValueSafe("$at", Now());
            try { id = Convert.ToInt64(await command.ExecuteScalarAsync()); } catch (SqliteException duplicate) when (duplicate.SqliteErrorCode == 19) { throw new InvalidOperationException("同名标签已存在。"); }
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19) { throw new InvalidOperationException("同名标签已存在。"); }
        long audit = await AuditAsync(connection, transaction, "TagCreate", "Tag", id, null, new { Id = id, Name = name });
        await transaction.CommitAsync();
        return (id, new(true, audit, "标签已创建。"));
    }

    public async Task<MutationResult> UpdateTagAsync(long tagId, TagCommand input)
    {
        string name = ValidateName(input.Name, "标签");
        await using var connection = await OpenAsync();
        var before = await ReadTagAsync(connection, tagId) ?? throw new KeyNotFoundException("标签不存在。");
        if (!IsManagedUserTag(before.Source, before.Name)) throw new InvalidOperationException("系统标签不能编辑。");
        await using var transaction = await connection.BeginTransactionAsync();
        try {
        await ExecuteAsync(connection, transaction, "UPDATE Tags SET Name=$name,NormalizedName=$normalized,Description=$description,Color=$color,UpdatedAt=$at WHERE Id=$id",
                ("$name", name), ("$normalized", Normalize(name)), ("$description", input.Description?.Trim() ?? before.Description), ("$color", input.Color?.Trim() ?? before.Color), ("$at", Now()), ("$id", tagId));
        } catch (SqliteException error) when (error.SqliteErrorCode == 19) { throw new InvalidOperationException("同名标签已存在。"); }
        long audit = await AuditAsync(connection, transaction, "TagUpdate", "Tag", tagId, before, new { Name = name, input.Description, input.Color });
        await transaction.CommitAsync();
        return new(true, audit, "标签已更新。");
    }

    public async Task<ImpactPreview> PreviewDeleteTagAsync(long tagId)
    {
        await using var connection = await OpenAsync();
        var tag = await ReadTagAsync(connection, tagId) ?? throw new KeyNotFoundException("标签不存在。");
        if (!IsManagedUserTag(tag.Source, tag.Name)) throw new InvalidOperationException("系统标签不能删除。");
        long count = await ScalarAsync(connection, "SELECT COUNT(*) FROM MovieTags WHERE TagId=$id", ("$id", tagId));
        string token = Grant("TagDelete", tagId);
        return new("DeleteTag", tagId, tag.Name, count, token,
            count > 0 ? new List<string> { $"将解除 {count} 部影片的标签关系；影片本身不会删除。" } : new List<string>());
    }

    public async Task<MutationResult> DeleteTagAsync(long tagId, ConfirmCommand input)
    {
        Consume(input.ConfirmationToken, "TagDelete", tagId);
        await using var connection = await OpenAsync();
        var tag = await ReadTagAsync(connection, tagId) ?? throw new KeyNotFoundException("标签不存在。");
        if (!IsManagedUserTag(tag.Source, tag.Name)) throw new InvalidOperationException("系统标签不能删除。");
        long relationCount = await ScalarAsync(connection, "SELECT COUNT(*) FROM MovieTags WHERE TagId=$id", ("$id", tagId));
        if (relationCount > 0) throw new InvalidOperationException($"标签仍关联 {relationCount} 部影片，请先移除关系或使用合并；不会强制删除。");
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, "DELETE FROM Tags WHERE Id=$id", ("$id", tagId));
        long audit = await AuditAsync(connection, transaction, "TagDelete", "Tag", tagId, new { Tag = tag, MovieIds = Array.Empty<long>() }, new { });
        await transaction.CommitAsync();
        return new(true, audit, "标签已删除；审计记录可用于恢复。");
    }

    public async Task<MutationResult> RollbackAsync(long auditId)
    {
        await using var connection = await OpenAsync();
        await using var lookup = connection.CreateCommand();
        lookup.CommandText = "SELECT OperationType,BeforeJson,RevertedAt FROM OperationAudit WHERE Id=$id";
        lookup.Parameters.AddWithValueSafe("$id", auditId);
        await using var reader = await lookup.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new KeyNotFoundException("审计记录不存在。");
        string operation = reader.GetString(0); string? beforeJson = reader.IsDBNull(1) ? null : reader.GetString(1); bool reverted = !reader.IsDBNull(2);
        await reader.DisposeAsync();
        if (reverted) throw new InvalidOperationException("该操作已经撤销。");
        if (operation != "TagDelete" || string.IsNullOrWhiteSpace(beforeJson)) throw new InvalidOperationException("该操作暂不支持应用内撤销；请使用审计记录中的数据库备份恢复。");
        using JsonDocument document = JsonDocument.Parse(beforeJson);
        JsonElement tag = document.RootElement.GetProperty("Tag");
        long tagId = tag.GetProperty("Id").GetInt64();
        await using var transaction = await connection.BeginTransactionAsync();
        var tagArgs = new[] { ("$id", (object?)tagId), ("$name", (object?)tag.GetProperty("Name").GetString()), ("$normalized", (object?)Normalize(tag.GetProperty("Name").GetString() ?? "")), ("$description", (object?)(tag.TryGetProperty("Description", out var description) && description.ValueKind != JsonValueKind.Null ? description.GetString() : null)), ("$color", (object?)(tag.TryGetProperty("Color", out var color) && color.ValueKind != JsonValueKind.Null ? color.GetString() : null)), ("$source", (object?)tag.GetProperty("Source").GetString()), ("$category", (object?)(tag.TryGetProperty("CategoryId", out var category) && category.ValueKind != JsonValueKind.Null ? category.GetInt64() : null)), ("$at", (object?)Now()) };
        try { await ExecuteAsync(connection, transaction, "INSERT INTO Tags(Id,Name,NormalizedName,Description,Color,Source,CategoryId,CreatedAt,UpdatedAt) VALUES($id,$name,$normalized,$description,$color,$source,$category,$at,$at)", tagArgs); }
        catch (SqliteException error) when (error.SqliteErrorCode == 1 && error.Message.Contains("CategoryId", StringComparison.OrdinalIgnoreCase)) { await ExecuteAsync(connection, transaction, "INSERT INTO Tags(Id,Name,NormalizedName,Description,Color,Source,CreatedAt,UpdatedAt) VALUES($id,$name,$normalized,$description,$color,$source,$at,$at)", tagArgs.Where(pair => pair.Item1 != "$category").ToArray()); }
        foreach (JsonElement movie in document.RootElement.GetProperty("MovieIds").EnumerateArray())
            await ExecuteAsync(connection, transaction, "INSERT OR IGNORE INTO MovieTags(MovieId,TagId,CreatedAt) SELECT $movie,$tag,$at WHERE EXISTS(SELECT 1 FROM Movies WHERE Id=$movie)",
                ("$movie", movie.GetInt64()), ("$tag", tagId), ("$at", Now()));
        await ExecuteAsync(connection, transaction, "UPDATE OperationAudit SET RevertedAt=$at WHERE Id=$id", ("$at", Now()), ("$id", auditId));
        long rollbackAudit = await AuditAsync(connection, transaction, "Rollback", "OperationAudit", auditId, null, new { RestoredTagId = tagId });
        await transaction.CommitAsync();
        return new(true, rollbackAudit, "标签删除操作已撤销。");
    }

    public Task<MutationResult> UpdateMovieTagsAsync(long movieId, MovieTagsCommand input) =>
        UpdateTagsCoreAsync([movieId], input.AddTagIds, input.RemoveTagIds);

    public Task<MutationResult> UpdateBatchTagsAsync(BatchTagsCommand input) =>
        UpdateTagsCoreAsync(input.MovieIds, input.AddTagIds, input.RemoveTagIds);

    private async Task<MutationResult> UpdateTagsCoreAsync(IReadOnlyList<long> movieIds, IReadOnlyList<long>? addTagIds, IReadOnlyList<long>? removeTagIds)
    {
        long[] movies = movieIds.Distinct().Where(id => id > 0).ToArray();
        long[] adds = (addTagIds ?? []).Distinct().Where(id => id > 0).ToArray();
        long[] removes = (removeTagIds ?? []).Distinct().Where(id => id > 0 && !adds.Contains(id)).ToArray();
        if (movies.Length is 0 or > 10000) throw new ArgumentException("请选择 1 到 10000 部影片。");
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        foreach (long tagId in adds) await EnsureTagAsync(connection, tagId, transaction);
        int? selectedRating = await ReadRatingForTagAsync(connection, transaction, adds);
        bool removedRating = false;
        if (!selectedRating.HasValue) {
            foreach (long id in removes) if (await IsRatingTagAsync(connection, transaction, id)) { removedRating = true; break; }
        }
        string at = Now();
        bool hasExclusions = await TableExistsAsync(connection, transaction, "MovieTagExclusions");
        foreach (long movieId in movies) {
            await EnsureMovieAsync(connection, movieId, transaction);
            foreach (long tagId in adds) {
                await ExecuteAsync(connection, transaction, "INSERT OR IGNORE INTO MovieTags(MovieId,TagId,CreatedAt) VALUES($movie,$tag,$at)", ("$movie", movieId), ("$tag", tagId), ("$at", at));
                if (hasExclusions)
                    await ExecuteAsync(connection, transaction, "DELETE FROM MovieTagExclusions WHERE MovieId=$movie AND TagId=$tag", ("$movie", movieId), ("$tag", tagId));
            }
            foreach (long tagId in removes) {
                await ExecuteAsync(connection, transaction, "DELETE FROM MovieTags WHERE MovieId=$movie AND TagId=$tag", ("$movie", movieId), ("$tag", tagId));
                if (hasExclusions && !await IsRatingTagAsync(connection, transaction, tagId))
                    await ExecuteAsync(connection, transaction, "INSERT OR REPLACE INTO MovieTagExclusions(MovieId,TagId,CreatedAt) VALUES($movie,$tag,$at)", ("$movie", movieId), ("$tag", tagId), ("$at", at));
            }
            if (selectedRating.HasValue) { await SyncRatingTagAsync(connection, transaction, movieId, selectedRating.Value); await UpdateRatingStateAsync(connection, transaction, movieId, selectedRating.Value); }
            else if (removedRating) await SyncRatingFromTagsAsync(connection, transaction, movieId);
        }
        long audit = await AuditAsync(connection, transaction, "MovieTags", "Movie", null, null, new { MovieIds = movies, AddTagIds = adds, RemoveTagIds = removes });
        if (adds.Length > 0 || removes.Length > 0) {
            try {
                await ExecuteAsync(connection, transaction, "DELETE FROM TagSortCache WHERE TagId IN (SELECT value FROM json_each($tagIds))",
                    ("$tagIds", JsonSerializer.Serialize(adds.Concat(removes).Distinct().ToArray())));
            } catch (SqliteException error) when (error.SqliteErrorCode == 1) { /* pre-0029 test fixture */ }
        }
        await transaction.CommitAsync();
        LibraryCacheVersion.RecordUserStateOnlyWrite(databasePath, affectsDashboardCounts: selectedRating.HasValue || removedRating);
        return new(true, audit, $"已更新 {movies.Length} 部影片的标签关系。");
    }

    internal static async Task DetachMovieFromGroupsAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, long movieId)
    {
        try {
            var memberships = new List<(long GroupId, long SortOrder)>();
            await using (var query = connection.CreateCommand()) {
                query.Transaction = (SqliteTransaction)transaction;
                query.CommandText = "SELECT GroupId, SortOrder FROM MovieGroupMembers WHERE MovieId=$id";
                query.Parameters.AddWithValueSafe("$id", movieId);
                await using var reader = await query.ExecuteReaderAsync();
                while (await reader.ReadAsync()) memberships.Add((reader.GetInt64(0), reader.GetInt64(1)));
            }
            string at = Now();
            foreach ((long groupId, long order) in memberships) {
                long count = await ScalarAsync(connection, transaction, "SELECT COUNT(*) FROM MovieGroupMembers WHERE GroupId=$group", ("$group", groupId));
                if (count <= 2) {
                    await ExecuteAsync(connection, transaction, "DELETE FROM MovieGroups WHERE Id=$group", ("$group", groupId));
                } else {
                    await ExecuteAsync(connection, transaction, "DELETE FROM MovieGroupMembers WHERE GroupId=$group AND MovieId=$id", ("$group", groupId), ("$id", movieId));
                    await ExecuteAsync(connection, transaction, "UPDATE MovieGroupMembers SET SortOrder=SortOrder-1 WHERE GroupId=$group AND SortOrder>$order", ("$group", groupId), ("$order", order));
                    await ExecuteAsync(connection, transaction, """
                        UPDATE MovieGroups
                           SET CanonicalMovieId=(SELECT MovieId FROM MovieGroupMembers WHERE GroupId=$group ORDER BY SortOrder,MovieId LIMIT 1),
                               UpdatedAt=$at
                         WHERE Id=$group AND CanonicalMovieId=$id
                        """, ("$group", groupId), ("$id", movieId), ("$at", at));
                }
            }
            await ExecuteAsync(connection, transaction, "DELETE FROM MovieGroups WHERE CanonicalMovieId=$id", ("$id", movieId));
        } catch (SqliteException error) when (error.SqliteErrorCode == 1) { /* pre-0032 test fixture without MovieGroups */ }
    }

    public async Task<MutationResult> UpdateActorAsync(long actorId, ActorCommand input)
    {
        string name = ValidateName(input.Name, "演员");
        if (!input.ClearHeightCm && input.HeightCm is int h && (h < 100 || h > 250))
            throw new ArgumentException("身高必须在 100 至 250 cm 之间。", nameof(input));
        if (!input.ClearGender && input.Gender is int g && (g < 0 || g > 2))
            throw new ArgumentException("性别参数无效。", nameof(input));

        string? resolvedMeasurements = null;
        if (!string.IsNullOrWhiteSpace(input.Measurements)) {
            resolvedMeasurements = ActorProfileService.NormalizeMeasurements(input.Measurements)
                ?? throw new ArgumentException("三围格式无效，请填写如 B85 / W56 / H86。", nameof(input));
        }
        string? resolvedBloodType = null;
        if (!string.IsNullOrWhiteSpace(input.BloodType)) {
            resolvedBloodType = ActorProfileService.NormalizeBloodType(input.BloodType)
                ?? throw new ArgumentException("血型仅支持 A、B、O、AB。", nameof(input));
        }
        string? resolvedDebutDate = null;
        if (!string.IsNullOrWhiteSpace(input.DebutDate)) {
            resolvedDebutDate = ActorProfileService.NormalizeDebutDate(input.DebutDate)
                ?? throw new ArgumentException("出道日期格式无效，支持 YYYY、YYYY-MM 或 YYYY-MM-DD。", nameof(input));
        }
        string? resolvedSourceUrl = null;
        if (!string.IsNullOrWhiteSpace(input.SourceUrl)) {
            resolvedSourceUrl = ActorProfileService.NormalizeSourceUrl(input.SourceUrl)
                ?? throw new ArgumentException("来源链接必须是有效的 http:// 或 https:// 网址。", nameof(input));
        }
        string? resolvedCup = null;
        if (!string.IsNullOrWhiteSpace(input.Cup)) {
            string cleanCup = input.Cup.Trim().ToUpperInvariant().Replace("カップ", "", StringComparison.Ordinal).Replace("罩杯", "", StringComparison.Ordinal).Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(cleanCup, "^[A-N]$"))
                throw new ArgumentException("罩杯仅支持 A 至 N。", nameof(input));
            resolvedCup = cleanCup;
        }
        string? resolvedBirthDate = null;
        if (!string.IsNullOrWhiteSpace(input.BirthDate)) {
            resolvedBirthDate = DateOnly.TryParse(input.BirthDate.Trim(), out DateOnly parsedBirth)
                ? parsedBirth.ToString("yyyy-MM-dd")
                : input.BirthDate.Trim();
        }

        await using var connection = await OpenAsync();
        bool hasExtended = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Measurements");
        var before = await ReadActorAsync(connection, actorId, hasExtended: hasExtended) ?? throw new KeyNotFoundException("演员不存在。");
        await using var transaction = await connection.BeginTransactionAsync();
        string now = Now();

        static string? ResolveOptionalText(string? incoming, string? normalizedNonEmpty, string? previous) =>
            incoming is null ? previous : (string.IsNullOrWhiteSpace(incoming) ? null : normalizedNonEmpty ?? incoming.Trim());

        string? sanitizedAlias = ActorCatalogService.MergeAliasStrings(
            input.Alias is null ? (string?)before.Alias : input.Alias,
            null,
            name);
        int? finalGender = input.ClearGender ? null : (input.Gender ?? (int?)before.Gender);
        int? finalHeight = input.ClearHeightCm ? null : (input.HeightCm ?? (int?)before.HeightCm);
        string? finalBirthDate = ResolveOptionalText(input.BirthDate, resolvedBirthDate, (string?)before.BirthDate);
        string? finalDescription = ResolveOptionalText(input.Description, input.Description?.Trim(), (string?)before.Description);
        string? finalCup = ResolveOptionalText(input.Cup, resolvedCup, (string?)before.Cup);
        string? finalBirthPlace = ResolveOptionalText(input.BirthPlace, input.BirthPlace?.Trim(), (string?)before.BirthPlace);
        string? finalActivityPeriod = ResolveOptionalText(input.ActivityPeriod, input.ActivityPeriod?.Trim(), (string?)before.ActivityPeriod);
        string? finalMeasurements = ResolveOptionalText(input.Measurements, resolvedMeasurements, (string?)before.Measurements);
        string? finalBloodType = ResolveOptionalText(input.BloodType, resolvedBloodType, (string?)before.BloodType);
        string? finalDebutDate = ResolveOptionalText(input.DebutDate, resolvedDebutDate, (string?)before.DebutDate);
        string? finalSourceUrl = ResolveOptionalText(input.SourceUrl, resolvedSourceUrl, (string?)before.SourceUrl);

        var lockFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unlockFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void TrackText(string field, string? prevVal, string? nextVal)
        {
            if (string.IsNullOrWhiteSpace(nextVal)) {
                unlockFields.Add(field);
                return;
            }
            if (!string.Equals(prevVal?.Trim(), nextVal.Trim(), StringComparison.Ordinal))
                lockFields.Add(field);
        }
        void TrackInt(string field, int? prevVal, int? nextVal)
        {
            if (!nextVal.HasValue) {
                unlockFields.Add(field);
                return;
            }
            if (prevVal != nextVal)
                lockFields.Add(field);
        }

        TrackText("Alias", (string?)before.Alias, sanitizedAlias);
        TrackInt("Gender", (int?)before.Gender, finalGender);
        TrackText("BirthDate", (string?)before.BirthDate, finalBirthDate);
        TrackText("Description", (string?)before.Description, finalDescription);
        TrackInt("HeightCm", (int?)before.HeightCm, finalHeight);
        TrackText("Cup", (string?)before.Cup, finalCup);
        TrackText("BirthPlace", (string?)before.BirthPlace, finalBirthPlace);
        TrackText("ActivityPeriod", (string?)before.ActivityPeriod, finalActivityPeriod);
        TrackText("Measurements", (string?)before.Measurements, finalMeasurements);
        TrackText("BloodType", (string?)before.BloodType, finalBloodType);
        TrackText("DebutDate", (string?)before.DebutDate, finalDebutDate);
        TrackText("SourceUrl", (string?)before.SourceUrl, finalSourceUrl);

        var nonEmptyMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) {
            ["Alias"] = !string.IsNullOrWhiteSpace(sanitizedAlias),
            ["Gender"] = finalGender.HasValue,
            ["BirthDate"] = !string.IsNullOrWhiteSpace(finalBirthDate),
            ["Description"] = !string.IsNullOrWhiteSpace(finalDescription),
            ["HeightCm"] = finalHeight.HasValue,
            ["Cup"] = !string.IsNullOrWhiteSpace(finalCup),
            ["BirthPlace"] = !string.IsNullOrWhiteSpace(finalBirthPlace),
            ["ActivityPeriod"] = !string.IsNullOrWhiteSpace(finalActivityPeriod),
            ["Measurements"] = !string.IsNullOrWhiteSpace(finalMeasurements),
            ["BloodType"] = !string.IsNullOrWhiteSpace(finalBloodType),
            ["DebutDate"] = !string.IsNullOrWhiteSpace(finalDebutDate),
            ["SourceUrl"] = !string.IsNullOrWhiteSpace(finalSourceUrl),
        };
        if (input.LockedFields is not null) {
            foreach (string field in input.LockedFields) {
                if (nonEmptyMap.TryGetValue(field, out bool hasValue) && hasValue) {
                    unlockFields.Remove(field);
                    lockFields.Add(field);
                }
            }
        }
        if (input.UnlockedFields is not null) {
            foreach (string field in input.UnlockedFields) {
                lockFields.Remove(field);
                unlockFields.Add(field);
            }
        }

        string sources = ActorProfileService.UpdateUserEditedSources((string?)before.ProfileFieldSourcesJson, lockFields, unlockFields, now);
        if (hasExtended) {
            await ExecuteAsync(connection, transaction,
                "UPDATE Actors SET Name=$name,NormalizedName=$normalized,Alias=$alias,Gender=$gender,BirthDate=$birth,Description=$description,HeightCm=$height,Cup=$cup,BirthPlace=$place,ActivityPeriod=$period,Measurements=$measurements,BloodType=$blood,DebutDate=$debut,SourceUrl=$sourceUrl,ProfileFieldSourcesJson=$sources,UpdatedAt=$at WHERE Id=$id",
                ("$name", name), ("$normalized", Normalize(name)), ("$alias", sanitizedAlias), ("$gender", finalGender),
                ("$birth", finalBirthDate), ("$description", finalDescription),
                ("$height", finalHeight), ("$cup", finalCup), ("$place", finalBirthPlace),
                ("$period", finalActivityPeriod), ("$measurements", finalMeasurements), ("$blood", finalBloodType),
                ("$debut", finalDebutDate), ("$sourceUrl", finalSourceUrl),
                ("$sources", sources), ("$at", now), ("$id", actorId));
        } else {
            await ExecuteAsync(connection, transaction,
                "UPDATE Actors SET Name=$name,NormalizedName=$normalized,Alias=$alias,Gender=$gender,BirthDate=$birth,Description=$description,HeightCm=$height,Cup=$cup,BirthPlace=$place,ActivityPeriod=$period,ProfileFieldSourcesJson=$sources,UpdatedAt=$at WHERE Id=$id",
                ("$name", name), ("$normalized", Normalize(name)), ("$alias", sanitizedAlias), ("$gender", finalGender),
                ("$birth", finalBirthDate), ("$description", finalDescription),
                ("$height", finalHeight), ("$cup", finalCup), ("$place", finalBirthPlace),
                ("$period", finalActivityPeriod), ("$sources", sources), ("$at", now), ("$id", actorId));
        }
        long audit = await AuditAsync(connection, transaction, "ActorUpdate", "Actor", actorId, before, input);
        await transaction.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        return new(true, audit, "演员资料已保存。");
    }

    public async Task<MutationResult> SetMovieActorsAsync(long movieId, MovieActorsCommand input)
    {
        long[] actors = input.ActorIds.Distinct().Where(id => id > 0).ToArray();
        await using var connection = await OpenAsync();
        await EnsureMovieAsync(connection, movieId);
        await using var transaction = await connection.BeginTransactionAsync();
        foreach (long actorId in actors) await EnsureActorAsync(connection, actorId, transaction);
        long[] before = (await ReadIdsAsync(connection, transaction, "SELECT ActorId FROM MovieActors WHERE MovieId=$id ORDER BY ActorId", ("$id", movieId))).ToArray();
        await ExecuteAsync(connection, transaction, "DELETE FROM MovieActors WHERE MovieId=$id", ("$id", movieId));
        int order = 0;
        foreach (long actorId in actors)
            await ExecuteAsync(connection, transaction, "INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES($movie,$actor,'',$order)", ("$movie", movieId), ("$actor", actorId), ("$order", order++));
        if (await TableExistsAsync(connection, transaction, "MovieManualEdits"))
        {
            if (actors.Length > 0)
                await ExecuteAsync(connection, transaction, "INSERT OR REPLACE INTO MovieManualEdits(MovieId,FieldName,UpdatedAt) VALUES($movie,'Actors',$at)", ("$movie", movieId), ("$at", Now()));
            else
                await ExecuteAsync(connection, transaction, "DELETE FROM MovieManualEdits WHERE MovieId=$movie AND FieldName='Actors'", ("$movie", movieId));
        }
        long audit = await AuditAsync(connection, transaction, "MovieActors", "Movie", movieId, before, actors);
        await transaction.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        return new(true, audit, "演员关系已保存。");
    }

    public async Task<MutationResult> SetPrimaryMediaFileAsync(long movieId, long mediaFileId)
    {
        await using var connection = await OpenAsync();
        await EnsureMovieAsync(connection, movieId);
        await using var transaction = await connection.BeginTransactionAsync();
        long targetExists = await ScalarAsync(connection, transaction,
            "SELECT COUNT(*) FROM MediaFiles WHERE Id=$file AND MovieId=$movie AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing'",
            ("$file", mediaFileId), ("$movie", movieId));
        if (targetExists == 0)
            throw new KeyNotFoundException("指定的关联视频文件不存在或当前不可用。");

        long previousPrimary = await ScalarAsync(connection, transaction,
            "SELECT COALESCE(MAX(Id),0) FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' AND IsPrimary=1",
            ("$movie", movieId));
        string at = Now();
        await ExecuteAsync(connection, transaction,
            "UPDATE MediaFiles SET IsPrimary=CASE WHEN Id=$file THEN 1 ELSE 0 END, UpdatedAt=$at WHERE MovieId=$movie AND MediaType='Video'",
            ("$file", mediaFileId), ("$at", at), ("$movie", movieId));
        if (await TableExistsAsync(connection, transaction, "MovieManualEdits"))
            await ExecuteAsync(connection, transaction,
                "INSERT OR REPLACE INTO MovieManualEdits(MovieId,FieldName,UpdatedAt) VALUES($movie,'PrimaryMediaFile',$at)",
                ("$movie", movieId), ("$at", at));
        long audit = await AuditAsync(connection, transaction, "SetPrimaryMediaFile", "Movie", movieId,
            new { PrimaryMediaFileId = previousPrimary }, new { PrimaryMediaFileId = mediaFileId });
        await transaction.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        return new(true, audit, "已将该文件设为默认播放主版本。");
    }

    public sealed record ClearSuspectPartIndexCommand(IReadOnlyList<long> MovieIds, IReadOnlyList<long>? MediaFileIds = null);
    public sealed record ClearSuspectPartIndexResult(int ClearedFiles, int AffectedMovies, string Message);

    public async Task<ClearSuspectPartIndexResult> ClearSuspectPartIndexAsync(ClearSuspectPartIndexCommand command, CancellationToken token = default)
    {
        long[] movieIds = (command.MovieIds ?? []).Distinct().Where(id => id > 0).ToArray();
        long[] fileIds = (command.MediaFileIds ?? []).Distinct().Where(id => id > 0).ToArray();
        if (movieIds.Length == 0 && fileIds.Length == 0)
            throw new ArgumentException("请选择至少一条需要清除分段标记的影片或文件。");

        await using var connection = await OpenAsync();
        if (!await SqlitePriority.ColumnExistsAsync(connection, "MediaFiles", "PartIndex", token))
            return new(0, 0, "当前数据库结构未包含分段标记列，无需清理。");

        string at = Now();
        await using var transaction = await connection.BeginTransactionAsync(token);
        var targetFiles = new List<(long FileId, long MovieId, int PartIndex)>();
        await using (var select = connection.CreateCommand()) {
            select.Transaction = (SqliteTransaction)transaction;
            if (fileIds.Length > 0) {
                select.CommandText = "SELECT Id, MovieId, PartIndex FROM MediaFiles WHERE MediaType='Video' AND PartIndex IS NOT NULL AND Id IN (SELECT value FROM json_each($ids))";
                select.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(fileIds));
            } else {
                select.CommandText = "SELECT Id, MovieId, PartIndex FROM MediaFiles WHERE MediaType='Video' AND PartIndex IS NOT NULL AND MovieId IN (SELECT value FROM json_each($ids))";
                select.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(movieIds));
            }
            await using var reader = await select.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) {
                targetFiles.Add((reader.GetInt64(0), reader.GetInt64(1), Convert.ToInt32(reader.GetInt64(2))));
            }
        }

        if (targetFiles.Count == 0) {
            await transaction.CommitAsync(token);
            return new(0, 0, "所选记录当前没有需要清除的数据库分段标记。");
        }

        long[] clearFileIds = targetFiles.Select(t => t.FileId).ToArray();
        int clearedCount = 0;
        foreach (long[] chunk in clearFileIds.Chunk(400)) {
            await using SqliteCommand update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE MediaFiles SET PartIndex=NULL, UpdatedAt=$at WHERE MediaType='Video' AND PartIndex IS NOT NULL AND Id IN (SELECT value FROM json_each($ids))";
            update.Parameters.AddWithValueSafe("$at", at);
            update.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(chunk));
            clearedCount += await update.ExecuteNonQueryAsync(token);
        }
        int affectedMovies = targetFiles.Select(t => t.MovieId).Distinct().Count();
        await AuditAsync(connection, transaction, "ClearSuspectPartIndex", "MediaFiles", affectedMovies,
            new { Files = targetFiles.Take(50).Select(t => new { t.FileId, t.MovieId, t.PartIndex }) },
            new { ClearedFiles = clearedCount, AffectedMovies = affectedMovies });
        await transaction.CommitAsync(token);
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        return new(clearedCount, affectedMovies, $"已清除 {affectedMovies} 部影片共 {clearedCount} 条误判分段标记（仅更新数据库记录，未改动磁盘文件）。");
    }

    public async Task<ActorRepairPreview> PreviewActorRepairAsync()
    {
        await using var connection = await OpenAsync();
        long actors = await ScalarAsync(connection, "SELECT COUNT(*) FROM Actors WHERE Id=0");
        long relations = await ScalarAsync(connection, "SELECT COUNT(*) FROM MovieActors WHERE ActorId=0");
        string token = Grant("ActorRepair", 0);
        var warnings = new List<string>();
        if (actors == 0 && relations == 0) warnings.Add("当前数据库没有 ActorID=0 候选，无需修改。");
        else warnings.Add("仅修复 ActorID=0；空名或无法确定身份的演员不会被自动覆盖。");
        return new(actors, relations, token, warnings);
    }

    public async Task<MutationResult> ApplyActorRepairAsync(ConfirmCommand input)
    {
        Consume(input.ConfirmationToken, "ActorRepair", 0);
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        long relations = await ScalarAsync(connection, transaction, "SELECT COUNT(*) FROM MovieActors WHERE ActorId=0");
        if (relations == 0) {
            long taskId = await RecordTaskAsync(connection, transaction, "ActorRepair", "Completed", "没有需要修复的 ActorID=0 关系。");
            await transaction.CommitAsync();
            return new(false, taskId, "没有需要修复的 ActorID=0 关系。");
        }
        await transaction.RollbackAsync();
        string backupPath = await BackupDatabaseAsync("actor-repair");
        await using var repairTransaction = await connection.BeginTransactionAsync();
        var actor = await ReadActorAsync(connection, 0, repairTransaction) ?? throw new InvalidOperationException("ActorID=0 关系缺少对应演员，自动修复已停止。");
        string normalized = Normalize(actor.Name);
        if (string.IsNullOrWhiteSpace(normalized)) throw new InvalidOperationException("ActorID=0 演员名称为空，无法安全判断身份。");
        long target = await ScalarAsync(connection, repairTransaction, "SELECT COALESCE(MAX(Id),0) FROM Actors WHERE Id<>0 AND NormalizedName=$name", ("$name", normalized));
        if (target == 0) {
            await ExecuteAsync(connection, repairTransaction, "INSERT INTO Actors(Name,NormalizedName,SortName,Alias,Gender,BirthDate,Description,ExternalId,LegacySource,LegacyId,CreatedAt,UpdatedAt) SELECT Name,NormalizedName,SortName,Alias,Gender,BirthDate,Description,ExternalId,LegacySource,NULL,$at,$at FROM Actors WHERE Id=0", ("$at", Now()));
            target = await ScalarAsync(connection, repairTransaction, "SELECT last_insert_rowid()");
        }
        var movieIds = await ReadIdsAsync(connection, repairTransaction, "SELECT MovieId FROM MovieActors WHERE ActorId=0", Array.Empty<(string, object?)>());
        foreach (long movieId in movieIds)
            await ExecuteAsync(connection, repairTransaction, "INSERT OR IGNORE INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) SELECT MovieId,$target,RoleName,SortOrder FROM MovieActors WHERE MovieId=$movie AND ActorId=0", ("$target", target), ("$movie", movieId));
        await ExecuteAsync(connection, repairTransaction, "DELETE FROM MovieActors WHERE ActorId=0");
        await ExecuteAsync(connection, repairTransaction, "DELETE FROM Actors WHERE Id=0");
        long audit = await AuditAsync(connection, repairTransaction, "ActorRepair", "Actor", target, new { Actor = actor, MovieIds = movieIds }, new { TargetActorId = target, BackupPath = backupPath });
        await RecordTaskAsync(connection, repairTransaction, "ActorRepair", "Completed", $"已修复 {relations} 条关系。", relations);
        await repairTransaction.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        return new(true, audit, $"已修复 {relations} 条 ActorID=0 关系。");
    }

    public async Task RecordPlaybackAsync(long movieId, long mediaFileId, string? playerName, DateTimeOffset startedAt, DateTimeOffset endedAt)
    {
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, """
            INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPlayedAt,LastPositionSeconds,UpdatedAt,HasUserRating)
            VALUES($movie,0,0,1,$ended,0,$ended,0)
            ON CONFLICT(MovieId) DO UPDATE SET PlayCount=PlayCount+1,LastPlayedAt=$ended,UpdatedAt=$ended
            """, ("$movie", movieId), ("$ended", endedAt.ToString("O")));
        await ExecuteAsync(connection, transaction, "INSERT INTO PlayHistory(MovieId,MediaFileId,StartedAt,EndedAt,Completed,PlayerName) VALUES($movie,$file,$started,$ended,1,$player)",
            ("$movie", movieId), ("$file", mediaFileId), ("$started", startedAt.ToString("O")), ("$ended", endedAt.ToString("O")), ("$player", playerName));
        await ExecuteAsync(connection, transaction,
            "DELETE FROM PlayHistory WHERE datetime(COALESCE(NULLIF(EndedAt,''), StartedAt)) < $cutoff",
            ("$cutoff", DateTimeOffset.UtcNow.AddDays(-30).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)));
        await transaction.CommitAsync();
        LibraryCacheVersion.RecordUserStateOnlyWrite(databasePath, affectsDashboardCounts: true);
    }

    public async Task<PlaybackHistoryClearResult> ClearPlaybackHistoryAsync()
    {
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        long clearedMovies = await ScalarAsync(connection, transaction,
            "SELECT COUNT(*) FROM UserMovieState WHERE COALESCE(PlayCount,0)>0 OR LastPlayedAt IS NOT NULL OR COALESCE(LastPositionSeconds,0)>0");
        if (clearedMovies > 0) {
            await ExecuteAsync(connection, transaction,
                "UPDATE UserMovieState SET PlayCount=0, LastPlayedAt=NULL, LastPositionSeconds=0 WHERE COALESCE(PlayCount,0)>0 OR LastPlayedAt IS NOT NULL OR COALESCE(LastPositionSeconds,0)>0");
        }
        long clearedHistoryRows = 0;
        if (await TableExistsAsync(connection, transaction, "PlayHistory")) {
            clearedHistoryRows = await ScalarAsync(connection, transaction, "SELECT COUNT(*) FROM PlayHistory");
            if (clearedHistoryRows > 0)
                await ExecuteAsync(connection, transaction, "DELETE FROM PlayHistory");
        }
        long audit = await AuditAsync(connection, transaction, "PlaybackHistoryClear", "UserMovieState", null,
            null, new { ClearedMovies = clearedMovies, ClearedHistoryRows = clearedHistoryRows });
        await transaction.CommitAsync();
        LibraryCacheVersion.RecordUserStateOnlyWrite(databasePath, affectsDashboardCounts: true);
        string message = clearedMovies == 0 && clearedHistoryRows == 0
            ? "当前没有可清理的播放记录。"
            : $"已清空 {clearedMovies} 部影片的播放记录（收藏、评分、标签与媒体文件均未受影响）。";
        return new(clearedMovies, clearedHistoryRows, audit, message);
    }

    public async Task SavePlaybackPositionAsync(long movieId, long positionSeconds)
    {
        await using var connection = await OpenAsync();
        await EnsureMovieAsync(connection, movieId);
        await using var transaction = await connection.BeginTransactionAsync();
        string at = Now();
        // Preserve existing UpdatedAt on conflict so playback scrubbing does not scramble Favorites ordering.
        await ExecuteAsync(connection, transaction, """
            INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating)
            VALUES($movie,0,0,0,$position,$at,0)
            ON CONFLICT(MovieId) DO UPDATE SET LastPositionSeconds=$position
            """, ("$movie", movieId), ("$position", Math.Clamp(positionSeconds, 0, 172800)), ("$at", at));
        await transaction.CommitAsync();
        LibraryCacheVersion.RecordUserStateOnlyWrite(databasePath, affectsDashboardCounts: false);
    }

    public async Task DismissRecommendationAsync(long movieId)
    {
        await using var connection = await OpenAsync();
        await EnsureMovieAsync(connection, movieId);
        if (!await TableExistsAsync(connection, null, "RecommendationFeedback"))
            return;
        string at = Now();
        await ExecuteAsync(connection, null, """
            INSERT INTO RecommendationFeedback(MovieId,Action,CreatedAt,UpdatedAt)
            VALUES($movie,'Dismissed',$at,$at)
            ON CONFLICT(MovieId) DO UPDATE SET Action='Dismissed', UpdatedAt=excluded.UpdatedAt
            """, ("$movie", movieId), ("$at", at));
        LibraryCacheVersion.RecordUserStateOnlyWrite(databasePath, affectsDashboardCounts: false);
    }

    private Task<SqliteConnection> OpenAsync() =>
        SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, foreground: true);

    internal Task<string> CreateMovieDeleteBackupAsync() => BackupDatabaseAsync("movie-delete");

    private async Task<string> BackupDatabaseAsync(string operation)
    {
        string databaseDirectory = Path.GetDirectoryName(databasePath) ?? throw new InvalidOperationException("无法确定数据库目录。");
        string operationsRoot = Path.Combine(databaseDirectory, "backups", "operations");
        string backupDirectory = Path.Combine(operationsRoot, DateTimeOffset.Now.ToString("yyyyMMdd_HHmmss_fff"));
        Directory.CreateDirectory(backupDirectory);
        string backupPath = Path.Combine(backupDirectory, $"{operation}-LocalMediaManager.db");
        await using var source = await OpenAsync();
        await using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        await destination.OpenAsync();
        source.BackupDatabase(destination);
        if (string.Equals(operation, "movie-delete", StringComparison.Ordinal))
            PruneOperationBackups(operationsRoot, operation, 10);
        return backupPath;
    }

    internal static void PruneOperationBackups(string operationsRoot, string operation, int retainCount)
    {
        if (retainCount < 1) throw new ArgumentOutOfRangeException(nameof(retainCount));
        string root = Path.GetFullPath(operationsRoot);
        if (!Directory.Exists(root)) return;
        string expectedFileName = $"{operation}-LocalMediaManager.db";
        FileInfo[] backups = Directory.EnumerateFiles(root, expectedFileName, SearchOption.AllDirectories)
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.FullName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (FileInfo backup in backups.Skip(retainCount)) {
            string fullPath = Path.GetFullPath(backup.FullName);
            string relative = Path.GetRelativePath(root, fullPath);
            if (relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
                throw new InvalidOperationException("备份清理目标超出操作备份目录。");
            File.Delete(fullPath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (directory is not null && !string.Equals(directory, root, StringComparison.OrdinalIgnoreCase) &&
                !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
    }

    private static async Task SyncLegacyFavoriteTagAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, long movieId, bool favorite)
    {
        var ids = await ReadIdsAsync(connection, transaction, "SELECT Id FROM Tags WHERE lower(trim(Name)) IN ('已收藏','我的收藏') OR lower(trim(NormalizedName)) IN ('已收藏','我的收藏')", Array.Empty<(string, object?)>());
        foreach (long tagId in ids) {
            if (favorite) await ExecuteAsync(connection, transaction, "INSERT OR IGNORE INTO MovieTags(MovieId,TagId,CreatedAt) VALUES($movie,$tag,$at)", ("$movie", movieId), ("$tag", tagId), ("$at", Now()));
            else await ExecuteAsync(connection, transaction, "DELETE FROM MovieTags WHERE MovieId=$movie AND TagId=$tag", ("$movie", movieId), ("$tag", tagId));
        }
    }

    private static readonly string[] RatingTagNames = ["五星", "四星", "三星", "二星", "一星"];

    internal static async Task SyncRatingTagAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, long movieId, int? rating)
    {
        try
        {
            await ExecuteAsync(connection, transaction, "DELETE FROM MovieTags WHERE MovieId=$movie AND TagId IN (SELECT Id FROM Tags WHERE Name IN ('五星','四星','三星','二星','一星'))", ("$movie", movieId));
            if (rating is null) return;
            string name = RatingTagNames[5 - rating.Value];
            await ExecuteAsync(connection, transaction, "INSERT OR IGNORE INTO MovieTags(MovieId,TagId,CreatedAt) SELECT $movie,Id,$at FROM Tags WHERE Name=$name", ("$movie", movieId), ("$name", name), ("$at", Now()));
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 1) { /* pre-0029 test fixture */ }
    }

    private static async Task SyncRatingFromTagsAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, long movieId)
    {
        try
        {
            long tagId = await ScalarAsync(connection, transaction, "SELECT t.Id FROM MovieTags mt JOIN Tags t ON t.Id=mt.TagId WHERE mt.MovieId=$movie AND t.Name IN ('五星','四星','三星','二星','一星') ORDER BY CASE t.Name WHEN '五星' THEN 1 WHEN '四星' THEN 2 WHEN '三星' THEN 3 WHEN '二星' THEN 4 ELSE 5 END LIMIT 1", ("$movie", movieId));
            await ExecuteAsync(connection, transaction, "DELETE FROM MovieTags WHERE MovieId=$movie AND TagId IN (SELECT Id FROM Tags WHERE Name IN ('五星','四星','三星','二星','一星')) AND TagId<>$keep", ("$movie", movieId), ("$keep", tagId));
            await ExecuteAsync(connection, transaction, "INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating) VALUES($id,0,$rating,0,0,$at,$has) ON CONFLICT(MovieId) DO UPDATE SET UserRating=excluded.UserRating,HasUserRating=excluded.HasUserRating,UpdatedAt=excluded.UpdatedAt", ("$id", movieId), ("$rating", tagId == 0 ? 0 : await ScalarAsync(connection, transaction, "SELECT CASE t.Name WHEN '五星' THEN 5 WHEN '四星' THEN 4 WHEN '三星' THEN 3 WHEN '二星' THEN 2 ELSE 1 END FROM Tags t WHERE t.Id=$id", ("$id", tagId))), ("$has", tagId == 0 ? 0 : 1), ("$at", Now()));
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 1) { }
    }

    private static async Task<int?> ReadRatingForTagAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, IReadOnlyList<long> ids)
    {
        foreach (long id in ids) { long rating = await ScalarAsync(connection, transaction, "SELECT CASE Name WHEN '五星' THEN 5 WHEN '四星' THEN 4 WHEN '三星' THEN 3 WHEN '二星' THEN 2 WHEN '一星' THEN 1 ELSE 0 END FROM Tags WHERE Id=$id", ("$id", id)); if (rating > 0) return (int)rating; }
        return null;
    }

    private static async Task<bool> IsRatingTagAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, long id) => await ScalarAsync(connection, transaction, "SELECT CASE WHEN Name IN ('五星','四星','三星','二星','一星') THEN 1 ELSE 0 END FROM Tags WHERE Id=$id", ("$id", id)) == 1;

    internal static Task UpdateRatingStateAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, long movieId, int? rating) =>
        ExecuteAsync(connection, transaction, "INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,PlayCount,LastPositionSeconds,UpdatedAt,HasUserRating) VALUES($id,0,$rating,0,0,$at,$has) ON CONFLICT(MovieId) DO UPDATE SET UserRating=excluded.UserRating,HasUserRating=excluded.HasUserRating,UpdatedAt=excluded.UpdatedAt", ("$id", movieId), ("$rating", rating ?? 0), ("$has", rating.HasValue ? 1 : 0), ("$at", Now()));

    private string Grant(string operation, long entityId) { string token = Convert.ToHexString(Guid.NewGuid().ToByteArray()); grants[token] = new(operation, entityId, DateTimeOffset.UtcNow.AddMinutes(5)); return token; }
    private void Consume(string token, string operation, long entityId) { if (!grants.TryRemove(token, out var grant) || grant.Operation != operation || grant.EntityId != entityId || grant.ExpiresAt < DateTimeOffset.UtcNow) throw new UnauthorizedAccessException("确认令牌无效或已过期，请重新预览影响范围。"); }
    private static string ValidateName(string value, string label) { string name = value?.Trim() ?? ""; if (name.Length is < 1 or > 100) throw new ArgumentException($"{label}名称长度必须为 1 到 100 个字符。"); return name; }
    private static string Normalize(string value) => value.Trim().ToLowerInvariant();
    private static bool IsManagedUserTag(string source, string name) =>
        (string.Equals(source, "User", StringComparison.OrdinalIgnoreCase) || string.Equals(source, "LegacyLabel", StringComparison.OrdinalIgnoreCase)) &&
        !ProtectedTagNames.Contains(name);
    private static string NormalizeFile(string value) => Path.GetFileName(value).Trim().ToLowerInvariant();
    public async Task<MutationResult> SetFolderCollectionCoverAsync(long libraryId, string folderPath, long movieId, CancellationToken token = default)
    {
        string normalizedFolder = NormalizeFolderCollectionPath(folderPath);
        string folderKey = normalizedFolder.ToLowerInvariant();
        string prefixLike = normalizedFolder.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "/%";

        await using var connection = await OpenAsync();
        await EnsureFolderLibraryExistsAsync(connection, libraryId, token);

        await using (var verifyCmd = connection.CreateCommand()) {
            verifyCmd.CommandText = """
                SELECT COUNT(*)
                  FROM Movies m
                  JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                 WHERE m.Id=$movie
                   AND f.LibraryId=$library
                   AND COALESCE(f.ExistsState,'')<>'Missing'
                   AND f.FolderRelativePath LIKE $prefix ESCAPE '\'
                """;
            verifyCmd.Parameters.AddWithValueSafe("$movie", movieId);
            verifyCmd.Parameters.AddWithValueSafe("$library", libraryId);
            verifyCmd.Parameters.AddWithValueSafe("$prefix", prefixLike);
            if (Convert.ToInt64(await verifyCmd.ExecuteScalarAsync(token) ?? 0L) == 0)
                throw new ArgumentException("所选分集不属于当前文件夹合集，或文件当前不可用。");
        }

        await using var transaction = await connection.BeginTransactionAsync(token);
        await ExecuteAsync(connection, transaction, """
            INSERT INTO FolderCollectionCovers(LibraryId,FolderKey,CoverMovieId,UpdatedAt)
            VALUES($library,$key,$movie,$at)
            ON CONFLICT(LibraryId,FolderKey) DO UPDATE SET
                CoverMovieId=excluded.CoverMovieId,
                UpdatedAt=excluded.UpdatedAt
            """, ("$library", libraryId), ("$key", folderKey), ("$movie", movieId), ("$at", Now()));
        long audit = await AuditAsync(connection, transaction, "FolderCollectionCoverSet", "Library", libraryId,
            new { FolderKey = folderKey }, new { FolderKey = folderKey, CoverMovieId = movieId });
        await transaction.CommitAsync(token);
        LibraryCacheVersion.BumpMetadata(databasePath);
        return new(true, audit, "已设为文件夹合集封面。");
    }

    public async Task<MutationResult> ClearFolderCollectionCoverAsync(long libraryId, string folderPath, CancellationToken token = default)
    {
        string normalizedFolder = NormalizeFolderCollectionPath(folderPath);
        string folderKey = normalizedFolder.ToLowerInvariant();

        await using var connection = await OpenAsync();
        await EnsureFolderLibraryExistsAsync(connection, libraryId, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        long? previousMovieId = null;
        await using (var readCmd = connection.CreateCommand()) {
            readCmd.Transaction = (SqliteTransaction)transaction;
            readCmd.CommandText = "SELECT CoverMovieId FROM FolderCollectionCovers WHERE LibraryId=$library AND FolderKey=$key LIMIT 1";
            readCmd.Parameters.AddWithValueSafe("$library", libraryId);
            readCmd.Parameters.AddWithValueSafe("$key", folderKey);
            object? raw = await readCmd.ExecuteScalarAsync(token);
            if (raw is not null and not DBNull) previousMovieId = Convert.ToInt64(raw);
        }
        await ExecuteAsync(connection, transaction,
            "DELETE FROM FolderCollectionCovers WHERE LibraryId=$library AND FolderKey=$key",
            ("$library", libraryId), ("$key", folderKey));
        long audit = await AuditAsync(connection, transaction, "FolderCollectionCoverClear", "Library", libraryId,
            new { FolderKey = folderKey, CoverMovieId = previousMovieId }, new { FolderKey = folderKey, CoverMovieId = (long?)null });
        await transaction.CommitAsync(token);
        LibraryCacheVersion.BumpMetadata(databasePath);
        return new(previousMovieId.HasValue, audit, "已恢复自动挑选合集封面。");
    }

    internal static bool TryResolveFavoriteEntityType(
        string? raw,
        out string canonicalType,
        out string tableName,
        out string displayLabel)
    {
        switch ((raw ?? string.Empty).Trim().ToLowerInvariant()) {
            case "actor":
            case "actors":
                canonicalType = "actor";
                tableName = "Actors";
                displayLabel = "演员";
                return true;
            case "genre":
            case "genres":
                canonicalType = "genre";
                tableName = "Genres";
                displayLabel = "标签";
                return true;
            case "studio":
            case "studios":
                canonicalType = "studio";
                tableName = "Studios";
                displayLabel = "厂商";
                return true;
            case "director":
            case "directors":
                canonicalType = "director";
                tableName = "Directors";
                displayLabel = "导演";
                return true;
            case "series":
                canonicalType = "series";
                tableName = "Series";
                displayLabel = "系列";
                return true;
            default:
                canonicalType = string.Empty;
                tableName = string.Empty;
                displayLabel = string.Empty;
                return false;
        }
    }

    public async Task<EntityFavoriteResultDto> SetEntityFavoriteAsync(
        string entityType,
        long entityId,
        bool favorite,
        CancellationToken token = default)
    {
        if (!TryResolveFavoriteEntityType(entityType, out string canonicalType, out string tableName, out string displayLabel))
            throw new ArgumentException("仅支持收藏演员、标签、厂商、导演或系列。");
        if (entityId <= 0)
            throw new ArgumentException("实体 ID 无效。");

        await using var connection = await OpenAsync();
        if (!await TableExistsAsync(connection, null, "UserEntityFavorites"))
            throw new InvalidOperationException("数据库尚未升级到支持实体收藏的版本 (0045)。");
        if (!await TableExistsAsync(connection, null, tableName))
            throw new KeyNotFoundException($"{displayLabel}不存在。");

        string? name;
        await using (var nameCmd = connection.CreateCommand()) {
            nameCmd.CommandText = $"SELECT Name FROM {tableName} WHERE Id=$id LIMIT 1";
            nameCmd.Parameters.AddWithValueSafe("$id", entityId);
            object? rawName = await nameCmd.ExecuteScalarAsync(token);
            if (rawName is null or DBNull)
                throw new KeyNotFoundException($"{displayLabel}不存在。");
            name = Convert.ToString(rawName) ?? string.Empty;
        }

        await using var transaction = await connection.BeginTransactionAsync(token);
        bool changed;
        await using (var cmd = connection.CreateCommand()) {
            cmd.Transaction = (SqliteTransaction)transaction;
            if (favorite) {
                cmd.CommandText = "INSERT OR IGNORE INTO UserEntityFavorites(EntityType, EntityId, CreatedAt) VALUES($type, $id, $at)";
                cmd.Parameters.AddWithValueSafe("$type", canonicalType);
                cmd.Parameters.AddWithValueSafe("$id", entityId);
                cmd.Parameters.AddWithValueSafe("$at", Now());
            } else {
                cmd.CommandText = "DELETE FROM UserEntityFavorites WHERE EntityType=$type AND EntityId=$id";
                cmd.Parameters.AddWithValueSafe("$type", canonicalType);
                cmd.Parameters.AddWithValueSafe("$id", entityId);
            }
            changed = await cmd.ExecuteNonQueryAsync(token) > 0;
        }
        await transaction.CommitAsync(token);

        if (changed)
            LibraryCacheVersion.BumpMetadata(databasePath);

        string message = favorite
            ? $"已收藏{displayLabel}「{name}」"
            : $"已取消收藏{displayLabel}「{name}」";
        return new(canonicalType, entityId, favorite, changed, message);
    }

    public async Task<RenameKeptDuplicateResultDto> RenameKeptDuplicateAsync(
        RenameKeptDuplicateCommand command,
        CancellationToken token = default)
    {
        if (command.MovieId <= 0)
            throw new ArgumentException("影片 ID 无效。");

        string? requestedTitle = string.IsNullOrWhiteSpace(command.NewTitle) ? null : command.NewTitle.Trim();
        string? requestedFileName = string.IsNullOrWhiteSpace(command.NewFileName) ? null : command.NewFileName.Trim();
        if (requestedTitle is null && requestedFileName is null)
            throw new ArgumentException("请至少提供要修改的影片标题或视频文件名。");

        await using var connection = await OpenAsync();
        await EnsureMovieAsync(connection, command.MovieId);

        string currentTitle = string.Empty;
        bool isScraped = false;
        await using (var titleCmd = connection.CreateCommand()) {
            titleCmd.CommandText = "SELECT COALESCE(Title,''), COALESCE(IsScraped,0) FROM Movies WHERE Id=$id LIMIT 1";
            titleCmd.Parameters.AddWithValueSafe("$id", command.MovieId);
            await using var tr = await titleCmd.ExecuteReaderAsync(token);
            if (await tr.ReadAsync(token)) {
                currentTitle = tr.GetString(0);
                isScraped = tr.GetInt64(1) != 0;
            }
        }

        long? targetFileId = null;
        string? sourcePath = null;
        string? currentFileName = null;
        string? destinationPath = null;
        string? finalFileName = null;

        if (requestedFileName is not null) {
            if (command.MediaFileId is null or <= 0)
                throw new ArgumentException("修改文件名时必须指定目标视频文件 ID。");
            if (requestedFileName.Contains('/') || requestedFileName.Contains('\\') || requestedFileName.Contains("..", StringComparison.Ordinal))
                throw new ArgumentException("文件名不能包含路径分隔符或 .. 段。");
            char[] invalidChars = Path.GetInvalidFileNameChars();
            if (requestedFileName.IndexOfAny(invalidChars) >= 0)
                throw new ArgumentException("文件名包含系统不允许的字符。");

            bool hasReadOnlyCol = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", token);
            string readOnlyExpr = hasReadOnlyCol ? "COALESCE(l.IsReadOnlySidecar,0)" : "0";
            await using var fileCmd = connection.CreateCommand();
            fileCmd.CommandText = $"""
                SELECT f.Id, f.FilePath, f.FileName, {readOnlyExpr}
                  FROM MediaFiles f
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE f.Id=$fid AND f.MovieId=$mid AND f.MediaType='Video'
                 LIMIT 1
                """;
            fileCmd.Parameters.AddWithValueSafe("$fid", command.MediaFileId.Value);
            fileCmd.Parameters.AddWithValueSafe("$mid", command.MovieId);
            await using var fr = await fileCmd.ExecuteReaderAsync(token);
            if (!await fr.ReadAsync(token))
                throw new KeyNotFoundException("未找到对应的保留视频文件。");
            targetFileId = fr.GetInt64(0);
            sourcePath = fr.GetString(1);
            currentFileName = fr.GetString(2);
            bool isReadOnlyLib = fr.GetInt64(3) == 1;
            if (isReadOnlyLib)
                throw new InvalidOperationException("只读资料库禁止修改磁盘原始视频文件名。");
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                throw new InvalidOperationException("磁盘原视频文件不存在，无法重命名。");

            string srcExt = Path.GetExtension(sourcePath);
            string suppliedExt = Path.GetExtension(requestedFileName);
            string baseFileName = requestedFileName;
            if (!string.IsNullOrEmpty(srcExt)) {
                if (string.IsNullOrEmpty(suppliedExt)) {
                    baseFileName = requestedFileName + srcExt;
                } else if (!string.Equals(suppliedExt, srcExt, StringComparison.OrdinalIgnoreCase)) {
                    throw new ArgumentException($"禁止更改视频扩展名（请保持 {srcExt}）。");
                }
            }
            string stemOnly = Path.GetFileNameWithoutExtension(baseFileName).Trim();
            if (string.IsNullOrWhiteSpace(stemOnly))
                throw new ArgumentException("文件名主体不能为空。");

            if (requestedTitle is null) {
                string oldStem = Path.GetFileNameWithoutExtension(currentFileName ?? string.Empty).Trim();
                if (!isScraped
                    || string.IsNullOrWhiteSpace(currentTitle)
                    || string.Equals(currentTitle.Trim(), oldStem, StringComparison.OrdinalIgnoreCase)) {
                    requestedTitle = stemOnly;
                }
            }

            finalFileName = stemOnly + srcExt;
            string dir = Path.GetDirectoryName(sourcePath) ?? throw new InvalidOperationException("无法定位文件所在目录。");
            destinationPath = Path.Combine(dir, finalFileName);
            string normDest = Path.GetFullPath(destinationPath);
            string normSrc = Path.GetFullPath(sourcePath);

            if (!string.Equals(normSrc, normDest, StringComparison.Ordinal)) {
                bool isCaseOnly = string.Equals(normSrc, normDest, StringComparison.OrdinalIgnoreCase);
                if (!isCaseOnly && (File.Exists(destinationPath) || Directory.Exists(destinationPath)))
                    throw new InvalidOperationException("同目录下已存在同名文件，请更换文件名。");

                await using var dupCheck = connection.CreateCommand();
                dupCheck.CommandText = """
                    SELECT COUNT(*)
                      FROM MediaFiles
                     WHERE Id<>$fid AND NormalizedPath=$norm
                    """;
                dupCheck.Parameters.AddWithValueSafe("$fid", targetFileId.Value);
                dupCheck.Parameters.AddWithValueSafe("$norm", normDest.ToLowerInvariant());
                if (Convert.ToInt64(await dupCheck.ExecuteScalarAsync(token) ?? 0L) > 0)
                    throw new InvalidOperationException("数据库中已存在指向该路径的其他文件记录。");
            } else {
                destinationPath = null;
                finalFileName = currentFileName;
            }
        }

        bool titleChanged = requestedTitle is not null && !string.Equals(requestedTitle, currentTitle, StringComparison.Ordinal);
        bool fileChanged = destinationPath is not null && sourcePath is not null && targetFileId.HasValue;
        if (!titleChanged && !fileChanged) {
            return new(false, currentTitle, currentFileName, sourcePath, "名称未发生变化。");
        }

        string? movedFrom = null;
        string? movedTo = null;
        if (fileChanged) {
            bool isCaseOnly = string.Equals(Path.GetFullPath(sourcePath!), Path.GetFullPath(destinationPath!), StringComparison.OrdinalIgnoreCase);
            if (isCaseOnly) {
                string tempPath = Path.Combine(Path.GetDirectoryName(sourcePath!)!, $".lmm-rename-{Guid.NewGuid():N}{Path.GetExtension(sourcePath!)}");
                File.Move(sourcePath!, tempPath);
                try {
                    File.Move(tempPath, destinationPath!);
                } catch {
                    if (File.Exists(tempPath) && !File.Exists(sourcePath!)) File.Move(tempPath, sourcePath!);
                    throw;
                }
            } else {
                File.Move(sourcePath!, destinationPath!);
            }
            movedFrom = sourcePath;
            movedTo = destinationPath;
        }

        try {
            string now = Now();
            await using var transaction = await connection.BeginTransactionAsync(token);
            if (titleChanged) {
                await ExecuteAsync(connection, transaction,
                    "UPDATE Movies SET Title=$title, SortTitle=$title, UpdatedAt=$at WHERE Id=$id",
                    ("$title", requestedTitle!), ("$at", now), ("$id", command.MovieId));
                if (await TableExistsAsync(connection, transaction, "MovieManualEdits")) {
                    await ExecuteAsync(connection, transaction,
                        "INSERT OR REPLACE INTO MovieManualEdits(MovieId,FieldName,UpdatedAt) VALUES($movie,'Title',$at)",
                        ("$movie", command.MovieId), ("$at", now));
                }
            }
            if (fileChanged && targetFileId.HasValue && destinationPath is not null && finalFileName is not null) {
                bool hasIdentityCols = await ColumnExistsAsync(connection, "MediaFiles", "RenamedByLmm", token, transaction);
                string normDest = Path.GetFullPath(destinationPath).ToLowerInvariant();
                if (hasIdentityCols) {
                    await ExecuteAsync(connection, transaction, """
                        UPDATE MediaFiles
                           SET FilePath=$path, NormalizedPath=$norm, FileName=$name, RenamedByLmm=1, ManagedFileName=$name, UpdatedAt=$at
                         WHERE Id=$id
                        """, ("$path", destinationPath), ("$norm", normDest), ("$name", finalFileName), ("$at", now), ("$id", targetFileId.Value));
                } else {
                    await ExecuteAsync(connection, transaction,
                        "UPDATE MediaFiles SET FilePath=$path, NormalizedPath=$norm, FileName=$name, UpdatedAt=$at WHERE Id=$id",
                        ("$path", destinationPath), ("$norm", normDest), ("$name", finalFileName), ("$at", now), ("$id", targetFileId.Value));
                }
            }
            await AuditAsync(connection, transaction, "DuplicateKeepRename", "Movie", command.MovieId,
                new { Title = currentTitle, FileName = currentFileName, FilePath = sourcePath },
                new { Title = titleChanged ? requestedTitle : currentTitle, FileName = finalFileName, FilePath = movedTo ?? sourcePath });
            await transaction.CommitAsync(token);
        } catch {
            if (movedFrom is not null && movedTo is not null && File.Exists(movedTo) && !File.Exists(movedFrom)) {
                try { File.Move(movedTo, movedFrom); } catch { /* best-effort rollback */ }
            }
            throw;
        }

        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        string updatedTitle = titleChanged ? requestedTitle! : currentTitle;
        return new(true, updatedTitle, finalFileName, movedTo ?? sourcePath, "已保存保留影片名称。");
    }

    private static async Task<bool> ColumnExistsAsync(SqliteConnection connection, string table, string column, CancellationToken token, System.Data.Common.DbTransaction? tx = null)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx as SqliteTransaction;
        cmd.CommandText = $"PRAGMA table_info({table})";
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string NormalizeFolderCollectionPath(string? value)
    {
        string trimmed = (value ?? string.Empty).Replace('\\', '/').Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ArgumentException("文件夹合集路径不能为空。");
        var segments = new List<string>();
        foreach (string part in trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries)) {
            if (part is "." or "..")
                throw new ArgumentException("文件夹合集路径包含非法段。");
            segments.Add(part);
        }
        if (segments.Count == 0) throw new ArgumentException("文件夹合集路径不能为空。");
        return string.Join('/', segments);
    }

    private static async Task EnsureFolderLibraryExistsAsync(SqliteConnection connection, long libraryId, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*)
              FROM Libraries
             WHERE Id=$library
               AND IsEnabled=1
               AND (LibraryType='Folder' OR (LibraryType='Local' AND COALESCE(IsFolder,0)=1))
            """;
        cmd.Parameters.AddWithValueSafe("$library", libraryId);
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token) ?? 0L) == 0)
            throw new ArgumentException("目标媒体库不是可用的文件夹媒体库。");
    }

    private static async Task EnsureMovieAsync(SqliteConnection c, long id, System.Data.Common.DbTransaction? tx = null) { if (await ScalarAsync(c, tx, "SELECT COUNT(*) FROM Movies WHERE Id=$id", ("$id", id)) == 0) throw new KeyNotFoundException("影片不存在。"); }
    private static async Task EnsureTagAsync(SqliteConnection c, long id, System.Data.Common.DbTransaction tx) { if (await ScalarAsync(c, tx, "SELECT COUNT(*) FROM Tags WHERE Id=$id", ("$id", id)) == 0) throw new KeyNotFoundException($"标签 {id} 不存在。"); }
    private static async Task EnsureActorAsync(SqliteConnection c, long id, System.Data.Common.DbTransaction tx) { if (await ScalarAsync(c, tx, "SELECT COUNT(*) FROM Actors WHERE Id=$id", ("$id", id)) == 0) throw new KeyNotFoundException($"演员 {id} 不存在。"); }
    private static async Task<(bool Favorite, double Rating, bool HasRating)> ReadStateAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, long id) { await using var cmd=c.CreateCommand();cmd.Transaction=(SqliteTransaction)tx;cmd.CommandText="SELECT IsFavorite,UserRating,HasUserRating FROM UserMovieState WHERE MovieId=$id";cmd.Parameters.AddWithValueSafe("$id",id);await using var r=await cmd.ExecuteReaderAsync();return await r.ReadAsync()?(r.GetInt64(0)==1,r.GetDouble(1),r.GetInt64(2)==1):(false,0,false); }
    private static async Task<dynamic?> ReadTagAsync(SqliteConnection c, long id, System.Data.Common.DbTransaction? tx=null)
    {
        try { await using var cmd=c.CreateCommand(); cmd.Transaction=tx as SqliteTransaction; cmd.CommandText="SELECT Id,Name,Description,Color,Source,CategoryId FROM Tags WHERE Id=$id"; cmd.Parameters.AddWithValueSafe("$id",id); await using var r=await cmd.ExecuteReaderAsync(); return await r.ReadAsync()?new { Id=r.GetInt64(0),Name=r.GetString(1),Description=r.IsDBNull(2)?null:r.GetString(2),Color=r.IsDBNull(3)?null:r.GetString(3),Source=r.GetString(4),CategoryId=r.IsDBNull(5)?(long?)null:r.GetInt64(5)}:null; }
        catch (SqliteException error) when (error.SqliteErrorCode == 1) { await using var cmd=c.CreateCommand(); cmd.Transaction=tx as SqliteTransaction; cmd.CommandText="SELECT Id,Name,Description,Color,Source FROM Tags WHERE Id=$id"; cmd.Parameters.AddWithValueSafe("$id",id); await using var r=await cmd.ExecuteReaderAsync(); return await r.ReadAsync()?new { Id=r.GetInt64(0),Name=r.GetString(1),Description=r.IsDBNull(2)?null:r.GetString(2),Color=r.IsDBNull(3)?null:r.GetString(3),Source=r.GetString(4),CategoryId=(long?)null}:null; }
    }
    private static async Task<dynamic?> ReadActorAsync(SqliteConnection c, long id, System.Data.Common.DbTransaction? tx=null, bool hasExtended = false) { await using var cmd=c.CreateCommand();cmd.Transaction=tx as SqliteTransaction;string ext = hasExtended ? ",Measurements,BloodType,DebutDate,SourceUrl" : ",NULL,NULL,NULL,NULL";cmd.CommandText=$"SELECT Id,Name,Alias,Gender,BirthDate,Description,HeightCm,Cup,BirthPlace,ActivityPeriod,ProfileFieldSourcesJson{ext} FROM Actors WHERE Id=$id";cmd.Parameters.AddWithValueSafe("$id",id);await using var r=await cmd.ExecuteReaderAsync();return await r.ReadAsync()?new {Id=r.GetInt64(0),Name=r.GetString(1),Alias=r.IsDBNull(2)?null:r.GetString(2),Gender=r.IsDBNull(3)?(int?)null:r.GetInt32(3),BirthDate=r.IsDBNull(4)?null:r.GetString(4),Description=r.IsDBNull(5)?null:r.GetString(5),HeightCm=r.IsDBNull(6)?(int?)null:r.GetInt32(6),Cup=r.IsDBNull(7)?null:r.GetString(7),BirthPlace=r.IsDBNull(8)?null:r.GetString(8),ActivityPeriod=r.IsDBNull(9)?null:r.GetString(9),ProfileFieldSourcesJson=r.GetString(10),Measurements=r.IsDBNull(11)?null:r.GetString(11),BloodType=r.IsDBNull(12)?null:r.GetString(12),DebutDate=r.IsDBNull(13)?null:r.GetString(13),SourceUrl=r.IsDBNull(14)?null:r.GetString(14)}:null; }
    private static async Task<long> AuditAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string operation, string entity, long? id, object? before, object? after) { await using var cmd=c.CreateCommand();cmd.Transaction=(SqliteTransaction)tx;cmd.CommandText="INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt) VALUES($op,$entity,$id,$before,$after,$at);SELECT last_insert_rowid();";cmd.Parameters.AddWithValueSafe("$op",operation);cmd.Parameters.AddWithValueSafe("$entity",entity);cmd.Parameters.AddWithValueSafe("$id",(object?)id??DBNull.Value);cmd.Parameters.AddWithValueSafe("$before",before is null?DBNull.Value:JsonSerializer.Serialize(before));cmd.Parameters.AddWithValueSafe("$after",after is null?DBNull.Value:JsonSerializer.Serialize(after));cmd.Parameters.AddWithValueSafe("$at",Now());return Convert.ToInt64(await cmd.ExecuteScalarAsync()); }
    private static async Task<long> RecordTaskAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string type, string status, string result, long completed=0) { await using var cmd=c.CreateCommand();cmd.Transaction=(SqliteTransaction)tx;cmd.CommandText="INSERT INTO Tasks(TaskType,Status,Progress,TotalItems,CompletedItems,ResultJson,CreatedAt,StartedAt,CompletedAt) VALUES($type,$status,100,$total,$completed,$result,$at,$at,$at);SELECT last_insert_rowid();";cmd.Parameters.AddWithValueSafe("$type",type);cmd.Parameters.AddWithValueSafe("$status",status);cmd.Parameters.AddWithValueSafe("$total",completed);cmd.Parameters.AddWithValueSafe("$completed",completed);cmd.Parameters.AddWithValueSafe("$result",JsonSerializer.Serialize(new { message=result }));cmd.Parameters.AddWithValueSafe("$at",Now());return Convert.ToInt64(await cmd.ExecuteScalarAsync()); }
    private static async Task ExecuteAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string sql, params (string Name, object? Value)[] args) { await using var cmd=c.CreateCommand();cmd.Transaction=tx as SqliteTransaction;cmd.CommandText=sql;foreach(var a in args)cmd.Parameters.AddWithValueSafe(a.Name,a.Value??DBNull.Value);await cmd.ExecuteNonQueryAsync(); }
    private static async Task<long> ScalarAsync(SqliteConnection c, string sql, params (string Name, object? Value)[] args)=>await ScalarAsync(c,null,sql,args);
    private static async Task<long> ScalarAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string sql, params (string Name, object? Value)[] args){await using var cmd=c.CreateCommand();cmd.Transaction=tx as SqliteTransaction;cmd.CommandText=sql;foreach(var a in args)cmd.Parameters.AddWithValueSafe(a.Name,a.Value??DBNull.Value);return Convert.ToInt64(await cmd.ExecuteScalarAsync()??0L);}
    private static async Task<IReadOnlyList<long>> ReadIdsAsync(SqliteConnection c,System.Data.Common.DbTransaction tx,string sql,params (string Name,object? Value)[] args){await using var cmd=c.CreateCommand();cmd.Transaction=(SqliteTransaction)tx;cmd.CommandText=sql;foreach(var a in args)cmd.Parameters.AddWithValueSafe(a.Name,a.Value??DBNull.Value);var ids=new List<long>();await using var r=await cmd.ExecuteReaderAsync();while(await r.ReadAsync())ids.Add(r.GetInt64(0));return ids;}
    private static Task<bool> TableExistsAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string table) =>
        SqlitePriority.TableExistsAsync(c, table, transaction: tx as SqliteTransaction);
    private sealed record PreviewGrant(string Operation, long EntityId, DateTimeOffset ExpiresAt);
}

public sealed record PlaybackHistoryClearResult(long ClearedMovies, long ClearedHistoryRows, long AuditId, string Message);
