using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record ActorCategoryCommand(string Name);
public sealed record ActorCategoryOrderCommand(int SortOrder);
public sealed record ActorCategoryAssignmentCommand(long CategoryId);
public sealed record CustomActorCreateCommand(
    string Name,
    string? Alias = null,
    int? Gender = null,
    string? BirthDate = null,
    string? Description = null,
    long? CategoryId = null,
    IReadOnlyList<long>? LinkMovieIds = null,
    bool AutoLinkMatchedMovies = false);
public sealed record CustomActorOptionDto(long Id, string Name, string? Alias, long MovieCount, long CategoryId, string? ImageUrl, bool IsFavorite = false);
public sealed record ActorCategoryDto(long Id, string Name, int SortOrder, bool IsSystem, IReadOnlyList<CustomActorOptionDto> Actors);
public sealed record ActorMergeCommand(IReadOnlyList<long> SourceActorIds, string TargetName, long? CategoryId = null);
public sealed record ActorMergeMutationResult(bool Changed, long AuditId, string Message, long TargetId, long MovieCount);
public sealed record ActorRecommendationDto(
    string Name,
    string Source,
    string SourceLabel,
    string SuggestedCategory,
    long MovieCount,
    IReadOnlyList<long> MovieIds,
    IReadOnlyList<string> SampleTitles,
    long? ExistingActorId = null,
    bool AlreadyLinked = false,
    IReadOnlyList<string>? SuggestedAliases = null);
public sealed record ActorRecommendationAdoptItem(
    string Name,
    string? Alias,
    long? CategoryId,
    bool LinkMatchedMovies,
    IReadOnlyList<long>? MovieIds = null,
    string? OriginalName = null);
public sealed record ActorRecommendationAdoptCommand(IReadOnlyList<ActorRecommendationAdoptItem> Items);
public sealed record ActorRecommendationIgnoreCommand(IReadOnlyList<string> Names);
public sealed record ActorRecommendationAdoptResult(int CreatedCount, int PromotedCount, int LinkedRelations, string Message, int MergedCount = 0);
public sealed record ActorDuplicateGroupDto(
    string GroupKey,
    string SuggestedTargetName,
    string Reason,
    bool HighConfidence,
    IReadOnlyList<CustomActorOptionDto> Actors);
public sealed record ActorLinkMatchedResult(long ActorId, int LinkedCount, long TotalMovies, string Message);
public sealed record ActorLinkAllMatchedResult(int ScannedActors, int UpdatedActors, int LinkedRelations, string Message);
public sealed record ActorDeleteCommand(string ConfirmationToken, bool UnlinkMovies = false);
public sealed record EmptyActorItemDto(
    long Id,
    string Name,
    string Source,
    string? Alias,
    bool IsCustom,
    bool HasUserEditedProfile,
    bool HasAvatar,
    string? CreatedAt,
    bool IsFavorite = false,
    string Reason = "Empty",
    int MovieCount = 0);
public sealed record EmptyActorCleanPreviewDto(
    int TotalEmpty,
    int EligibleCount,
    int SystemCount,
    int CustomCount,
    int UserEditedCount,
    int AvatarFileCount,
    bool IncludeCustom,
    bool IncludeUserEdited,
    string ConfirmationToken,
    IReadOnlyList<EmptyActorItemDto> Items,
    bool Truncated,
    int FavoriteCount = 0,
    bool IncludeFavorites = false,
    int MaleActorCount = 0,
    int DirtyNameCount = 0,
    bool IncludeMaleActors = false,
    bool IncludeDirtyNames = false);
public sealed record EmptyActorCleanCommand(
    string ConfirmationToken,
    bool IncludeCustom = false,
    bool IncludeUserEdited = false,
    IReadOnlyList<long>? ActorIds = null,
    IReadOnlyList<long>? ExcludedIds = null,
    bool AllMatching = false,
    bool IncludeFavorites = false,
    bool IncludeMaleActors = false,
    bool IncludeDirtyNames = false);
public sealed record EmptyActorCleanResultDto(
    int DeletedCount,
    int SkippedCount,
    int RetainedAvatarCount,
    long? AuditId,
    string Message);

