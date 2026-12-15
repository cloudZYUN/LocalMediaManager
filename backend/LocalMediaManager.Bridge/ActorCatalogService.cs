using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record ActorCategoryCommand(string Name);
public sealed record ActorCategoryOrderCommand(int SortOrder);
public sealed record ActorCategoryAssignmentCommand(long CategoryId);
public sealed record ActorFolderBindingInput(long? LibraryId, string FolderPath);
public sealed record CustomActorCreateCommand(
    string Name,
    string? Alias = null,
    int? Gender = null,
    string? BirthDate = null,
    string? Description = null,
    long? CategoryId = null,
    IReadOnlyList<long>? LinkMovieIds = null,
    bool AutoLinkMatchedMovies = false,
    IReadOnlyList<string>? FolderPaths = null,
    IReadOnlyList<ActorFolderBindingInput>? Folders = null);
public sealed record LibraryFolderOptionDto(
    long LibraryId,
    string LibraryName,
    string LibraryType,
    string FolderPath,
    string DisplayPath,
    long MovieCount);
public sealed record ActorLinkFoldersCommand(
    IReadOnlyList<string>? FolderPaths = null,
    IReadOnlyList<ActorFolderBindingInput>? Folders = null);
public sealed record ActorLinkFoldersResultDto(
    long ActorId,
    int LinkedCount,
    int FolderCount,
    long? AuditId,
    string Message);
public sealed record CustomActorOptionDto(
    long Id,
    string Name,
    string? Alias,
    long MovieCount,
    long CategoryId,
    string? ImageUrl,
    bool IsFavorite = false,
    long StandardMovieCount = 0,
    long NonStandardMovieCount = 0);
public sealed record ActorUnlinkMoviesCommand(IReadOnlyList<long> MovieIds);
public sealed record ActorUnlinkMoviesResultDto(long ActorId, int UnlinkedCount, long RemainingMovies, long? AuditId, string Message);
public sealed record ActorDemoteCommand(IReadOnlyList<long> ActorIds);
public sealed record ActorDemoteResultDto(int DemotedCount, int SkippedCount, long? AuditId, string Message);
public sealed record MisclassifiedCustomActorItemDto(
    long Id,
    string Name,
    string? Alias,
    long CategoryId,
    string CategoryName,
    long StandardMovieCount,
    long NonStandardMovieCount,
    long TotalMovieCount,
    string? ImageUrl);
public sealed record MisclassifiedCustomActorPreviewDto(
    int TotalCustomActors,
    int TotalAffected,
    IReadOnlyList<MisclassifiedCustomActorItemDto> Items);
public sealed record MislinkedActorMovieItemDto(
    long ActorId,
    string ActorName,
    long MovieId,
    string MovieTitle,
    string FilePath,
    string LibraryName,
    string LibraryType,
    string Reason,
    string ReasonLabel,
    string? MatchedAlias = null);
public sealed record MislinkedActorMoviesPreviewDto(
    int TotalScannedRelations,
    int TotalAffected,
    int AffectedActorCount,
    string ConfirmationToken,
    IReadOnlyList<MislinkedActorMovieItemDto> Items,
    bool Truncated);
public sealed record MislinkedActorMoviesUnlinkItem(long ActorId, long MovieId);
public sealed record MislinkedActorMoviesUnlinkCommand(
    string ConfirmationToken,
    IReadOnlyList<MislinkedActorMoviesUnlinkItem>? Pairs = null,
    bool AllMatching = false,
    IReadOnlyList<MislinkedActorMoviesUnlinkItem>? ExcludedPairs = null);
public sealed record MislinkedActorMoviesUnlinkResultDto(
    int UnlinkedCount,
    int AffectedActorCount,
    int SkippedCount,
    long? AuditId,
    string Message);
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
    bool IncludeDirtyNames = false,
    int AmateurNameCount = 0,
    bool IncludeAmateurNames = false,
    int ShortKanaBucketCount = 0,
    bool IncludeShortKanaBuckets = false,
    int ProtectedSkippedCount = 0);
public sealed record EmptyActorCleanCommand(
    string ConfirmationToken,
    bool IncludeCustom = false,
    bool IncludeUserEdited = false,
    IReadOnlyList<long>? ActorIds = null,
    IReadOnlyList<long>? ExcludedIds = null,
    bool AllMatching = false,
    bool IncludeFavorites = false,
    bool IncludeMaleActors = false,
    bool IncludeDirtyNames = false,
    bool IncludeAmateurNames = false,
    bool IncludeShortKanaBuckets = false);
public sealed record EmptyActorCleanResultDto(
    int DeletedCount,
    int SkippedCount,
    int RetainedAvatarCount,
    long? AuditId,
    string Message);
public sealed record PollutedActorItemDto(
    long Id,
    string Name,
    int MovieCount,
    int AliasCount,
    int SafeFullAliasCount,
    string? AliasSample,
    string Reason,
    string ReasonLabel,
    string RepairAction,
    bool HasAutoAvatar,
    bool HasUserEditedProfile,
    string? InvalidBirthDate = null,
    string? InvalidDebutDate = null);
public sealed record ActorProfilePollutionPreviewDto(
    int TotalScanned,
    int TotalAffected,
    int AliasExplosionCount,
    int ShortNamePollutedCount,
    int ZeroDateOnlyCount,
    int AutoAvatarCount,
    string ConfirmationToken,
    IReadOnlyList<PollutedActorItemDto> Items,
    bool Truncated);
public sealed record ActorProfilePollutionRepairCommand(
    string ConfirmationToken,
    IReadOnlyList<long>? ActorIds = null,
    bool AllMatching = false,
    IReadOnlyList<long>? ExcludedIds = null,
    bool ClearAutoAvatars = true);
public sealed record ActorProfilePollutionRepairResultDto(
    int RepairedCount,
    int ResetProfileCount,
    int ClearedZeroDateCount,
    int ClearedAvatarCount,
    int SkippedCount,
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
    private readonly ConcurrentDictionary<string, DateTimeOffset> pollutionRepairGrants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> mislinkedUnlinkGrants = new(StringComparer.Ordinal);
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
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder");
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar");
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType");
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
        string favoriteExpr = hasFavorites
            ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='actor' AND f.EntityId=a.Id)"
            : "0";
        string prefix = string.IsNullOrWhiteSpace(bridgeUrl) ? string.Empty : bridgeUrl.TrimEnd('/');
        await using (var command = connection.CreateCommand()) {
            command.CommandText = $"""
                SELECT a.Id, a.Name, a.Alias, a.CategoryId,
                       COUNT(DISTINCT CASE WHEN {ActiveMovieExistsSql} THEN m.Id END) AS MovieCount,
                       {favoriteExpr} AS IsFavorite,
                       COUNT(DISTINCT CASE WHEN mf.Id IS NOT NULL AND {libTypeExpr}='Standard' AND COALESCE(trim(m.Code),'')<>'' THEN m.Id END) AS StandardMovieCount,
                       COUNT(DISTINCT CASE WHEN mf.Id IS NOT NULL AND {libTypeExpr} IN ('Local','Folder') THEN m.Id END) AS NonStandardMovieCount
                  FROM Actors a
                  LEFT JOIN MovieActors ma ON ma.ActorId=a.Id
                  LEFT JOIN Movies m ON m.Id=ma.MovieId
                  LEFT JOIN MediaFiles mf ON mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
                  LEFT JOIN Libraries l ON l.Id=mf.LibraryId AND COALESCE(l.IsEnabled,1)=1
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
                long standardMovieCount = reader.GetInt64(6);
                long nonStandardMovieCount = reader.GetInt64(7);
                if (!actorsByCategory.TryGetValue(categoryId, out var list))
                    list = actorsByCategory[fallbackCategoryId];
                string? imageUrl = hasImageAssets || !string.IsNullOrEmpty(prefix)
                    ? $"{prefix}/api/actors/{id}/image?variant=thumbnail"
                    : null;
                list.Add(new(id, name, alias, movieCount, categoryId, imageUrl, isFavorite, standardMovieCount, nonStandardMovieCount));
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

        long[] folderMovieIds = [];
        ActorFolderBindingInput[] folderInputs = NormalizeFolderBindingInputs(input.Folders, input.FolderPaths);
        if (folderInputs.Length > 0) {
            folderMovieIds = await ResolveMovieIdsInValidatedLibraryFoldersAsync(
                connection, (SqliteTransaction)tx, folderInputs);
        }
        long[] allExplicitMovieIds = explicitMovieIds.Concat(folderMovieIds).Distinct().ToArray();
        int linked = await LinkMoviesToActorAsync(
            connection, (SqliteTransaction)tx, actorId, allExplicitMovieIds, now,
            respectManualActorsLock: false, markManualLock: true);
        if (input.AutoLinkMatchedMovies) {
            IReadOnlyList<long> matchedMovieIds = await FindMatchedMovieIdsForActorAsync(
                connection, (SqliteTransaction)tx, finalName, SplitAliases(finalAlias));
            long[] autoOnly = matchedMovieIds.Except(allExplicitMovieIds).Distinct().ToArray();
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
        string targetCanon = CanonicalKey(name);

        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = await connection.BeginTransactionAsync();
        var sqlTx = (SqliteTransaction)tx;
        bool hasExtendedActorProfile = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "HeightCm", transaction: sqlTx);
        bool hasExtended0043 = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Measurements", transaction: sqlTx);
        bool hasSourcesJson = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", transaction: sqlTx);
        bool hasAvatarStatus = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "AvatarFetchStatus", transaction: sqlTx);
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder", sqlTx);
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", sqlTx);
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType", sqlTx);
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);

        string profileSelect = hasExtendedActorProfile
            ? (hasExtended0043
                ? "Gender, BirthDate, HeightCm, Cup, BirthPlace, ActivityPeriod, Description, ProfileFieldSourcesJson, Measurements, BloodType, DebutDate, SourceUrl"
                : "Gender, BirthDate, HeightCm, Cup, BirthPlace, ActivityPeriod, Description, ProfileFieldSourcesJson, NULL, NULL, NULL, NULL")
            : "Gender, BirthDate, NULL, NULL, NULL, NULL, Description, NULL, NULL, NULL, NULL, NULL";

        var sourceRows = new List<MergeActorSnapshot>();
        foreach (long id in sources) {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = sqlTx;
            cmd.CommandText = $"SELECT Id, Name, Alias, COALESCE(Source,''), CategoryId, {profileSelect} FROM Actors WHERE Id=$id AND Id>0";
            cmd.Parameters.AddWithValueSafe("$id", id);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync())
                throw new KeyNotFoundException($"演员 {id} 不存在。");
            sourceRows.Add(ReadMergeSnapshot(r));
        }

        // Clean aliases from all sources, stripping dirty UI / amateur tokens.
        string? mergedAliases = null;
        foreach (var row in sourceRows) {
            if (!string.Equals(CanonicalKey(row.Name), targetCanon, StringComparison.Ordinal)
                && !ActorNameSanitizer.IsDirtyUiActorName(row.Name)
                && !ActorNameSanitizer.IsAmateurPersonaName(row.Name)) {
                mergedAliases = MergeAliasStrings(mergedAliases, row.Name, name);
            }
            string[] cleanSourceAliases = SplitAliases(row.Alias)
                .Where(a => !ActorNameSanitizer.IsDirtyUiActorName(a) && !ActorNameSanitizer.IsAmateurPersonaName(a))
                .ToArray();
            if (cleanSourceAliases.Length > 0)
                mergedAliases = MergeAliasStrings(mergedAliases, string.Join(", ", cleanSourceAliases), name);
        }

        // Prevent contagious Source='User' promotion when merging scraped Standard-library actresses
        // with a historically tainted card: promote to 'User' only if CategoryId is explicitly provided,
        // OR all source cards are 'User', OR (mixed and no Standard coded movies exist on the merged set).
        bool allCustomSources = sourceRows.All(r => string.Equals(r.Source, "User", StringComparison.OrdinalIgnoreCase));
        bool anyCustomSource = sourceRows.Any(r => string.Equals(r.Source, "User", StringComparison.OrdinalIgnoreCase));
        bool hasStandardCodedMovie = false;
        bool hasNonStandardMovie = false;
        if (anyCustomSource && !allCustomSources && input.CategoryId is not > 0) {
            string srcIdsJson = JsonSerializer.Serialize(sources);
            await using var libCmd = connection.CreateCommand();
            libCmd.Transaction = sqlTx;
            libCmd.CommandText = $"""
                SELECT
                    COUNT(DISTINCT CASE WHEN {libTypeExpr}='Standard' AND COALESCE(trim(m.Code),'')<>'' THEN m.Id END),
                    COUNT(DISTINCT CASE WHEN {libTypeExpr} IN ('Local','Folder') THEN m.Id END)
                  FROM MovieActors ma
                  JOIN Movies m ON m.Id=ma.MovieId
                  JOIN MediaFiles mf ON mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
                  JOIN Libraries l ON l.Id=mf.LibraryId
                 WHERE ma.ActorId IN (SELECT value FROM json_each($ids))
                """;
            libCmd.Parameters.AddWithValueSafe("$ids", srcIdsJson);
            await using var lr = await libCmd.ExecuteReaderAsync();
            if (await lr.ReadAsync()) {
                hasStandardCodedMovie = lr.GetInt64(0) > 0;
                hasNonStandardMovie = lr.GetInt64(1) > 0;
            }
        }
        bool keepAsCustom = input.CategoryId is > 0
            || allCustomSources
            || (anyCustomSource && (!hasStandardCodedMovie || hasNonStandardMovie));
        long? resolvedUserCategoryId = keepAsCustom ? await ResolveCategoryIdAsync(connection, sqlTx, input.CategoryId) : null;
        string fallbackNonCustomSource = sourceRows
            .Select(r => r.Source)
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s) && !string.Equals(s, "User", StringComparison.OrdinalIgnoreCase)) ?? "Scraper";

        // Prefer an actor already inside SourceActorIds whose canonical name matches targetName
        // before falling back to a global NormalizedName lookup (avoids silently hijacking an unrelated 3rd row).
        string now = Now();
        long targetId = sourceRows.FirstOrDefault(r => string.Equals(CanonicalKey(r.Name), targetCanon, StringComparison.Ordinal))?.Id ?? 0;
        if (targetId == 0) {
            targetId = await ScalarAsync(connection, tx,
                "SELECT COALESCE(MAX(Id),0) FROM Actors WHERE Id>0 AND NormalizedName=$name",
                ("$name", normalized));
        }

        MergeActorSnapshot? targetSnap = null;
        string? combinedAlias;
        if (targetId == 0) {
            combinedAlias = mergedAliases;
            string insertSource = keepAsCustom ? "User" : fallbackNonCustomSource;
            string legacySource = keepAsCustom ? "User" : fallbackNonCustomSource;
            targetId = await ScalarAsync(connection, tx, """
                INSERT INTO Actors(Name,NormalizedName,SortName,Alias,ExternalId,LegacySource,LegacyId,Source,CategoryId,CreatedAt,UpdatedAt)
                VALUES($name,$normalized,$name,$alias,NULL,$legacySource,NULL,$source,$category,$at,$at);
                SELECT last_insert_rowid();
                """, ("$name", name), ("$normalized", normalized), ("$alias", combinedAlias),
                ("$legacySource", legacySource), ("$source", insertSource),
                ("$category", resolvedUserCategoryId.HasValue ? resolvedUserCategoryId.Value : DBNull.Value), ("$at", now));
            targetSnap = new MergeActorSnapshot(targetId, name, combinedAlias, insertSource, resolvedUserCategoryId,
                null, null, null, null, null, null, null, "{}", null, null, null, null);
        } else {
            await using (var tCmd = connection.CreateCommand()) {
                tCmd.Transaction = sqlTx;
                tCmd.CommandText = $"SELECT Id, Name, Alias, COALESCE(Source,''), CategoryId, {profileSelect} FROM Actors WHERE Id=$id";
                tCmd.Parameters.AddWithValueSafe("$id", targetId);
                await using var tr = await tCmd.ExecuteReaderAsync();
                if (await tr.ReadAsync())
                    targetSnap = ReadMergeSnapshot(tr);
            }
            bool targetIsCustom = keepAsCustom
                || (string.Equals(targetSnap?.Source, "User", StringComparison.OrdinalIgnoreCase) && (!hasStandardCodedMovie || hasNonStandardMovie));
            string finalSource = targetIsCustom
                ? "User"
                : (string.IsNullOrWhiteSpace(targetSnap?.Source) || string.Equals(targetSnap.Source, "User", StringComparison.OrdinalIgnoreCase)
                    ? fallbackNonCustomSource
                    : targetSnap.Source);
            long? finalCategoryId = targetIsCustom
                ? (targetSnap?.CategoryId is > 0 ? targetSnap.CategoryId : (resolvedUserCategoryId ?? await ResolveCategoryIdAsync(connection, sqlTx, input.CategoryId)))
                : null;
            combinedAlias = MergeAliasStrings(targetSnap?.Alias, mergedAliases, name);
            await ExecuteAsync(connection, tx,
                "UPDATE Actors SET Name=$name,NormalizedName=$normalized,SortName=$name,Alias=$alias,Source=$source,CategoryId=$category,UpdatedAt=$at WHERE Id=$id",
                ("$name", name), ("$normalized", normalized), ("$alias", combinedAlias), ("$source", finalSource),
                ("$category", finalCategoryId.HasValue ? finalCategoryId.Value : DBNull.Value), ("$at", now), ("$id", targetId));
        }

        // Merge profile fields & ProfileFieldSourcesJson cleanly in C# so:
        // 1) ProfileFieldSourcesJson DEFAULT '{}' never discards source UserEdited locks;
        // 2) Invalid 0001-01-01 dates, Gender=0, HeightCm<=0 never win over valid source values.
        Dictionary<string, ActorProfileFieldSource> mergedSources = ActorProfileService.ParseSources(targetSnap?.SourcesJson);
        int? finalGender = targetSnap?.Gender is >= 1 and <= 2 ? targetSnap.Gender : null;
        string? finalBirth = ActorProfileService.IsValidStoredDate(targetSnap?.BirthDate) ? targetSnap!.BirthDate!.Trim() : null;
        int? finalHeight = targetSnap?.HeightCm is >= 100 and <= 250 ? targetSnap.HeightCm : null;
        string? finalCup = CleanNonEmpty(targetSnap?.Cup);
        string? finalBirthPlace = CleanNonEmpty(targetSnap?.BirthPlace);
        string? finalActivity = CleanNonEmpty(targetSnap?.ActivityPeriod);
        string? finalDesc = CleanNonEmpty(targetSnap?.Description);
        string? finalMeas = CleanNonEmpty(targetSnap?.Measurements);
        string? finalBlood = CleanNonEmpty(targetSnap?.BloodType);
        string? finalDebut = ActorProfileService.IsValidStoredDate(targetSnap?.DebutDate) ? targetSnap!.DebutDate!.Trim() : null;
        string? finalSourceUrl = CleanNonEmpty(targetSnap?.SourceUrl);

        // Preserve Alias UserEdited lock if ANY merged actor had UserEdited Alias or if combined aliases
        // come from an explicit manual merge (preventing a clean merge from tripping auto-pollution scanner).
        bool anyAliasUserEdited = mergedSources.TryGetValue("Alias", out var tAliasSrc) && tAliasSrc.UserEdited;

        foreach (var src in sourceRows) {
            if (src.Id == targetId) continue;
            Dictionary<string, ActorProfileFieldSource> srcMap = ActorProfileService.ParseSources(src.SourcesJson);
            if (srcMap.TryGetValue("Alias", out var sAliasSrc) && sAliasSrc.UserEdited)
                anyAliasUserEdited = true;

            void CopyProvenance(string field)
            {
                if (srcMap.TryGetValue(field, out var entry))
                    mergedSources[field] = entry;
            }
            void PreserveLock(string field)
            {
                if (srcMap.TryGetValue(field, out var entry) && entry.UserEdited
                    && (!mergedSources.TryGetValue(field, out var existing) || !existing.UserEdited)) {
                    mergedSources[field] = entry;
                }
            }

            if (finalGender is null && src.Gender is >= 1 and <= 2) { finalGender = src.Gender; CopyProvenance("Gender"); } else PreserveLock("Gender");
            if (finalBirth is null && ActorProfileService.IsValidStoredDate(src.BirthDate)) { finalBirth = src.BirthDate!.Trim(); CopyProvenance("BirthDate"); } else PreserveLock("BirthDate");
            if (finalHeight is null && src.HeightCm is >= 100 and <= 250) { finalHeight = src.HeightCm; CopyProvenance("HeightCm"); } else PreserveLock("HeightCm");
            if (finalCup is null && CleanNonEmpty(src.Cup) is string sc) { finalCup = sc; CopyProvenance("Cup"); } else PreserveLock("Cup");
            if (finalBirthPlace is null && CleanNonEmpty(src.BirthPlace) is string sbp) { finalBirthPlace = sbp; CopyProvenance("BirthPlace"); } else PreserveLock("BirthPlace");
            if (finalActivity is null && CleanNonEmpty(src.ActivityPeriod) is string sa) { finalActivity = sa; CopyProvenance("ActivityPeriod"); } else PreserveLock("ActivityPeriod");
            if (finalDesc is null && CleanNonEmpty(src.Description) is string sd) { finalDesc = sd; CopyProvenance("Description"); } else PreserveLock("Description");
            if (finalMeas is null && CleanNonEmpty(src.Measurements) is string sm) { finalMeas = sm; CopyProvenance("Measurements"); } else PreserveLock("Measurements");
            if (finalBlood is null && CleanNonEmpty(src.BloodType) is string sbl) { finalBlood = sbl; CopyProvenance("BloodType"); } else PreserveLock("BloodType");
            if (finalDebut is null && ActorProfileService.IsValidStoredDate(src.DebutDate)) { finalDebut = src.DebutDate!.Trim(); CopyProvenance("DebutDate"); } else PreserveLock("DebutDate");
            if (finalSourceUrl is null && CleanNonEmpty(src.SourceUrl) is string ssu) { finalSourceUrl = ssu; CopyProvenance("SourceUrl"); } else PreserveLock("SourceUrl");
        }

        if (anyAliasUserEdited && !string.IsNullOrWhiteSpace(combinedAlias))
            mergedSources["Alias"] = new("User", now, true);

        string mergedSourcesJson = JsonSerializer.Serialize(mergedSources, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (hasExtendedActorProfile) {
            if (hasExtended0043) {
                await ExecuteAsync(connection, tx, """
                    UPDATE Actors
                       SET Gender=$gender, BirthDate=$birth, HeightCm=$height, Cup=$cup,
                           BirthPlace=$place, ActivityPeriod=$activity, Description=$desc,
                           Measurements=$meas, BloodType=$blood, DebutDate=$debut, SourceUrl=$sourceUrl,
                           ProfileFieldSourcesJson=$sources, UpdatedAt=$at
                     WHERE Id=$target
                    """,
                    ("$gender", finalGender), ("$birth", finalBirth), ("$height", finalHeight), ("$cup", finalCup),
                    ("$place", finalBirthPlace), ("$activity", finalActivity), ("$desc", finalDesc),
                    ("$meas", finalMeas), ("$blood", finalBlood), ("$debut", finalDebut), ("$sourceUrl", finalSourceUrl),
                    ("$sources", mergedSourcesJson), ("$at", now), ("$target", targetId));
            } else {
                await ExecuteAsync(connection, tx, $"""
                    UPDATE Actors
                       SET Gender=$gender, BirthDate=$birth, HeightCm=$height, Cup=$cup,
                           BirthPlace=$place, ActivityPeriod=$activity, Description=$desc
                           {(hasSourcesJson ? ", ProfileFieldSourcesJson=$sources" : "")}, UpdatedAt=$at
                     WHERE Id=$target
                    """,
                    ("$gender", finalGender), ("$birth", finalBirth), ("$height", finalHeight), ("$cup", finalCup),
                    ("$place", finalBirthPlace), ("$activity", finalActivity), ("$desc", finalDesc),
                    ("$sources", mergedSourcesJson), ("$at", now), ("$target", targetId));
            }
        } else {
            await ExecuteAsync(connection, tx, """
                UPDATE Actors
                   SET Gender=$gender, BirthDate=$birth, Description=$desc, UpdatedAt=$at
                 WHERE Id=$target
                """, ("$gender", finalGender), ("$birth", finalBirth), ("$desc", finalDesc), ("$at", now), ("$target", targetId));
        }

        bool targetHasPrimaryAvatar = await ScalarAsync(connection, tx,
            "SELECT COUNT(*) FROM Images WHERE MovieId IS NULL AND ActorId=$target AND ImageType='ActorAvatar' AND IsPrimary=1",
            ("$target", targetId)) > 0;
        bool hasImageCacheEntries = await SqlitePriority.TableExistsAsync(connection, "ImageCacheEntries", transaction: sqlTx);
        foreach (long sourceId in sources) {
            if (sourceId == targetId) continue;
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
            if (hasImageCacheEntries) {
                await ExecuteAsync(connection, tx,
                    "UPDATE ImageCacheEntries SET ActorId=$target WHERE MovieId IS NULL AND ActorId=$source",
                    ("$target", targetId), ("$source", sourceId));
            }
            if (await SqlitePriority.TableExistsAsync(connection, "ExternalIds", transaction: sqlTx)) {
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
            if (await SqlitePriority.TableExistsAsync(connection, "UserEntityFavorites", transaction: sqlTx)) {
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

        if (hasAvatarStatus && targetHasPrimaryAvatar) {
            await ExecuteAsync(connection, tx,
                "UPDATE Actors SET AvatarFetchStatus='Ready', AvatarFetchReason=NULL, UpdatedAt=$at WHERE Id=$target",
                ("$at", now), ("$target", targetId));
        }

        long? auditCategoryId = keepAsCustom ? resolvedUserCategoryId : null;
        long movieCount = await ScalarAsync(connection, tx, "SELECT COUNT(DISTINCT MovieId) FROM MovieActors WHERE ActorId=$id", ("$id", targetId));
        long audit = await AuditAsync(connection, tx, "ActorMerge", "Actor", targetId,
            new { SourceActorIds = sources, Names = sourceRows.Select(s => s.Name).ToArray() },
            new { TargetId = targetId, Name = name, Alias = combinedAlias, CategoryId = auditCategoryId });
        await tx.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        return new(true, audit, $"已合并为「{name}」，保留 {movieCount} 部关联影片并汇总别名。", targetId, movieCount);
    }

    private sealed record MergeActorSnapshot(
        long Id,
        string Name,
        string? Alias,
        string Source,
        long? CategoryId,
        int? Gender,
        string? BirthDate,
        int? HeightCm,
        string? Cup,
        string? BirthPlace,
        string? ActivityPeriod,
        string? Description,
        string? SourcesJson,
        string? Measurements,
        string? BloodType,
        string? DebutDate,
        string? SourceUrl);

    private static MergeActorSnapshot ReadMergeSnapshot(SqliteDataReader r) => new(
        Id: r.GetInt64(0),
        Name: r.GetString(1),
        Alias: r.IsDBNull(2) ? null : r.GetString(2),
        Source: r.IsDBNull(3) ? string.Empty : r.GetString(3),
        CategoryId: r.IsDBNull(4) ? null : r.GetInt64(4),
        Gender: r.IsDBNull(5) ? null : r.GetInt32(5),
        BirthDate: r.IsDBNull(6) ? null : r.GetString(6),
        HeightCm: r.IsDBNull(7) ? null : r.GetInt32(7),
        Cup: r.IsDBNull(8) ? null : r.GetString(8),
        BirthPlace: r.IsDBNull(9) ? null : r.GetString(9),
        ActivityPeriod: r.IsDBNull(10) ? null : r.GetString(10),
        Description: r.IsDBNull(11) ? null : r.GetString(11),
        SourcesJson: r.IsDBNull(12) ? null : r.GetString(12),
        Measurements: r.IsDBNull(13) ? null : r.GetString(13),
        BloodType: r.IsDBNull(14) ? null : r.GetString(14),
        DebutDate: r.IsDBNull(15) ? null : r.GetString(15),
        SourceUrl: r.IsDBNull(16) ? null : r.GetString(16));

    private static string? CleanNonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<ImpactPreview> PreviewDeleteAsync(long actorId)
    {
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        await EnsureSchemaReadyAsync(connection);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Name, COALESCE(Source,'Scraper') FROM Actors WHERE Id=$id AND Id>0";
        cmd.Parameters.AddWithValueSafe("$id", actorId);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) throw new KeyNotFoundException("演员不存在。");
        string name = r.GetString(0);
        string source = r.IsDBNull(1) ? "Scraper" : r.GetString(1);
        await r.DisposeAsync();
        bool isCustom = string.Equals(source, "User", StringComparison.OrdinalIgnoreCase);
        long count = await ScalarAsync(connection, null, "SELECT COUNT(DISTINCT MovieId) FROM MovieActors WHERE ActorId=$id", ("$id", actorId));
        string token = GrantDelete(actorId);
        string kindLabel = isCustom ? "自定义演员" : "演员";
        string[] warnings = count > 0
            ? [$"该{kindLabel}当前关联 {count} 部影片；若要删除，请勾选「解除全部影片关联并删除」（仅移除演员卡片与影片关联，绝不会删除影片与磁盘文件）。"]
            : [];
        return new(isCustom ? "DeleteCustomActor" : "DeleteActor", actorId, name, count, token, warnings);
    }

    public async Task<MutationResult> DeleteAsync(long actorId, ActorDeleteCommand input)
    {
        ConsumeDelete(input.ConfirmationToken, actorId);
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Name, COALESCE(Source,'Scraper') FROM Actors WHERE Id=$id AND Id>0";
        cmd.Parameters.AddWithValueSafe("$id", actorId);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) throw new KeyNotFoundException("演员不存在。");
        string name = r.GetString(0);
        string source = r.IsDBNull(1) ? "Scraper" : r.GetString(1);
        await r.DisposeAsync();
        bool isCustom = string.Equals(source, "User", StringComparison.OrdinalIgnoreCase);
        long relationCount = await ScalarAsync(connection, null, "SELECT COUNT(DISTINCT MovieId) FROM MovieActors WHERE ActorId=$id", ("$id", actorId));
        if (relationCount > 0 && !input.UnlinkMovies)
            throw new InvalidOperationException($"演员“{name}”仍关联 {relationCount} 部影片，请先移除关联、合并或勾选解除关联后删除。");

        await using var tx = await connection.BeginTransactionAsync();
        var sqlTx = (SqliteTransaction)tx;
        List<string> actorAssetPaths = await ReadActorManagedCandidatePathsAsync(connection, tx, [actorId]);
        var unlinkedMovieIds = new List<long>();
        if (relationCount > 0) {
            await using (var q = connection.CreateCommand()) {
                q.Transaction = sqlTx;
                q.CommandText = "SELECT DISTINCT MovieId FROM MovieActors WHERE ActorId=$id ORDER BY MovieId";
                q.Parameters.AddWithValueSafe("$id", actorId);
                await using var mr = await q.ExecuteReaderAsync();
                while (await mr.ReadAsync()) unlinkedMovieIds.Add(mr.GetInt64(0));
            }
            await ExecuteAsync(connection, tx, "DELETE FROM MovieActors WHERE ActorId=$id", ("$id", actorId));
            if (unlinkedMovieIds.Count > 0
                && await SqlitePriority.TableExistsAsync(connection, "MovieManualEdits", transaction: sqlTx)) {
                await ExecuteAsync(connection, tx, """
                    DELETE FROM MovieManualEdits
                     WHERE FieldName='Actors'
                       AND MovieId IN (SELECT value FROM json_each($movieIds))
                       AND NOT EXISTS (SELECT 1 FROM MovieActors ma WHERE ma.MovieId = MovieManualEdits.MovieId)
                    """, ("$movieIds", JsonSerializer.Serialize(unlinkedMovieIds)));
            }
        }
        await ExecuteAsync(connection, tx, "DELETE FROM Actors WHERE Id=$id", ("$id", actorId));
        if (await SqlitePriority.TableExistsAsync(connection, "ExternalIds", transaction: sqlTx))
            await ExecuteAsync(connection, tx, "DELETE FROM ExternalIds WHERE EntityType='Actor' AND EntityId=$id", ("$id", actorId));
        if (await SqlitePriority.TableExistsAsync(connection, "UserEntityFavorites", transaction: sqlTx))
            await ExecuteAsync(connection, tx, "DELETE FROM UserEntityFavorites WHERE EntityType='actor' AND EntityId=$id", ("$id", actorId));
        if (await SqlitePriority.TableExistsAsync(connection, "Images", transaction: sqlTx))
            await ExecuteAsync(connection, tx, "DELETE FROM Images WHERE MovieId IS NULL AND ActorId=$id", ("$id", actorId));
        if (await SqlitePriority.TableExistsAsync(connection, "ImageCacheEntries", transaction: sqlTx))
            await ExecuteAsync(connection, tx, "DELETE FROM ImageCacheEntries WHERE MovieId IS NULL AND ActorId=$id", ("$id", actorId));
        long audit = await AuditAsync(connection, tx, isCustom ? "CustomActorDelete" : "ActorDelete", "Actor", actorId,
            new { Id = actorId, Name = name, Source = source, UnlinkedMovieIds = unlinkedMovieIds },
            new { UnlinkedMovieCount = unlinkedMovieIds.Count });
        await tx.CommitAsync();
        if (actorAssetPaths.Count > 0) {
            (_, int fallbackRetained) = await SafeDeleteWorkflowService.CleanupManagedPathsImmediateAsync(
                databasePath, orphanImageRoot, mediaStorageResolver, actorAssetPaths);
            if (fallbackRetained > 0) {
                await using var staleConn = await OpenAsync();
                await SafeDeleteWorkflowService.MarkOrphanScanStaleAsync(staleConn, null, CancellationToken.None);
            }
        }
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        string kindLabel = isCustom ? "自定义演员" : "演员";
        string message = unlinkedMovieIds.Count > 0
            ? $"已解除 {unlinkedMovieIds.Count} 部影片关联并删除{kindLabel}「{name}」（未改动任何影片文件）。"
            : $"已删除{kindLabel}「{name}」。";
        return new(true, audit, message);
    }

    public async Task<ActorUnlinkMoviesResultDto> UnlinkMoviesAsync(long actorId, ActorUnlinkMoviesCommand input, CancellationToken token = default)
    {
        if (actorId <= 0) throw new ArgumentOutOfRangeException(nameof(actorId), "演员 ID 无效。");
        long[] movieIds = (input.MovieIds ?? []).Distinct().Where(id => id > 0).ToArray();
        if (movieIds.Length == 0)
            throw new ArgumentException("请至少选择 1 部需要解除关联的影片。");

        await using var connection = await OpenAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        string? actorName = null;
        await using (var q = connection.CreateCommand()) {
            q.Transaction = tx;
            q.CommandText = "SELECT Name FROM Actors WHERE Id=$id AND Id>0";
            q.Parameters.AddWithValueSafe("$id", actorId);
            actorName = Convert.ToString(await q.ExecuteScalarAsync(token));
        }
        if (string.IsNullOrWhiteSpace(actorName))
            throw new KeyNotFoundException("演员不存在。");

        int unlinked = 0;
        bool hasManualEdits = await SqlitePriority.TableExistsAsync(connection, "MovieManualEdits", token, tx);
        foreach (long[] chunk in movieIds.Chunk(400)) {
            string chunkJson = JsonSerializer.Serialize(chunk);
            await using var del = connection.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM MovieActors WHERE ActorId=$actor AND MovieId IN (SELECT value FROM json_each($ids))";
            del.Parameters.AddWithValueSafe("$actor", actorId);
            del.Parameters.AddWithValueSafe("$ids", chunkJson);
            unlinked += await del.ExecuteNonQueryAsync(token);
            if (hasManualEdits) {
                await ExecuteAsync(connection, tx, """
                    DELETE FROM MovieManualEdits
                     WHERE FieldName='Actors'
                       AND MovieId IN (SELECT value FROM json_each($ids))
                       AND NOT EXISTS (SELECT 1 FROM MovieActors ma WHERE ma.MovieId = MovieManualEdits.MovieId)
                    """, ("$ids", chunkJson));
            }
        }

        long remaining = await ScalarAsync(connection, tx,
            $"SELECT COUNT(DISTINCT m.Id) FROM MovieActors ma JOIN Movies m ON m.Id=ma.MovieId WHERE ma.ActorId=$id AND {ActiveMovieExistsSql}",
            ("$id", actorId));
        long? audit = unlinked > 0
            ? await AuditAsync(connection, tx, "ActorUnlinkMovies", "Actor", actorId,
                new { ActorName = actorName, MovieIds = movieIds.Take(100).ToArray() },
                new { UnlinkedCount = unlinked, RemainingMovies = remaining })
            : null;
        await tx.CommitAsync(token);
        if (unlinked > 0) {
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
        }
        string msg = unlinked > 0
            ? $"已从「{actorName}」移出 {unlinked} 部关联影片（剩余 {remaining} 部，未改动任何磁盘文件）。"
            : $"选中的影片未关联到「{actorName}」。";
        return new(actorId, unlinked, remaining, audit, msg);
    }

    public async Task<MisclassifiedCustomActorPreviewDto> PreviewMisclassifiedCustomActorsAsync(string bridgeUrl = "", CancellationToken token = default)
    {
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        if (!await ColumnExistsAsync(connection, "Actors", "Source"))
            return new(0, 0, []);

        bool hasCategories = await SqlitePriority.TableExistsAsync(connection, "ActorCategories");
        bool hasImageAssets = await SqlitePriority.TableExistsAsync(connection, "ImageAssets");
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder");
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar");
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType");
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
        string catJoin = hasCategories ? "LEFT JOIN ActorCategories c ON c.Id = a.CategoryId" : "";
        string catNameExpr = hasCategories ? "COALESCE(c.Name, '其他')" : "'其他'";
        string prefix = string.IsNullOrWhiteSpace(bridgeUrl) ? string.Empty : bridgeUrl.TrimEnd('/');

        int totalCustom = 0;
        var items = new List<MisclassifiedCustomActorItemDto>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT a.Id, a.Name, a.Alias, COALESCE(a.CategoryId, 0), {catNameExpr},
                   COUNT(DISTINCT CASE WHEN mf.Id IS NOT NULL AND {libTypeExpr}='Standard' AND COALESCE(trim(m.Code),'')<>'' THEN m.Id END) AS StandardMovieCount,
                   COUNT(DISTINCT CASE WHEN mf.Id IS NOT NULL AND {libTypeExpr} IN ('Local','Folder') THEN m.Id END) AS NonStandardMovieCount,
                   COUNT(DISTINCT CASE WHEN mf.Id IS NOT NULL THEN m.Id END) AS TotalMovieCount
              FROM Actors a
              {catJoin}
              LEFT JOIN MovieActors ma ON ma.ActorId=a.Id
              LEFT JOIN Movies m ON m.Id=ma.MovieId
              LEFT JOIN MediaFiles mf ON mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
              LEFT JOIN Libraries l ON l.Id=mf.LibraryId AND COALESCE(l.IsEnabled,1)=1
             WHERE a.Id>0 AND a.Source='User'
             GROUP BY a.Id, a.Name, a.Alias, a.CategoryId
             ORDER BY StandardMovieCount DESC, TotalMovieCount DESC, a.Id ASC
            """;
        await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) {
            totalCustom++;
            long stdCount = r.GetInt64(5);
            if (stdCount <= 0) continue;
            long id = r.GetInt64(0);
            string name = r.GetString(1);
            string? alias = MergeAliasStrings(r.IsDBNull(2) ? null : r.GetString(2), null, name);
            long catId = r.GetInt64(3);
            string catName = r.GetString(4);
            long nonStdCount = r.GetInt64(6);
            long totalCount = r.GetInt64(7);
            string? imageUrl = hasImageAssets || !string.IsNullOrEmpty(prefix)
                ? $"{prefix}/api/actors/{id}/image?variant=thumbnail"
                : null;
            items.Add(new(id, name, alias, catId, catName, stdCount, nonStdCount, totalCount, imageUrl));
        }

        return new(totalCustom, items.Count, items);
    }

    public async Task<ActorDemoteResultDto> DemoteToStandardAsync(ActorDemoteCommand input, CancellationToken token = default)
    {
        long[] ids = (input.ActorIds ?? []).Distinct().Where(id => id > 0).ToArray();
        if (ids.Length == 0)
            throw new ArgumentException("请至少选择 1 位需要转回普通演员的记录。");

        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        string now = Now();
        int demoted = 0;
        int skipped = 0;
        var demotedNames = new List<string>();

        foreach (long[] chunk in ids.Chunk(400)) {
            string chunkJson = JsonSerializer.Serialize(chunk);
            var chunkIds = new List<long>();
            await using (var q = connection.CreateCommand()) {
                q.Transaction = tx;
                q.CommandText = "SELECT Id, Name, COALESCE(Source,'Scraper') FROM Actors WHERE Id IN (SELECT value FROM json_each($ids)) AND Id>0";
                q.Parameters.AddWithValueSafe("$ids", chunkJson);
                await using var r = await q.ExecuteReaderAsync(token);
                while (await r.ReadAsync(token)) {
                    long id = r.GetInt64(0);
                    string name = r.GetString(1);
                    string source = r.GetString(2);
                    if (string.Equals(source, "User", StringComparison.OrdinalIgnoreCase)) {
                        chunkIds.Add(id);
                        if (demotedNames.Count < 30) demotedNames.Add(name);
                    } else {
                        skipped++;
                    }
                }
            }
            if (chunkIds.Count > 0) {
                await ExecuteAsync(connection, tx,
                    "UPDATE Actors SET Source='Scraper', CategoryId=NULL, UpdatedAt=$at WHERE Id IN (SELECT value FROM json_each($ids))",
                    ("$at", now), ("$ids", JsonSerializer.Serialize(chunkIds)));
                demoted += chunkIds.Count;
            }
        }

        long? audit = demoted > 0
            ? await AuditAsync(connection, tx, "ActorDemoteToStandard", "Actor", null,
                new { RequestedIds = ids.Take(100).ToArray() },
                new { DemotedCount = demoted, SkippedCount = skipped, SampleNames = demotedNames.ToArray() })
            : null;
        await tx.CommitAsync(token);
        if (demoted > 0) {
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
        }
        string msg = demoted > 0
            ? $"已将 {demoted} 位演员转回普通同步演员（完整保留资料、头像与全部关联影片）。"
            : "所选演员已经是普通演员，无需转换。";
        return new(demoted, skipped, audit, msg);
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

    private static bool IsShortKanaNoProfileBucket(
        string name,
        bool hasAvatar,
        string? birthDate,
        string? description,
        int? heightCm,
        string? cup)
    {
        if (hasAvatar) return false;
        if (ActorProfileService.IsValidStoredDate(birthDate)) return false;
        if (!string.IsNullOrWhiteSpace(description)) return false;
        if (heightCm is >= 100 and <= 250) return false;
        if (!string.IsNullOrWhiteSpace(cup)) return false;
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) return false;
        // Never include pure ASCII names (protects miru / Nia / RUU / JULIA) or >=2-Han full names (似鳥 / 小桃).
        if (trimmed.All(ch => ch < 128)) return false;
        string canon = CanonicalKey(trimmed);
        return ActorNameSanitizer.IsShortPureKanaName(trimmed, canon)
            || ActorNameSanitizer.IsUltraShortGenericName(trimmed, canon);
    }

    public async Task<EmptyActorCleanPreviewDto> PreviewEmptyActorsCleanAsync(
        bool includeCustom = false,
        bool includeUserEdited = false,
        CancellationToken token = default,
        bool includeFavorites = false,
        bool includeMaleActors = false,
        bool includeDirtyNames = false,
        bool includeAmateurNames = false,
        bool includeShortKanaBuckets = false)
    {
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        bool hasSource = await ColumnExistsAsync(connection, "Actors", "Source");
        bool hasGender = await ColumnExistsAsync(connection, "Actors", "Gender");
        bool hasSourcesJson = await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson");
        bool hasImages = await SqlitePriority.TableExistsAsync(connection, "Images");
        bool hasValidationCol = hasImages && await ColumnExistsAsync(connection, "Images", "ValidationStatus");
        bool hasFavorites = await SqlitePriority.TableExistsAsync(connection, "UserEntityFavorites");
        string sourceExpr = hasSource ? "COALESCE(a.Source,'Scraper')" : "'Scraper'";
        string genderExpr = hasGender ? "a.Gender" : "NULL";
        string jsonExpr = hasSourcesJson ? "COALESCE(a.ProfileFieldSourcesJson,'')" : "''";
        string validImgClause = hasValidationCol ? " AND COALESCE(i.ValidationStatus,'Valid') NOT IN ('Invalid','Missing','Corrupt','Unsupported')" : "";
        string avatarExpr = hasImages
            ? $"EXISTS(SELECT 1 FROM Images i WHERE i.MovieId IS NULL AND i.ActorId=a.Id AND i.ImageType='ActorAvatar' AND COALESCE(trim(i.FilePath),'')<>''{validImgClause})"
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
        int amateurNameCount = 0;
        int shortKanaBucketCount = 0;
        int protectedSkippedCount = 0;
        var eligibleIds = new List<long>();

        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = $"""
                SELECT a.Id, a.Name, {sourceExpr}, a.Alias, {jsonExpr}, {avatarExpr}, COALESCE(a.CreatedAt,''), {favExpr},
                       {genderExpr},
                       (SELECT COUNT(*) FROM MovieActors ma JOIN Movies m ON m.Id = ma.MovieId WHERE ma.ActorId = a.Id) AS MovieCnt,
                       a.BirthDate, a.Description, a.HeightCm, a.Cup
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
                string? birthDate = r.IsDBNull(10) ? null : r.GetString(10);
                string? description = r.IsDBNull(11) ? null : r.GetString(11);
                int? heightCm = r.IsDBNull(12) ? null : r.GetInt32(12);
                string? cup = r.IsDBNull(13) ? null : r.GetString(13);

                bool isMale = ActorNameSanitizer.IsMaleActor(genderVal, alias);
                bool isDirty = ActorNameSanitizer.IsDirtyUiActorName(name);
                bool isAmateur = !isDirty && !isMale && ActorNameSanitizer.IsAmateurPersonaName(name);
                bool isCustom = string.Equals(source, "User", StringComparison.OrdinalIgnoreCase);
                bool isShortKanaBucket = !isDirty && !isMale && !isAmateur && !isCustom
                    && IsShortKanaNoProfileBucket(name, hasAvatar, birthDate, description, heightCm, cup);
                bool hasUserEdited = !isCustom && HasUserEditedProfileFields(sourcesJson);
                bool passesProtection = (!isCustom || includeCustom) && (!hasUserEdited || includeUserEdited) && (!isFavorite || includeFavorites);

                if (movieCount == 0) {
                    if (isFavorite) favoriteCount++;
                    if (isCustom) customCount++;
                    else if (hasUserEdited) userEditedCount++;
                    else if (!isFavorite) systemCount++;
                    if (isMale) maleActorCount++;
                    if (isDirty) dirtyNameCount++;
                    if (isAmateur && !hasAvatar) amateurNameCount++;
                    if (isShortKanaBucket) shortKanaBucketCount++;

                    string reason = isDirty ? "DirtyName" : isMale ? "Male" : isAmateur ? "AmateurName" : isShortKanaBucket ? "ShortKanaBucket" : "Empty";
                    if (passesProtection) eligibleIds.Add(id);
                    else protectedSkippedCount++;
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
                } else if (isDirty || isMale || (isAmateur && !hasAvatar) || isShortKanaBucket) {
                    if (isDirty) dirtyNameCount++;
                    else if (isMale) maleActorCount++;
                    else if (isAmateur && !hasAvatar) amateurNameCount++;
                    else if (isShortKanaBucket) shortKanaBucketCount++;

                    bool optedIn = (isDirty && includeDirtyNames)
                        || (isMale && includeMaleActors)
                        || (isAmateur && !hasAvatar && includeAmateurNames)
                        || (isShortKanaBucket && includeShortKanaBuckets);
                    bool eligible = optedIn && passesProtection;
                    if (optedIn && !passesProtection) {
                        protectedSkippedCount++;
                        if (isFavorite) favoriteCount++;
                        if (isCustom) customCount++;
                        else if (hasUserEdited) userEditedCount++;
                    }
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
                            isDirty ? "DirtyName" : isMale ? "Male" : isAmateur ? "AmateurName" : "ShortKanaBucket",
                            movieCount), eligible));
                    }
                }
            }
        }

        int avatarFileCount = 0;
        if (hasImages && eligibleIds.Count > 0) {
            string validImgNoAlias = hasValidationCol ? " AND COALESCE(ValidationStatus,'Valid') NOT IN ('Invalid','Missing','Corrupt','Unsupported')" : "";
            foreach (long[] idChunk in eligibleIds.Chunk(400)) {
                await using var imgCmd = connection.CreateCommand();
                imgCmd.CommandText = $"SELECT COUNT(DISTINCT FilePath) FROM Images WHERE MovieId IS NULL AND ActorId IN (SELECT value FROM json_each($ids)) AND ImageType='ActorAvatar' AND COALESCE(trim(FilePath),'')<>''{validImgNoAlias}";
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

        string confirmToken = GrantEmptyClean(includeCustom, includeUserEdited, includeFavorites, includeMaleActors, includeDirtyNames, includeAmateurNames, includeShortKanaBuckets);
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
            IncludeDirtyNames: includeDirtyNames,
            AmateurNameCount: amateurNameCount,
            IncludeAmateurNames: includeAmateurNames,
            ShortKanaBucketCount: shortKanaBucketCount,
            IncludeShortKanaBuckets: includeShortKanaBuckets,
            ProtectedSkippedCount: protectedSkippedCount);
    }

    public async Task<EmptyActorCleanResultDto> CleanEmptyActorsAsync(EmptyActorCleanCommand command, CancellationToken token = default)
    {
        ConsumeEmptyClean(command.ConfirmationToken, command.IncludeCustom, command.IncludeUserEdited, command.IncludeFavorites, command.IncludeMaleActors, command.IncludeDirtyNames, command.IncludeAmateurNames, command.IncludeShortKanaBuckets);

        await using var connection = await OpenAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(token);

        bool hasSource = await ColumnExistsAsync(connection, "Actors", "Source", tx);
        bool hasGender = await ColumnExistsAsync(connection, "Actors", "Gender", tx);
        bool hasSourcesJson = await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", tx);
        bool hasImages = await SqlitePriority.TableExistsAsync(connection, "Images", transaction: tx);
        bool hasValidationCol = hasImages && await ColumnExistsAsync(connection, "Images", "ValidationStatus", tx);
        bool hasFavorites = await SqlitePriority.TableExistsAsync(connection, "UserEntityFavorites", transaction: tx);
        string sourceExpr = hasSource ? "COALESCE(a.Source,'Scraper')" : "'Scraper'";
        string genderExpr = hasGender ? "a.Gender" : "NULL";
        string jsonExpr = hasSourcesJson ? "COALESCE(a.ProfileFieldSourcesJson,'')" : "''";
        string validImgClause = hasValidationCol ? " AND COALESCE(i.ValidationStatus,'Valid') NOT IN ('Invalid','Missing','Corrupt','Unsupported')" : "";
        string avatarExpr = hasImages
            ? $"EXISTS(SELECT 1 FROM Images i WHERE i.MovieId IS NULL AND i.ActorId=a.Id AND i.ImageType='ActorAvatar' AND COALESCE(trim(i.FilePath),'')<>''{validImgClause})"
            : "0";
        string favExpr = hasFavorites
            ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='actor' AND f.EntityId=a.Id)"
            : "0";

        var candidateRows = new List<(long Id, string Name, string Source, string SourcesJson, bool HasMovies, bool IsFavorite, object? Gender, bool HasAvatar, string? BirthDate, string? Description, int? HeightCm, string? Cup, string? Alias)>();
        if (command.AllMatching) {
            long[] excluded = (command.ExcludedIds ?? []).Distinct().Where(id => id > 0).ToArray();
            await using var q = connection.CreateCommand();
            q.Transaction = tx;
            string whereExtra = command.IncludeMaleActors || command.IncludeDirtyNames || command.IncludeAmateurNames || command.IncludeShortKanaBuckets
                ? ""
                : " AND NOT EXISTS (SELECT 1 FROM MovieActors ma JOIN Movies m ON m.Id = ma.MovieId WHERE ma.ActorId = a.Id)";
            q.CommandText = $"""
                SELECT a.Id, a.Name, {sourceExpr}, {jsonExpr},
                       EXISTS (SELECT 1 FROM MovieActors ma JOIN Movies m ON m.Id = ma.MovieId WHERE ma.ActorId = a.Id),
                       {favExpr}, {genderExpr}, {avatarExpr},
                       a.BirthDate, a.Description, a.HeightCm, a.Cup, a.Alias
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
                    r.IsDBNull(6) ? null : r.GetValue(6),
                    !r.IsDBNull(7) && r.GetInt64(7) == 1,
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetString(9),
                    r.IsDBNull(10) ? null : r.GetInt32(10),
                    r.IsDBNull(11) ? null : r.GetString(11),
                    r.IsDBNull(12) ? null : r.GetString(12)));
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
                           {favExpr}, {genderExpr}, {avatarExpr},
                           a.BirthDate, a.Description, a.HeightCm, a.Cup, a.Alias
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
                        r.IsDBNull(6) ? null : r.GetValue(6),
                        !r.IsDBNull(7) && r.GetInt64(7) == 1,
                        r.IsDBNull(8) ? null : r.GetString(8),
                        r.IsDBNull(9) ? null : r.GetString(9),
                        r.IsDBNull(10) ? null : r.GetInt32(10),
                        r.IsDBNull(11) ? null : r.GetString(11),
                        r.IsDBNull(12) ? null : r.GetString(12)));
                }
            }
        }

        var eligible = new List<(long Id, string Name)>();
        int skipped = 0;
        foreach (var row in candidateRows) {
            bool isMale = ActorNameSanitizer.IsMaleActor(row.Gender, row.Alias);
            bool isDirty = ActorNameSanitizer.IsDirtyUiActorName(row.Name);
            bool isAmateur = !isDirty && !isMale && ActorNameSanitizer.IsAmateurPersonaName(row.Name);
            bool isCustom = string.Equals(row.Source, "User", StringComparison.OrdinalIgnoreCase);
            bool isShortKanaBucket = !isDirty && !isMale && !isAmateur && !isCustom
                && IsShortKanaNoProfileBucket(row.Name, row.HasAvatar, row.BirthDate, row.Description, row.HeightCm, row.Cup);
            bool allowWithMovies = (command.IncludeMaleActors && isMale)
                || (command.IncludeDirtyNames && isDirty)
                || (command.IncludeAmateurNames && isAmateur && !row.HasAvatar)
                || (command.IncludeShortKanaBuckets && isShortKanaBucket);
            if (row.HasMovies && !allowWithMovies) {
                if (!command.AllMatching) skipped++;
                continue;
            }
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
            if (await SqlitePriority.TableExistsAsync(connection, "ExternalIds", token, tx as SqliteTransaction)) {
                await ExecuteAsync(connection, tx,
                    "DELETE FROM ExternalIds WHERE EntityType='Actor' AND EntityId IN (SELECT value FROM json_each($ids));",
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
        string scopeLabel = command.IncludeMaleActors || command.IncludeDirtyNames || command.IncludeAmateurNames || command.IncludeShortKanaBuckets ? "演员" : "0 影片演员";
        string msg = skipped > 0
            ? $"已清理 {eligible.Count} 位{scopeLabel}（跳过 {skipped} 位{avatarNote}）。"
            : $"已清理 {eligible.Count} 位{scopeLabel}{avatarNote}。";
        return new(eligible.Count, skipped, fallbackRetained, audit, msg);
    }

    internal const int PollutionAliasExplosionTotalThreshold = 60;
    internal const int PollutionAliasExplosionKanjiThreshold = 22;
    internal const int PollutionShortBucketAliasExplosionTotalThreshold = 30;
    internal const int PollutionShortBucketAliasExplosionKanjiThreshold = 10;
    internal const int PollutionShortNameTotalThreshold = 10;
    internal const int PollutionShortNameKanjiThreshold = 2;

    internal static bool IsBlockedFromAliasHijack(string? name, string? precomputedCanon = null)
    {
        string canon = precomputedCanon ?? CanonicalKey(name);
        return ActorNameSanitizer.IsUltraShortGenericName(name, canon)
            || ActorNameSanitizer.IsShortPureKanaName(name, canon);
    }

    internal static bool IsLikelyPollutedAliasSet(string name, string nameCanon, IReadOnlyCollection<string> aliases)
    {
        if (aliases.Count == 0) return false;
        int distinctCount = aliases.Count;
        int kanjiFullCount = aliases.Count(a => ActorNameSanitizer.IsKanjiFullActorName(a));
        bool isFullName = IsSafeFullActorNameForGlobalAlias(name, nameCanon);
        int totalThreshold = isFullName ? PollutionAliasExplosionTotalThreshold : PollutionShortBucketAliasExplosionTotalThreshold;
        int kanjiThreshold = isFullName ? PollutionAliasExplosionKanjiThreshold : PollutionShortBucketAliasExplosionKanjiThreshold;
        if (distinctCount >= totalThreshold || kanjiFullCount >= kanjiThreshold)
            return true;
        if (ActorNameSanitizer.IsUltraShortGenericName(name, nameCanon)
            && (kanjiFullCount >= PollutionShortNameKanjiThreshold || distinctCount >= PollutionShortNameTotalThreshold))
            return true;
        return false;
    }

    internal static bool IsLikelyPollutedAliasSet(string name, string nameCanon, int distinctAliasCount)
    {
        bool isFullName = IsSafeFullActorNameForGlobalAlias(name, nameCanon);
        int totalThreshold = isFullName ? PollutionAliasExplosionTotalThreshold : PollutionShortBucketAliasExplosionTotalThreshold;
        if (distinctAliasCount >= totalThreshold)
            return true;
        if (ActorNameSanitizer.IsUltraShortGenericName(name, nameCanon) && distinctAliasCount >= PollutionShortNameTotalThreshold)
            return true;
        return false;
    }

    internal static bool IsForeignPersonDescriptionForUltraShortActor(string name, string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return false;
        string trimmed = description.Trim();
        if (trimmed.Length < 25) return false;
        string nameClean = (name ?? string.Empty).Trim();
        if (nameClean.Length == 0) return false;
        string nameCanon = CanonicalKey(nameClean);
        string lead = trimmed.Length <= 100 ? trimmed : trimmed[..100];

        // First check explicit biographical subject at the start of lead (e.g. "七濑爱丽丝（日语：七瀬 アリス…）是日本AV女优"
        // or "七瀬アリス（ななせ アリス）は、日本のAV女優"). Compare the full subject canon rather than a naive substring
        // so single-character cards like "爱" are NOT fooled by appearing inside "七濑【爱】丽丝".
        var subjectMatch = System.Text.RegularExpressions.Regex.Match(lead,
            @"^([\u4E00-\u9FFF\u3040-\u30FF\u3400-\u4DBF]{2,12})\s*(?:[（(][^）)]{2,80}[）)]|は[、,\s])");
        if (subjectMatch.Success) {
            string subjectCanon = CanonicalKey(subjectMatch.Groups[1].Value);
            if (subjectCanon.Length >= 2 && !string.Equals(subjectCanon, nameCanon, StringComparison.Ordinal))
                return true;
        }

        // Only allow own-name mention short-circuit when the primary name is >= 2 chars (never 1-char "爱").
        if (nameClean.Length >= 2 && lead.Contains(nameClean, StringComparison.OrdinalIgnoreCase))
            return false;

        return System.Text.RegularExpressions.Regex.IsMatch(lead,
            @"^[\u4E00-\u9FFF\u3040-\u30FF]{2,12}\s*[（(][^）)]{2,60}[）)]\s*(?:是|は|为|為)|(?:日本|日本の)\s*(?:AV女優|AV女优|女优|女優|写実|写真偶像)");
    }

    internal static (string Reason, string ReasonLabel, string RepairAction, int AliasCount, int SafeFullAliasCount, string? AliasSample, string? InvalidBirthDate, string? InvalidDebutDate)?
        InspectActorPollution(string name, string? aliasRaw, string? birthDate, string? debutDate, string? description, string sourcesJson)
    {
        string nameCanon = CanonicalKey(name);
        bool ultraShort = ActorNameSanitizer.IsUltraShortGenericName(name, nameCanon);
        Dictionary<string, ActorProfileFieldSource> sources = ActorProfileService.ParseSources(sourcesJson);
        bool aliasUserEdited = sources.TryGetValue("Alias", out ActorProfileFieldSource? aliasSrc) && aliasSrc.UserEdited;
        bool descUserEdited = sources.TryGetValue("Description", out ActorProfileFieldSource? descSrc) && descSrc.UserEdited;

        var distinctAliases = new List<string>();
        var aliasCanonSeen = new HashSet<string>(StringComparer.Ordinal);
        int kanjiFullAliasCount = 0;
        foreach (string part in SplitAliases(aliasRaw)) {
            string trimmed = part.Trim();
            if (trimmed.Length == 0) continue;
            string canon = CanonicalKey(trimmed);
            if (canon.Length == 0 || canon == nameCanon) continue;
            if (!aliasCanonSeen.Add(canon)) continue;
            distinctAliases.Add(trimmed);
            if (ActorNameSanitizer.IsKanjiFullActorName(trimmed, canon))
                kanjiFullAliasCount++;
        }

        string? invalidBirth = !string.IsNullOrWhiteSpace(birthDate) && !ActorProfileService.IsValidStoredDate(birthDate)
            ? birthDate.Trim()
            : null;
        string? invalidDebut = !string.IsNullOrWhiteSpace(debutDate) && !ActorProfileService.IsValidStoredDate(debutDate)
            ? debutDate.Trim()
            : null;

        string? sample = distinctAliases.Count == 0
            ? null
            : string.Join("、", distinctAliases.Take(6)) + (distinctAliases.Count > 6 ? $" 等 {distinctAliases.Count} 个" : "");

        bool hasWikiCssGarbage = !descUserEdited
            && !string.IsNullOrWhiteSpace(description)
            && description.Contains(".mw-parser-output", StringComparison.OrdinalIgnoreCase);

        // 1. Extreme cross-person alias explosion:
        //    - Full-name commercial actresses (e.g. 藤森里穂 / 黒川すみれ) can legitimately accumulate 30-45 aliases across
        //      12-15 stage names in AVBASE/Amane -> only flag at >=60 aliases or >=22 kanji full names.
        //    - Non-full / short-kana buckets (e.g. うらら 57 / ほのか 47 / みさき 36) flag at >=30 aliases or >=10 kanji full names
        //      while real 3-kana actresses (つぼみ 20 / なごみ 18 / ゆいか 16 / このみ 16 / みくる 10) remain 100% untouched.
        bool isFullName = IsSafeFullActorNameForGlobalAlias(name, nameCanon);
        int explosionTotalThreshold = isFullName ? PollutionAliasExplosionTotalThreshold : PollutionShortBucketAliasExplosionTotalThreshold;
        int explosionKanjiThreshold = isFullName ? PollutionAliasExplosionKanjiThreshold : PollutionShortBucketAliasExplosionKanjiThreshold;
        if (!aliasUserEdited
            && (distinctAliases.Count >= explosionTotalThreshold || kanjiFullAliasCount >= explosionKanjiThreshold)) {
            return ("AliasExplosion", $"别名串并爆炸 ({distinctAliases.Count}个 / {kanjiFullAliasCount}个汉字全名)", "ResetAutoProfile",
                distinctAliases.Count, kanjiFullAliasCount, sample, invalidBirth, invalidDebut);
        }

        // 2. Ultra-short generic names (<=1 Han, <=2 Kana, <=2 ASCII, or explicit English stopword)
        //    NEVER flags 3-letter non-stopword ASCII stage names (Nia/RUU/RIO), >=4 ASCII (JULIA/miru), or >=2-Han (似鳥).
        if (ultraShort) {
            bool shortAliasPolluted = !aliasUserEdited
                && (kanjiFullAliasCount >= PollutionShortNameKanjiThreshold || distinctAliases.Count >= PollutionShortNameTotalThreshold);
            bool shortForeignDesc = !descUserEdited && IsForeignPersonDescriptionForUltraShortActor(name, description);
            if (shortAliasPolluted || shortForeignDesc || hasWikiCssGarbage) {
                string label = shortAliasPolluted
                    ? $"超短名误串并 ({distinctAliases.Count}个别名)"
                    : (hasWikiCssGarbage ? "超短名含维基样式乱码" : "超短名写入他人简介");
                string? detailSample = sample ?? (shortForeignDesc ? (description!.Trim().Length > 48 ? description.Trim()[..48] + "…" : description.Trim()) : null);
                return ("ShortNamePolluted", label, "ResetAutoProfile",
                    distinctAliases.Count, kanjiFullAliasCount, detailSample, invalidBirth, invalidDebut);
            }
        }

        // 3. Wikipedia TemplateStyles CSS garbage leaked into auto-filled Description.
        if (hasWikiCssGarbage) {
            return ("WikiCssGarbage", "维基样式乱码简介", "ClearAutoDescriptionOnly",
                distinctAliases.Count, kanjiFullAliasCount, ".mw-parser-output CSS 残留", invalidBirth, invalidDebut);
        }

        // 4. Invalid zero dates (0001-01-01).
        if (invalidBirth is not null || invalidDebut is not null) {
            return ("InvalidZeroDate", "异常零值日期 (0001-01-01)", "ClearZeroDatesOnly",
                distinctAliases.Count, kanjiFullAliasCount, sample, invalidBirth, invalidDebut);
        }

        return null;
    }

    public async Task<ActorProfilePollutionPreviewDto> PreviewProfilePollutionAsync(CancellationToken token = default)
    {
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        bool hasExtended = await ColumnExistsAsync(connection, "Actors", "DebutDate");
        bool hasSourcesJson = await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson");
        bool hasImages = await SqlitePriority.TableExistsAsync(connection, "Images");
        string debutExpr = hasExtended ? "a.DebutDate" : "NULL";
        string jsonExpr = hasSourcesJson ? "COALESCE(a.ProfileFieldSourcesJson,'')" : "''";
        string autoAvatarExpr = hasImages
            ? "EXISTS(SELECT 1 FROM Images i WHERE i.MovieId IS NULL AND i.ActorId=a.Id AND i.ImageType='ActorAvatar' AND COALESCE(i.IsLocked,0)=0 AND COALESCE(i.Ownership,'')<>'User' AND COALESCE(trim(i.FilePath),'')<>'')"
            : "0";

        int totalScanned = 0;
        int aliasExplosionCount = 0;
        int shortNamePollutedCount = 0;
        int zeroDateOnlyCount = 0;
        int autoAvatarCount = 0;
        var items = new List<PollutedActorItemDto>();

        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = $"""
                SELECT a.Id, a.Name, a.Alias, a.BirthDate, {debutExpr}, a.Description, {jsonExpr}, {autoAvatarExpr},
                       (SELECT COUNT(*) FROM MovieActors ma JOIN Movies m ON m.Id = ma.MovieId WHERE ma.ActorId = a.Id) AS MovieCnt
                  FROM Actors a
                 WHERE a.Id > 0
                 ORDER BY a.Id DESC
                """;
            await using var r = await cmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                totalScanned++;
                long id = r.GetInt64(0);
                string name = r.GetString(1);
                string? alias = r.IsDBNull(2) ? null : r.GetString(2);
                string? birthDate = r.IsDBNull(3) ? null : r.GetString(3);
                string? debutDate = r.IsDBNull(4) ? null : r.GetString(4);
                string? description = r.IsDBNull(5) ? null : r.GetString(5);
                string sourcesJson = r.IsDBNull(6) ? string.Empty : r.GetString(6);
                bool hasAutoAvatar = !r.IsDBNull(7) && r.GetInt64(7) == 1;
                int movieCount = r.IsDBNull(8) ? 0 : r.GetInt32(8);

                var inspected = InspectActorPollution(name, alias, birthDate, debutDate, description, sourcesJson);
                if (inspected is null) continue;

                var info = inspected.Value;
                if (info.Reason == "AliasExplosion") aliasExplosionCount++;
                else if (info.Reason == "ShortNamePolluted") shortNamePollutedCount++;
                else zeroDateOnlyCount++;

                bool avatarEligible = info.RepairAction == "ResetAutoProfile" && hasAutoAvatar;
                if (avatarEligible) autoAvatarCount++;

                items.Add(new(
                    Id: id,
                    Name: name,
                    MovieCount: movieCount,
                    AliasCount: info.AliasCount,
                    SafeFullAliasCount: info.SafeFullAliasCount,
                    AliasSample: info.AliasSample,
                    Reason: info.Reason,
                    ReasonLabel: info.ReasonLabel,
                    RepairAction: info.RepairAction,
                    HasAutoAvatar: avatarEligible,
                    HasUserEditedProfile: HasUserEditedProfileFields(sourcesJson),
                    InvalidBirthDate: info.InvalidBirthDate,
                    InvalidDebutDate: info.InvalidDebutDate));
            }
        }

        items.Sort((a, b) => {
            int Rank(string reason) => reason switch { "AliasExplosion" => 0, "ShortNamePolluted" => 1, "WikiCssGarbage" => 2, _ => 3 };
            int cmp = Rank(a.Reason).CompareTo(Rank(b.Reason));
            if (cmp != 0) return cmp;
            cmp = b.AliasCount.CompareTo(a.AliasCount);
            return cmp != 0 ? cmp : b.MovieCount.CompareTo(a.MovieCount);
        });

        const int MaxPreviewItems = 500;
        bool truncated = items.Count > MaxPreviewItems;
        IReadOnlyList<PollutedActorItemDto> previewItems = truncated ? items.Take(MaxPreviewItems).ToArray() : items;
        string confirmToken = GrantPollutionRepair();

        return new(
            TotalScanned: totalScanned,
            TotalAffected: items.Count,
            AliasExplosionCount: aliasExplosionCount,
            ShortNamePollutedCount: shortNamePollutedCount,
            ZeroDateOnlyCount: zeroDateOnlyCount,
            AutoAvatarCount: autoAvatarCount,
            ConfirmationToken: confirmToken,
            Items: previewItems,
            Truncated: truncated);
    }

    public async Task<ActorProfilePollutionRepairResultDto> RepairProfilePollutionAsync(
        ActorProfilePollutionRepairCommand command,
        CancellationToken token = default)
    {
        ConsumePollutionRepair(command.ConfirmationToken);

        await using var connection = await OpenAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(token);

        bool hasExtended = await ColumnExistsAsync(connection, "Actors", "DebutDate", tx);
        bool hasSourcesJson = await ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", tx);
        bool hasAvatarStatus = await ColumnExistsAsync(connection, "Actors", "AvatarFetchStatus", tx);
        bool hasImages = await SqlitePriority.TableExistsAsync(connection, "Images", token, tx);

        string debutExpr = hasExtended ? "DebutDate" : "NULL";
        string jsonExpr = hasSourcesJson ? "COALESCE(ProfileFieldSourcesJson,'')" : "''";

        var rows = new List<(long Id, string Name, string? Alias, string? BirthDate, string? DebutDate, string? Description, string SourcesJson)>();
        if (command.AllMatching) {
            long[] excluded = (command.ExcludedIds ?? []).Distinct().Where(id => id > 0).ToArray();
            await using var q = connection.CreateCommand();
            q.Transaction = tx;
            q.CommandText = $"""
                SELECT Id, Name, Alias, BirthDate, {debutExpr}, Description, {jsonExpr}
                  FROM Actors
                 WHERE Id > 0
                   AND Id NOT IN (SELECT value FROM json_each($excluded))
                 ORDER BY Id
                """;
            q.Parameters.AddWithValueSafe("$excluded", JsonSerializer.Serialize(excluded));
            await using var r = await q.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                rows.Add((
                    r.GetInt64(0),
                    r.GetString(1),
                    r.IsDBNull(2) ? null : r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.IsDBNull(6) ? string.Empty : r.GetString(6)));
            }
        } else {
            long[] ids = (command.ActorIds ?? []).Distinct().Where(id => id > 0).ToArray();
            if (ids.Length == 0)
                throw new ArgumentException("请选择至少 1 位需要修复的演员。");
            foreach (long[] idChunk in ids.Chunk(400)) {
                await using var q = connection.CreateCommand();
                q.Transaction = tx;
                q.CommandText = $"""
                    SELECT Id, Name, Alias, BirthDate, {debutExpr}, Description, {jsonExpr}
                      FROM Actors
                     WHERE Id > 0 AND Id IN (SELECT value FROM json_each($ids))
                    """;
                q.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(idChunk));
                await using var r = await q.ExecuteReaderAsync(token);
                while (await r.ReadAsync(token)) {
                    rows.Add((
                        r.GetInt64(0),
                        r.GetString(1),
                        r.IsDBNull(2) ? null : r.GetString(2),
                        r.IsDBNull(3) ? null : r.GetString(3),
                        r.IsDBNull(4) ? null : r.GetString(4),
                        r.IsDBNull(5) ? null : r.GetString(5),
                        r.IsDBNull(6) ? string.Empty : r.GetString(6)));
                }
            }
        }

        string now = Now();
        int resetProfileCount = 0;
        int clearedZeroDateCount = 0;
        int skippedCount = 0;
        var avatarClearNormalIds = new List<long>();
        var avatarClearUltraShortIds = new List<long>();
        var repairedSampleNames = new List<string>();

        foreach (var row in rows) {
            var inspected = InspectActorPollution(row.Name, row.Alias, row.BirthDate, row.DebutDate, row.Description, row.SourcesJson);
            if (inspected is null) {
                if (!command.AllMatching) skippedCount++;
                continue;
            }

            var info = inspected.Value;
            bool lockBatchAfterReset = ActorNameSanitizer.IsUltraShortGenericName(row.Name)
                || ActorNameSanitizer.IsShortPureKanaName(row.Name);
            Dictionary<string, ActorProfileFieldSource> sources = ActorProfileService.ParseSources(row.SourcesJson);
            bool IsUserEdited(string field) => sources.TryGetValue(field, out ActorProfileFieldSource? src) && src.UserEdited;

            var setClauses = new List<string>();
            if (info.RepairAction == "ResetAutoProfile") {
                string[] baseFields = ["Alias", "BirthDate", "HeightCm", "Cup", "BirthPlace", "ActivityPeriod", "Description"];
                string[] extendedFields = hasExtended ? ["Measurements", "BloodType", "DebutDate", "SourceUrl"] : [];
                foreach (string field in baseFields.Concat(extendedFields)) {
                    if (IsUserEdited(field)) continue;
                    setClauses.Add($"{field}=NULL");
                    sources.Remove(field);
                }
                sources.Remove("Gender");
                if (lockBatchAfterReset) {
                    // Break death-loop permanently: mark ultra-short and polluted short-kana buckets as batch-checked so background enrichment never re-pollutes them.
                    sources[ActorProfileService.BatchNoMetadataCheckedMarker] = new("System", now, false);
                } else {
                    sources.Remove(ActorProfileService.BatchNoMetadataCheckedMarker);
                    sources.Remove(ActorProfileService.ExtendedProfileChecked0043Marker);
                }
                if (hasSourcesJson) setClauses.Add("ProfileFieldSourcesJson=$sourcesJson");
                if (command.ClearAutoAvatars) {
                    if (lockBatchAfterReset) avatarClearUltraShortIds.Add(row.Id);
                    else avatarClearNormalIds.Add(row.Id);
                }
                resetProfileCount++;
            } else if (info.RepairAction == "ClearAutoDescriptionOnly") {
                if (!IsUserEdited("Description")) {
                    setClauses.Add("Description=NULL");
                    sources.Remove("Description");
                }
                if (info.InvalidBirthDate is not null && !IsUserEdited("BirthDate")) {
                    setClauses.Add("BirthDate=NULL");
                    sources.Remove("BirthDate");
                }
                if (hasExtended && info.InvalidDebutDate is not null && !IsUserEdited("DebutDate")) {
                    setClauses.Add("DebutDate=NULL");
                    sources.Remove("DebutDate");
                }
                if (setClauses.Count == 0) {
                    skippedCount++;
                    continue;
                }
                if (hasSourcesJson) setClauses.Add("ProfileFieldSourcesJson=$sourcesJson");
                clearedZeroDateCount++;
            } else {
                if (info.InvalidBirthDate is not null && !IsUserEdited("BirthDate")) {
                    setClauses.Add("BirthDate=NULL");
                    sources.Remove("BirthDate");
                }
                if (hasExtended && info.InvalidDebutDate is not null && !IsUserEdited("DebutDate")) {
                    setClauses.Add("DebutDate=NULL");
                    sources.Remove("DebutDate");
                }
                if (setClauses.Count == 0) {
                    skippedCount++;
                    continue;
                }
                if (hasSourcesJson) setClauses.Add("ProfileFieldSourcesJson=$sourcesJson");
                clearedZeroDateCount++;
            }

            setClauses.Add("UpdatedAt=$at");
            await using var update = connection.CreateCommand();
            update.Transaction = tx;
            update.CommandText = $"UPDATE Actors SET {string.Join(",", setClauses)} WHERE Id=$id AND Id>0";
            update.Parameters.AddWithValueSafe("$id", row.Id);
            update.Parameters.AddWithValueSafe("$at", now);
            if (hasSourcesJson)
                update.Parameters.AddWithValueSafe("$sourcesJson", JsonSerializer.Serialize(sources, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await update.ExecuteNonQueryAsync(token);
            if (repairedSampleNames.Count < 20) repairedSampleNames.Add(row.Name);
        }

        int clearedAvatarCount = 0;
        var avatarPathsToCleanup = new List<string>();
        async Task ClearAvatarsBatchAsync(List<long> ids, string nextAvatarStatus, string? nextAvatarReason)
        {
            if (!hasImages || ids.Count == 0) return;
            foreach (long[] idChunk in ids.Chunk(400)) {
                string idsJson = JsonSerializer.Serialize(idChunk);
                await using (var readImg = connection.CreateCommand()) {
                    readImg.Transaction = tx;
                    readImg.CommandText = """
                        SELECT DISTINCT FilePath FROM Images
                         WHERE MovieId IS NULL AND ImageType='ActorAvatar'
                           AND ActorId IN (SELECT value FROM json_each($ids))
                           AND COALESCE(IsLocked,0)=0 AND COALESCE(Ownership,'')<>'User'
                           AND COALESCE(trim(FilePath),'')<>''
                        """;
                    readImg.Parameters.AddWithValueSafe("$ids", idsJson);
                    await using var ir = await readImg.ExecuteReaderAsync(token);
                    while (await ir.ReadAsync(token)) avatarPathsToCleanup.Add(ir.GetString(0));
                }
                await using (var delImg = connection.CreateCommand()) {
                    delImg.Transaction = tx;
                    delImg.CommandText = """
                        DELETE FROM Images
                         WHERE MovieId IS NULL AND ImageType='ActorAvatar'
                           AND ActorId IN (SELECT value FROM json_each($ids))
                           AND COALESCE(IsLocked,0)=0 AND COALESCE(Ownership,'')<>'User'
                        """;
                    delImg.Parameters.AddWithValueSafe("$ids", idsJson);
                    clearedAvatarCount += await delImg.ExecuteNonQueryAsync(token);
                }
                if (hasAvatarStatus) {
                    await ExecuteAsync(connection, tx, """
                        UPDATE Actors
                           SET AvatarFetchStatus=$status, AvatarFetchReason=$reason, AvatarCheckedAt=$checkedAt, UpdatedAt=$at
                         WHERE Id IN (SELECT value FROM json_each($ids))
                           AND NOT EXISTS (SELECT 1 FROM Images i WHERE i.MovieId IS NULL AND i.ActorId=Actors.Id AND i.ImageType='ActorAvatar' AND COALESCE(trim(i.FilePath),'')<>'')
                        """, ("$status", nextAvatarStatus), ("$reason", nextAvatarReason),
                        ("$checkedAt", nextAvatarStatus == "NoSource" ? now : null), ("$ids", idsJson), ("$at", now));
                }
            }
        }
        await ClearAvatarsBatchAsync(avatarClearNormalIds, "Unknown", null);
        await ClearAvatarsBatchAsync(avatarClearUltraShortIds, "NoSource", "超短泛用名已跳过自动头像抓取");

        int repairedTotal = resetProfileCount + clearedZeroDateCount;
        long? audit = null;
        if (repairedTotal > 0) {
            audit = await AuditAsync(connection, tx, "ActorProfilePollutionRepair", "Actor", null,
                new { SampleNames = repairedSampleNames.ToArray() },
                new { RepairedCount = repairedTotal, ResetProfileCount = resetProfileCount, ClearedZeroDateCount = clearedZeroDateCount, ClearedAvatarCount = clearedAvatarCount, SkippedCount = skippedCount, command.ClearAutoAvatars });
        }
        await tx.CommitAsync(token);

        if (avatarPathsToCleanup.Count > 0) {
            (_, int fallbackRetained) = await SafeDeleteWorkflowService.CleanupManagedPathsImmediateAsync(
                databasePath, orphanImageRoot, mediaStorageResolver, avatarPathsToCleanup, token);
            if (fallbackRetained > 0) {
                await using var staleConn = await OpenAsync();
                await SafeDeleteWorkflowService.MarkOrphanScanStaleAsync(staleConn, null, token);
            }
        }

        if (repairedTotal > 0)
            LibraryCacheVersion.BumpMetadata(databasePath);

        string message = repairedTotal == 0
            ? "未发现需要修复的串并或异常日期演员。"
            : $"已安全修复 {repairedTotal} 位演员（重置串并自动资料 {resetProfileCount} 位、清理异常日期/乱码简介 {clearedZeroDateCount} 位{(clearedAvatarCount > 0 ? $"、清除自动抓取头像 {clearedAvatarCount} 张" : "")}；所有影片关联与手工编辑字段已完整保留）。";

        return new(repairedTotal, resetProfileCount, clearedZeroDateCount, clearedAvatarCount, skippedCount, audit, message);
    }

    /// <summary>
    /// High-precision scanner for provably mislinked uncoded/Western movies attached to Standard-library Japanese actresses
    /// (e.g. Western titles containing "you" auto-linked via a polluted Romaji alias "You").
    /// Strictly NEVER guesses on CJK/Japanese uncoded clips, scraped/NFO movies, or manually locked MovieActors.
    /// </summary>
    public async Task<MislinkedActorMoviesPreviewDto> PreviewMislinkedActorMoviesAsync(CancellationToken token = default)
    {
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder");
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar");
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType");
        bool hasManualEdits = await SqlitePriority.TableExistsAsync(connection, "MovieManualEdits");
        bool hasExternalIds = await SqlitePriority.TableExistsAsync(connection, "ExternalIds");
        bool hasNfoPath = await ColumnExistsAsync(connection, "Movies", "NfoPath");
        bool hasLastSyncedAt = await ColumnExistsAsync(connection, "Movies", "LastSyncedAt");
        bool hasLegacyId = await ColumnExistsAsync(connection, "Movies", "LegacyId");
        bool hasOriginalTitle = await ColumnExistsAsync(connection, "Movies", "OriginalTitle");
        bool hasOriginalFileName = await ColumnExistsAsync(connection, "MediaFiles", "OriginalFileName");
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);

        // Identify actresses who belong to Standard coded libraries (or scraped Japanese kana actors).
        var standardActorIds = new HashSet<long>();
        await using (var stdCmd = connection.CreateCommand()) {
            stdCmd.CommandText = $"""
                SELECT DISTINCT ma.ActorId
                  FROM MovieActors ma
                  JOIN Movies m ON m.Id = ma.MovieId
                  JOIN MediaFiles mf ON mf.MovieId = m.Id AND mf.IsPrimary = 1 AND mf.MediaType = 'Video' AND COALESCE(mf.ExistsState,'') <> 'Missing'
                  JOIN Libraries l ON l.Id = mf.LibraryId AND COALESCE(l.IsEnabled,1) = 1
                 WHERE {libTypeExpr} = 'Standard'
                   AND COALESCE(trim(m.Code),'') <> ''
                """;
            await using var sr = await stdCmd.ExecuteReaderAsync(token);
            while (await sr.ReadAsync(token)) standardActorIds.Add(sr.GetInt64(0));
        }

        var foldersByLibrary = await LoadLibraryFoldersAsync(connection);
        string manualLockFilter = hasManualEdits
            ? "AND NOT EXISTS (SELECT 1 FROM MovieManualEdits me WHERE me.MovieId = m.Id AND me.FieldName = 'Actors')"
            : "";
        string extIdFilter = hasExternalIds
            ? "AND NOT EXISTS (SELECT 1 FROM ExternalIds ei WHERE ei.EntityType = 'Movie' AND ei.EntityId = m.Id)"
            : "";
        string nfoFilter = hasNfoPath ? "AND COALESCE(trim(m.NfoPath),'') = ''" : "";
        string syncFilter = hasLastSyncedAt ? "AND COALESCE(trim(m.LastSyncedAt),'') = ''" : "";
        string legacyFilter = hasLegacyId ? "AND m.LegacyId IS NULL" : "";
        string origTitleExpr = hasOriginalTitle ? "COALESCE(m.OriginalTitle,'')" : "''";
        string origFileExpr = hasOriginalFileName ? "COALESCE(mf.OriginalFileName,'')" : "''";

        int totalScannedRelations = 0;
        var items = new List<MislinkedActorMovieItemDto>();
        var affectedActors = new HashSet<long>();

        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = $"""
                SELECT a.Id, a.Name, COALESCE(a.Alias,''), COALESCE(a.Source,'Scraper'),
                       m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), {origTitleExpr}, COALESCE(mf.FilePath,''), {origFileExpr},
                       COALESCE(l.Id,0), COALESCE(l.Name,''), {libTypeExpr}
                  FROM MovieActors ma
                  JOIN Actors a ON a.Id = ma.ActorId
                  JOIN Movies m ON m.Id = ma.MovieId
                  JOIN MediaFiles mf ON mf.MovieId = m.Id AND mf.IsPrimary = 1 AND mf.MediaType = 'Video' AND COALESCE(mf.ExistsState,'') <> 'Missing'
                  JOIN Libraries l ON l.Id = mf.LibraryId AND COALESCE(l.IsEnabled,1) = 1
                 WHERE a.Id > 0
                   AND {libTypeExpr} IN ('Local', 'Folder')
                   {manualLockFilter}
                   {extIdFilter}
                   {nfoFilter}
                   {syncFilter}
                   {legacyFilter}
                 ORDER BY a.Id, m.Id
                """;
            await using var r = await cmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                totalScannedRelations++;
                long actorId = r.GetInt64(0);
                string actorName = r.GetString(1).Trim();
                string rawAlias = r.GetString(2);
                string actorSource = r.GetString(3);
                long movieId = r.GetInt64(4);
                string code = r.GetString(5).Trim();
                string title = r.GetString(6).Trim();
                string origTitle = r.GetString(7).Trim();
                string filePath = r.GetString(8);
                string origFileName = r.GetString(9).Trim();
                long libId = r.GetInt64(10);
                string libName = r.GetString(11);
                string libType = r.GetString(12);

                if (LooksLikeStandardJavCode(code)) continue;

                bool isStandardJapaneseActor = standardActorIds.Contains(actorId)
                    || (!string.Equals(actorSource, "User", StringComparison.OrdinalIgnoreCase) && HasCjkChar(actorName));
                if (!isStandardJapaneseActor) continue;
                // Only audit actors whose primary name is CJK/Kana (never touch native Western custom actors like "Eva Elfie").
                if (!HasCjkChar(actorName)) continue;

                string fileStem = string.IsNullOrWhiteSpace(filePath) ? string.Empty : Path.GetFileNameWithoutExtension(filePath);
                string origStem = string.IsNullOrWhiteSpace(origFileName) ? string.Empty : Path.GetFileNameWithoutExtension(origFileName);
                string cleanFileStem = StripTrailingRatingTags(fileStem);
                string cleanOrigStem = StripTrailingRatingTags(origStem);
                string libRoot = ResolveLibraryRootForFile(filePath, libId, foldersByLibrary);
                string[] dirSegments = ExtractRelativeDirectorySegments(filePath, libRoot);
                string combinedText = $"{title} {origTitle} {fileStem} {origStem} {string.Join(' ', dirSegments)}";

                // If movie has ANY safe full name match (primary CJK name or safe full Romaji like "Misono Waka"), keep it!
                string[] aliases = SplitAliases(rawAlias);
                if (HasSafeFullNamePresenceInText(actorName, aliases, combinedText))
                    continue;

                // Ironclad proof #1: Pure Latin/Western movie (zero CJK/kana characters in title/filename, or explicit Western platform tag like OnlyFans/Fansly)
                // attached to a CJK/Kana Standard-library actress with no safe full Romaji match.
                bool hasExplicitWesternPlatform = WesternPlatformPrefixRegex.IsMatch(title)
                    || WesternPlatformPrefixRegex.IsMatch(cleanFileStem)
                    || WesternPlatformPrefixRegex.IsMatch(code);
                bool hasAnyCjkInTitleOrFile = HasCjkChar(title) || HasCjkChar(origTitle)
                    || HasCjkChar(cleanFileStem) || HasCjkChar(cleanOrigStem);
                bool hasAnyCjkInMovie = hasAnyCjkInTitleOrFile || dirSegments.Any(HasCjkChar);
                bool hasLatinLetters = combinedText.Any(char.IsAsciiLetter);
                string? unsafeAliasHit = FindMatchedUnsafeEnglishAlias(aliases, $"{title} {fileStem}");

                if ((!hasAnyCjkInMovie || (hasExplicitWesternPlatform && !hasAnyCjkInTitleOrFile)) && hasLatinLetters) {
                    affectedActors.Add(actorId);
                    string label = unsafeAliasHit is not null
                        ? $"纯英文欧美片 · 疑似短英文别名「{unsafeAliasHit}」误关联"
                        : (hasExplicitWesternPlatform ? "日系标准库演员误挂欧美平台无番号片" : "日系标准库演员误挂纯英文无番号欧美片");
                    items.Add(new(
                        actorId, actorName, movieId,
                        string.IsNullOrWhiteSpace(title) ? fileStem : title,
                        filePath, libName, libType,
                        "WesternCrossLibraryMislink", label, unsafeAliasHit));
                } else if (unsafeAliasHit is not null) {
                    affectedActors.Add(actorId);
                    items.Add(new(
                        actorId, actorName, movieId,
                        string.IsNullOrWhiteSpace(title) ? fileStem : title,
                        filePath, libName, libType,
                        "UnsafeShortAliasHit", $"命中短英文/常用词别名「{unsafeAliasHit}」误关联", unsafeAliasHit));
                }
            }
        }

        const int MaxPreviewItems = 500;
        bool truncated = items.Count > MaxPreviewItems;
        IReadOnlyList<MislinkedActorMovieItemDto> previewItems = truncated ? items.Take(MaxPreviewItems).ToArray() : items;
        string confirmToken = GrantMislinkedUnlink();
        return new(totalScannedRelations, items.Count, affectedActors.Count, confirmToken, previewItems, truncated);
    }

    public async Task<MislinkedActorMoviesUnlinkResultDto> UnlinkMislinkedActorMoviesAsync(
        MislinkedActorMoviesUnlinkCommand command,
        CancellationToken token = default)
    {
        ConsumeMislinkedUnlink(command.ConfirmationToken);

        List<(long ActorId, long MovieId)> targetPairs;
        if (command.AllMatching) {
            MislinkedActorMoviesPreviewDto fresh = await PreviewMislinkedActorMoviesAsync(token);
            var excluded = new HashSet<(long, long)>((command.ExcludedPairs ?? []).Select(p => (p.ActorId, p.MovieId)));
            targetPairs = fresh.Items
                .Select(i => (i.ActorId, i.MovieId))
                .Where(p => !excluded.Contains(p))
                .Distinct()
                .ToList();
        } else {
            targetPairs = (command.Pairs ?? [])
                .Where(p => p.ActorId > 0 && p.MovieId > 0)
                .Select(p => (p.ActorId, p.MovieId))
                .Distinct()
                .ToList();
            if (targetPairs.Count == 0)
                throw new ArgumentException("请至少选择 1 条需要解除的误关联记录。");
        }

        await using var connection = await OpenAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        bool hasManualEdits = await SqlitePriority.TableExistsAsync(connection, "MovieManualEdits", token, tx);

        int unlinked = 0;
        int skipped = 0;
        var affectedActors = new HashSet<long>();
        var unlinkedMovieIds = new HashSet<long>();
        foreach (var (actorId, movieId) in targetPairs) {
            // Double-check manual Actors lock never gets bypassed.
            if (hasManualEdits) {
                long locked = await ScalarAsync(connection, tx,
                    "SELECT COUNT(*) FROM MovieManualEdits WHERE MovieId=$m AND FieldName='Actors'",
                    ("$m", movieId));
                if (locked > 0) {
                    skipped++;
                    continue;
                }
            }
            await using var del = connection.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM MovieActors WHERE ActorId=$actor AND MovieId=$movie";
            del.Parameters.AddWithValueSafe("$actor", actorId);
            del.Parameters.AddWithValueSafe("$movie", movieId);
            int affected = await del.ExecuteNonQueryAsync(token);
            if (affected > 0) {
                unlinked += affected;
                affectedActors.Add(actorId);
                unlinkedMovieIds.Add(movieId);
            } else {
                skipped++;
            }
        }

        long? audit = unlinked > 0
            ? await AuditAsync(connection, tx, "ActorMislinkedMoviesUnlink", "Actor", null,
                new { RequestedCount = targetPairs.Count },
                new { UnlinkedCount = unlinked, AffectedActorCount = affectedActors.Count, SkippedCount = skipped, SampleMovieIds = unlinkedMovieIds.Take(50).ToArray() })
            : null;
        await tx.CommitAsync(token);
        if (unlinked > 0) {
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
        }

        string message = unlinked > 0
            ? $"已安全解除 {unlinked} 条跨库误关联影片（涉及 {affectedActors.Count} 位演员；仅移出关联，绝未改动任何磁盘文件）。"
            : "未发现可解除的误关联影片记录。";
        return new(unlinked, affectedActors.Count, skipped, audit, message);
    }

    private static bool HasSafeFullNamePresenceInText(string actorName, IReadOnlyList<string> aliases, string combinedText)
    {
        if (string.IsNullOrWhiteSpace(combinedText)) return false;
        string primaryClean = actorName.Trim();
        if (primaryClean.Length >= 2 && !ActorNameSanitizer.IsUltraShortGenericName(primaryClean)
            && UncodedTitleCleaner.MatchesActorToken(combinedText, primaryClean))
            return true;

        foreach (string alias in aliases) {
            string clean = alias.Trim();
            string canon = CanonicalKey(clean);
            if (!IsSafeFullActorNameForGlobalAlias(clean, canon)) continue;
            if (!ActorNameSanitizer.IsSafeTokenForUncodedMatch(clean)) continue;
            if (UncodedTitleCleaner.MatchesActorToken(combinedText, clean))
                return true;
        }
        return false;
    }

    private static readonly System.Text.RegularExpressions.Regex WesternPlatformPrefixRegex = new(
        @"(?<![A-Za-z])(?:OnlyFans|Fansly|Pornhub|Brazzers|Blacked(?:Raw)?|Vixen|Tushy(?:Raw)?|Deeper|Slayed|NaughtyAmerica|RealityKings|BangBros|Mofos|EvilAngel|JulesJordan|ManyVids|Clips4Sale|Chaturbate|MyFreeCams|XVideos|XHamster)(?![A-Za-z])",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex StandardJavCodeRegex = new(
        @"^(?:[A-Z]{2,6}-?\d{2,5}|[0-9]{2,3}[A-Z]{2,6}-\d{2,5}|FC2-?PPV-?\d{5,8}|[0-9]{6}[_-][0-9]{2,4})$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex TrailingRatingTagRegex = new(
        @"(?:\s*[+＋]\s*(?:[一二三四五1-5]星|0|无码|有码|中字|高清|4K|原画|合集|精华|推荐|收藏))+$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool LooksLikeStandardJavCode(string? code)
    {
        string trimmed = (code ?? string.Empty).Trim();
        return trimmed.Length > 0 && StandardJavCodeRegex.IsMatch(trimmed);
    }

    private static string StripTrailingRatingTags(string? value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length == 0 ? string.Empty : TrailingRatingTagRegex.Replace(trimmed, string.Empty).Trim();
    }

    private static string? FindMatchedUnsafeEnglishAlias(IReadOnlyList<string> aliases, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || aliases.Count == 0) return null;
        foreach (string raw in aliases) {
            string clean = raw.Trim();
            if (clean.Length < 2 || !clean.All(ch => ch < 128)) continue;
            if (!ActorNameSanitizer.IsUnsafeEnglishCommonWord(clean)) continue;
            string pattern = $@"(?<![A-Za-z0-9]){System.Text.RegularExpressions.Regex.Escape(clean)}(?![A-Za-z0-9])";
            if (System.Text.RegularExpressions.Regex.IsMatch(text, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return clean;
        }
        return null;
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
                await FindMatchingActorAsync(connection, (SqliteTransaction)tx, name, alias, restrictToUserOrSafeExact: true);
            long actorId;
            string finalName;
            string? finalAlias;
            if (existingId > 0) {
                bool isExistingUser = string.Equals(existingSource, "User", StringComparison.OrdinalIgnoreCase);
                bool hasStandardCoded = !isExistingUser && await HasStandardCodedMoviesAsync(connection, (SqliteTransaction)tx, existingId);
                actorId = existingId;
                finalName = string.IsNullOrWhiteSpace(existingName) ? name : existingName;
                string? extraNameAlias = !string.Equals(CanonicalKey(finalName), CanonicalKey(name), StringComparison.Ordinal)
                    && ActorNameSanitizer.IsSafeTokenForUncodedMatch(name) ? name : null;
                string? incomingAliases = MergeAliasStrings(alias, extraNameAlias, finalName);
                finalAlias = MergeAliasStrings(existingAlias, incomingAliases, finalName);
                if (hasStandardCoded) {
                    // Never auto-promote a Standard-library scraped actress into Custom Actors during recommendation adopt.
                    merged++;
                } else {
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
                    if (isExistingUser)
                        merged++;
                    else
                        promoted++;
                }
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
        bool hasBirthDate = await ColumnExistsAsync(connection, "Actors", "BirthDate");
        bool hasGender = await ColumnExistsAsync(connection, "Actors", "Gender");
        string birthExpr = hasBirthDate ? "a.BirthDate" : "NULL";
        string genderExpr = hasGender ? "a.Gender" : "NULL";
        string prefix = string.IsNullOrWhiteSpace(bridgeUrl) ? string.Empty : bridgeUrl.TrimEnd('/');
        var actors = new List<DuplicateActorNode>();
        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = $"""
                SELECT a.Id, a.Name, COALESCE(a.Alias,''), COALESCE(a.CategoryId,0),
                       COUNT(DISTINCT CASE WHEN {ActiveMovieExistsSql} THEN m.Id END) AS MovieCount,
                       {birthExpr}, {genderExpr}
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
                string? rawBirth = r.IsDBNull(5) ? null : r.GetString(5);
                string? validBirth = ActorProfileService.IsValidStoredDate(rawBirth)
                    ? ActorProfileService.NormalizeDate(rawBirth) ?? rawBirth?.Trim()
                    : null;
                int? gender = r.IsDBNull(6) ? null : r.GetInt32(6);
                if (gender is not (1 or 2)) gender = null;
                string[] aliases = SplitAliases(cleanAlias)
                    .Where(a => !ActorNameSanitizer.IsGenericShortAliasToken(a))
                    .ToArray();
                // Dirty UI strings and pure amateur role descriptions never participate in duplicate merging.
                // Exception: honorific handles (e.g. かんなさん -> 美咲かんな) that ALREADY resolved a confirmed
                // real BirthDate or real non-generic Alias are allowed so they can merge into their canonical actress.
                bool hasConfirmedIdentity = !string.IsNullOrWhiteSpace(validBirth) || aliases.Length > 0;
                bool skipAmateur = ActorNameSanitizer.IsAmateurPersonaName(name)
                    && !(ActorNameSanitizer.IsHonorificAmateurHandle(name) && hasConfirmedIdentity);
                if (ActorNameSanitizer.IsDirtyUiActorName(name) || skipAmateur)
                    continue;
                var aliasCanon = new HashSet<string>(aliases.Select(CanonicalKey).Where(k => k.Length >= 2), StringComparer.Ordinal);
                // Extract parenthetical inner stage names from compound names like "美谷朱音（美谷朱里）"
                // so they can also match standalone cards named "美谷朱里" (when safe & zero birthday conflict).
                foreach (string innerAlias in ExtractParentheticalInnerNames(name)) {
                    string innerKey = CanonicalKey(innerAlias);
                    if (innerKey.Length >= 2 && !ActorNameSanitizer.IsGenericShortAliasToken(innerAlias))
                        aliasCanon.Add(innerKey);
                }
                string? imageUrl = hasImageAssets || !string.IsNullOrEmpty(prefix)
                    ? $"{prefix}/api/actors/{id}/image?variant=thumbnail"
                    : null;
                actors.Add(new(id, name, cleanAlias, count, categoryId, imageUrl, CanonicalKey(name), DuplicateGroupingCoreKey(name), aliases, aliasCanon, validBirth, gender));
            }
        }

        int n = actors.Count;
        if (n < 2) return [];

        // Track component-level BirthDate & Gender sets so transitive Union-Find (A(1994)-B(null)-C(2000))
        // can NEVER chain two people with contradicting birthdays or genders into one group.
        int[] parent = Enumerable.Range(0, n).ToArray();
        var compBirths = new HashSet<string>[n];
        var compGenders = new HashSet<int>[n];
        for (int i = 0; i < n; i++) {
            compBirths[i] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (actors[i].ValidBirthDate is string bd) compBirths[i].Add(bd);
            compGenders[i] = [];
            if (actors[i].Gender is int g) compGenders[i].Add(g);
        }

        int Find(int x) => parent[x] == x ? x : (parent[x] = Find(parent[x]));
        bool CanUnionWithoutConflict(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra == rb) return true;
            if (compBirths[ra].Count > 0 && compBirths[rb].Count > 0) {
                foreach (string ba in compBirths[ra]) {
                    foreach (string bb in compBirths[rb]) {
                        if (!string.Equals(ba, bb, StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                }
            }
            if (compGenders[ra].Count > 0 && compGenders[rb].Count > 0) {
                foreach (int ga in compGenders[ra]) {
                    foreach (int gb in compGenders[rb]) {
                        if (ga != gb) return false;
                    }
                }
            }
            return true;
        }
        bool TryUnion(int a, int b)
        {
            if (!CanUnionWithoutConflict(a, b)) return false;
            int ra = Find(a), rb = Find(b);
            if (ra == rb) return true;
            parent[rb] = ra;
            compBirths[ra].UnionWith(compBirths[rb]);
            compGenders[ra].UnionWith(compGenders[rb]);
            return true;
        }

        var highEdgeReasons = new Dictionary<long, HashSet<string>>();
        var lowCandidatePairs = new List<(int I, int J, string Reason)>();
        var lowPairSeen = new HashSet<long>();
        static long EdgeKey(int a, int b) => ((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b);
        void AddHighEdge(int i, int j, string reason)
        {
            if (i == j) return;
            if (!TryUnion(i, j)) return;
            long key = EdgeKey(i, j);
            if (!highEdgeReasons.TryGetValue(key, out var set)) highEdgeReasons[key] = set = new(StringComparer.Ordinal);
            set.Add(reason);
        }
        void RecordLowCandidate(int i, int j, string reason)
        {
            if (i == j) return;
            long key = EdgeKey(i, j);
            if (lowPairSeen.Add(key))
                lowCandidatePairs.Add((i, j, reason));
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

            if (!CanUnionWithoutConflict(i, j))
                return;

            bool aUltraShort = ActorNameSanitizer.IsUltraShortGenericName(a.Name, a.NameCanon);
            bool bUltraShort = ActorNameSanitizer.IsUltraShortGenericName(b.Name, b.NameCanon);
            bool aShortKana = ActorNameSanitizer.IsShortPureKanaName(a.Name, a.NameCanon) || ActorNameSanitizer.IsShortPureKanaName(a.CoreKey, a.CoreKey);
            bool bShortKana = ActorNameSanitizer.IsShortPureKanaName(b.Name, b.NameCanon) || ActorNameSanitizer.IsShortPureKanaName(b.CoreKey, b.CoreKey);

            bool exactName = a.NameCanon.Length >= 2 && a.NameCanon == b.NameCanon;
            if (exactName)
                AddHighEdge(i, j, "规范化名称完全一致");

            // Stripped-core match is high confidence ONLY when neither side is an ultra-short/generic placeholder
            // or a 1-3 char pure-kana given-name bucket (prevents "ほのか" + "ほのか (22)" or "あい" + "あい（新人）" from auto-merging).
            bool safeCoreMatch = !aUltraShort && !bUltraShort && !aShortKana && !bShortKana
                && !IsGenericOrPlaceholderActorToken(a.Name, a.CoreKey)
                && !IsGenericOrPlaceholderActorToken(b.Name, b.CoreKey)
                && a.CoreKey.Length >= 2 && a.CoreKey == b.CoreKey;
            if (safeCoreMatch && !exactName)
                AddHighEdge(i, j, "去除括号或后缀后核心名相同");

            bool aPolluted = IsLikelyPollutedAliasSet(a.Name, a.NameCanon, a.Aliases);
            bool bPolluted = IsLikelyPollutedAliasSet(b.Name, b.NameCanon, b.Aliases);
            bool aSafeFull = IsSafeFullActorNameForGlobalAlias(a.Name, a.NameCanon);
            bool bSafeFull = IsSafeFullActorNameForGlobalAlias(b.Name, b.NameCanon);

            bool mutualAlias = !aPolluted && !bPolluted
                && !aUltraShort && !bUltraShort && !aShortKana && !bShortKana
                && (aSafeFull || bSafeFull)
                && b.NameCanon.Length >= 2 && a.AliasCanonSet.Contains(b.NameCanon)
                && a.NameCanon.Length >= 2 && b.AliasCanonSet.Contains(a.NameCanon);
            if (mutualAlias)
                AddHighEdge(i, j, "双方别名互相指向");

            if (!exactName && !safeCoreMatch && !mutualAlias && !aPolluted && !bPolluted && !aUltraShort && !bUltraShort && !aShortKana && !bShortKana) {
                // 常见重复：一边刮过资料带别名、另一边从未刮过（别名为空）。仅在对方是完整名时低置信度提示，
                // 避免把 Mina / TINA / しおん 之类短昵称误合并；且绝不并入高置信分组继承 HighConfidence。
                bool aPointsToB = aSafeFull
                    && b.NameCanon.Length >= 2
                    && a.AliasCanonSet.Contains(b.NameCanon)
                    && b.AliasCanonSet.Count == 0
                    && IsFullActorNameForOneWayAlias(b.Name, b.NameCanon);
                bool bPointsToA = bSafeFull
                    && a.NameCanon.Length >= 2
                    && b.AliasCanonSet.Contains(a.NameCanon)
                    && a.AliasCanonSet.Count == 0
                    && IsFullActorNameForOneWayAlias(a.Name, a.NameCanon);
                if (aPointsToB || bPointsToA)
                    RecordLowCandidate(i, j, "单向别名指向待确认");
            }
        }

        void LinkBucket(List<int> bucket)
        {
            if (bucket.Count < 2) return;
            int cap = Math.Min(bucket.Count, 120);
            for (int a = 0; a < cap; a++)
                for (int b = a + 1; b < cap; b++)
                    LinkPair(bucket[a], bucket[b]);
            for (int b = cap; b < bucket.Count; b++)
                LinkPair(bucket[0], bucket[b]);
        }

        foreach (List<int> bucket in canonBuckets.Values) LinkBucket(bucket);
        foreach (List<int> bucket in coreBuckets.Values) LinkBucket(bucket);

        // Pass 1.5: Conservative legacy 5-char truncation detector (low confidence, never auto-checked).
        // Older scrapers/imports truncated 6+ char actress names to exactly 5 chars
        // (e.g. "高橋しょう" -> "高橋しょう子", "美ノ嶋めぐ" -> "美ノ嶋めぐり", "キャシー・" -> "キャシー・デルシア",
        //  "めぐり（藤" -> "めぐり"). Only pair with longer names when there is zero birthday/gender conflict.
        for (int i = 0; i < n; i++) {
            DuplicateActorNode shortNode = actors[i];
            if (shortNode.Name.Length != 5) continue;
            if (ActorNameSanitizer.IsUltraShortGenericName(shortNode.Name, shortNode.NameCanon)) continue;
            bool unclosedParen = HasUnclosedOpenParen(shortNode.Name);
            string? unclosedOuter = unclosedParen ? ExtractBeforeOpenParen(shortNode.Name) : null;
            string? unclosedOuterCanon = string.IsNullOrWhiteSpace(unclosedOuter) ? null : CanonicalKey(unclosedOuter);
            string? unclosedInnerPrefix = unclosedParen ? ExtractAfterOpenParen(shortNode.Name) : null;

            int bestMatch = -1;
            long bestMovies = -1;
            int matchCount = 0;
            for (int j = 0; j < n; j++) {
                if (i == j) continue;
                DuplicateActorNode longNode = actors[j];
                if (!CanUnionWithoutConflict(i, j)) continue;
                bool isDirectPrefix = longNode.Name.Length >= 6
                    && !HasUnclosedOpenParen(longNode.Name)
                    && longNode.Name.StartsWith(shortNode.Name, StringComparison.OrdinalIgnoreCase);
                bool isUnclosedParenMatch = false;
                if (!isDirectPrefix && unclosedOuterCanon is { Length: >= 2 } && !HasUnclosedOpenParen(longNode.Name)) {
                    bool outerMatches = longNode.NameCanon == unclosedOuterCanon || longNode.CoreKey == unclosedOuterCanon;
                    bool innerCompatible = string.IsNullOrWhiteSpace(unclosedInnerPrefix)
                        || longNode.Name.Contains(unclosedInnerPrefix, StringComparison.OrdinalIgnoreCase)
                        || (longNode.Alias?.Contains(unclosedInnerPrefix, StringComparison.OrdinalIgnoreCase) ?? false)
                        || longNode.NameCanon == unclosedOuterCanon;
                    isUnclosedParenMatch = outerMatches && innerCompatible;
                }
                if (!isDirectPrefix && !isUnclosedParenMatch) continue;
                matchCount++;
                if (longNode.MovieCount > bestMovies) {
                    bestMovies = longNode.MovieCount;
                    bestMatch = j;
                }
            }
            if (matchCount == 1 && bestMatch >= 0) {
                RecordLowCandidate(i, bestMatch, "历史5字截断待确认");
            }
        }

        var highComponents = new Dictionary<int, List<int>>();
        for (int i = 0; i < n; i++) {
            int rootId = Find(i);
            if (!highComponents.TryGetValue(rootId, out var list)) highComponents[rootId] = list = [];
            list.Add(i);
        }

        var inHighGroup = new HashSet<int>();
        var groups = new List<ActorDuplicateGroupDto>();

        ActorDuplicateGroupDto BuildGroupDto(List<int> indices, IReadOnlyList<string> reasons, bool high)
        {
            List<DuplicateActorNode> members = indices.Select(idx => actors[idx]).ToList();
            bool IsProperTruncatedPrefixOfAnother(DuplicateActorNode candidate) =>
                candidate.Name.Length == 5
                && members.Any(other => other.Id != candidate.Id
                    && other.Name.Length >= 6
                    && !HasAnnotationBrackets(other.Name)
                    && other.Name.StartsWith(candidate.Name, StringComparison.OrdinalIgnoreCase));
            DuplicateActorNode suggested = members
                .OrderBy(candidate => IsTruncatedOrMalformedName(candidate.Name) || IsProperTruncatedPrefixOfAnother(candidate) ? 1 : 0)
                .ThenBy(candidate => ActorNameSanitizer.IsHonorificAmateurHandle(candidate.Name) ? 1 : 0)
                .ThenBy(candidate => HasAnnotationBrackets(candidate.Name) ? 1 : 0)
                .ThenByDescending(candidate => candidate.MovieCount)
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

            return new(
                string.Join(',', orderedMembers.Select(m => m.Id)),
                suggested.Name,
                reasons.Count > 0 ? string.Join("；", reasons) : "疑似重复演员",
                high,
                orderedMembers);
        }

        foreach (List<int> indices in highComponents.Values) {
            if (indices.Count < 2) continue;
            foreach (int idx in indices) inHighGroup.Add(idx);
            var reasons = new List<string>();
            for (int a = 0; a < indices.Count; a++) {
                for (int b = a + 1; b < indices.Count; b++) {
                    long key = EdgeKey(indices[a], indices[b]);
                    if (highEdgeReasons.TryGetValue(key, out var set)) {
                        foreach (string r in set)
                            if (!reasons.Contains(r)) reasons.Add(r);
                    }
                }
            }
            groups.Add(BuildGroupDto(indices, reasons, high: true));
        }

        // Pass 2: Emit low-confidence one-way alias pairs strictly outside high-confidence groups
        // so low-confidence pairs never get promoted to HighConfidence or dragged into auto-merge.
        var usedInLowGroup = new HashSet<int>();
        foreach (var (i, j, reason) in lowCandidatePairs) {
            if (inHighGroup.Contains(i) || inHighGroup.Contains(j)) continue;
            if (usedInLowGroup.Contains(i) || usedInLowGroup.Contains(j)) continue;
            if (!CanUnionWithoutConflict(i, j)) continue;
            usedInLowGroup.Add(i);
            usedInLowGroup.Add(j);
            groups.Add(BuildGroupDto([i, j], [reason], high: false));
        }

        return groups
            .OrderByDescending(g => g.HighConfidence)
            .ThenByDescending(g => g.Actors.Sum(a => a.MovieCount))
            .ThenBy(g => g.SuggestedTargetName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool HasUnclosedOpenParen(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        int openFull = name.IndexOf('（');
        if (openFull >= 0 && name.IndexOf('）', openFull + 1) < 0) return true;
        int openHalf = name.IndexOf('(');
        if (openHalf >= 0 && name.IndexOf(')', openHalf + 1) < 0) return true;
        return false;
    }

    private static string? ExtractBeforeOpenParen(string name)
    {
        int idx = name.IndexOfAny(['（', '(']);
        return idx > 0 ? name[..idx].Trim() : null;
    }

    private static string? ExtractAfterOpenParen(string name)
    {
        int idx = name.IndexOfAny(['（', '(']);
        return idx >= 0 && idx + 1 < name.Length ? name[(idx + 1)..].Trim() : null;
    }

    private static bool IsTruncatedOrMalformedName(string name) =>
        HasUnclosedOpenParen(name) || name.EndsWith('・') || name.EndsWith('･');

    private static IEnumerable<string> ExtractParentheticalInnerNames(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) yield break;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(name, @"[（(]\s*([^（）()]+?)\s*[）)]")) {
            string inner = m.Groups[1].Value.Trim();
            foreach (string part in SplitAliases(inner)) {
                if (part.Length >= 2 && !ActorNameSanitizer.IsDirtyUiActorName(part) && !ActorNameSanitizer.IsAmateurPersonaName(part))
                    yield return part;
            }
        }
    }

    public async Task<IReadOnlyList<LibraryFolderOptionDto>> ListLibraryFoldersAsync(
        string? query = null, int limit = 200, CancellationToken token = default)
    {
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType");
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder");
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar");
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);

        var libraryRoots = new Dictionary<long, List<string>>();
        if (await SqlitePriority.TableExistsAsync(connection, "LibraryFolders", token)) {
            await using var lfCmd = connection.CreateCommand();
            lfCmd.CommandText = "SELECT LibraryId, FolderPath FROM LibraryFolders WHERE trim(COALESCE(FolderPath,''))<>''";
            await using var r = await lfCmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                long libId = r.GetInt64(0);
                string norm = NormalizeFolderComparable(r.GetString(1));
                if (norm.Length == 0) continue;
                if (!libraryRoots.TryGetValue(libId, out var list)) libraryRoots[libId] = list = [];
                list.Add(norm);
            }
        }
        if (await ColumnExistsAsync(connection, "Libraries", "RemoteRootPath")) {
            await using var rrCmd = connection.CreateCommand();
            rrCmd.CommandText = "SELECT Id, RemoteRootPath FROM Libraries WHERE trim(COALESCE(RemoteRootPath,''))<>''";
            await using var r = await rrCmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                long libId = r.GetInt64(0);
                string norm = NormalizeFolderComparable(r.GetString(1));
                if (norm.Length == 0) continue;
                if (!libraryRoots.TryGetValue(libId, out var list)) libraryRoots[libId] = list = [];
                if (!list.Contains(norm, StringComparer.OrdinalIgnoreCase))
                    list.Add(norm);
            }
        }

        var folderMovies = new Dictionary<(long LibId, string NormPath), (string LibName, string LibType, string RawPath, HashSet<long> MovieIds)>();
        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = $"""
                SELECT mf.LibraryId, COALESCE(l.Name,'媒体库'), {libTypeExpr}, mf.MovieId, mf.FilePath
                  FROM MediaFiles mf
                  JOIN Libraries l ON l.Id=mf.LibraryId
                 WHERE trim(COALESCE(mf.FilePath,''))<>''
                """;
            await using var r = await cmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                long libId = r.GetInt64(0);
                string libName = r.GetString(1);
                string libType = r.GetString(2);
                long movieId = r.GetInt64(3);
                string filePath = r.GetString(4);
                string? rawDir = ExtractDirectoryPart(filePath);
                if (string.IsNullOrWhiteSpace(rawDir)) continue;
                string normDir = NormalizeFolderComparable(rawDir);
                if (normDir.Length == 0) continue;
                var key = (libId, normDir);
                if (!folderMovies.TryGetValue(key, out var entry)) {
                    folderMovies[key] = entry = (libName, libType, rawDir, new HashSet<long>());
                }
                entry.MovieIds.Add(movieId);
            }
        }

        string q = (query ?? "").Trim();
        var results = new List<LibraryFolderOptionDto>(folderMovies.Count);
        foreach (var ((libId, normPath), entry) in folderMovies) {
            string relative = entry.RawPath;
            if (libraryRoots.TryGetValue(libId, out var roots)) {
                string? bestRoot = roots
                    .Where(root => IsSameOrSubPath(normPath, root))
                    .OrderByDescending(root => root.Length)
                    .FirstOrDefault();
                if (bestRoot is not null) {
                    string rel = normPath.Length == bestRoot.Length ? "" : normPath[bestRoot.Length..].TrimStart('/');
                    relative = rel.Length == 0 ? entry.LibName : $"{entry.LibName} / {rel}";
                } else {
                    relative = $"{entry.LibName} / {entry.RawPath}";
                }
            } else {
                relative = $"{entry.LibName} / {entry.RawPath}";
            }
            if (q.Length > 0
                && !relative.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !entry.RawPath.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            results.Add(new(libId, entry.LibName, entry.LibType, entry.RawPath, relative, entry.MovieIds.Count));
        }

        int cap = Math.Clamp(limit, 10, 500);
        return results
            .OrderByDescending(x => x.MovieCount)
            .ThenBy(x => x.DisplayPath, StringComparer.OrdinalIgnoreCase)
            .Take(cap)
            .ToArray();
    }

    public Task<ActorLinkFoldersResultDto> LinkActorToFoldersAsync(
        long actorId, IReadOnlyList<string> folderPaths, CancellationToken token = default) =>
        LinkActorToFoldersAsync(actorId, folderPaths, null, token);

    public async Task<ActorLinkFoldersResultDto> LinkActorToFoldersAsync(
        long actorId,
        IReadOnlyList<string>? folderPaths,
        IReadOnlyList<ActorFolderBindingInput>? folders,
        CancellationToken token = default)
    {
        if (actorId <= 0) throw new ArgumentException("无效的演员 ID。");
        ActorFolderBindingInput[] bindings = NormalizeFolderBindingInputs(folders, folderPaths);
        if (bindings.Length == 0)
            return new(actorId, 0, 0, null, "未选择需要关联的文件夹。");

        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        if (await ScalarAsync(connection, tx, "SELECT COUNT(*) FROM Actors WHERE Id=$id AND Id>0", ("$id", actorId)) == 0)
            throw new KeyNotFoundException("演员不存在。");

        long[] movieIds = await ResolveMovieIdsInValidatedLibraryFoldersAsync(connection, tx, bindings);
        string now = Now();
        int linked = await LinkMoviesToActorAsync(
            connection, tx, actorId, movieIds, now,
            respectManualActorsLock: false, markManualLock: true);
        long? auditId = linked > 0
            ? await AuditAsync(connection, tx, "ActorLinkFolders", "Actor", actorId, null,
                new { Folders = bindings, LinkedCount = linked })
            : null;
        await tx.CommitAsync(token);
        if (linked > 0) LibraryCacheVersion.BumpMetadata(databasePath);
        string msg = linked > 0
            ? $"已从所选 {bindings.Length} 个媒体库文件夹关联 {linked} 部影片。"
            : $"所选文件夹内共有 {movieIds.Length} 部影片，均已关联过该演员。";
        return new(actorId, linked, bindings.Length, auditId, msg);
    }

    private static ActorFolderBindingInput[] NormalizeFolderBindingInputs(
        IReadOnlyList<ActorFolderBindingInput>? folders,
        IReadOnlyList<string>? legacyFolderPaths)
    {
        // Prefer structured (LibraryId, FolderPath) bindings when supplied so multi-cloud
        // libraries sharing identical remote paths never cross-link; fall back to legacy FolderPaths.
        IEnumerable<ActorFolderBindingInput> source = folders is { Count: > 0 }
            ? folders
            : (legacyFolderPaths ?? []).Select(p => new ActorFolderBindingInput(null, p));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ActorFolderBindingInput>();
        foreach (ActorFolderBindingInput item in source) {
            string path = (item.FolderPath ?? "").Trim();
            if (path.Length == 0) continue;
            long? libId = item.LibraryId is > 0 ? item.LibraryId : null;
            string dedupKey = $"{libId?.ToString() ?? "*"}\0{path}";
            if (seen.Add(dedupKey))
                result.Add(new ActorFolderBindingInput(libId, path));
        }
        return result.ToArray();
    }

    private async Task<long[]> ResolveMovieIdsInValidatedLibraryFoldersAsync(
        SqliteConnection connection, SqliteTransaction tx, IReadOnlyList<ActorFolderBindingInput> rawBindings)
    {
        var normalizedInputs = new List<(long? LibraryId, string NormPath)>();
        foreach (ActorFolderBindingInput raw in rawBindings) {
            string trimmed = (raw.FolderPath ?? "").Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.Contains("..", StringComparison.Ordinal))
                throw new ArgumentException("文件夹路径不允许包含上级目录跳转（..）。");
            string norm = NormalizeFolderComparable(trimmed);
            if (norm.Length == 0 || norm.Contains("..", StringComparison.Ordinal))
                throw new ArgumentException("文件夹路径无效。");
            long? libId = raw.LibraryId is > 0 ? raw.LibraryId : null;
            normalizedInputs.Add((libId, norm));
        }
        if (normalizedInputs.Count == 0) return [];

        // Collect all authorized library roots from LibraryFolders + Libraries.RemoteRootPath.
        var allowedRoots = new List<(long LibraryId, string NormRoot)>();
        if (await SqlitePriority.TableExistsAsync(connection, "LibraryFolders", transaction: tx)) {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT LibraryId, FolderPath FROM LibraryFolders WHERE trim(COALESCE(FolderPath,''))<>''";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                string norm = NormalizeFolderComparable(r.GetString(1));
                if (norm.Length > 0) allowedRoots.Add((r.GetInt64(0), norm));
            }
        }
        if (await ColumnExistsAsync(connection, "Libraries", "RemoteRootPath", tx)) {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT Id, RemoteRootPath FROM Libraries WHERE trim(COALESCE(RemoteRootPath,''))<>''";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                string norm = NormalizeFolderComparable(r.GetString(1));
                if (norm.Length > 0) allowedRoots.Add((r.GetInt64(0), norm));
            }
        }

        // Scan MediaFiles once with LibraryId to validate folders and collect matching MovieIds.
        var allMediaFiles = new List<(long LibraryId, long MovieId, string NormDir)>();
        await using (var cmd = connection.CreateCommand()) {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT COALESCE(LibraryId,0), MovieId, FilePath FROM MediaFiles WHERE trim(COALESCE(FilePath,''))<>''";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                string? dir = ExtractDirectoryPart(r.GetString(2));
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string normDir = NormalizeFolderComparable(dir);
                if (normDir.Length > 0) allMediaFiles.Add((r.GetInt64(0), r.GetInt64(1), normDir));
            }
        }

        foreach (var (libId, target) in normalizedInputs) {
            bool insideConfiguredRoot = allowedRoots.Any(root =>
                (libId is null || root.LibraryId == libId.Value) && IsSameOrSubPath(target, root.NormRoot));
            bool matchesExistingMediaDir = allMediaFiles.Any(mf =>
                (libId is null || mf.LibraryId == libId.Value) && IsSameOrSubPath(mf.NormDir, target));
            if (!insideConfiguredRoot && !matchesExistingMediaDir)
                throw new ArgumentException($"所选文件夹「{target}」不在已添加的媒体库内，请选择媒体库内的文件夹。");
        }

        // Deduplicate nested paths within the same LibraryId scope (e.g. (1,/a) and (1,/a/b) -> keep (1,/a)).
        var minimalFolders = normalizedInputs
            .OrderBy(p => p.NormPath.Length)
            .Aggregate(new List<(long? LibraryId, string NormPath)>(), (acc, item) => {
                if (!acc.Any(existing =>
                        (existing.LibraryId is null || existing.LibraryId == item.LibraryId)
                        && IsSameOrSubPath(item.NormPath, existing.NormPath)))
                    acc.Add(item);
                return acc;
            });

        var matchedMovieIds = new HashSet<long>();
        foreach (var (libId, movieId, normDir) in allMediaFiles) {
            if (minimalFolders.Any(folder =>
                    (folder.LibraryId is null || folder.LibraryId.Value == libId)
                    && IsSameOrSubPath(normDir, folder.NormPath)))
                matchedMovieIds.Add(movieId);
        }
        return matchedMovieIds.ToArray();
    }

    private static string? ExtractDirectoryPart(string filePath)
    {
        string trimmed = (filePath ?? "").Trim();
        int idx = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        if (idx <= 0) return null;
        return trimmed[..idx];
    }

    private static string NormalizeFolderComparable(string rawPath)
    {
        string replaced = (rawPath ?? "").Trim().Replace('\\', '/');
        while (replaced.Contains("//", StringComparison.Ordinal))
            replaced = replaced.Replace("//", "/", StringComparison.Ordinal);
        if (replaced.Length > 1)
            replaced = replaced.TrimEnd('/');
        return replaced;
    }

    private static bool IsSameOrSubPath(string candidate, string root)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(root)) return false;
        // Case-insensitive when Windows drive path (e.g. D:/...) or running on Windows;
        // case-sensitive on POSIX Linux paths.
        bool ignoreCase = OperatingSystem.IsWindows()
            || (root.Length >= 2 && root[1] == ':')
            || (candidate.Length >= 2 && candidate[1] == ':');
        StringComparison cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(candidate, root, cmp)) return true;
        string prefix = root == "/" ? "/" : root + "/";
        return candidate.StartsWith(prefix, cmp);
    }

    public async Task<ActorLinkMatchedResult> LinkMatchedMoviesAsync(long actorId)
    {
        await using var connection = await OpenAsync();
        await EnsureSchemaReadyAsync(connection);
        string? name = null;
        string? alias = null;
        string source = "Scraper";
        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = "SELECT Name, COALESCE(Alias,''), COALESCE(Source,'Scraper') FROM Actors WHERE Id=$id AND Id>0";
            cmd.Parameters.AddWithValueSafe("$id", actorId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) {
                name = r.GetString(0).Trim();
                alias = r.GetString(1);
                source = r.GetString(2);
            }
        }
        if (string.IsNullOrWhiteSpace(name))
            throw new KeyNotFoundException("演员不存在。");

        await using var tx = await connection.BeginTransactionAsync();
        var sqlTx = (SqliteTransaction)tx;
        bool isScrapedStandard = !string.Equals(source, "User", StringComparison.OrdinalIgnoreCase)
            && await HasStandardCodedMoviesAsync(connection, sqlTx, actorId);
        string[] rawAliases = SplitAliases(alias);
        // For Standard-library scraped Japanese actresses, never blast Romaji/English aliases across uncoded Western libraries.
        string[] safeAliases = isScrapedStandard
            ? rawAliases.Where(a => HasCjkChar(a) && ActorNameSanitizer.IsSafeTokenForUncodedMatch(a)).ToArray()
            : rawAliases;

        IReadOnlyList<long> matchedIds = await FindMatchedMovieIdsForActorAsync(
            connection, sqlTx, name, safeAliases);
        int linked = await LinkMoviesToActorAsync(
            connection, sqlTx, actorId, matchedIds, Now(),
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

        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder");
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar");
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType");
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);

        var actors = new List<(long Id, string Name, string[] Tokens, HashSet<string> TokenCores, string? ShortBracketPrimary)>();
        await using (var cmd = connection.CreateCommand()) {
            // Skip historically misclassified Standard-library actresses (who have Standard coded movies & no non-Standard movies)
            // and filter every token strictly with IsSafeTokenForUncodedMatch so short English/Romaji words never match Western videos.
            cmd.CommandText = $"""
                SELECT a.Id, a.Name, COALESCE(a.Alias,''),
                       EXISTS(
                           SELECT 1 FROM MovieActors ma
                             JOIN Movies m ON m.Id=ma.MovieId
                             JOIN MediaFiles mf ON mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
                             JOIN Libraries l ON l.Id=mf.LibraryId AND COALESCE(l.IsEnabled,1)=1
                            WHERE ma.ActorId=a.Id AND {libTypeExpr}='Standard' AND COALESCE(trim(m.Code),'')<>''
                       ) AS HasStd
                  FROM Actors a
                 WHERE a.Id>0 AND a.Source='User'
                 ORDER BY a.Id
                """;
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                long id = r.GetInt64(0);
                string actorName = r.GetString(1).Trim();
                string[] aliases = SplitAliases(r.GetString(2));
                bool hasStd = !r.IsDBNull(3) && r.GetInt64(3) == 1;
                string nameCanon = CanonicalKey(actorName);
                if (IsLikelyPollutedAliasSet(actorName, nameCanon, aliases))
                    aliases = [];
                // If an actor has Standard coded Japanese movies, restrict matching to safe CJK tokens only (never ASCII Romaji).
                IEnumerable<string> candidateTokens = hasStd && HasCjkChar(actorName)
                    ? new[] { actorName }.Concat(aliases.Where(HasCjkChar))
                    : new[] { actorName }.Concat(aliases);
                string[] tokens = candidateTokens
                    .Select(t => t.Trim())
                    .Where(ActorNameSanitizer.IsSafeTokenForUncodedMatch)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                string? shortBracketPrimary = !hasStd && ActorNameSanitizer.IsSafeShortAsciiPrimaryToken(actorName)
                    ? actorName
                    : null;
                if (tokens.Length == 0 && shortBracketPrimary is null) continue;
                var tokenCores = new HashSet<string>(
                    tokens.Where(t => !t.All(ch => ch < 128) || t.Length >= 5).Select(CoreKey).Where(k => k.Length >= 2),
                    StringComparer.Ordinal);
                actors.Add((id, actorName, tokens, tokenCores, shortBracketPrimary));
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

        var pendingByActor = new Dictionary<long, List<long>>();
        await using (var movieCmd = connection.CreateCommand()) {
            movieCmd.CommandText = $"""
                SELECT m.Id, COALESCE(m.Title,''), COALESCE(f.FilePath,''), COALESCE(f.LibraryId,0), {libTypeExpr}
                  FROM Movies m
                  JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                  JOIN Libraries l ON l.Id=f.LibraryId AND COALESCE(l.IsEnabled,1)=1
                 WHERE (trim(COALESCE(m.Code,''))='' OR {libTypeExpr} IN ('Folder','Local'))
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
                    if (!MatchesMovieForActor(stem, fileStem, folderCand, dirSegments, actor.Tokens, actor.TokenCores, actor.ShortBracketPrimary)) continue;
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
        if (!ActorNameSanitizer.IsSafeTokenForUncodedMatch(candidate)) return null;
        string candCanon = CanonicalKey(candidate);
        if (candCanon.Length == 0) return null;
        string candCore = CoreKey(candidate);
        bool candIsSafeFull = IsSafeFullActorNameForGlobalAlias(candidate, candCanon);

        // 1. Exact canonical primary name match on User custom actors first.
        ExistingActorEntry? byUserExact = existingActors.FirstOrDefault(a => a.IsUser && a.NameCanon == candCanon);
        if (byUserExact is not null) return byUserExact;

        // 2. Exact primary name match on scraped actors ONLY if candidate is a safe full name (prevents hijacking short Japanese cards).
        if (candIsSafeFull) {
            ExistingActorEntry? byScrapedExact = existingActors.FirstOrDefault(a => !a.IsUser && a.NameCanon == candCanon);
            if (byScrapedExact is not null) return byScrapedExact;
        }

        // 3. Alias match ONLY on User custom actors (and only when unambiguous and non-polluted).
        var userAliasMatches = existingActors
            .Where(a => a.IsUser && !IsLikelyPollutedAliasSet(a.Name, a.NameCanon, a.Aliases) && a.AliasCanonSet.Contains(candCanon))
            .ToList();
        if (userAliasMatches.Count == 1) return userAliasMatches[0];

        // 4. CoreKey match ONLY on User custom actors when candidate is non-short and unambiguous.
        if (candCore.Length >= 2 && !ActorNameSanitizer.IsUltraShortGenericName(candidate, candCore)) {
            var userCoreMatches = existingActors.Where(a => a.IsUser && a.CoreKey == candCore).ToList();
            if (userCoreMatches.Count == 1) return userCoreMatches[0];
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

    private static async Task<bool> HasStandardCodedMoviesAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        long actorId)
    {
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder", tx);
        bool hasIsReadOnly = await ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", tx);
        bool hasLibType = await ColumnExistsAsync(connection, "Libraries", "LibraryType", tx);
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
        long count = await ScalarAsync(connection, tx, $"""
            SELECT COUNT(*)
              FROM MovieActors ma
              JOIN Movies m ON m.Id=ma.MovieId
              JOIN MediaFiles mf ON mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
              JOIN Libraries l ON l.Id=mf.LibraryId AND COALESCE(l.IsEnabled,1)=1
             WHERE ma.ActorId=$actor AND {libTypeExpr}='Standard' AND COALESCE(trim(m.Code),'')<>''
            """, ("$actor", actorId));
        return count > 0;
    }

    internal static async Task<(long Id, string? Name, string? Source, string? Alias)> FindMatchingActorAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        string name,
        string? alias = null,
        bool restrictToUserOrSafeExact = false)
    {
        string nameCanon = CanonicalKey(name);
        string nameCore = CoreKey(name);
        bool nameIsSafeFull = IsSafeFullActorNameForGlobalAlias(name, nameCanon);
        bool nameIsUltraShort = ActorNameSanitizer.IsUltraShortGenericName(name, nameCanon);
        string[] incomingAliasCanons = SplitAliases(alias)
            .Where(a => IsSafeFullActorNameForGlobalAlias(a, CanonicalKey(a)))
            .Select(CanonicalKey)
            .Where(k => k.Length >= 2 && k != nameCanon)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var rows = new List<(long Id, string Name, string Source, string? Alias, string NameCanon, string Core, string[] Aliases, HashSet<string> AliasCanons)>();
        await using (var cmd = connection.CreateCommand()) {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT Id, Name, COALESCE(Source,'Scraper'), Alias FROM Actors WHERE Id>0 ORDER BY CASE WHEN Source='User' THEN 0 ELSE 1 END, Id";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                long id = r.GetInt64(0);
                string rowName = r.GetString(1);
                string source = r.GetString(2);
                string? rowAlias = r.IsDBNull(3) ? null : r.GetString(3);
                string[] aliasList = SplitAliases(rowAlias);
                var aliasSet = new HashSet<string>(
                    aliasList.Select(CanonicalKey).Where(k => k.Length > 0),
                    StringComparer.Ordinal);
                rows.Add((id, rowName, source, rowAlias, CanonicalKey(rowName), CoreKey(rowName), aliasList, aliasSet));
            }
        }

        // 1. Exact canonical primary name match (already ordered User-first)
        var exact = rows.FirstOrDefault(x => x.NameCanon == nameCanon
            && (!restrictToUserOrSafeExact || string.Equals(x.Source, "User", StringComparison.OrdinalIgnoreCase) || nameIsSafeFull));
        if (exact.Id > 0) return (exact.Id, exact.Name, exact.Source, exact.Alias);

        // 2. Incoming name matches an existing actor's alias — strictly require safe full name (or User custom actor with non-short token),
        //    non-polluted alias set, and unambiguous single match so short tokens ("Ai"/"You"/"あい") never hijack unrelated actresses.
        if (nameCanon.Length >= 2 && !nameIsUltraShort) {
            var aliasCandidates = rows.Where(x =>
                !IsLikelyPollutedAliasSet(x.Name, x.NameCanon, x.Aliases)
                && (string.Equals(x.Source, "User", StringComparison.OrdinalIgnoreCase)
                    ? (!ActorNameSanitizer.IsUltraShortGenericName(x.Name, x.NameCanon) && ActorNameSanitizer.IsSafeTokenForUncodedMatch(name))
                    : (!IsBlockedFromAliasHijack(x.Name, x.NameCanon) && !restrictToUserOrSafeExact && nameIsSafeFull))
                && x.AliasCanons.Contains(nameCanon))
                .ToList();
            if (aliasCandidates.Count == 1) {
                var hit = aliasCandidates[0];
                return (hit.Id, hit.Name, hit.Source, hit.Alias);
            }
        }

        // 3. Any safe full incoming alias points unambiguously to an existing actor's primary name
        if (incomingAliasCanons.Length > 0) {
            var incomingMatches = rows.Where(x =>
                incomingAliasCanons.Contains(x.NameCanon)
                && (!restrictToUserOrSafeExact || string.Equals(x.Source, "User", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (incomingMatches.Count == 1) {
                var hit = incomingMatches[0];
                return (hit.Id, hit.Name, hit.Source, hit.Alias);
            }
        }

        // 4. Normalized suffix-stripped core name matches an existing User actor unambiguously
        if (nameCore.Length >= 2 && !nameIsUltraShort) {
            var userCoreMatches = rows
                .Where(x => string.Equals(x.Source, "User", StringComparison.OrdinalIgnoreCase) && x.Core == nameCore)
                .ToList();
            if (userCoreMatches.Count == 1) {
                var hit = userCoreMatches[0];
                return (hit.Id, hit.Name, hit.Source, hit.Alias);
            }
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
        string existingCanon = CanonicalKey(existingName);
        bool existingBlockedFromAlias = IsLikelyPollutedAliasSet(existingName ?? string.Empty, existingCanon, SplitAliases(existingAlias))
            || IsBlockedFromAliasHijack(existingName, existingCanon);
        string existBaseRaw = existingName ?? string.Empty;
        string existBaseCanon = existingCanon;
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
        if (!existingBlockedFromAlias && (directCanons.Contains(incomingCanon) || expandedCanons.Contains(incomingCanon))) return true;

        if (TryExtractAnnotationParts(clean, out string incBaseRaw, out string incBaseCanon, out _)
            && incBaseCanon.Length >= 2
            && !IsGenericOrPlaceholderActorToken(incBaseRaw, incBaseCanon)) {
            if (string.Equals(incBaseCanon, existingCanon, StringComparison.Ordinal)
                || (canMatchExistBase && string.Equals(incBaseCanon, existBaseCanon, StringComparison.Ordinal))
                || (!existingBlockedFromAlias && (directCanons.Contains(incBaseCanon) || expandedCanons.Contains(incBaseCanon))))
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
                string[] aliasList = SplitAliases(alias);
                (HashSet<string> directAliasCanons, HashSet<string> expandedAliasCanons) = BuildAliasMatchSets(alias);
                rows.Add(new SyncActorRow(id, name, alias, nameCanon, baseNameRaw, baseNameCanon, hasBrackets,
                    aliasList, directAliasCanons, expandedAliasCanons));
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
                .Where(row => !IsBlockedFromAliasHijack(row.Name, row.NameCanon)
                    && !IsLikelyPollutedAliasSet(row.Name, row.NameCanon, row.Aliases)
                    && (row.DirectAliasCanons.Contains(incomingCanon) || row.ExpandedAliasCanons.Contains(incomingCanon)))
                .ToList();
            if (aliasMatches.Count == 1 && !HasInnerBracketContradiction(aliasMatches[0].Id)) return aliasMatches[0].Id;
            if (aliasMatches.Count >= 2) return 0;
        }

        if (incomingHasBrackets
            && IsSafeFullActorNameForGlobalAlias(incBaseRaw, incBaseCanon)
            && !string.Equals(incBaseCanon, incomingCanon, StringComparison.Ordinal)) {
            var baseAliasMatches = rows
                .Where(row => !IsBlockedFromAliasHijack(row.Name, row.NameCanon)
                    && !IsLikelyPollutedAliasSet(row.Name, row.NameCanon, row.Aliases)
                    && (row.DirectAliasCanons.Contains(incBaseCanon) || row.ExpandedAliasCanons.Contains(incBaseCanon)))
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
        string actorCanon = CanonicalKey(actorName);
        IReadOnlyList<string> effectiveAliases = IsLikelyPollutedAliasSet(actorName, actorCanon, aliases)
            ? []
            : aliases;
        string[] tokens = new[] { actorName }
            .Concat(effectiveAliases)
            .Select(t => t.Trim())
            .Where(ActorNameSanitizer.IsSafeTokenForUncodedMatch)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string? shortBracketPrimary = ActorNameSanitizer.IsSafeShortAsciiPrimaryToken(actorName) ? actorName.Trim() : null;
        if (tokens.Length == 0 && shortBracketPrimary is null) return [];

        var tokenCores = new HashSet<string>(
            tokens.Where(t => !t.All(ch => ch < 128) || t.Length >= 5).Select(CoreKey).Where(k => k.Length >= 2),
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
              JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
              JOIN Libraries l ON l.Id=f.LibraryId AND COALESCE(l.IsEnabled,1)=1
             WHERE (trim(COALESCE(m.Code,''))='' OR {libTypeExpr} IN ('Folder','Local'))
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

            if (MatchesMovieForActor(stem, fileStem, folderCand, dirSegments, tokens, tokenCores, shortBracketPrimary))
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
            // If library root is known and does not match, do not slice unrelated system mount directories.
            return [];
        }

        string[] allSegments = dirPart.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (allSegments.Length == 0) return [];
        // When library root is unknown (e.g. unit test fixtures without LibraryFolders), only inspect immediate parent folder.
        return [allSegments[^1]];
    }

    private static bool MatchesMovieForActor(
        string stem,
        string fileStem,
        string? folderCand,
        IReadOnlyList<string> dirSegments,
        IReadOnlyList<string> tokens,
        HashSet<string> tokenCores,
        string? shortBracketPrimary = null)
    {
        if (tokens.Any(token =>
            UncodedTitleCleaner.MatchesActorToken(stem, token)
            || (!string.IsNullOrEmpty(fileStem) && !string.Equals(fileStem, stem, StringComparison.OrdinalIgnoreCase) && UncodedTitleCleaner.MatchesActorToken(fileStem, token))
            || (!string.IsNullOrWhiteSpace(folderCand) && UncodedTitleCleaner.MatchesActorToken(folderCand, token))
            || dirSegments.Any(seg => UncodedTitleCleaner.MatchesActorToken(seg, token)))) {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(shortBracketPrimary)
            && (UncodedTitleCleaner.MatchesExplicitBracketOrExactToken(stem, shortBracketPrimary)
                || (!string.IsNullOrEmpty(fileStem) && !string.Equals(fileStem, stem, StringComparison.OrdinalIgnoreCase) && UncodedTitleCleaner.MatchesExplicitBracketOrExactToken(fileStem, shortBracketPrimary))
                || (!string.IsNullOrWhiteSpace(folderCand) && string.Equals(folderCand.Trim(), shortBracketPrimary, StringComparison.OrdinalIgnoreCase))
                || dirSegments.Any(seg => string.Equals(seg.Trim(), shortBracketPrimary, StringComparison.OrdinalIgnoreCase)))) {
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

    private string GrantEmptyClean(bool includeCustom, bool includeUserEdited, bool includeFavorites = false, bool includeMaleActors = false, bool includeDirtyNames = false, bool includeAmateurNames = false, bool includeShortKanaBuckets = false)
    {
        string token = Convert.ToHexString(Guid.NewGuid().ToByteArray());
        emptyCleanGrants[token] = new(includeCustom, includeUserEdited, DateTimeOffset.UtcNow.AddMinutes(10), includeFavorites, includeMaleActors, includeDirtyNames, includeAmateurNames, includeShortKanaBuckets);
        return token;
    }

    private void ConsumeEmptyClean(string token, bool includeCustom, bool includeUserEdited, bool includeFavorites = false, bool includeMaleActors = false, bool includeDirtyNames = false, bool includeAmateurNames = false, bool includeShortKanaBuckets = false)
    {
        if (string.IsNullOrWhiteSpace(token)
            || !emptyCleanGrants.TryRemove(token, out var grant)
            || grant.IncludeCustom != includeCustom
            || grant.IncludeUserEdited != includeUserEdited
            || grant.IncludeFavorites != includeFavorites
            || grant.IncludeMaleActors != includeMaleActors
            || grant.IncludeDirtyNames != includeDirtyNames
            || grant.IncludeAmateurNames != includeAmateurNames
            || grant.IncludeShortKanaBuckets != includeShortKanaBuckets
            || grant.ExpiresAt < DateTimeOffset.UtcNow) {
            throw new UnauthorizedAccessException("清理空演员确认令牌无效或已过期，请重新预览后再试。");
        }
    }

    private string GrantMislinkedUnlink()
    {
        string token = Convert.ToHexString(Guid.NewGuid().ToByteArray());
        mislinkedUnlinkGrants[token] = DateTimeOffset.UtcNow.AddMinutes(10);
        return token;
    }

    private void ConsumeMislinkedUnlink(string token)
    {
        if (string.IsNullOrWhiteSpace(token)
            || !mislinkedUnlinkGrants.TryRemove(token, out DateTimeOffset expiresAt)
            || expiresAt < DateTimeOffset.UtcNow) {
            throw new UnauthorizedAccessException("解除误关联确认令牌无效或已过期，请重新扫描后再试。");
        }
    }

    private string GrantPollutionRepair()
    {
        string token = Convert.ToHexString(Guid.NewGuid().ToByteArray());
        pollutionRepairGrants[token] = DateTimeOffset.UtcNow.AddMinutes(10);
        return token;
    }

    private void ConsumePollutionRepair(string token)
    {
        if (string.IsNullOrWhiteSpace(token)
            || !pollutionRepairGrants.TryRemove(token, out DateTimeOffset expiresAt)
            || expiresAt < DateTimeOffset.UtcNow) {
            throw new UnauthorizedAccessException("清理串并资料确认令牌无效或已过期，请重新扫描后再试。");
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
        string[] Aliases,
        HashSet<string> DirectAliasCanons,
        HashSet<string> ExpandedAliasCanons);
    private sealed record PreviewGrant(long ActorId, DateTimeOffset ExpiresAt);
    private sealed record EmptyCleanGrant(bool IncludeCustom, bool IncludeUserEdited, DateTimeOffset ExpiresAt, bool IncludeFavorites = false, bool IncludeMaleActors = false, bool IncludeDirtyNames = false, bool IncludeAmateurNames = false, bool IncludeShortKanaBuckets = false);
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
        string[] Aliases,
        HashSet<string> AliasCanonSet,
        string? ValidBirthDate = null,
        int? Gender = null);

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