public sealed class ActorCatalogService(
    string databasePath,
    string? orphanImageRoot = null,
    MediaStoragePathResolver? mediaStorageResolver = null)
{
    private const string IgnoredRecommendationsKey = "actor.recommendations.ignored";
    private const string ActiveMovieExistsSql =
        "EXISTS(SELECT 1 FROM MediaFiles mf WHERE mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing')";
    private readonly ConcurrentDictionary<string, PreviewGrant> deleteGrants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, EmptyCleanGrant> emptyCleanGrants = new(StringComparer.Ordinal);
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static string Normalize(string value) => value.Trim().ToLowerInvariant();

    public async Task<IReadOnlyList<ActorCategoryDto>> ReadGroupsAsync(string bridgeUrl = "")
    {
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        if (!await SqlitePriority.TableExistsAsync(connection, "ActorCategories"))
            return [];

        var categories = new List<(long Id, string Name, int Sort, bool System)>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = "SELECT Id,Name,SortOrder,IsSystem FROM ActorCategories ORDER BY SortOrder,Id";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                categories.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3) == 1));
        }

        if (categories.Count == 0) return [];
        long fallbackCategoryId = categories.FirstOrDefault(c => c.Name == "其他").Id;
        if (fallbackCategoryId == 0) fallbackCategoryId = categories[^1].Id;

        var actorsByCategory = new Dictionary<long, List<CustomActorOptionDto>>();
        foreach (var category in categories) actorsByCategory[category.Id] = [];

        bool hasImageAssets = await SqlitePriority.TableExistsAsync(connection, "ImageAssets");
        bool hasFavorites = await SqlitePriority.TableExistsAsync(connection, "UserEntityFavorites");
        string favoriteExpr = hasFavorites
            ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='actor' AND f.EntityId=a.Id)"
            : "0";
        string prefix = string.IsNullOrWhiteSpace(bridgeUrl) ? string.Empty : bridgeUrl.TrimEnd('/');
        await using (var command = connection.CreateCommand()) {
            command.CommandText = $"""
                SELECT a.Id, a.Name, a.Alias, a.CategoryId, COUNT(DISTINCT CASE WHEN {ActiveMovieExistsSql} THEN m.Id END) AS MovieCount, {favoriteExpr} AS IsFavorite
                  FROM Actors a
                  LEFT JOIN MovieActors ma ON ma.ActorId=a.Id
                  LEFT JOIN Movies m ON m.Id=ma.MovieId
                 WHERE a.Id>0 AND a.Source='User'
                 GROUP BY a.Id, a.Name, a.Alias, a.CategoryId
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) {
                long id = reader.GetInt64(0);
                string name = reader.GetString(1);
                string? rawAlias = reader.IsDBNull(2) ? null : reader.GetString(2);
                string? alias = MergeAliasStrings(rawAlias, null, name);
                long categoryId = reader.IsDBNull(3) ? fallbackCategoryId : reader.GetInt64(3);
                long movieCount = reader.GetInt64(4);
                bool isFavorite = reader.GetInt64(5) == 1;
                if (!actorsByCategory.TryGetValue(categoryId, out var list))
                    list = actorsByCategory[fallbackCategoryId];
                string? imageUrl = hasImageAssets || !string.IsNullOrEmpty(prefix)
                    ? $"{prefix}/api/actors/{id}/image?variant=thumbnail"
                    : null;
                list.Add(new(id, name, alias, movieCount, categoryId, imageUrl, isFavorite));
            }
        }

        return categories.Select(category => new ActorCategoryDto(
            category.Id,
            category.Name,
            category.Sort,
            category.System,
            actorsByCategory[category.Id]
                .OrderByDescending(actor => actor.MovieCount)
                .ThenBy(actor => actor.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray())).ToArray();
    }

    public async Task<(long Id, MutationResult Result)> CreateCategoryAsync(ActorCategoryCommand input)
    {
        string name = ValidateName(input.Name, "分类");
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = await connection.BeginTransactionAsync();
        long sort = await ScalarAsync(connection, tx, "SELECT COALESCE(MAX(SortOrder),-1)+1 FROM ActorCategories");
        long id;
        try {
            id = await ScalarAsync(connection, tx,
                "INSERT INTO ActorCategories(Name,NormalizedName,SortOrder,IsSystem,CreatedAt,UpdatedAt) VALUES($name,$normalized,$sort,0,$at,$at);SELECT last_insert_rowid();",
                ("$name", name), ("$normalized", Normalize(name)), ("$sort", sort), ("$at", Now()));
        } catch (SqliteException ex) when (ex.SqliteErrorCode == 19) {
            throw new InvalidOperationException("同名演员分类已存在。");
        }
        await tx.CommitAsync();
        return (id, new(true, 0, "演员分类已创建。"));
    }

    public async Task<MutationResult> UpdateCategoryAsync(long id, ActorCategoryCommand input)
    {
        string name = ValidateName(input.Name, "分类");
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = await connection.BeginTransactionAsync();
        if (await ScalarAsync(connection, tx, "SELECT COUNT(*) FROM ActorCategories WHERE Id=$id", ("$id", id)) == 0)
            throw new KeyNotFoundException("演员分类不存在。");
        try {
            await ExecuteAsync(connection, tx,
                "UPDATE ActorCategories SET Name=$name,NormalizedName=$normalized,UpdatedAt=$at WHERE Id=$id",
                ("$name", name), ("$normalized", Normalize(name)), ("$at", Now()), ("$id", id));
        } catch (SqliteException ex) when (ex.SqliteErrorCode == 19) {
            throw new InvalidOperationException("同名演员分类已存在。");
        }
        await tx.CommitAsync();
        return new(true, 0, "演员分类已更新。");
    }

    public async Task<MutationResult> ReorderCategoryAsync(long id, ActorCategoryOrderCommand input)
    {
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = await connection.BeginTransactionAsync();
        if (await ScalarAsync(connection, tx, "SELECT COUNT(*) FROM ActorCategories WHERE Id=$id", ("$id", id)) == 0)
            throw new KeyNotFoundException("演员分类不存在。");
        var ids = new List<long>();
        await using (var command = connection.CreateCommand()) {
            command.Transaction = (SqliteTransaction)tx;
            command.CommandText = "SELECT Id FROM ActorCategories ORDER BY SortOrder,Id";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) ids.Add(reader.GetInt64(0));
        }
        int current = ids.IndexOf(id);
        int target = Math.Clamp(input.SortOrder, 0, Math.Max(0, ids.Count - 1));
        ids.Remove(id);
        ids.Insert(target, id);
        for (int index = 0; index < ids.Count; index++)
            await ExecuteAsync(connection, tx, "UPDATE ActorCategories SET SortOrder=$sort,UpdatedAt=$at WHERE Id=$id",
                ("$sort", index), ("$at", Now()), ("$id", ids[index]));
        await tx.CommitAsync();
        return new(current != target, 0, current == target ? "分类顺序未改变。" : "分类顺序已更新。");
    }

    public async Task<MutationResult> DeleteCategoryAsync(long id)
    {
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = await connection.BeginTransactionAsync();
        if (await ScalarAsync(connection, tx, "SELECT COUNT(*) FROM ActorCategories WHERE Id=$id", ("$id", id)) == 0)
            throw new KeyNotFoundException("演员分类不存在。");
        long count = await ScalarAsync(connection, tx, "SELECT COUNT(*) FROM Actors WHERE CategoryId=$id", ("$id", id));
        if (count > 0)
            throw new InvalidOperationException($"该分类仍包含 {count} 位演员，请先移动或合并演员后再删除。");
        await ExecuteAsync(connection, tx, "DELETE FROM ActorCategories WHERE Id=$id", ("$id", id));
        await tx.CommitAsync();
        return new(true, 0, "演员分类已删除。");
    }

    public async Task<(long Id, bool Promoted, int LinkedMovies, MutationResult Result)> CreateCustomActorAsync(CustomActorCreateCommand input)
    {
        string name = ValidateName(input.Name, "演员");
        string normalized = Normalize(name);
        string? alias = MergeAliasStrings(input.Alias, null, name);
        string? birthDate = string.IsNullOrWhiteSpace(input.BirthDate) ? null : input.BirthDate.Trim();
        string? description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        long[] explicitMovieIds = (input.LinkMovieIds ?? []).Where(id => id > 0).Distinct().ToArray();

        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = await connection.BeginTransactionAsync();
        long categoryId = await ResolveCategoryIdAsync(connection, (SqliteTransaction)tx, input.CategoryId);

        bool hasFieldSources = await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", (SqliteTransaction)tx);
        (long existingId, string? existingName, string? existingSource, string? existingAlias) =
            await FindMatchingActorAsync(connection, (SqliteTransaction)tx, name, alias);
        string now = Now();
        long actorId;
        bool promoted = false;
        long auditId;
        string finalName;
        string? finalAlias;
        if (existingId > 0) {
            if (string.Equals(existingSource, "User", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"已存在相同或别名冲突的自定义演员「{existingName}」，请直接编辑或合并。");

            promoted = true;
            finalName = string.IsNullOrWhiteSpace(existingName) ? name : existingName;
            string? extraAlias = !string.Equals(CanonicalKey(finalName), CanonicalKey(name), StringComparison.Ordinal) ? name : null;
            string? incomingAliases = MergeAliasStrings(alias, extraAlias, finalName);
            finalAlias = MergeAliasStrings(existingAlias, incomingAliases, finalName);
            if (hasFieldSources) {
                string? existingSourcesJson = await ReadActorFieldSourcesJsonAsync(connection, (SqliteTransaction)tx, existingId);
                var editedFields = new List<string>(4);
                if (!string.IsNullOrWhiteSpace(finalAlias) && !string.Equals(finalAlias, existingAlias, StringComparison.Ordinal))
                    editedFields.Add("Alias");
                if (input.Gender.HasValue) editedFields.Add("Gender");
                if (!string.IsNullOrWhiteSpace(birthDate)) editedFields.Add("BirthDate");
                if (!string.IsNullOrWhiteSpace(description)) editedFields.Add("Description");
                string? updatedSources = editedFields.Count > 0
                    ? ActorProfileService.MarkUserEdited(existingSourcesJson, editedFields, now)
                    : existingSourcesJson;
                await ExecuteAsync(connection, tx, """
                    UPDATE Actors
                       SET Source='User',
                           CategoryId=$category,
                           Alias=COALESCE($alias, Alias),
                           Gender=COALESCE($gender, Gender),
                           BirthDate=COALESCE($birth, BirthDate),
                           Description=COALESCE($desc, Description),
                           ProfileFieldSourcesJson=COALESCE($sources, ProfileFieldSourcesJson),
                           UpdatedAt=$at
                     WHERE Id=$id
                    """, ("$category", categoryId), ("$alias", finalAlias), ("$gender", input.Gender),
                    ("$birth", birthDate), ("$desc", description), ("$sources", updatedSources), ("$at", now), ("$id", existingId));
            } else {
                await ExecuteAsync(connection, tx, """
                    UPDATE Actors
                       SET Source='User',
                           CategoryId=$category,
                           Alias=COALESCE($alias, Alias),
                           Gender=COALESCE($gender, Gender),
                           BirthDate=COALESCE($birth, BirthDate),
                           Description=COALESCE($desc, Description),
                           UpdatedAt=$at
                     WHERE Id=$id
                    """, ("$category", categoryId), ("$alias", finalAlias), ("$gender", input.Gender),
                    ("$birth", birthDate), ("$desc", description), ("$at", now), ("$id", existingId));
            }
            actorId = existingId;
            auditId = await AuditAsync(connection, tx, "ActorPromoteCustom", "Actor", actorId,
                new { Source = existingSource, Alias = existingAlias },
                new { Name = finalName, CategoryId = categoryId, Alias = finalAlias });
        } else {
            finalName = name;
            finalAlias = alias;
            if (hasFieldSources) {
                var suppliedFields = new List<string>(4);
                if (!string.IsNullOrWhiteSpace(finalAlias)) suppliedFields.Add("Alias");
                if (input.Gender.HasValue) suppliedFields.Add("Gender");
                if (!string.IsNullOrWhiteSpace(birthDate)) suppliedFields.Add("BirthDate");
                if (!string.IsNullOrWhiteSpace(description)) suppliedFields.Add("Description");
                string sourcesJson = ActorProfileService.MarkUserEdited(null, suppliedFields, now);
                actorId = await ScalarAsync(connection, tx, """
                    INSERT INTO Actors(Name,NormalizedName,SortName,Alias,Gender,BirthDate,Description,ExternalId,LegacySource,LegacyId,Source,CategoryId,ProfileFieldSourcesJson,CreatedAt,UpdatedAt)
                    VALUES($name,$normalized,$name,$alias,$gender,$birth,$desc,NULL,'User',NULL,'User',$category,$sources,$at,$at);
                    SELECT last_insert_rowid();
                    """, ("$name", name), ("$normalized", normalized), ("$alias", finalAlias), ("$gender", input.Gender),
                    ("$birth", birthDate), ("$desc", description), ("$category", categoryId), ("$sources", sourcesJson), ("$at", now));
            } else {
                actorId = await ScalarAsync(connection, tx, """
                    INSERT INTO Actors(Name,NormalizedName,SortName,Alias,Gender,BirthDate,Description,ExternalId,LegacySource,LegacyId,Source,CategoryId,CreatedAt,UpdatedAt)
                    VALUES($name,$normalized,$name,$alias,$gender,$birth,$desc,NULL,'User',NULL,'User',$category,$at,$at);
                    SELECT last_insert_rowid();
                    """, ("$name", name), ("$normalized", normalized), ("$alias", finalAlias), ("$gender", input.Gender),
                    ("$birth", birthDate), ("$desc", description), ("$category", categoryId), ("$at", now));
            }
            auditId = await AuditAsync(connection, tx, "ActorCreate", "Actor", actorId, null,
                new { Id = actorId, Name = name, Alias = finalAlias, CategoryId = categoryId });
        }

        int linked = await LinkMoviesToActorAsync(
            connection, (SqliteTransaction)tx, actorId, explicitMovieIds, now,
            respectManualActorsLock: false, markManualLock: true);
        if (input.AutoLinkMatchedMovies) {
            IReadOnlyList<long> matchedMovieIds = await FindMatchedMovieIdsForActorAsync(
                connection, (SqliteTransaction)tx, finalName, SplitAliases(finalAlias));
            long[] autoOnly = matchedMovieIds.Except(explicitMovieIds).Distinct().ToArray();
            linked += await LinkMoviesToActorAsync(
                connection, (SqliteTransaction)tx, actorId, autoOnly, now,
                respectManualActorsLock: true, markManualLock: false);
        }
        await tx.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        string msg = promoted ? $"已将「{finalName}」纳入自定义演员。" : "自定义演员已创建。";
        if (linked > 0) msg += $" 并关联 {linked} 部影片。";
        return (actorId, promoted, linked, new(true, auditId, msg));
    }

    public async Task<MutationResult> AssignCategoryAsync(long actorId, ActorCategoryAssignmentCommand input)
    {
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = await connection.BeginTransactionAsync();
        if (await ScalarAsync(connection, tx, "SELECT COUNT(*) FROM Actors WHERE Id=$id AND Id>0", ("$id", actorId)) == 0)
            throw new KeyNotFoundException("演员不存在。");
        if (await ScalarAsync(connection, tx, "SELECT COUNT(*) FROM ActorCategories WHERE Id=$id", ("$id", input.CategoryId)) == 0)
            throw new KeyNotFoundException("演员分类不存在。");
        await ExecuteAsync(connection, tx,
            "UPDATE Actors SET CategoryId=$category, Source='User', UpdatedAt=$at WHERE Id=$id",
            ("$category", input.CategoryId), ("$at", Now()), ("$id", actorId));
        long audit = await AuditAsync(connection, tx, "ActorCategoryAssign", "Actor", actorId, null, new { input.CategoryId });
        await tx.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        return new(true, audit, "演员分类已更新。");
    }

    public async Task<ActorMergeMutationResult> MergeAsync(ActorMergeCommand input)
    {
        long[] sources = input.SourceActorIds.Distinct().Where(id => id > 0).ToArray();
        if (sources.Length < 2)
            throw new ArgumentException("至少选择两位演员合并。");
        string name = ValidateName(input.TargetName, "演员");
        string normalized = Normalize(name);

        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = await connection.BeginTransactionAsync();
        var sourceRows = new List<(long Id, string Name, string? Alias, string Source)>();
        foreach (long id in sources) {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = "SELECT Id, Name, Alias, COALESCE(Source,'') FROM Actors WHERE Id=$id AND Id>0";
            cmd.Parameters.AddWithValueSafe("$id", id);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync())
                throw new KeyNotFoundException($"演员 {id} 不存在。");
            sourceRows.Add((r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3)));
        }

        string? mergedAliases = null;
        foreach (var row in sourceRows) {
            if (!string.Equals(CanonicalKey(row.Name), CanonicalKey(name), StringComparison.Ordinal))
                mergedAliases = MergeAliasStrings(mergedAliases, row.Name, name);
            mergedAliases = MergeAliasStrings(mergedAliases, row.Alias, name);
        }

        bool anyCustomSource = sourceRows.Any(r => string.Equals(r.Source, "User", StringComparison.OrdinalIgnoreCase))
            || input.CategoryId is > 0;
        long? resolvedUserCategoryId = anyCustomSource ? await ResolveCategoryIdAsync(connection, (SqliteTransaction)tx, input.CategoryId) : null;
        string fallbackNonCustomSource = sourceRows.Select(r => r.Source).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "Scraper";

        string now = Now();
        long targetId = await ScalarAsync(connection, tx,
            "SELECT COALESCE(MAX(Id),0) FROM Actors WHERE Id>0 AND NormalizedName=$name",
            ("$name", normalized));
        if (targetId == 0) {
            string insertSource = anyCustomSource ? "User" : fallbackNonCustomSource;
            string legacySource = anyCustomSource ? "User" : fallbackNonCustomSource;
            targetId = await ScalarAsync(connection, tx, """
                INSERT INTO Actors(Name,NormalizedName,SortName,Alias,ExternalId,LegacySource,LegacyId,Source,CategoryId,CreatedAt,UpdatedAt)
                VALUES($name,$normalized,$name,$alias,NULL,$legacySource,NULL,$source,$category,$at,$at);
                SELECT last_insert_rowid();
                """, ("$name", name), ("$normalized", normalized), ("$alias", mergedAliases),
                ("$legacySource", legacySource), ("$source", insertSource),
                ("$category", resolvedUserCategoryId.HasValue ? resolvedUserCategoryId.Value : DBNull.Value), ("$at", now));
        } else {
            string? targetAlias = null;
            string targetSource = string.Empty;
            long? targetExistingCategoryId = null;
            await using (var tCmd = connection.CreateCommand()) {
                tCmd.Transaction = (SqliteTransaction)tx;
                tCmd.CommandText = "SELECT COALESCE(Alias,''), COALESCE(Source,''), CategoryId FROM Actors WHERE Id=$id";
                tCmd.Parameters.AddWithValueSafe("$id", targetId);
                await using var tr = await tCmd.ExecuteReaderAsync();
                if (await tr.ReadAsync()) {
                    targetAlias = tr.GetString(0);
                    targetSource = tr.GetString(1);
                    targetExistingCategoryId = tr.IsDBNull(2) ? null : tr.GetInt64(2);
                }
            }
            bool targetIsCustom = anyCustomSource || string.Equals(targetSource, "User", StringComparison.OrdinalIgnoreCase);
            string finalSource = targetIsCustom
                ? "User"
                : (string.IsNullOrWhiteSpace(targetSource) ? fallbackNonCustomSource : targetSource);
            long? finalCategoryId = targetIsCustom
                ? (targetExistingCategoryId is > 0 ? targetExistingCategoryId : (resolvedUserCategoryId ?? await ResolveCategoryIdAsync(connection, (SqliteTransaction)tx, input.CategoryId)))
                : targetExistingCategoryId;
            string? combinedAlias = MergeAliasStrings(targetAlias, mergedAliases, name);
            await ExecuteAsync(connection, tx,
                "UPDATE Actors SET Name=$name,NormalizedName=$normalized,Alias=$alias,Source=$source,CategoryId=$category,UpdatedAt=$at WHERE Id=$id",
                ("$name", name), ("$normalized", normalized), ("$alias", combinedAlias), ("$source", finalSource),
                ("$category", finalCategoryId.HasValue ? finalCategoryId.Value : DBNull.Value), ("$at", now), ("$id", targetId));
        }

        bool targetHasPrimaryAvatar = await ScalarAsync(connection, tx,
            "SELECT COUNT(*) FROM Images WHERE MovieId IS NULL AND ActorId=$target AND ImageType='ActorAvatar' AND IsPrimary=1",
            ("$target", targetId)) > 0;
        bool hasExtendedActorProfile = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "HeightCm", transaction: tx as SqliteTransaction);
        bool hasExtended0043 = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Measurements", transaction: tx as SqliteTransaction);
        foreach (long sourceId in sources) {
            if (sourceId == targetId) continue;
            // Coalesce non-empty bio fields from source actor into blank target fields before deletion.
            string extra0043Sql = hasExtended0043
                ? """
                         , Measurements = COALESCE(NULLIF(trim(Measurements),''), (SELECT NULLIF(trim(Measurements),'') FROM Actors WHERE Id=$source)),
                         BloodType = COALESCE(NULLIF(trim(BloodType),''), (SELECT NULLIF(trim(BloodType),'') FROM Actors WHERE Id=$source)),
                         DebutDate = COALESCE(NULLIF(trim(DebutDate),''), (SELECT NULLIF(trim(DebutDate),'') FROM Actors WHERE Id=$source)),
                         SourceUrl = COALESCE(NULLIF(trim(SourceUrl),''), (SELECT NULLIF(trim(SourceUrl),'') FROM Actors WHERE Id=$source))
                  """
                : "";
            string bioSql = hasExtendedActorProfile
                ? $"""
                  UPDATE Actors
                     SET Gender = COALESCE(Gender, (SELECT Gender FROM Actors WHERE Id=$source)),
                         BirthDate = COALESCE(NULLIF(trim(BirthDate),''), (SELECT NULLIF(trim(BirthDate),'') FROM Actors WHERE Id=$source)),
                         HeightCm = COALESCE(HeightCm, (SELECT HeightCm FROM Actors WHERE Id=$source)),
                         Cup = COALESCE(NULLIF(trim(Cup),''), (SELECT NULLIF(trim(Cup),'') FROM Actors WHERE Id=$source)),
                         BirthPlace = COALESCE(NULLIF(trim(BirthPlace),''), (SELECT NULLIF(trim(BirthPlace),'') FROM Actors WHERE Id=$source)),
                         ActivityPeriod = COALESCE(NULLIF(trim(ActivityPeriod),''), (SELECT NULLIF(trim(ActivityPeriod),'') FROM Actors WHERE Id=$source)),
                         Description = COALESCE(NULLIF(trim(Description),''), (SELECT NULLIF(trim(Description),'') FROM Actors WHERE Id=$source)),
                         ProfileFieldSourcesJson = COALESCE(NULLIF(trim(ProfileFieldSourcesJson),''), (SELECT NULLIF(trim(ProfileFieldSourcesJson),'') FROM Actors WHERE Id=$source)),
                         UpdatedAt = $at{extra0043Sql}
                   WHERE Id=$target
                  """
                : """
                  UPDATE Actors
                     SET Gender = COALESCE(Gender, (SELECT Gender FROM Actors WHERE Id=$source)),
                         BirthDate = COALESCE(NULLIF(trim(BirthDate),''), (SELECT NULLIF(trim(BirthDate),'') FROM Actors WHERE Id=$source)),
                         Description = COALESCE(NULLIF(trim(Description),''), (SELECT NULLIF(trim(Description),'') FROM Actors WHERE Id=$source)),
                         UpdatedAt = $at
                   WHERE Id=$target
                  """;
            await ExecuteAsync(connection, tx, bioSql, ("$target", targetId), ("$source", sourceId), ("$at", now));
            // Migrate Images (ActorId) before DELETE FROM Actors so ON DELETE CASCADE never drops avatars.
            if (targetHasPrimaryAvatar) {
                await ExecuteAsync(connection, tx,
                    "UPDATE Images SET ActorId=$target, IsPrimary=0, UpdatedAt=$at WHERE ActorId=$source",
                    ("$target", targetId), ("$source", sourceId), ("$at", now));
            } else {
                await ExecuteAsync(connection, tx,
                    "UPDATE Images SET ActorId=$target, UpdatedAt=$at WHERE ActorId=$source",
                    ("$target", targetId), ("$source", sourceId), ("$at", now));
                targetHasPrimaryAvatar = await ScalarAsync(connection, tx,
                    "SELECT COUNT(*) FROM Images WHERE MovieId IS NULL AND ActorId=$target AND ImageType='ActorAvatar' AND IsPrimary=1",
                    ("$target", targetId)) > 0;
            }
            if (await SqlitePriority.TableExistsAsync(connection, "ExternalIds", transaction: tx as SqliteTransaction)) {
                await ExecuteAsync(connection, tx, """
                    INSERT OR IGNORE INTO ExternalIds(EntityType, EntityId, Provider, ExternalId)
                    SELECT EntityType, $target, Provider, ExternalId
                      FROM ExternalIds
                     WHERE EntityType='Actor' AND EntityId=$source
                    """, ("$target", targetId), ("$source", sourceId));
                await ExecuteAsync(connection, tx,
                    "DELETE FROM ExternalIds WHERE EntityType='Actor' AND EntityId=$source",
                    ("$source", sourceId));
            }
            await ExecuteAsync(connection, tx, """
                INSERT OR IGNORE INTO MovieActors(MovieId, ActorId, RoleName, SortOrder)
                SELECT MovieId, $target, RoleName, SortOrder FROM MovieActors WHERE ActorId=$source
                """, ("$target", targetId), ("$source", sourceId));
            await ExecuteAsync(connection, tx, "DELETE FROM MovieActors WHERE ActorId=$source", ("$source", sourceId));
            if (await SqlitePriority.TableExistsAsync(connection, "UserEntityFavorites", transaction: tx as SqliteTransaction)) {
                await ExecuteAsync(connection, tx, """
                    INSERT OR IGNORE INTO UserEntityFavorites(EntityType, EntityId, CreatedAt)
                    SELECT EntityType, $target, CreatedAt
                      FROM UserEntityFavorites
                     WHERE EntityType='actor' AND EntityId=$source
                    """, ("$target", targetId), ("$source", sourceId));
                await ExecuteAsync(connection, tx,
                    "DELETE FROM UserEntityFavorites WHERE EntityType='actor' AND EntityId=$source",
                    ("$source", sourceId));
            }
            await ExecuteAsync(connection, tx, "DELETE FROM Actors WHERE Id=$source", ("$source", sourceId));
        }

        long? auditCategoryId = anyCustomSource ? resolvedUserCategoryId : null;
        long movieCount = await ScalarAsync(connection, tx, "SELECT COUNT(DISTINCT MovieId) FROM MovieActors WHERE ActorId=$id", ("$id", targetId));
        long audit = await AuditAsync(connection, tx, "ActorMerge", "Actor", targetId,
            new { SourceActorIds = sources, Names = sourceRows.Select(s => s.Name).ToArray() },
            new { TargetId = targetId, Name = name, Alias = mergedAliases, CategoryId = auditCategoryId });
        await tx.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        return new(true, audit, $"已合并为「{name}」，保留 {movieCount} 部关联影片并汇总别名。", targetId, movieCount);
    }

    public async Task<ImpactPreview> PreviewDeleteAsync(long actorId)
    {
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        await EnsureSchemaReadyAsync(connection);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Name, Source FROM Actors WHERE Id=$id AND Id>0";
        cmd.Parameters.AddWithValueSafe("$id", actorId);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) throw new KeyNotFoundException("演员不存在。");
        string name = r.GetString(0);
        string source = r.IsDBNull(1) ? "Scraper" : r.GetString(1);
        await r.DisposeAsync();
        if (!string.Equals(source, "User", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("仅支持删除自定义演员，系统/同步演员请保留。");
        long count = await ScalarAsync(connection, null, "SELECT COUNT(DISTINCT MovieId) FROM MovieActors WHERE ActorId=$id", ("$id", actorId));
        string token = GrantDelete(actorId);
        return new("DeleteCustomActor", actorId, name, count, token,
            count > 0 ? [$"该自定义演员当前关联 {count} 部影片；若要删除，可勾选「解除全部影片关联并删除」（仅移除演员关联，不会删除影片与磁盘文件）。"] : []);
    }

    public async Task<MutationResult> DeleteAsync(long actorId, ActorDeleteCommand input)
    {
        ConsumeDelete(input.ConfirmationToken, actorId);
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Name, Source FROM Actors WHERE Id=$id AND Id>0";
        cmd.Parameters.AddWithValueSafe("$id", actorId);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) throw new KeyNotFoundException("演员不存在。");
        string name = r.GetString(0);
        string source = r.IsDBNull(1) ? "Scraper" : r.GetString(1);
        await r.DisposeAsync();
        if (!string.Equals(source, "User", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("仅支持删除自定义演员。");
        long relationCount = await ScalarAsync(connection, null, "SELECT COUNT(DISTINCT MovieId) FROM MovieActors WHERE ActorId=$id", ("$id", actorId));
        if (relationCount > 0 && !input.UnlinkMovies)
            throw new InvalidOperationException($"演员“{name}”仍关联 {relationCount} 部影片，请先移除关联、合并或勾选解除关联后删除。");

        await using var tx = await connection.BeginTransactionAsync();
        List<string> actorAssetPaths = await ReadActorManagedCandidatePathsAsync(connection, tx, [actorId]);
        var unlinkedMovieIds = new List<long>();
        if (relationCount > 0) {
            await using (var q = connection.CreateCommand()) {
                q.Transaction = (SqliteTransaction)tx;
                q.CommandText = "SELECT DISTINCT MovieId FROM MovieActors WHERE ActorId=$id ORDER BY MovieId";
                q.Parameters.AddWithValueSafe("$id", actorId);
                await using var mr = await q.ExecuteReaderAsync();
                while (await mr.ReadAsync()) unlinkedMovieIds.Add(mr.GetInt64(0));
            }
            await ExecuteAsync(connection, tx, "DELETE FROM MovieActors WHERE ActorId=$id", ("$id", actorId));
            if (unlinkedMovieIds.Count > 0
                && await SqlitePriority.TableExistsAsync(connection, "MovieManualEdits", transaction: tx as SqliteTransaction)) {
                await ExecuteAsync(connection, tx, """
                    DELETE FROM MovieManualEdits
                     WHERE FieldName='Actors'
                       AND MovieId IN (SELECT value FROM json_each($movieIds))
                       AND NOT EXISTS (SELECT 1 FROM MovieActors ma WHERE ma.MovieId = MovieManualEdits.MovieId)
                    """, ("$movieIds", JsonSerializer.Serialize(unlinkedMovieIds)));
            }
        }
        await ExecuteAsync(connection, tx, "DELETE FROM Actors WHERE Id=$id", ("$id", actorId));
        if (await SqlitePriority.TableExistsAsync(connection, "UserEntityFavorites", transaction: tx as SqliteTransaction))
            await ExecuteAsync(connection, tx, "DELETE FROM UserEntityFavorites WHERE EntityType='actor' AND EntityId=$id", ("$id", actorId));
        if (await SqlitePriority.TableExistsAsync(connection, "Images", transaction: tx as SqliteTransaction))
            await ExecuteAsync(connection, tx, "DELETE FROM Images WHERE MovieId IS NULL AND ActorId=$id", ("$id", actorId));
        if (await SqlitePriority.TableExistsAsync(connection, "ImageCacheEntries", transaction: tx as SqliteTransaction))
            await ExecuteAsync(connection, tx, "DELETE FROM ImageCacheEntries WHERE MovieId IS NULL AND ActorId=$id", ("$id", actorId));
        long audit = await AuditAsync(connection, tx, "CustomActorDelete", "Actor", actorId,
            new { Id = actorId, Name = name, UnlinkedMovieIds = unlinkedMovieIds },
            new { UnlinkedMovieCount = unlinkedMovieIds.Count });
        await tx.CommitAsync();
        if (actorAssetPaths.Count > 0) {
            await SafeDeleteWorkflowService.CleanupManagedPathsImmediateAsync(
                databasePath, orphanImageRoot, mediaStorageResolver, actorAssetPaths);
        }
        LibraryCacheVersion.BumpMetadata(databasePath);
        string message = unlinkedMovieIds.Count > 0
            ? $"已解除 {unlinkedMovieIds.Count} 部影片关联并删除自定义演员「{name}」。"
            : $"已删除自定义演员「{name}」。";
        return new(true, audit, message);
    }

    private static async Task<List<string>> ReadActorManagedCandidatePathsAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        IReadOnlyList<long> actorIds,
        CancellationToken token = default)
    {
        var paths = new List<string>();
        if (actorIds.Count == 0) return paths;
        string idsJson = JsonSerializer.Serialize(actorIds);
        foreach (var (table, col) in new[] { ("Images", "FilePath"), ("ImageCacheEntries", "CachePath") }) {
            if (!await SqlitePriority.TableExistsAsync(connection, table, token, transaction as SqliteTransaction)) continue;
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = (SqliteTransaction)transaction;
            cmd.CommandText = $"""
                SELECT {col}
                  FROM {table}
                 WHERE ActorId IN (SELECT value FROM json_each($ids))
                   AND {col} IS NOT NULL
                   AND trim({col}) <> ''
                """;
            cmd.Parameters.AddWithValueSafe("$ids", idsJson);
            await using var r = await cmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) paths.Add(r.GetString(0));
        }
        return paths;
    }

    internal static bool HasUserEditedProfileFields(string? sourcesJson)
    {
        if (string.IsNullOrWhiteSpace(sourcesJson)) return false;
        Dictionary<string, ActorProfileFieldSource> sources = ActorProfileService.ParseSources(sourcesJson);
        return sources.Values.Any(static v => v.UserEdited);
    }

    internal static async Task<int> CleanupOrphanedSystemActorsInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<long> candidateActorIds,
        CancellationToken token = default)
    {
        long[] ids = candidateActorIds.Distinct().Where(id => id > 0).ToArray();
        if (ids.Length == 0) return 0;
        if (!await SqlitePriority.TableExistsAsync(connection, "Actors", transaction: transaction)
            || !await SqlitePriority.TableExistsAsync(connection, "MovieActors", transaction: transaction))
            return 0;

        bool hasSource = await ColumnExistsAsync(connection, "Actors", "Source", transaction);
        bool hasSourcesJson = await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", transaction);
        bool hasFavorites = await SqlitePriority.TableExistsAsync(connection, "UserEntityFavorites", transaction: transaction);
        string sourceExpr = hasSource ? "COALESCE(a.Source,'Scraper')" : "'Scraper'";
        string jsonExpr = hasSourcesJson ? "COALESCE(a.ProfileFieldSourcesJson,'')" : "''";
        string favExpr = hasFavorites
            ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='actor' AND f.EntityId=a.Id)"
            : "0";

        var eligibleIds = new List<long>(ids.Length);
        foreach (long[] idChunk in ids.Chunk(400)) {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                SELECT a.Id, {sourceExpr}, {jsonExpr}, {favExpr}
                  FROM Actors a
                 WHERE a.Id IN (SELECT value FROM json_each($ids))
                   AND a.Id > 0
                   AND NOT EXISTS (
                       SELECT 1 FROM MovieActors ma
                       JOIN Movies m ON m.Id = ma.MovieId
                      WHERE ma.ActorId = a.Id
                   )
                """;
            cmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(idChunk));
            await using var r = await cmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                string source = r.IsDBNull(1) ? "Scraper" : r.GetString(1);
                string sourcesJson = r.IsDBNull(2) ? string.Empty : r.GetString(2);
                bool isFavorite = !r.IsDBNull(3) && r.GetInt64(3) == 1;
                if (isFavorite) continue;
                if (string.Equals(source, "User", StringComparison.OrdinalIgnoreCase)) continue;
                if (HasUserEditedProfileFields(sourcesJson)) continue;
                eligibleIds.Add(r.GetInt64(0));
            }
        }

        if (eligibleIds.Count == 0) return 0;

        int retained = await SafeDeleteWorkflowService.RetainActorResourcesAsync(connection, transaction, eligibleIds, token);
        foreach (long[] idChunk in eligibleIds.Chunk(400)) {
            string jsonIds = JsonSerializer.Serialize(idChunk);
            await ExecuteAsync(connection, transaction,
                "DELETE FROM MovieActors WHERE ActorId IN (SELECT value FROM json_each($ids)); DELETE FROM Actors WHERE Id IN (SELECT value FROM json_each($ids));",
                ("$ids", jsonIds));
        }
        if (retained > 0)
            await SafeDeleteWorkflowService.MarkOrphanScanStaleAsync(connection, transaction, token);

        return eligibleIds.Count;
    }

    public async Task<EmptyActorCleanPreviewDto> PreviewEmptyActorsCleanAsync(
        bool includeCustom = false,
        bool includeUserEdited = false,
        CancellationToken token = default,
        bool includeFavorites = false,
        bool includeMaleActors = false,
        bool includeDirtyNames = false)
    {
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        bool hasSource = await ColumnExistsAsync(connection, "Actors", "Source");
        bool hasGender = await ColumnExistsAsync(connection, "Actors", "Gender");
        bool hasSourcesJson = await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson");
        bool hasImages = await SqlitePriority.TableExistsAsync(connection, "Images");
        bool hasFavorites = await SqlitePriority.TableExistsAsync(connection, "UserEntityFavorites");
        string sourceExpr = hasSource ? "COALESCE(a.Source,'Scraper')" : "'Scraper'";
        string genderExpr = hasGender ? "a.Gender" : "NULL";
        string jsonExpr = hasSourcesJson ? "COALESCE(a.ProfileFieldSourcesJson,'')" : "''";
        string avatarExpr = hasImages
            ? "EXISTS(SELECT 1 FROM Images i WHERE i.ActorId=a.Id AND COALESCE(trim(i.FilePath),'')<>'')"
            : "0";
        string favExpr = hasFavorites
            ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='actor' AND f.EntityId=a.Id)"
            : "0";

        var allEmpty = new List<(EmptyActorItemDto Item, bool Eligible)>();
        var extraItems = new List<(EmptyActorItemDto Item, bool Eligible)>();
        int systemCount = 0;
        int customCount = 0;
        int userEditedCount = 0;
        int favoriteCount = 0;
        int maleActorCount = 0;
        int dirtyNameCount = 0;
        var eligibleIds = new List<long>();

        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = $"""
                SELECT a.Id, a.Name, {sourceExpr}, a.Alias, {jsonExpr}, {avatarExpr}, COALESCE(a.CreatedAt,''), {favExpr},
                       {genderExpr},
                       (SELECT COUNT(*) FROM MovieActors ma JOIN Movies m ON m.Id = ma.MovieId WHERE ma.ActorId = a.Id) AS MovieCnt
                  FROM Actors a
                 WHERE a.Id > 0
                 ORDER BY a.Id DESC
                """;
            await using var r = await cmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                long id = r.GetInt64(0);
                string name = r.GetString(1);
                string source = r.IsDBNull(2) ? "Scraper" : r.GetString(2);
                string? alias = r.IsDBNull(3) ? null : r.GetString(3);
                string sourcesJson = r.IsDBNull(4) ? string.Empty : r.GetString(4);
                bool hasAvatar = !r.IsDBNull(5) && r.GetInt64(5) == 1;
                string? createdAt = r.IsDBNull(6) ? null : r.GetString(6);
                bool isFavorite = !r.IsDBNull(7) && r.GetInt64(7) == 1;
                object? genderVal = r.IsDBNull(8) ? null : r.GetValue(8);
                int movieCount = r.IsDBNull(9) ? 0 : r.GetInt32(9);

                bool isMale = ActorNameSanitizer.IsMaleGenderValue(genderVal);
                bool isDirty = ActorNameSanitizer.IsDirtyUiActorName(name);
                bool isCustom = string.Equals(source, "User", StringComparison.OrdinalIgnoreCase);
                bool hasUserEdited = !isCustom && HasUserEditedProfileFields(sourcesJson);
                bool passesProtection = (!isCustom || includeCustom) && (!hasUserEdited || includeUserEdited) && (!isFavorite || includeFavorites);

                if (movieCount == 0) {
                    if (isFavorite) favoriteCount++;
                    if (isCustom) customCount++;
                    else if (hasUserEdited) userEditedCount++;
                    else if (!isFavorite) systemCount++;
                    if (isMale) maleActorCount++;
                    if (isDirty) dirtyNameCount++;

                    string reason = isDirty ? "DirtyName" : isMale ? "Male" : "Empty";
                    if (passesProtection) eligibleIds.Add(id);
                    allEmpty.Add((new(
                        id,
                        name,
                        source,
                        string.IsNullOrWhiteSpace(alias) ? null : alias,
                        isCustom,
                        hasUserEdited,
                        hasAvatar,
                        string.IsNullOrWhiteSpace(createdAt) ? null : createdAt,
                        isFavorite,
                        reason,
                        0), passesProtection));
                } else if (isDirty || isMale) {
                    if (isDirty) dirtyNameCount++;
                    else if (isMale) maleActorCount++;

                    bool optedIn = (isDirty && includeDirtyNames) || (isMale && includeMaleActors);
                    bool eligible = optedIn && passesProtection;
                    if (eligible) eligibleIds.Add(id);
                    if (optedIn) {
                        extraItems.Add((new(
                            id,
                            name,
                            source,
                            string.IsNullOrWhiteSpace(alias) ? null : alias,
                            isCustom,
                            hasUserEdited,
                            hasAvatar,
                            string.IsNullOrWhiteSpace(createdAt) ? null : createdAt,
                            isFavorite,
                            isDirty ? "DirtyName" : "Male",
                            movieCount), eligible));
                    }
                }
            }
        }

        int avatarFileCount = 0;
        if (hasImages && eligibleIds.Count > 0) {
            foreach (long[] idChunk in eligibleIds.Chunk(400)) {
                await using var imgCmd = connection.CreateCommand();
                imgCmd.CommandText = "SELECT COUNT(DISTINCT FilePath) FROM Images WHERE ActorId IN (SELECT value FROM json_each($ids)) AND COALESCE(trim(FilePath),'')<>''";
                imgCmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(idChunk));
                avatarFileCount += Convert.ToInt32(await imgCmd.ExecuteScalarAsync(token) ?? 0);
            }
        }

        List<EmptyActorItemDto> eligibleItems = extraItems.Where(x => x.Eligible).Select(x => x.Item)
            .Concat(allEmpty.Where(x => x.Eligible).Select(x => x.Item))
            .ToList();
        const int MaxPreviewItems = 500;
        bool truncated = eligibleItems.Count > MaxPreviewItems;
        IReadOnlyList<EmptyActorItemDto> previewItems = truncated ? eligibleItems.Take(MaxPreviewItems).ToArray() : eligibleItems;

        string confirmToken = GrantEmptyClean(includeCustom, includeUserEdited, includeFavorites, includeMaleActors, includeDirtyNames);
        return new(
            TotalEmpty: allEmpty.Count,
            EligibleCount: eligibleItems.Count,
            SystemCount: systemCount,
            CustomCount: customCount,
            UserEditedCount: userEditedCount,
            AvatarFileCount: avatarFileCount,
            IncludeCustom: includeCustom,
            IncludeUserEdited: includeUserEdited,
            ConfirmationToken: confirmToken,
            Items: previewItems,
            Truncated: truncated,
            FavoriteCount: favoriteCount,
            IncludeFavorites: includeFavorites,
            MaleActorCount: maleActorCount,
            DirtyNameCount: dirtyNameCount,
            IncludeMaleActors: includeMaleActors,
            IncludeDirtyNames: includeDirtyNames);
    }

    public async Task<EmptyActorCleanResultDto> CleanEmptyActorsAsync(EmptyActorCleanCommand command, CancellationToken token = default)
    {
        ConsumeEmptyClean(command.ConfirmationToken, command.IncludeCustom, command.IncludeUserEdited, command.IncludeFavorites, command.IncludeMaleActors, command.IncludeDirtyNames);

        await using var connection = await OpenAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(token);

        bool hasSource = await ColumnExistsAsync(connection, "Actors", "Source", tx);
        bool hasGender = await ColumnExistsAsync(connection, "Actors", "Gender", tx);
        bool hasSourcesJson = await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", tx);
        bool hasFavorites = await SqlitePriority.TableExistsAsync(connection, "UserEntityFavorites", transaction: tx);
        string sourceExpr = hasSource ? "COALESCE(a.Source,'Scraper')" : "'Scraper'";
        string genderExpr = hasGender ? "a.Gender" : "NULL";
        string jsonExpr = hasSourcesJson ? "COALESCE(a.ProfileFieldSourcesJson,'')" : "''";
        string favExpr = hasFavorites
            ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='actor' AND f.EntityId=a.Id)"
            : "0";

        var candidateRows = new List<(long Id, string Name, string Source, string SourcesJson, bool HasMovies, bool IsFavorite, object? Gender)>();
        if (command.AllMatching) {
            long[] excluded = (command.ExcludedIds ?? []).Distinct().Where(id => id > 0).ToArray();
            await using var q = connection.CreateCommand();
            q.Transaction = tx;
            string whereExtra = command.IncludeMaleActors || command.IncludeDirtyNames
                ? ""
                : " AND NOT EXISTS (SELECT 1 FROM MovieActors ma JOIN Movies m ON m.Id = ma.MovieId WHERE ma.ActorId = a.Id)";
            q.CommandText = $"""
                SELECT a.Id, a.Name, {sourceExpr}, {jsonExpr},
                       EXISTS (SELECT 1 FROM MovieActors ma JOIN Movies m ON m.Id = ma.MovieId WHERE ma.ActorId = a.Id),
                       {favExpr}, {genderExpr}
                  FROM Actors a
                 WHERE a.Id > 0{whereExtra}
                   AND a.Id NOT IN (SELECT value FROM json_each($excluded))
                 ORDER BY a.Id
                """;
            q.Parameters.AddWithValueSafe("$excluded", JsonSerializer.Serialize(excluded));
            await using var r = await q.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                candidateRows.Add((
                    r.GetInt64(0),
                    r.GetString(1),
                    r.IsDBNull(2) ? "Scraper" : r.GetString(2),
                    r.IsDBNull(3) ? string.Empty : r.GetString(3),
                    !r.IsDBNull(4) && r.GetInt64(4) == 1,
                    !r.IsDBNull(5) && r.GetInt64(5) == 1,
                    r.IsDBNull(6) ? null : r.GetValue(6)));
            }
        } else {
            long[] ids = (command.ActorIds ?? []).Distinct().Where(id => id > 0).ToArray();
            if (ids.Length == 0)
                throw new ArgumentException("请选择至少 1 位需要清理的演员。");
            foreach (long[] idChunk in ids.Chunk(400)) {
                await using var q = connection.CreateCommand();
                q.Transaction = tx;
                q.CommandText = $"""
                    SELECT a.Id, a.Name, {sourceExpr}, {jsonExpr},
                           EXISTS (
                               SELECT 1 FROM MovieActors ma
                               JOIN Movies m ON m.Id = ma.MovieId
                              WHERE ma.ActorId = a.Id
                           ),
                           {favExpr}, {genderExpr}
                      FROM Actors a
                     WHERE a.Id > 0 AND a.Id IN (SELECT value FROM json_each($ids))
                    """;
                q.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(idChunk));
                await using var r = await q.ExecuteReaderAsync(token);
                while (await r.ReadAsync(token)) {
                    candidateRows.Add((
                        r.GetInt64(0),
                        r.GetString(1),
                        r.IsDBNull(2) ? "Scraper" : r.GetString(2),
                        r.IsDBNull(3) ? string.Empty : r.GetString(3),
                        !r.IsDBNull(4) && r.GetInt64(4) == 1,
                        !r.IsDBNull(5) && r.GetInt64(5) == 1,
                        r.IsDBNull(6) ? null : r.GetValue(6)));
                }
            }
        }

        var eligible = new List<(long Id, string Name)>();
        int skipped = 0;
        foreach (var row in candidateRows) {
            bool isMale = ActorNameSanitizer.IsMaleGenderValue(row.Gender);
            bool isDirty = ActorNameSanitizer.IsDirtyUiActorName(row.Name);
            bool allowWithMovies = (command.IncludeMaleActors && isMale) || (command.IncludeDirtyNames && isDirty);
            if (row.HasMovies && !allowWithMovies) {
                if (!command.AllMatching) skipped++;
                continue;
            }
            bool isCustom = string.Equals(row.Source, "User", StringComparison.OrdinalIgnoreCase);
            bool hasUserEdited = !isCustom && HasUserEditedProfileFields(row.SourcesJson);
            if ((row.IsFavorite && !command.IncludeFavorites) || (isCustom && !command.IncludeCustom) || (hasUserEdited && !command.IncludeUserEdited)) {
                skipped++;
                continue;
            }
            eligible.Add((row.Id, row.Name));
        }

        if (eligible.Count == 0) {
            await tx.CommitAsync(token);
            string emptyMsg = skipped > 0
                ? $"无可清理空演员（已跳过 {skipped} 位受保护或已重新关联影片的演员）。"
                : "当前没有可清理的演员。";
            return new(0, skipped, 0, null, emptyMsg);
        }

        long[] eligibleIds = eligible.Select(x => x.Id).ToArray();
        List<string> avatarCandidatePaths = await ReadActorManagedCandidatePathsAsync(connection, tx, eligibleIds, token);
        int retainedAvatars = await SafeDeleteWorkflowService.RetainActorResourcesAsync(connection, tx, eligibleIds, token);

        foreach (long[] idChunk in eligibleIds.Chunk(400)) {
            string idsJson = JsonSerializer.Serialize(idChunk);
            if (hasFavorites) {
                await ExecuteAsync(connection, tx,
                    "DELETE FROM UserEntityFavorites WHERE EntityType='actor' AND EntityId IN (SELECT value FROM json_each($ids));",
                    ("$ids", idsJson));
            }
            if (await SqlitePriority.TableExistsAsync(connection, "Images", token, tx as SqliteTransaction)) {
                await ExecuteAsync(connection, tx,
                    "DELETE FROM Images WHERE MovieId IS NULL AND ActorId IN (SELECT value FROM json_each($ids));",
                    ("$ids", idsJson));
            }
            if (await SqlitePriority.TableExistsAsync(connection, "ImageCacheEntries", token, tx as SqliteTransaction)) {
                await ExecuteAsync(connection, tx,
                    "DELETE FROM ImageCacheEntries WHERE MovieId IS NULL AND ActorId IN (SELECT value FROM json_each($ids));",
                    ("$ids", idsJson));
            }
            await ExecuteAsync(connection, tx,
                "DELETE FROM MovieActors WHERE ActorId IN (SELECT value FROM json_each($ids)); DELETE FROM Actors WHERE Id IN (SELECT value FROM json_each($ids));",
                ("$ids", idsJson));
        }

        long audit = await AuditAsync(connection, tx, "EmptyActorsClean", "Actor", null,
            new { SampleNames = eligible.Take(20).Select(x => x.Name).ToArray(), TotalCandidates = candidateRows.Count },
            new { DeletedCount = eligible.Count, SkippedCount = skipped, RetainedAvatarCount = retainedAvatars, command.IncludeCustom, command.IncludeUserEdited });
        await tx.CommitAsync(token);

        (int deletedFiles, int fallbackRetained) = avatarCandidatePaths.Count > 0
            ? await SafeDeleteWorkflowService.CleanupManagedPathsImmediateAsync(
                databasePath, orphanImageRoot, mediaStorageResolver, avatarCandidatePaths, token)
            : (0, 0);
        if (fallbackRetained > 0) {
            await using var staleConn = await OpenAsync();
            await SafeDeleteWorkflowService.MarkOrphanScanStaleAsync(staleConn, null, token);
        }

        LibraryCacheVersion.BumpMetadata(databasePath);
        string avatarNote = deletedFiles > 0 && fallbackRetained > 0
            ? $"；已同步删除 {deletedFiles} 个独占头像，{fallbackRetained} 项转入孤立资源兜底"
            : deletedFiles > 0
                ? $"；已同步删除 {deletedFiles} 个独占头像文件"
                : fallbackRetained > 0
                    ? $"；{fallbackRetained} 条头像已转入孤立资源兜底"
                    : string.Empty;
        string scopeLabel = command.IncludeMaleActors || command.IncludeDirtyNames ? "演员" : "0 影片演员";
        string msg = skipped > 0
            ? $"已清理 {eligible.Count} 位{scopeLabel}（跳过 {skipped} 位{avatarNote}）。"
            : $"已清理 {eligible.Count} 位{scopeLabel}{avatarNote}。";
        return new(eligible.Count, skipped, fallbackRetained, audit, msg);
    }

    public async Task<IReadOnlyList<ActorRecommendationDto>> ReadRecommendationsAsync(long? movieId = null, int limit = 80)
    {
        limit = Math.Clamp(limit, 1, 200);
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        bool hasActorSource = await ColumnExistsAsync(connection, "Actors", "Source");
        HashSet<string> ignored = await ReadIgnoredAsync(connection);
        HashSet<string> ignoredCanon = new(ignored.Select(CanonicalKey).Where(k => k.Length > 0), StringComparer.Ordinal);

        var knownNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var customActors = new List<CustomActorMatchInfo>();
        var existingActors = new List<ExistingActorEntry>();
        await using (var actorCmd = connection.CreateCommand()) {
            actorCmd.CommandText = hasActorSource
                ? "SELECT Id, Name, COALESCE(Alias,''), COALESCE(Source,'Scraper') FROM Actors WHERE Id>0 ORDER BY CASE WHEN Source='User' THEN 0 ELSE 1 END, Id"
                : "SELECT Id, Name, COALESCE(Alias,''), 'Scraper' FROM Actors WHERE Id>0 ORDER BY Id";
            await using var r = await actorCmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                long id = r.GetInt64(0);
                string name = r.GetString(1).Trim();
                string[] aliases = SplitAliases(r.GetString(2));
                bool isUser = string.Equals(r.GetString(3), "User", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(name)) knownNames.Add(name);
                foreach (string alias in aliases) knownNames.Add(alias);
                if (isUser) customActors.Add(new(id, name, aliases, true));
                var aliasCanon = new HashSet<string>(aliases.Select(CanonicalKey).Where(k => k.Length > 0), StringComparer.Ordinal);
                existingActors.Add(new(id, name, aliases, isUser, CanonicalKey(name), CoreKey(name), aliasCanon));
            }
        }

        if (movieId.HasValue) {
            return await ReadSingleMovieRecommendationsAsync(connection, movieId.Value, knownNames, customActors, ignored, limit);
        }

        var existingLinks = new HashSet<(long ActorId, long MovieId)>();
        await using (var linkCmd = connection.CreateCommand()) {
            linkCmd.CommandText = "SELECT ActorId, MovieId FROM MovieActors";
            await using var r = await linkCmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) existingLinks.Add((r.GetInt64(0), r.GetInt64(1)));
        }

        var foldersByLibrary = await LoadLibraryFoldersAsync(connection);
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder");
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar");
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType");
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);

        // Global catalog scan across present uncoded movies & Folder-type/Local library movies
        var buckets = new Dictionary<string, RecommendationBucket>(StringComparer.Ordinal);
        var existingMatchBuckets = new Dictionary<long, RecommendationBucket>();
        await using (var movieCmd = connection.CreateCommand()) {
            movieCmd.CommandText = $"""
                SELECT m.Id, COALESCE(m.Title,''), COALESCE(m.Code,''), COALESCE(f.FilePath,''),
                       COALESCE(f.LibraryId,0), {libTypeExpr}
                  FROM Movies m
                  LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE (f.Id IS NULL OR COALESCE(f.ExistsState,'')<>'Missing')
                   AND (trim(COALESCE(m.Code,''))='' OR {libTypeExpr} IN ('Folder','Local'))
                """;
            await using var r = await movieCmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                long mId = r.GetInt64(0);
                string title = r.GetString(1).Trim();
                string filePath = r.GetString(3);
                long libId = r.GetInt64(4);
                string libRoot = ResolveLibraryRootForFile(filePath, libId, foldersByLibrary);
                string libType = r.GetString(5);
                string stem = string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(filePath)
                    ? Path.GetFileNameWithoutExtension(filePath)
                    : title;

                void ProcessCandidate(string? rawCand, string source)
                {
                    if (string.IsNullOrWhiteSpace(rawCand)) return;
                    string cand = rawCand.Trim();
                    if (cand.Length is < 2 or > 40) return;
                    ExistingActorEntry? matched = MatchExistingActor(cand, existingActors);
                    if (matched is not null) {
                        if (existingLinks.Contains((matched.Id, mId))) return;
                        if (ignored.Contains(matched.Name) || ignoredCanon.Contains(matched.NameCanon) || ignoredCanon.Contains(CanonicalKey(cand))) return;
                        if (!existingMatchBuckets.TryGetValue(matched.Id, out RecommendationBucket? existingBucket)) {
                            existingBucket = new RecommendationBucket(matched.Name, "existing_match", matched.Id);
                            existingMatchBuckets[matched.Id] = existingBucket;
                        }
                        existingBucket.Add(mId, "existing_match", stem, cand);
                        return;
                    }
                    AddClusteredCandidate(buckets, knownNames, ignored, ignoredCanon, cand, source, mId, stem);
                }

                ProcessCandidate(UncodedTitleCleaner.ExtractFolderCreator(filePath, libRoot, libType), "folder");
                var bracketCand = UncodedTitleCleaner.ExtractBracketedProtagonistCandidate(stem);
                if (bracketCand is not null)
                    ProcessCandidate(bracketCand.Value.Candidate, "title_bracket");
                ProcessCandidate(UncodedTitleCleaner.ExtractWesternActorCandidate(stem), "western_pattern");
            }
        }

        return existingMatchBuckets.Values
            .Concat(buckets.Values)
            .OrderByDescending(b => b.MovieIds.Count)
            .ThenBy(b => SourcePriority(b.BestSource))
            .ThenBy(b => b.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(b => {
                string[] suggestedAliases = b.Variants
                    .Where(v => !string.Equals(CanonicalKey(v), CanonicalKey(b.DisplayName), StringComparison.Ordinal))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return new ActorRecommendationDto(
                    b.DisplayName,
                    b.BestSource,
                    SourceLabel(b.BestSource),
                    SuggestCategory(b.DisplayName),
                    b.MovieIds.Count,
                    b.MovieIds.ToArray(),
                    b.SampleTitles.ToArray(),
                    ExistingActorId: b.ExistingActorId,
                    AlreadyLinked: false,
                    SuggestedAliases: suggestedAliases.Length > 0 ? suggestedAliases : null);
            })
            .ToArray();
    }

    public async Task<ActorRecommendationAdoptResult> AdoptRecommendationsAsync(ActorRecommendationAdoptCommand input)
    {
        if (input.Items.Count == 0)
            throw new ArgumentException("至少选择一项推荐演员。");

        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = await connection.BeginTransactionAsync();
        int created = 0, promoted = 0, merged = 0, linked = 0;
        string now = Now();

        bool hasFieldSources = await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", (SqliteTransaction)tx);
        foreach (ActorRecommendationAdoptItem item in input.Items) {
            string name = ValidateName(item.Name, "演员");
            string normalized = Normalize(name);
            string? alias = MergeAliasStrings(item.Alias, null, name);
            if (!string.IsNullOrWhiteSpace(item.OriginalName)) {
                string orig = item.OriginalName.Trim();
                if (!UncodedTitleCleaner.IsGenericOrCodeFolder(orig)
                    && !string.Equals(CanonicalKey(orig), CanonicalKey(name), StringComparison.Ordinal)) {
                    alias = MergeAliasStrings(alias, orig, name);
                }
            }
            long categoryId = await ResolveCategoryIdAsync(connection, (SqliteTransaction)tx, item.CategoryId);

            (long existingId, string? existingName, string? existingSource, string? existingAlias) =
                await FindMatchingActorAsync(connection, (SqliteTransaction)tx, name, alias);
            long actorId;
            string finalName;
            string? finalAlias;
            if (existingId > 0) {
                actorId = existingId;
                finalName = string.IsNullOrWhiteSpace(existingName) ? name : existingName;
                string? extraNameAlias = !string.Equals(CanonicalKey(finalName), CanonicalKey(name), StringComparison.Ordinal) ? name : null;
                string? incomingAliases = MergeAliasStrings(alias, extraNameAlias, finalName);
                finalAlias = MergeAliasStrings(existingAlias, incomingAliases, finalName);
                if (hasFieldSources && !string.IsNullOrWhiteSpace(finalAlias) && !string.Equals(finalAlias, existingAlias, StringComparison.Ordinal)) {
                    string? existingSourcesJson = await ReadActorFieldSourcesJsonAsync(connection, (SqliteTransaction)tx, actorId);
                    string updatedSources = ActorProfileService.MarkUserEdited(existingSourcesJson, ["Alias"], now);
                    await ExecuteAsync(connection, tx,
                        "UPDATE Actors SET Source='User', CategoryId=COALESCE(CategoryId, $category), Alias=$alias, ProfileFieldSourcesJson=$sources, UpdatedAt=$at WHERE Id=$id",
                        ("$category", categoryId), ("$alias", finalAlias), ("$sources", updatedSources), ("$at", now), ("$id", actorId));
                } else {
                    await ExecuteAsync(connection, tx,
                        "UPDATE Actors SET Source='User', CategoryId=COALESCE(CategoryId, $category), Alias=$alias, UpdatedAt=$at WHERE Id=$id",
                        ("$category", categoryId), ("$alias", finalAlias), ("$at", now), ("$id", actorId));
                }
                if (string.Equals(existingSource, "User", StringComparison.OrdinalIgnoreCase))
                    merged++;
                else
                    promoted++;
            } else {
                finalName = name;
                finalAlias = alias;
                if (hasFieldSources) {
                    string sourcesJson = ActorProfileService.MarkUserEdited(null, string.IsNullOrWhiteSpace(finalAlias) ? Array.Empty<string>() : ["Alias"], now);
                    actorId = await ScalarAsync(connection, tx, """
                        INSERT INTO Actors(Name,NormalizedName,SortName,Alias,ExternalId,LegacySource,LegacyId,Source,CategoryId,ProfileFieldSourcesJson,CreatedAt,UpdatedAt)
                        VALUES($name,$normalized,$name,$alias,NULL,'User',NULL,'User',$category,$sources,$at,$at);
                        SELECT last_insert_rowid();
                        """, ("$name", name), ("$normalized", normalized), ("$alias", finalAlias), ("$category", categoryId), ("$sources", sourcesJson), ("$at", now));
                } else {
                    actorId = await ScalarAsync(connection, tx, """
                        INSERT INTO Actors(Name,NormalizedName,SortName,Alias,ExternalId,LegacySource,LegacyId,Source,CategoryId,CreatedAt,UpdatedAt)
                        VALUES($name,$normalized,$name,$alias,NULL,'User',NULL,'User',$category,$at,$at);
                        SELECT last_insert_rowid();
                        """, ("$name", name), ("$normalized", normalized), ("$alias", finalAlias), ("$category", categoryId), ("$at", now));
                }
                created++;
            }

            if (item.LinkMatchedMovies) {
                IReadOnlyList<long> autoMatched = await FindMatchedMovieIdsForActorAsync(
                    connection, (SqliteTransaction)tx, finalName, SplitAliases(finalAlias));
                IEnumerable<long> toLink = (item.MovieIds ?? [])
                    .Concat(autoMatched)
                    .Where(id => id > 0)
                    .Distinct();
                linked += await LinkMoviesToActorAsync(
                    connection, (SqliteTransaction)tx, actorId, toLink, now,
                    respectManualActorsLock: true, markManualLock: false);
            }
        }

        await tx.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        var parts = new List<string>(3);
        if (created > 0) parts.Add($"新建 {created} 位");
        if (promoted > 0) parts.Add($"晋升 {promoted} 位");
        if (merged > 0) parts.Add($"归并到已有 {merged} 位");
        string summary = parts.Count > 0 ? string.Join("、", parts) : $"处理 {created + promoted + merged} 位";
        return new(created, promoted, linked, $"已添加自定义演员（{summary}），关联 {linked} 条影片关系。", merged);
    }

    public async Task<IReadOnlyList<ActorDuplicateGroupDto>> ReadDuplicateGroupsAsync(string bridgeUrl = "")
    {
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        if (!await ColumnExistsAsync(connection, "Actors", "Source"))
            return [];

        bool hasImageAssets = await SqlitePriority.TableExistsAsync(connection, "ImageAssets");
        string prefix = string.IsNullOrWhiteSpace(bridgeUrl) ? string.Empty : bridgeUrl.TrimEnd('/');
        var actors = new List<DuplicateActorNode>();
        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = $"""
                SELECT a.Id, a.Name, COALESCE(a.Alias,''), COALESCE(a.CategoryId,0), COUNT(DISTINCT CASE WHEN {ActiveMovieExistsSql} THEN m.Id END) AS MovieCount
                  FROM Actors a
                  LEFT JOIN MovieActors ma ON ma.ActorId=a.Id
                  LEFT JOIN Movies m ON m.Id=ma.MovieId
                 WHERE a.Id>0
                 GROUP BY a.Id, a.Name, a.Alias, a.CategoryId
                 ORDER BY MovieCount DESC, a.Id ASC
                """;
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                long id = r.GetInt64(0);
                string name = r.GetString(1).Trim();
                string? cleanAlias = MergeAliasStrings(r.GetString(2), null, name);
                long categoryId = r.GetInt64(3);
                long count = r.GetInt64(4);
                string[] aliases = SplitAliases(cleanAlias);
                var aliasCanon = new HashSet<string>(aliases.Select(CanonicalKey).Where(k => k.Length >= 2), StringComparer.Ordinal);
                string? imageUrl = hasImageAssets || !string.IsNullOrEmpty(prefix)
                    ? $"{prefix}/api/actors/{id}/image?variant=thumbnail"
                    : null;
                actors.Add(new(id, name, cleanAlias, count, categoryId, imageUrl, CanonicalKey(name), DuplicateGroupingCoreKey(name), aliasCanon));
            }
        }

        int n = actors.Count;
        if (n < 2) return [];

        int[] parent = Enumerable.Range(0, n).ToArray();
        int Find(int x) => parent[x] == x ? x : (parent[x] = Find(parent[x]));
        void Union(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        var edgeReasons = new Dictionary<long, HashSet<string>>();
        var edgeHighConfidence = new Dictionary<long, bool>();
        static long EdgeKey(int a, int b) => ((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b);
        void AddEdge(int i, int j, string reason, bool high)
        {
            if (i == j) return;
            Union(i, j);
            long key = EdgeKey(i, j);
            if (!edgeReasons.TryGetValue(key, out var set)) edgeReasons[key] = set = new(StringComparer.Ordinal);
            set.Add(reason);
            edgeHighConfidence[key] = edgeHighConfidence.GetValueOrDefault(key) || high;
        }

        var canonBuckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var coreBuckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var primaryNameCanons = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < n; i++) {
            DuplicateActorNode actor = actors[i];
            if (actor.NameCanon.Length >= 2) primaryNameCanons.Add(actor.NameCanon);
            if (actor.CoreKey.Length >= 2) {
                if (!coreBuckets.TryGetValue(actor.CoreKey, out var coreList)) coreBuckets[actor.CoreKey] = coreList = [];
                coreList.Add(i);
            }
        }

        for (int i = 0; i < n; i++) {
            DuplicateActorNode actor = actors[i];
            if (actor.NameCanon.Length >= 2) {
                if (!canonBuckets.TryGetValue(actor.NameCanon, out var list)) canonBuckets[actor.NameCanon] = list = [];
                list.Add(i);
            }
            // 只收录能对应到某位演员主名的别名，避免任意共享昵称把两位无关演员送进同一桶。
            foreach (string aliasKey in actor.AliasCanonSet) {
                if (aliasKey.Length < 2 || !primaryNameCanons.Contains(aliasKey)) continue;
                if (!canonBuckets.TryGetValue(aliasKey, out var list)) canonBuckets[aliasKey] = list = [];
                if (list.Count == 0 || list[^1] != i) list.Add(i);
            }
        }

        void LinkPair(int i, int j)
        {
            DuplicateActorNode a = actors[i];
            DuplicateActorNode b = actors[j];

            bool exactName = a.NameCanon.Length >= 2 && a.NameCanon == b.NameCanon;
            if (exactName)
                AddEdge(i, j, "规范化名称完全一致", true);

            bool sameCore = a.CoreKey.Length >= 2 && a.CoreKey == b.CoreKey;
            if (sameCore)
                AddEdge(i, j, "去除括号或后缀后核心名相同", true);

            bool mutualAlias = b.NameCanon.Length >= 2 && a.AliasCanonSet.Contains(b.NameCanon)
                && a.NameCanon.Length >= 2 && b.AliasCanonSet.Contains(a.NameCanon);
            if (mutualAlias)
                AddEdge(i, j, "双方别名互相指向", true);

            if (!mutualAlias) {
                // 常见重复：一边刮过资料带别名、另一边从未刮过（别名为空）。仅在对方是完整名时低置信度提示，
                // 避免把 Mina / TINA / しおん 之类短昵称误合并。
                bool aPointsToB = b.NameCanon.Length >= 2
                    && a.AliasCanonSet.Contains(b.NameCanon)
                    && b.AliasCanonSet.Count == 0
                    && IsFullActorNameForOneWayAlias(b.Name, b.NameCanon);
                bool bPointsToA = a.NameCanon.Length >= 2
                    && b.AliasCanonSet.Contains(a.NameCanon)
                    && a.AliasCanonSet.Count == 0
                    && IsFullActorNameForOneWayAlias(a.Name, a.NameCanon);
                if (aPointsToB || bPointsToA)
                    AddEdge(i, j, "单向别名指向待确认", false);
            }
        }

        foreach (List<int> bucket in canonBuckets.Values) {
            if (bucket.Count < 2) continue;
            if (bucket.Count <= 40) {
                for (int a = 0; a < bucket.Count; a++)
                    for (int b = a + 1; b < bucket.Count; b++)
                        LinkPair(bucket[a], bucket[b]);
            } else {
                for (int b = 1; b < bucket.Count; b++)
                    LinkPair(bucket[0], bucket[b]);
            }
        }

        foreach (List<int> bucket in coreBuckets.Values) {
            if (bucket.Count < 2) continue;
            if (bucket.Count <= 40) {
                for (int a = 0; a < bucket.Count; a++)
                    for (int b = a + 1; b < bucket.Count; b++)
                        LinkPair(bucket[a], bucket[b]);
            } else {
                for (int b = 1; b < bucket.Count; b++)
                    LinkPair(bucket[0], bucket[b]);
            }
        }

        var components = new Dictionary<int, List<int>>();
        for (int i = 0; i < n; i++) {
            int rootId = Find(i);
            if (!components.TryGetValue(rootId, out var list)) components[rootId] = list = [];
            list.Add(i);
        }

        var groups = new List<ActorDuplicateGroupDto>();
        foreach (List<int> indices in components.Values) {
            if (indices.Count < 2) continue;
            bool high = false;
            var reasons = new List<string>();
            for (int a = 0; a < indices.Count; a++) {
                for (int b = a + 1; b < indices.Count; b++) {
                    long key = EdgeKey(indices[a], indices[b]);
                    if (edgeHighConfidence.GetValueOrDefault(key)) high = true;
                    if (edgeReasons.TryGetValue(key, out var set)) {
                        foreach (string r in set)
                            if (!reasons.Contains(r)) reasons.Add(r);
                    }
                }
            }

            List<DuplicateActorNode> members = indices.Select(idx => actors[idx]).ToList();
            DuplicateActorNode suggested = members
                .OrderByDescending(candidate => candidate.MovieCount)
                .ThenBy(candidate => HasAnnotationBrackets(candidate.Name) ? 1 : 0)
                .ThenBy(candidate => IsSuffixDecoratedName(candidate.Name) ? 1 : 0)
                .ThenByDescending(candidate => HasCjkChar(candidate.Name) ? 1 : 0)
                .ThenBy(candidate => candidate.Name.Any(char.IsWhiteSpace) ? 1 : 0)
                .ThenByDescending(candidate => candidate.AliasCanonSet.Count)
                .ThenByDescending(candidate => string.IsNullOrWhiteSpace(candidate.ImageUrl) ? 0 : 1)
                .ThenBy(candidate => UncodedTitleCleaner.CleanFolderCreatorName(candidate.Name).Length)
                .ThenBy(candidate => candidate.Id)
                .First();

            CustomActorOptionDto[] orderedMembers = members
                .OrderByDescending(m => m.MovieCount)
                .ThenBy(m => m.Id)
                .Select(m => new CustomActorOptionDto(m.Id, m.Name, m.Alias, m.MovieCount, m.CategoryId, m.ImageUrl))
                .ToArray();

            groups.Add(new(
                string.Join(',', orderedMembers.Select(m => m.Id)),
                suggested.Name,
                reasons.Count > 0 ? string.Join("；", reasons) : "疑似重复演员",
                high,
                orderedMembers));
        }

        return groups
            .OrderByDescending(g => g.HighConfidence)
            .ThenByDescending(g => g.Actors.Sum(a => a.MovieCount))
            .ThenBy(g => g.SuggestedTargetName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<ActorLinkMatchedResult> LinkMatchedMoviesAsync(long actorId)
    {
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        string? name = null;
        string? alias = null;
        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = "SELECT Name, COALESCE(Alias,'') FROM Actors WHERE Id=$id AND Id>0";
            cmd.Parameters.AddWithValueSafe("$id", actorId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) {
                name = r.GetString(0).Trim();
                alias = r.GetString(1);
            }
        }
        if (string.IsNullOrWhiteSpace(name))
            throw new KeyNotFoundException("演员不存在。");

        await using var tx = await connection.BeginTransactionAsync();
        IReadOnlyList<long> matchedIds = await FindMatchedMovieIdsForActorAsync(
            connection, (SqliteTransaction)tx, name, SplitAliases(alias));
        int linked = await LinkMoviesToActorAsync(
            connection, (SqliteTransaction)tx, actorId, matchedIds, Now(),
            respectManualActorsLock: true, markManualLock: false);
        long totalMovies = await ScalarAsync(connection, tx,
            $"SELECT COUNT(DISTINCT m.Id) FROM MovieActors ma JOIN Movies m ON m.Id=ma.MovieId WHERE ma.ActorId=$id AND {ActiveMovieExistsSql}",
            ("$id", actorId));
        await tx.CommitAsync();
        if (linked > 0)
            LibraryCacheVersion.BumpMetadata(databasePath);

        string message = linked > 0
            ? $"已为「{name}」新关联 {linked} 部匹配影片（当前共 {totalMovies} 部）。"
            : $"「{name}」暂无新增可自动关联的影片（当前共 {totalMovies} 部）。";
        return new(actorId, linked, totalMovies, message);
    }

    public async Task<ActorLinkAllMatchedResult> LinkAllCustomActorsMatchedMoviesAsync()
    {
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);

        var actors = new List<(long Id, string Name, string[] Tokens, HashSet<string> TokenCores)>();
        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = "SELECT Id, Name, COALESCE(Alias,'') FROM Actors WHERE Id>0 AND Source='User' ORDER BY Id";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                long id = r.GetInt64(0);
                string actorName = r.GetString(1).Trim();
                string[] aliases = SplitAliases(r.GetString(2));
                string[] tokens = new[] { actorName }
                    .Concat(aliases)
                    .Select(t => t.Trim())
                    .Where(t => t.Length >= 2)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (tokens.Length == 0) continue;
                var tokenCores = new HashSet<string>(
                    tokens.Select(CoreKey).Where(k => k.Length >= 2),
                    StringComparer.Ordinal);
                actors.Add((id, actorName, tokens, tokenCores));
            }
        }

        if (actors.Count == 0)
            return new(0, 0, 0, "当前没有自定义演员需要扫描。");

        var existingLinks = new HashSet<(long ActorId, long MovieId)>();
        await using (var linkCmd = connection.CreateCommand()) {
            linkCmd.CommandText = "SELECT ActorId, MovieId FROM MovieActors";
            await using var r = await linkCmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) existingLinks.Add((r.GetInt64(0), r.GetInt64(1)));
        }

        var foldersByLibrary = await LoadLibraryFoldersAsync(connection);
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder");
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar");
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType");
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);

        var pendingByActor = new Dictionary<long, List<long>>();
        await using (var movieCmd = connection.CreateCommand()) {
            movieCmd.CommandText = $"""
                SELECT m.Id, COALESCE(m.Title,''), COALESCE(f.FilePath,''), COALESCE(f.LibraryId,0), {libTypeExpr}
                  FROM Movies m
                  LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE (f.Id IS NULL OR COALESCE(f.ExistsState,'')<>'Missing')
                   AND (trim(COALESCE(m.Code,''))='' OR {libTypeExpr} IN ('Folder','Local'))
                """;
            await using var r = await movieCmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                long mId = r.GetInt64(0);
                string title = r.GetString(1).Trim();
                string filePath = r.GetString(2);
                long libId = r.GetInt64(3);
                string libType = r.GetString(4);
                string fileStem = string.IsNullOrWhiteSpace(filePath) ? string.Empty : Path.GetFileNameWithoutExtension(filePath);
                string stem = string.IsNullOrWhiteSpace(title) ? fileStem : title;
                string libRoot = ResolveLibraryRootForFile(filePath, libId, foldersByLibrary);
                string? folderCand = UncodedTitleCleaner.ExtractFolderCreator(filePath, libRoot, libType);
                string[] dirSegments = ExtractRelativeDirectorySegments(filePath, libRoot);

                foreach (var actor in actors) {
                    if (existingLinks.Contains((actor.Id, mId))) continue;
                    if (!MatchesMovieForActor(stem, fileStem, folderCand, dirSegments, actor.Tokens, actor.TokenCores)) continue;
                    if (!pendingByActor.TryGetValue(actor.Id, out List<long>? movieList)) {
                        movieList = [];
                        pendingByActor[actor.Id] = movieList;
                    }
                    movieList.Add(mId);
                }
            }
        }

        if (pendingByActor.Count == 0)
            return new(actors.Count, 0, 0, $"已扫描 {actors.Count} 位自定义演员，当前均已关联全部匹配影片。");

        string now = Now();
        int updatedActors = 0;
        int totalLinked = 0;
        await using var tx = await connection.BeginTransactionAsync();
        foreach ((long actorId, List<long> movieIds) in pendingByActor) {
            int linked = await LinkMoviesToActorAsync(
                connection, (SqliteTransaction)tx, actorId, movieIds.Distinct(), now,
                respectManualActorsLock: true, markManualLock: false);
            if (linked > 0) {
                updatedActors++;
                totalLinked += linked;
            }
        }
        await tx.CommitAsync();
        if (totalLinked > 0)
            LibraryCacheVersion.BumpMetadata(databasePath);

        string message = totalLinked > 0
            ? $"已扫描 {actors.Count} 位自定义演员：为 {updatedActors} 位新关联了 {totalLinked} 部匹配影片。"
            : $"已扫描 {actors.Count} 位自定义演员，当前均已关联全部匹配影片。";
        return new(actors.Count, updatedActors, totalLinked, message);
    }

    public async Task<MutationResult> IgnoreRecommendationsAsync(ActorRecommendationIgnoreCommand input)
    {
        string[] additions = input.Names.Select(n => n.Trim()).Where(n => n.Length > 0).ToArray();
        if (additions.Length == 0) return new(false, 0, "没有需要忽略的项。");
        await using var connection = await OpenAsync();
        HashSet<string> ignored = await ReadIgnoredAsync(connection);
        int added = 0;
        foreach (string name in additions) {
            if (ignored.Add(name)) added++;
        }
        if (added > 0)
            await WriteIgnoredAsync(connection, ignored);
        return new(added > 0, 0, added > 0 ? $"已忽略 {added} 项推荐。" : "推荐项已在忽略列表中。");
    }

    public async Task<MutationResult> ClearIgnoredRecommendationsAsync()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, null, "DELETE FROM AppSettings WHERE Key=$key", ("$key", IgnoredRecommendationsKey));
        return new(true, 0, "已恢复全部已忽略的演员推荐。");
    }

    private static async Task<IReadOnlyList<ActorRecommendationDto>> ReadSingleMovieRecommendationsAsync(
        SqliteConnection connection,
        long movieId,
        HashSet<string> knownNames,
        List<CustomActorMatchInfo> customActors,
        HashSet<string> ignored,
        int limit)
    {
        string title = string.Empty;
        string filePath = string.Empty;
        long libId = 0;
        string libType = "Standard";
        var foldersByLibrary = await LoadLibraryFoldersAsync(connection);
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder");
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar");
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType");
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = $"""
                SELECT COALESCE(m.Title,''), COALESCE(f.FilePath,''), COALESCE(f.LibraryId,0), {libTypeExpr}
                  FROM Movies m
                  LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE m.Id=$id LIMIT 1
                """;
            cmd.Parameters.AddWithValueSafe("$id", movieId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return [];
            title = r.GetString(0).Trim();
            filePath = r.GetString(1);
            libId = r.GetInt64(2);
            libType = r.GetString(3);
        }
        string libRoot = ResolveLibraryRootForFile(filePath, libId, foldersByLibrary);

        var linkedIds = new HashSet<long>();
        await using (var linkedCmd = connection.CreateCommand()) {
            linkedCmd.CommandText = "SELECT ActorId FROM MovieActors WHERE MovieId=$id";
            linkedCmd.Parameters.AddWithValueSafe("$id", movieId);
            await using var r = await linkedCmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) linkedIds.Add(r.GetInt64(0));
        }

        string stem = string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(filePath)
            ? Path.GetFileNameWithoutExtension(filePath)
            : title;
        string? folderCand = UncodedTitleCleaner.ExtractFolderCreator(filePath, libRoot, libType);

        var results = new List<ActorRecommendationDto>();
        // 1. Existing unlinked custom actors whose Name or Alias matches title or folder
        foreach (CustomActorMatchInfo actor in customActors) {
            if (linkedIds.Contains(actor.Id)) continue;
            bool hit = new[] { actor.Name }.Concat(actor.Aliases)
                .Where(t => t.Length >= 2)
                .Any(t => UncodedTitleCleaner.MatchesActorToken(stem, t)
                       || (!string.IsNullOrWhiteSpace(folderCand) && UncodedTitleCleaner.MatchesActorToken(folderCand, t)));
            if (hit) {
                results.Add(new(actor.Name, "existing_custom", "已有自定义演员", SuggestCategory(actor.Name),
                    1, [movieId], [stem], ExistingActorId: actor.Id, AlreadyLinked: false));
            }
        }

        // 2. Unregistered candidates
        HashSet<string> ignoredCanon = new(ignored.Select(CanonicalKey).Where(k => k.Length > 0), StringComparer.Ordinal);
        var buckets = new Dictionary<string, RecommendationBucket>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(folderCand))
            AddClusteredCandidate(buckets, knownNames, ignored, ignoredCanon, folderCand, "folder", movieId, stem);
        var bracket = UncodedTitleCleaner.ExtractBracketedProtagonistCandidate(stem);
        if (bracket is not null)
            AddClusteredCandidate(buckets, knownNames, ignored, ignoredCanon, bracket.Value.Candidate, "title_bracket", movieId, stem);
        string? western = UncodedTitleCleaner.ExtractWesternActorCandidate(stem);
        if (!string.IsNullOrWhiteSpace(western))
            AddClusteredCandidate(buckets, knownNames, ignored, ignoredCanon, western, "western_pattern", movieId, stem);

        foreach (var b in buckets.Values) {
            results.Add(new(b.DisplayName, b.BestSource, SourceLabel(b.BestSource),
                SuggestCategory(b.DisplayName), 1, [movieId], b.SampleTitles.ToArray()));
        }

        return results.Take(limit).ToArray();
    }

    private static ExistingActorEntry? MatchExistingActor(string candidate, IReadOnlyList<ExistingActorEntry> existingActors)
    {
        string candCanon = CanonicalKey(candidate);
        if (candCanon.Length == 0) return null;
        string candCore = CoreKey(candidate);

        ExistingActorEntry? byExactName = existingActors.FirstOrDefault(a => a.NameCanon == candCanon);
        if (byExactName is not null) return byExactName;

        ExistingActorEntry? byAlias = existingActors.FirstOrDefault(a => a.AliasCanonSet.Contains(candCanon));
        if (byAlias is not null) return byAlias;

        if (candCore.Length >= 2) {
            ExistingActorEntry? byUserCore = existingActors.FirstOrDefault(a => a.IsUser && a.CoreKey == candCore);
            if (byUserCore is not null) return byUserCore;
            ExistingActorEntry? byAnyCore = existingActors.FirstOrDefault(a => a.CoreKey == candCore);
            if (byAnyCore is not null) return byAnyCore;
        }
        return null;
    }

    private static void AddClusteredCandidate(
        Dictionary<string, RecommendationBucket> buckets,
        HashSet<string> knownNames,
        HashSet<string> ignored,
        HashSet<string> ignoredCanon,
        string rawName,
        string source,
        long movieId,
        string sampleTitle)
    {
        string name = rawName.Trim();
        if (name.Length is < 2 or > 40) return;
        string cleanDisplay = UncodedTitleCleaner.CleanFolderCreatorName(name);
        if (cleanDisplay.Length < 2 || UncodedTitleCleaner.IsGenericOrCodeFolder(cleanDisplay))
            cleanDisplay = name;

        string canon = CanonicalKey(name);
        string cleanCanon = CanonicalKey(cleanDisplay);
        string clusterKey = CoreKey(cleanDisplay);
        if (clusterKey.Length < 2) clusterKey = cleanCanon.Length > 0 ? cleanCanon : canon;
        if (clusterKey.Length == 0) return;

        if (knownNames.Contains(name) || knownNames.Contains(cleanDisplay)) return;
        if (ignored.Contains(name) || ignored.Contains(cleanDisplay)
            || ignoredCanon.Contains(canon) || ignoredCanon.Contains(cleanCanon) || ignoredCanon.Contains(clusterKey))
            return;

        if (!buckets.TryGetValue(clusterKey, out RecommendationBucket? bucket)) {
            bucket = new RecommendationBucket(cleanDisplay, source);
            buckets[clusterKey] = bucket;
        } else if (cleanDisplay.Length < bucket.DisplayName.Length && !cleanDisplay.Any(char.IsDigit)) {
            bucket.PromoteDisplayName(cleanDisplay);
        }
        bucket.Add(movieId, source, sampleTitle, name);
    }

    private static int SourcePriority(string source) => source switch {
        "existing_match" => 0,
        "folder" => 1,
        "title_bracket" => 2,
        "western_pattern" => 3,
        _ => 4,
    };

    private static string SourceLabel(string source) => source switch {
        "existing_match" => "匹配已有演员",
        "folder" => "文件夹名识别",
        "title_bracket" => "标题主角识别",
        "western_pattern" => "欧美片名识别",
        "existing_custom" => "已有自定义演员",
        _ => "库内识别",
    };

    private static string SuggestCategory(string name)
    {
        if (name.Contains("探花", StringComparison.Ordinal) || name.Contains("俱乐部", StringComparison.Ordinal)
            || name.Contains("系列", StringComparison.Ordinal) || name.Contains("传媒", StringComparison.Ordinal))
            return "探花 / 厂牌";
        if (name.All(ch => ch < 128))
            return "欧美博主 / 演员";
        return "国产网红 / 博主";
    }

    private static async Task<long> ResolveCategoryIdAsync(SqliteConnection connection, SqliteTransaction tx, long? requestedCategoryId)
    {
        if (requestedCategoryId is > 0) {
            long exists = await ScalarAsync(connection, tx, "SELECT COUNT(*) FROM ActorCategories WHERE Id=$id", ("$id", requestedCategoryId.Value));
            if (exists == 0) throw new KeyNotFoundException("指定的演员分类不存在。");
            return requestedCategoryId.Value;
        }
        long fallback = await ScalarAsync(connection, tx, "SELECT COALESCE((SELECT Id FROM ActorCategories WHERE Name='其他'), (SELECT Id FROM ActorCategories ORDER BY SortOrder,Id LIMIT 1), 0)");
        if (fallback == 0)
            throw new InvalidOperationException("请先创建至少一个演员分类。");
        return fallback;
    }

    internal static async Task<(long Id, string? Name, string? Source, string? Alias)> FindMatchingActorAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        string name,
        string? alias = null)
    {
        string nameCanon = CanonicalKey(name);
        string nameCore = CoreKey(name);
        string[] incomingAliasCanons = SplitAliases(alias)
            .Select(CanonicalKey)
            .Where(k => k.Length >= 2 && k != nameCanon)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var rows = new List<(long Id, string Name, string Source, string? Alias, string NameCanon, string Core, HashSet<string> AliasCanons)>();
        await using (var cmd = connection.CreateCommand()) {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT Id, Name, COALESCE(Source,'Scraper'), Alias FROM Actors WHERE Id>0 ORDER BY CASE WHEN Source='User' THEN 0 ELSE 1 END, Id";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                long id = r.GetInt64(0);
                string rowName = r.GetString(1);
                string source = r.GetString(2);
                string? rowAlias = r.IsDBNull(3) ? null : r.GetString(3);
                var aliasSet = new HashSet<string>(
                    SplitAliases(rowAlias).Select(CanonicalKey).Where(k => k.Length > 0),
                    StringComparer.Ordinal);
                rows.Add((id, rowName, source, rowAlias, CanonicalKey(rowName), CoreKey(rowName), aliasSet));
            }
        }

        // 1. Exact canonical primary name match (already ordered User-first)
        var exact = rows.FirstOrDefault(x => x.NameCanon == nameCanon);
        if (exact.Id > 0) return (exact.Id, exact.Name, exact.Source, exact.Alias);

        // 2. Incoming name matches an existing actor's alias
        if (nameCanon.Length >= 2) {
            var byExistingAlias = rows.FirstOrDefault(x => x.AliasCanons.Contains(nameCanon));
            if (byExistingAlias.Id > 0) return (byExistingAlias.Id, byExistingAlias.Name, byExistingAlias.Source, byExistingAlias.Alias);
        }

        // 3. Any incoming alias points to an existing actor's primary name
        if (incomingAliasCanons.Length > 0) {
            var byIncomingAlias = rows.FirstOrDefault(x => incomingAliasCanons.Contains(x.NameCanon));
            if (byIncomingAlias.Id > 0) return (byIncomingAlias.Id, byIncomingAlias.Name, byIncomingAlias.Source, byIncomingAlias.Alias);
        }

        // 4. Normalized suffix-stripped core name matches an existing User actor
        if (nameCore.Length >= 2) {
            var byUserCore = rows.FirstOrDefault(x => string.Equals(x.Source, "User", StringComparison.OrdinalIgnoreCase) && x.Core == nameCore);
            if (byUserCore.Id > 0) return (byUserCore.Id, byUserCore.Name, byUserCore.Source, byUserCore.Alias);
        }

        return (0, null, null, null);
    }

    private static readonly HashSet<string> GenericActorPlaceholderTokens = BuildGenericActorPlaceholderTokens();

    private static HashSet<string> BuildGenericActorPlaceholderTokens()
    {
        string[] tokens = [
            "素人", "新人", "未知", "不明", "不详", "不詳", "无名", "無名", "佚名", "匿名", "仮名",
            "未收录", "未收錄", "未公开", "未公開", "非公开", "非公開", "不明女優", "素人娘", "名前なし", "名無し",
            "男優", "女優", "出演者", "スタッフ",
            "unknown", "anonymous", "various", "amateur", "none", "null", "na", "n/a", "tbd",
            "girl", "lady", "woman", "female", "model", "actress", "actor", "cast", "staff",
            "other", "others", "default", "test", "sample", "demo",
        ];
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string token in tokens) {
            set.Add(token);
            string canon = CanonicalKey(token);
            if (canon.Length > 0) set.Add(canon);
        }
        return set;
    }

    internal static bool IsGenericOrPlaceholderActorToken(string raw, string canon)
    {
        if (canon.Length < 2) return true;
        if (canon.All(ch => ch is >= '0' and <= '9')) return true;
        string rawKey = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return GenericActorPlaceholderTokens.Contains(rawKey)
            || GenericActorPlaceholderTokens.Contains(canon);
    }

    internal static bool IsSafeFullActorNameForGlobalAlias(string raw, string canon)
    {
        if (IsGenericOrPlaceholderActorToken(raw, canon)) return false;

        bool hasHan = false;
        bool hasKana = false;
        bool hasHangul = false;
        foreach (char ch in raw ?? string.Empty) {
            if (ch is >= '\u3400' and <= '\u4DBF' || ch is >= '\u4E00' and <= '\u9FFF') hasHan = true;
            else if (ch is >= '\u3040' and <= '\u30FF') hasKana = true;
            else if (ch is >= '\uAC00' and <= '\uD7AF') hasHangul = true;
        }

        if (hasHan) return canon.Length >= 3;
        if (hasKana) return canon.Length >= 5
            || ((raw ?? string.Empty).Trim().Any(char.IsWhiteSpace) && canon.Length >= 4);
        if (hasHangul) return canon.Length >= 3;
        return ((raw ?? string.Empty).Trim().Any(char.IsWhiteSpace) && canon.Length >= 6) || canon.Length >= 8;
    }

    internal static bool TryExtractAnnotationParts(string raw, out string baseRaw, out string baseCanon, out string[] innerRaws)
    {
        baseRaw = string.Empty;
        baseCanon = string.Empty;
        innerRaws = [];
        string trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0) return false;

        int bracketIndex = trimmed.IndexOfAny(['(', '（', '[', '【']);
        if (bracketIndex <= 0) return false;

        baseRaw = trimmed[..bracketIndex].Trim();
        baseCanon = CanonicalKey(baseRaw);

        var inner = new List<string>();
        int index = bracketIndex;
        while (index < trimmed.Length) {
            char close = trimmed[index] switch {
                '(' => ')',
                '（' => '）',
                '[' => ']',
                '【' => '】',
                _ => '\0',
            };
            if (close == '\0') {
                index++;
                continue;
            }

            int end = trimmed.IndexOf(close, index + 1);
            string segment;
            if (end < 0) {
                segment = trimmed[(index + 1)..];
                index = trimmed.Length;
            } else {
                segment = trimmed[(index + 1)..end];
                index = end + 1;
            }

            segment = segment.Trim().TrimEnd(')', '）', ']', '】').Trim();
            foreach (string part in SplitAliases(segment)) {
                string cleaned = part.Trim().TrimEnd(')', '）', ']', '】').Trim();
                if (cleaned.Length > 0) inner.Add(cleaned);
            }
        }

        innerRaws = inner.ToArray();
        return true;
    }

    internal static (HashSet<string> DirectCanons, HashSet<string> ExpandedCanons) BuildAliasMatchSets(string? rawAlias)
    {
        var direct = new HashSet<string>(StringComparer.Ordinal);
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        foreach (string token in SplitAliases(rawAlias)) {
            string tokenCanon = CanonicalKey(token);
            if (tokenCanon.Length > 0) {
                direct.Add(tokenCanon);
                expanded.Add(tokenCanon);
            }

            if (!TryExtractAnnotationParts(token, out string baseRaw, out string baseCanon, out string[] innerRaws)) continue;
            if (baseCanon.Length > 0 && IsSafeFullActorNameForGlobalAlias(baseRaw, baseCanon)) expanded.Add(baseCanon);
            foreach (string inner in innerRaws) {
                string innerCanon = CanonicalKey(inner);
                if (innerCanon.Length > 0 && IsSafeFullActorNameForGlobalAlias(inner, innerCanon)) expanded.Add(innerCanon);
            }
        }
        return (direct, expanded);
    }

    internal static bool MatchesMovieActorIdentity(string incoming, string existingName, string? existingAlias)
    {
        string clean = (incoming ?? string.Empty).Trim();
        string incomingCanon = CanonicalKey(clean);
        if (incomingCanon.Length == 0) return false;
        if (string.Equals(CanonicalKey(existingName), incomingCanon, StringComparison.Ordinal)) return true;
        if (IsGenericOrPlaceholderActorToken(clean, incomingCanon)) return false;

        (HashSet<string> directCanons, HashSet<string> expandedCanons) = BuildAliasMatchSets(existingAlias);
        string existBaseRaw = existingName ?? string.Empty;
        string existBaseCanon = CanonicalKey(existingName);
        bool existHasBrackets = TryExtractAnnotationParts(existingName ?? string.Empty, out string parsedBaseRaw, out string parsedBaseCanon, out _);
        if (existHasBrackets) {
            existBaseRaw = parsedBaseRaw;
            existBaseCanon = parsedBaseCanon;
        }
        bool canMatchExistBase = !existHasBrackets || IsSafeFullActorNameForGlobalAlias(existBaseRaw, existBaseCanon);

        if (canMatchExistBase
            && existBaseCanon.Length >= 2
            && !IsGenericOrPlaceholderActorToken(existBaseRaw, existBaseCanon)
            && string.Equals(incomingCanon, existBaseCanon, StringComparison.Ordinal))
            return true;
        if (directCanons.Contains(incomingCanon) || expandedCanons.Contains(incomingCanon)) return true;

        if (TryExtractAnnotationParts(clean, out string incBaseRaw, out string incBaseCanon, out _)
            && incBaseCanon.Length >= 2
            && !IsGenericOrPlaceholderActorToken(incBaseRaw, incBaseCanon)) {
            if (string.Equals(incBaseCanon, CanonicalKey(existingName), StringComparison.Ordinal)
                || (canMatchExistBase && string.Equals(incBaseCanon, existBaseCanon, StringComparison.Ordinal))
                || directCanons.Contains(incBaseCanon)
                || expandedCanons.Contains(incBaseCanon))
                return true;
        }

        return false;
    }

    internal static async Task<long> ResolveExistingActorForSyncAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string rawName,
        IReadOnlyCollection<long>? preferredMovieActorIds = null,
        CancellationToken cancellationToken = default)
    {
        string clean = rawName?.Trim() ?? string.Empty;
        if (clean.Length == 0) return 0;
        if (!await SqlitePriority.TableExistsAsync(connection, "Actors", cancellationToken, transaction))
            return 0;

        string normalized = string.Join(' ', clean.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        long tier1 = await ScalarAsync(connection, transaction,
            "SELECT COALESCE(MAX(Id),0) FROM Actors WHERE Id>0 AND NormalizedName=$name",
            ("$name", normalized));
        if (tier1 > 0) return tier1;

        var rows = new List<SyncActorRow>();
        await using (var cmd = connection.CreateCommand()) {
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT Id, Name, COALESCE(Alias,'') FROM Actors WHERE Id>0 ORDER BY Id";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                long id = reader.GetInt64(0);
                string name = reader.GetString(1);
                string alias = reader.GetString(2);
                string nameCanon = CanonicalKey(name);
                string baseNameRaw = name;
                string baseNameCanon = nameCanon;
                bool hasBrackets = TryExtractAnnotationParts(name, out string parsedBaseRaw, out string parsedBaseCanon, out _);
                if (hasBrackets && parsedBaseCanon.Length > 0) {
                    baseNameRaw = parsedBaseRaw;
                    baseNameCanon = parsedBaseCanon;
                }
                (HashSet<string> directAliasCanons, HashSet<string> expandedAliasCanons) = BuildAliasMatchSets(alias);
                rows.Add(new SyncActorRow(id, name, alias, nameCanon, baseNameRaw, baseNameCanon, hasBrackets,
                    directAliasCanons, expandedAliasCanons));
            }
        }

        string incomingCanon = CanonicalKey(clean);
        bool incomingHasBrackets = TryExtractAnnotationParts(clean, out string incBaseRaw, out string incBaseCanon, out string[] incInnerRaws);

        bool HasInnerBracketContradiction(long candidateId)
        {
            if (!incomingHasBrackets) return false;
            foreach (string inner in incInnerRaws) {
                string innerCanon = CanonicalKey(inner);
                if (!IsSafeFullActorNameForGlobalAlias(inner, innerCanon)) continue;
                if (rows.Any(row => row.Id != candidateId && string.Equals(row.NameCanon, innerCanon, StringComparison.Ordinal)))
                    return true;
            }
            return false;
        }

        if (preferredMovieActorIds is { Count: > 0 } && !IsGenericOrPlaceholderActorToken(clean, incomingCanon)) {
            var preferred = new HashSet<long>(preferredMovieActorIds);
            var hits = rows
                .Where(row => preferred.Contains(row.Id) && MatchesMovieActorIdentity(clean, row.Name, row.Alias))
                .ToList();
            if (hits.Count == 1 && !HasInnerBracketContradiction(hits[0].Id)) return hits[0].Id;
        }

        if (incomingCanon.Length >= 2) {
            var exactMatches = rows.Where(row => string.Equals(row.NameCanon, incomingCanon, StringComparison.Ordinal)).ToList();
            if (exactMatches.Count > 0) return exactMatches[0].Id;
        }

        if (incomingHasBrackets && IsSafeFullActorNameForGlobalAlias(incBaseRaw, incBaseCanon)) {
            var matches = rows
                .Where(row => string.Equals(row.NameCanon, incBaseCanon, StringComparison.Ordinal)
                    || (row.HasBrackets && string.Equals(row.BaseNameCanon, incBaseCanon, StringComparison.Ordinal)))
                .ToList();
            if (matches.Count == 1 && !HasInnerBracketContradiction(matches[0].Id)) return matches[0].Id;
            if (matches.Count >= 2) return 0;
        }

        if (!incomingHasBrackets && IsSafeFullActorNameForGlobalAlias(clean, incomingCanon)) {
            var matches = rows
                .Where(row => row.HasBrackets && string.Equals(row.BaseNameCanon, incomingCanon, StringComparison.Ordinal))
                .ToList();
            if (matches.Count == 1) return matches[0].Id;
            if (matches.Count >= 2) return 0;
        }

        if (IsSafeFullActorNameForGlobalAlias(clean, incomingCanon)) {
            var aliasMatches = rows
                .Where(row => row.DirectAliasCanons.Contains(incomingCanon) || row.ExpandedAliasCanons.Contains(incomingCanon))
                .ToList();
            if (aliasMatches.Count == 1 && !HasInnerBracketContradiction(aliasMatches[0].Id)) return aliasMatches[0].Id;
            if (aliasMatches.Count >= 2) return 0;
        }

        if (incomingHasBrackets
            && IsSafeFullActorNameForGlobalAlias(incBaseRaw, incBaseCanon)
            && !string.Equals(incBaseCanon, incomingCanon, StringComparison.Ordinal)) {
            var baseAliasMatches = rows
                .Where(row => row.DirectAliasCanons.Contains(incBaseCanon) || row.ExpandedAliasCanons.Contains(incBaseCanon))
                .ToList();
            if (baseAliasMatches.Count == 1 && !HasInnerBracketContradiction(baseAliasMatches[0].Id)) return baseAliasMatches[0].Id;
        }
        return 0;
    }

    private static async Task<IReadOnlyList<long>> FindMatchedMovieIdsForActorAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        string actorName,
        IReadOnlyList<string> aliases)
    {
        string[] tokens = new[] { actorName }
            .Concat(aliases)
            .Select(t => t.Trim())
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (tokens.Length == 0) return [];

        var tokenCores = new HashSet<string>(
            tokens.Select(CoreKey).Where(k => k.Length >= 2),
            StringComparer.Ordinal);
        var foldersByLibrary = await LoadLibraryFoldersAsync(connection, tx);
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder", tx);
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", tx);
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType", tx);
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);

        var matched = new List<long>();
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT m.Id, COALESCE(m.Title,''), COALESCE(f.FilePath,''), COALESCE(f.LibraryId,0), {libTypeExpr}
              FROM Movies m
              LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
              LEFT JOIN Libraries l ON l.Id=f.LibraryId
             WHERE (f.Id IS NULL OR COALESCE(f.ExistsState,'')<>'Missing')
               AND (trim(COALESCE(m.Code,''))='' OR {libTypeExpr} IN ('Folder','Local'))
            """;
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) {
            long mId = r.GetInt64(0);
            string title = r.GetString(1).Trim();
            string filePath = r.GetString(2);
            long libId = r.GetInt64(3);
            string libType = r.GetString(4);
            string fileStem = string.IsNullOrWhiteSpace(filePath) ? string.Empty : Path.GetFileNameWithoutExtension(filePath);
            string stem = string.IsNullOrWhiteSpace(title) ? fileStem : title;
            string libRoot = ResolveLibraryRootForFile(filePath, libId, foldersByLibrary);
            string? folderCand = UncodedTitleCleaner.ExtractFolderCreator(filePath, libRoot, libType);
            string[] dirSegments = ExtractRelativeDirectorySegments(filePath, libRoot);

            if (MatchesMovieForActor(stem, fileStem, folderCand, dirSegments, tokens, tokenCores))
                matched.Add(mId);
        }
        return matched;
    }

    private static string[] ExtractRelativeDirectorySegments(string filePath, string libRoot)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return [];
        char[] separators = ['\\', '/'];
        string normalizedFile = filePath.Trim();
        int lastSep = normalizedFile.LastIndexOfAny(separators);
        if (lastSep <= 0) return [];
        string dirPart = normalizedFile[..lastSep];

        if (!string.IsNullOrWhiteSpace(libRoot)) {
            string cleanRoot = libRoot.Trim().TrimEnd(separators);
            if (cleanRoot.Length > 0
                && dirPart.StartsWith(cleanRoot, StringComparison.OrdinalIgnoreCase)
                && (dirPart.Length == cleanRoot.Length || dirPart[cleanRoot.Length] is '\\' or '/')) {
                string relative = dirPart[cleanRoot.Length..].TrimStart(separators);
                if (relative.Length == 0) return [];
                return relative.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
        }

        string[] allSegments = dirPart.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (allSegments.Length == 0) return [];
        int start = Math.Max(0, allSegments.Length - 3);
        return allSegments[start..];
    }

    private static bool MatchesMovieForActor(
        string stem,
        string fileStem,
        string? folderCand,
        IReadOnlyList<string> dirSegments,
        IReadOnlyList<string> tokens,
        HashSet<string> tokenCores)
    {
        if (tokens.Any(token =>
            UncodedTitleCleaner.MatchesActorToken(stem, token)
            || (!string.IsNullOrEmpty(fileStem) && !string.Equals(fileStem, stem, StringComparison.OrdinalIgnoreCase) && UncodedTitleCleaner.MatchesActorToken(fileStem, token))
            || (!string.IsNullOrWhiteSpace(folderCand) && UncodedTitleCleaner.MatchesActorToken(folderCand, token))
            || dirSegments.Any(seg => UncodedTitleCleaner.MatchesActorToken(seg, token)))) {
            return true;
        }

        if (tokenCores.Count == 0) return false;
        if (!string.IsNullOrWhiteSpace(folderCand) && CoreKey(folderCand) is { Length: >= 2 } fcCore && tokenCores.Contains(fcCore))
            return true;

        return dirSegments.Any(seg => CoreKey(seg) is { Length: >= 2 } segCore && tokenCores.Contains(segCore));
    }

    private static async Task<int> LinkMoviesToActorAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        long actorId,
        IEnumerable<long> movieIds,
        string now,
        bool respectManualActorsLock = true,
        bool markManualLock = false)
    {
        bool hasManualEdits = await SqlitePriority.TableExistsAsync(connection, "MovieManualEdits", transaction: tx);
        int linked = 0;
        foreach (long movieId in movieIds) {
            if (await ScalarAsync(connection, tx, "SELECT COUNT(*) FROM Movies WHERE Id=$id", ("$id", movieId)) == 0) continue;
            if (respectManualActorsLock && hasManualEdits) {
                HashSet<string> lockedFields = await MovieManualEditLocks.ReadLockedFieldsAsync(connection, tx, movieId);
                if (MovieManualEditLocks.IsLocked(lockedFields, "Actors")) continue;
            }
            long nextOrder = await ScalarAsync(connection, tx, "SELECT COALESCE(MAX(SortOrder),-1)+1 FROM MovieActors WHERE MovieId=$m", ("$m", movieId));
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO MovieActors(MovieId, ActorId, RoleName, SortOrder) VALUES($movie, $actor, '', $order)";
            cmd.Parameters.AddWithValueSafe("$movie", movieId);
            cmd.Parameters.AddWithValueSafe("$actor", actorId);
            cmd.Parameters.AddWithValueSafe("$order", nextOrder);
            int rows = await cmd.ExecuteNonQueryAsync();
            if (rows > 0) {
                linked++;
                if (markManualLock && hasManualEdits)
                    await ExecuteAsync(connection, tx, "INSERT OR REPLACE INTO MovieManualEdits(MovieId,FieldName,UpdatedAt) VALUES($m,'Actors',$at)", ("$m", movieId), ("$at", now));
            }
        }
        return linked;
    }

    private static async Task<string?> ReadActorFieldSourcesJsonAsync(SqliteConnection connection, SqliteTransaction tx, long actorId)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT ProfileFieldSourcesJson FROM Actors WHERE Id=$id";
        cmd.Parameters.AddWithValueSafe("$id", actorId);
        object? value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToString(value);
    }

    internal static string CanonicalKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string nfkc = value.Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();
        var sb = new StringBuilder(nfkc.Length);
        foreach (char ch in nfkc) {
            if (char.IsWhiteSpace(ch) || ch is '_' or '-' or '.' or '·' or '\'' or '’') continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    internal static string CoreKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string cleaned = UncodedTitleCleaner.CleanFolderCreatorName(value);
        string core = CanonicalKey(cleaned);
        return core.Length > 0 ? core : CanonicalKey(value);
    }

    private static bool HasAnnotationBrackets(string name) =>
        name.IndexOfAny(['(', ')', '（', '）', '[', ']', '【', '】']) >= 0;

    private static bool IsSuffixDecoratedName(string name)
    {
        string trimmed = name.Trim();
        return !string.Equals(UncodedTitleCleaner.CleanFolderCreatorName(trimmed), trimmed, StringComparison.Ordinal);
    }

    // Duplicate grouping treats "主名（注释别名）" as the same actor as its clean base name.
    private static string DuplicateGroupingCoreKey(string name)
    {
        string core = CoreKey(name);
        int bracketIndex = name.IndexOfAny(['(', '（', '[', '【']);
        if (bracketIndex <= 0) return core;
        string baseCore = CoreKey(name[..bracketIndex].Trim());
        return baseCore.Length >= 2 ? baseCore : core;
    }

    private static bool HasCjkChar(string value)
    {
        foreach (char ch in value) {
            if ((ch >= '\u3040' && ch <= '\u309F')
                || (ch >= '\u30A0' && ch <= '\u30FF')
                || (ch >= '\u3400' && ch <= '\u4DBF')
                || (ch >= '\u4E00' && ch <= '\u9FFF'))
                return true;
        }
        return false;
    }

    private static bool IsFullActorNameForOneWayAlias(string name, string nameCanon)
    {
        if (nameCanon.Length < 3) return false;
        bool hasHan = false;
        bool hasKana = false;
        foreach (char ch in name) {
            if (ch is >= '\u3400' and <= '\u4DBF' || ch is >= '\u4E00' and <= '\u9FFF')
                hasHan = true;
            else if (ch is >= '\u3040' and <= '\u30FF')
                hasKana = true;
        }
        if (hasHan) return nameCanon.Length >= 3;
        if (hasKana) return nameCanon.Length >= 4;
        return (name.Trim().Any(char.IsWhiteSpace) && nameCanon.Length >= 6) || nameCanon.Length >= 8;
    }

    internal static string[] SplitAliases(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? []
            : raw.Split([',', '，', '/', '／', ';', '；', '、', '\r', '\n'],
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    internal static string? MergeAliasStrings(string? first, string? second, string? excludePrimaryName = null)
    {
        string excludeCanon = CanonicalKey(excludePrimaryName);
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string item in SplitAliases(first).Concat(SplitAliases(second))) {
            string canon = CanonicalKey(item);
            if (canon.Length == 0) continue;
            if (excludeCanon.Length > 0 && canon == excludeCanon) continue;
            if (seen.Add(canon)) list.Add(item);
        }
        return list.Count == 0 ? null : string.Join(", ", list);
    }

    private async Task<HashSet<string>> ReadIgnoredAsync(SqliteConnection connection)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!await SqlitePriority.TableExistsAsync(connection, "AppSettings")) return set;
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$key";
        cmd.Parameters.AddWithValueSafe("$key", IgnoredRecommendationsKey);
        string? raw = Convert.ToString(await cmd.ExecuteScalarAsync());
        if (string.IsNullOrWhiteSpace(raw)) return set;
        try {
            string[]? items = JsonSerializer.Deserialize<string[]>(raw);
            if (items is not null) {
                foreach (string item in items) {
                    string clean = item.Trim();
                    if (clean.Length > 0) set.Add(clean);
                }
            }
        } catch (JsonException) { }
        return set;
    }

    private async Task WriteIgnoredAsync(SqliteConnection connection, HashSet<string> ignored)
    {
        await ExecuteAsync(connection, null, """
            INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES($key,$val,'json',$at)
            ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson,UpdatedAt=excluded.UpdatedAt
            """, ("$key", IgnoredRecommendationsKey), ("$val", JsonSerializer.Serialize(ignored.OrderBy(x => x).ToArray())), ("$at", Now()));
    }

    private string GrantDelete(long actorId)
    {
        string token = Convert.ToHexString(Guid.NewGuid().ToByteArray());
        deleteGrants[token] = new(actorId, DateTimeOffset.UtcNow.AddMinutes(5));
        return token;
    }

    private void ConsumeDelete(string token, long actorId)
    {
        if (!deleteGrants.TryRemove(token, out var grant) || grant.ActorId != actorId || grant.ExpiresAt < DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException("确认令牌无效或已过期，请重新获取删除预览。");
    }

    private string GrantEmptyClean(bool includeCustom, bool includeUserEdited, bool includeFavorites = false, bool includeMaleActors = false, bool includeDirtyNames = false)
    {
        string token = Convert.ToHexString(Guid.NewGuid().ToByteArray());
        emptyCleanGrants[token] = new(includeCustom, includeUserEdited, DateTimeOffset.UtcNow.AddMinutes(10), includeFavorites, includeMaleActors, includeDirtyNames);
        return token;
    }

    private void ConsumeEmptyClean(string token, bool includeCustom, bool includeUserEdited, bool includeFavorites = false, bool includeMaleActors = false, bool includeDirtyNames = false)
    {
        if (string.IsNullOrWhiteSpace(token)
            || !emptyCleanGrants.TryRemove(token, out var grant)
            || grant.IncludeCustom != includeCustom
            || grant.IncludeUserEdited != includeUserEdited
            || grant.IncludeFavorites != includeFavorites
            || grant.IncludeMaleActors != includeMaleActors
            || grant.IncludeDirtyNames != includeDirtyNames
            || grant.ExpiresAt < DateTimeOffset.UtcNow) {
            throw new UnauthorizedAccessException("清理空演员确认令牌无效或已过期，请重新预览后再试。");
        }
    }

    private async Task EnsureSchemaReadyAsync(SqliteConnection connection)
    {
        if (!await SqlitePriority.TableExistsAsync(connection, "ActorCategories") || !await ColumnExistsAsync(connection, "Actors", "Source"))
            throw new InvalidOperationException("数据库尚未升级到包含自定义演员分类的版本 (0040)。");
    }

    private static async Task<Dictionary<long, List<string>>> LoadLibraryFoldersAsync(SqliteConnection connection, SqliteTransaction? tx = null)
    {
        var map = new Dictionary<long, List<string>>();
        if (!await SqlitePriority.TableExistsAsync(connection, "LibraryFolders", transaction: tx))
            return map;
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT LibraryId, FolderPath FROM LibraryFolders";
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) {
            long libId = r.GetInt64(0);
            string path = r.GetString(1);
            if (!map.TryGetValue(libId, out var list)) map[libId] = list = [];
            if (!string.IsNullOrWhiteSpace(path)) list.Add(path);
        }
        return map;
    }

    private static string ResolveLibraryRootForFile(string filePath, long libraryId, Dictionary<long, List<string>> foldersByLibrary)
    {
        if (string.IsNullOrWhiteSpace(filePath) || libraryId <= 0) return string.Empty;
        if (!foldersByLibrary.TryGetValue(libraryId, out List<string>? roots) || roots.Count == 0) return string.Empty;
        string fullFile = Path.GetFullPath(filePath);
        return roots
            .Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Where(r => fullFile.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                     || fullFile.StartsWith(r + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Length)
            .FirstOrDefault() ?? string.Empty;
    }

    private static async Task<bool> ColumnExistsAsync(SqliteConnection connection, string table, string column, SqliteTransaction? tx = null)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name=$col";
        cmd.Parameters.AddWithValueSafe("$col", column);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L) > 0;
    }

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Cache = SqliteCacheMode.Private }.ToString());
        await c.OpenAsync();
        await SqlitePriority.ConfigureForegroundConnectionAsync(c, mode);
        return c;
    }

    private static string ValidateName(string? value, string label)
    {
        string result = value?.Trim() ?? string.Empty;
        if (result.Length is < 1 or > 100)
            throw new ArgumentException($"{label}名称长度必须为 1 到 100 个字符。");
        return result;
    }

    private static async Task<long> AuditAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string op, string entity, long? id, object? before, object? after) =>
        await ScalarAsync(c, tx,
            "INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt) VALUES($op,$entity,$id,$before,$after,$at);SELECT last_insert_rowid();",
            ("$op", op), ("$entity", entity), ("$id", id),
            ("$before", before is null ? null : JsonSerializer.Serialize(before)),
            ("$after", after is null ? null : JsonSerializer.Serialize(after)),
            ("$at", Now()));

    private static async Task<long> ScalarAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = (SqliteTransaction?)tx;
        cmd.CommandText = sql;
        foreach (var a in args) cmd.Parameters.AddWithValueSafe(a.Name, a.Value ?? DBNull.Value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0);
    }

    private static async Task<string> ScalarStringAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = (SqliteTransaction?)tx;
        cmd.CommandText = sql;
        foreach (var a in args) cmd.Parameters.AddWithValueSafe(a.Name, a.Value ?? DBNull.Value);
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? string.Empty;
    }

    private static async Task ExecuteAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = (SqliteTransaction?)tx;
        cmd.CommandText = sql;
        foreach (var a in args) cmd.Parameters.AddWithValueSafe(a.Name, a.Value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed record SyncActorRow(
        long Id,
        string Name,
        string Alias,
        string NameCanon,
        string BaseNameRaw,
        string BaseNameCanon,
        bool HasBrackets,
        HashSet<string> DirectAliasCanons,
        HashSet<string> ExpandedAliasCanons);
    private sealed record PreviewGrant(long ActorId, DateTimeOffset ExpiresAt);
    private sealed record EmptyCleanGrant(bool IncludeCustom, bool IncludeUserEdited, DateTimeOffset ExpiresAt, bool IncludeFavorites = false, bool IncludeMaleActors = false, bool IncludeDirtyNames = false);
    private sealed record ExistingActorEntry(
        long Id,
        string Name,
        string[] Aliases,
        bool IsUser,
        string NameCanon,
        string CoreKey,
        HashSet<string> AliasCanonSet);
    private sealed record DuplicateActorNode(
        long Id,
        string Name,
        string? Alias,
        long MovieCount,
        long CategoryId,
        string? ImageUrl,
        string NameCanon,
        string CoreKey,
        HashSet<string> AliasCanonSet);

    private sealed class RecommendationBucket(string displayName, string bestSource, long? existingActorId = null)
    {
        public string DisplayName { get; private set; } = displayName;
        public string BestSource { get; private set; } = bestSource;
        public long? ExistingActorId { get; } = existingActorId;
        public List<long> MovieIds { get; } = [];
        private readonly HashSet<long> movieSet = [];
        public List<string> SampleTitles { get; } = [];
        public List<string> Variants { get; } = [];

        public void PromoteDisplayName(string candidate)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                DisplayName = candidate;
        }

        public void Add(long movieId, string source, string sampleTitle, string? variantName = null)
        {
            if (movieSet.Add(movieId)) {
                MovieIds.Add(movieId);
                if (SampleTitles.Count < 3 && !string.IsNullOrWhiteSpace(sampleTitle) && !SampleTitles.Contains(sampleTitle))
                    SampleTitles.Add(sampleTitle);
            }
            if (!string.IsNullOrWhiteSpace(variantName) && !Variants.Contains(variantName, StringComparer.OrdinalIgnoreCase))
                Variants.Add(variantName);
            if (SourcePriority(source) < SourcePriority(BestSource))
                BestSource = source;
        }
    }
}
