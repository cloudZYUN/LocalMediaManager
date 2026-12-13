using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record DuplicateDeleteGroupCommand(string GroupKey, long KeepMovieId, IReadOnlyList<long> CandidateMovieIds);
public sealed record DuplicateDeletePlanCommand(IReadOnlyList<DuplicateDeleteGroupCommand> Groups, string Mode = "permanent", bool DeleteDatabaseInfo = true);
public sealed record DuplicateDeleteExecuteRequest(IReadOnlyList<DuplicateDeleteGroupCommand> Groups, string Mode, bool DeleteDatabaseInfo,
    string ConfirmationToken, bool ConfirmOriginalMedia = false, int? ConfirmCount = null);
public sealed record DuplicateDeletePreview(SafeDeletePreview SafeDelete, IReadOnlyList<DuplicateMergePreview> Merges,
    bool CanExecute, string ConfirmationToken, IReadOnlyList<string> Warnings, IReadOnlyList<string> Blockers);
public sealed record DuplicateMergePreview(string GroupKey, long KeepMovieId, IReadOnlyList<long> DeleteMovieIds,
    bool FavoriteWillMerge, double? RatingToApply, bool RatingConflict, string? RatingConflictDetail,
    IReadOnlyList<string> TagsToMerge, long PlayCountToApply, string? LastPlayedAtToApply, bool NotesConflict,
    string? NotesConflictDetail, IReadOnlyList<string> Warnings);

public sealed class DuplicateOrganizerWorkflowService(string databasePath, SafeDeleteWorkflowService safeDelete)
{
    private readonly ConcurrentDictionary<string, (DuplicateDeletePreview Preview, DateTimeOffset Expires)> confirmations = new();

    public async Task<DuplicateDeletePreview> PreviewAsync(DuplicateDeletePlanCommand command, CancellationToken token = default)
    {
        if (!command.Mode.Equals("permanent", StringComparison.OrdinalIgnoreCase))
            throw new PlatformNotSupportedException("重复影片整理仅支持明确确认后的永久视频删除。旧版回收站和仅删资料模式不会先行合并用户数据；请更新客户端后重新预检。");
        if (!command.DeleteDatabaseInfo)
            throw new ArgumentException("重复影片永久删除必须同时删除候选资料库记录。");
        DuplicateDeleteGroupCommand[] groups = NormalizeGroups(command.Groups);
        long[] deleteIds = groups.SelectMany(group => group.CandidateMovieIds.Where(id => id != group.KeepMovieId)).Distinct().Order().ToArray();
        if (deleteIds.Length == 0) throw new ArgumentException("请选择至少 1 部待处理重复影片。");
        SafeDeletePreview safePreview = await safeDelete.PreviewAsync(new(deleteIds, "permanent", true), allowSharedVideoRetention: true, token);

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        List<DuplicateMergePreview> merges = await BuildMergePreviewsAsync(connection, groups, token);
        var blockers = new List<string>();
        foreach (DuplicateMergePreview merge in merges) {
            if (merge.RatingConflict) {
                string message = $"{merge.GroupKey}: 评分冲突，系统不会静默覆盖保留项已有评分。";
                blockers.Add(message);
            }
            if (merge.NotesConflict) {
                string message = $"{merge.GroupKey}: 用户备注冲突，系统不会静默合并不同备注。";
                blockers.Add(message);
            }
        }

        int willDeleteVideoCount = safePreview.Items.SelectMany(item => item.Files).Count(file => file.Kind == "Video" && file.WillDelete);
        int sharedVideoCount = safePreview.Items.SelectMany(item => item.Files).Count(file => file.Kind == "Video" && !file.WillDelete && file.Status == "Shared");
        string primaryWarning = sharedVideoCount > 0 && willDeleteVideoCount == 0
            ? "不会删除物理视频文件，仅清理多余资料库记录；保留磁盘原文件不动，并将收藏、评分、标签、播放记录与无冲突备注合并到保留影片。"
            : sharedVideoCount > 0
                ? $"确认后永久删除 {willDeleteVideoCount} 个独立视频文件；其余 {sharedVideoCount} 个与保留影片共享路径的条目不会删除物理视频文件，仅清理多余资料库记录。"
                : "确认后永久删除候选影片的全部已登记视频；图片、NFO 和缓存保留待孤立资源检查。";

        var warnings = new List<string> {
            primaryWarning,
            "执行前会校验一次性确认计划；重复范围或用户资料变化时需重新预览。",
            "每个成功删除的候选会在同一数据库事务中合并收藏、评分、标签、播放次数、最后播放时间和无冲突备注；冲突时保留候选资料等待处理。"
        };
        warnings.AddRange(safePreview.Warnings);
        string confirmationToken = Token(groups, safePreview, merges);
        var result = new DuplicateDeletePreview(safePreview, merges, blockers.Count == 0, confirmationToken, warnings, blockers);
        foreach (var stale in confirmations.Where(pair => pair.Value.Expires < DateTimeOffset.UtcNow).ToArray())
            confirmations.TryRemove(stale.Key, out _);
        confirmations[confirmationToken] = (result, DateTimeOffset.UtcNow.AddMinutes(15));
        return result;
    }

    public async Task<SafeDeleteLaunchResult> ExecuteAsync(DuplicateDeleteExecuteRequest request, CancellationToken token = default)
    {
        if (!request.Mode.Equals("permanent", StringComparison.OrdinalIgnoreCase))
            throw new PlatformNotSupportedException("旧版重复影片删除模式已停用，未合并或删除任何资料。请更新客户端并重新预检永久删除范围。");
        if (!confirmations.TryGetValue(request.ConfirmationToken, out var saved) || saved.Expires < DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException("重复删除确认已失效，请重新预览。");
        DuplicateDeletePreview preview = saved.Preview;
        DuplicateDeleteGroupCommand[] normalizedGroups = NormalizeGroups(request.Groups);
        VerifyToken(Token(normalizedGroups, preview.SafeDelete, preview.Merges), request.ConfirmationToken);
        if (request.ConfirmCount != preview.SafeDelete.MovieCount || !request.ConfirmOriginalMedia || !request.DeleteDatabaseInfo)
            throw new UnauthorizedAccessException("永久删除必须确认影片数量和原始视频不可恢复删除。");
        await using SqliteConnection check = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        List<DuplicateMergePreview> currentMerges = await BuildMergePreviewsAsync(check, normalizedGroups, token);
        foreach (DuplicateMergePreview current in currentMerges) {
            DuplicateMergePreview original = preview.Merges.Single(merge => merge.GroupKey == current.GroupKey);
            if (JsonSerializer.Serialize(current) != JsonSerializer.Serialize(original))
                throw new InvalidOperationException("重复影片用户资料已变化，请重新预览。");
        }
        VerifyToken(preview.ConfirmationToken, request.ConfirmationToken);
        if (!preview.CanExecute) throw new InvalidOperationException("重复处理预览存在阻塞项，请重新预览后再执行。");

        long[] deleteIds = preview.Merges.SelectMany(merge => merge.DeleteMovieIds).Distinct().Order().ToArray();
        if (!confirmations.TryRemove(request.ConfirmationToken, out _))
            throw new UnauthorizedAccessException("该重复删除计划已提交，请检查任务中心。");
        DuplicateMergeItemPlan[] plans = preview.Merges.SelectMany(merge => merge.DeleteMovieIds.Select(id =>
            new DuplicateMergeItemPlan(merge.GroupKey, merge.KeepMovieId, id))).ToArray();
        return await safeDelete.ExecuteAsync(new(deleteIds, "permanent", true),
            new(preview.SafeDelete.ConfirmationToken, true, deleteIds.Length, true), token, plans);
    }

    private async Task<List<DuplicateMergePreview>> BuildMergePreviewsAsync(SqliteConnection connection, IReadOnlyList<DuplicateDeleteGroupCommand> groups, CancellationToken token)
    {
        long[] allMovieIds = groups
            .SelectMany(group => group.CandidateMovieIds.Append(group.KeepMovieId))
            .Distinct()
            .Order()
            .ToArray();
        string idsJson = JsonSerializer.Serialize(allMovieIds);

        var existingMovies = new HashSet<long>();
        await using (SqliteCommand existCommand = connection.CreateCommand()) {
            existCommand.CommandText = "SELECT Id FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))";
            existCommand.Parameters.AddWithValueSafe("$ids", idsJson);
            await using SqliteDataReader reader = await existCommand.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) existingMovies.Add(reader.GetInt64(0));
        }

        var statesByMovie = new Dictionary<long, UserState>();
        await using (SqliteCommand command = connection.CreateCommand()) {
            command.CommandText = """
                SELECT MovieId,COALESCE(IsFavorite,0),COALESCE(UserRating,0),COALESCE(HasUserRating,CASE WHEN COALESCE(UserRating,0)>0 THEN 1 ELSE 0 END),
                       COALESCE(PlayCount,0),LastPlayedAt,Notes
                  FROM UserMovieState
                 WHERE MovieId IN (SELECT value FROM json_each($ids))
                """;
            command.Parameters.AddWithValueSafe("$ids", idsJson);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) {
                long movieId = reader.GetInt64(0);
                statesByMovie[movieId] = new(movieId, reader.GetInt64(1) == 1, reader.GetDouble(2), reader.GetInt64(3) == 1,
                    reader.GetInt64(4), Text(reader, 5), Text(reader, 6));
            }
        }

        var tagsByMovie = new Dictionary<long, List<string>>();
        await using (SqliteCommand tagsCommand = connection.CreateCommand()) {
            tagsCommand.CommandText = """
                SELECT mt.MovieId, t.Name
                  FROM MovieTags mt JOIN Tags t ON t.Id=mt.TagId
                 WHERE mt.MovieId IN (SELECT value FROM json_each($ids))
                 ORDER BY t.Name COLLATE NOCASE
                """;
            tagsCommand.Parameters.AddWithValueSafe("$ids", idsJson);
            await using SqliteDataReader reader = await tagsCommand.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) {
                long movieId = reader.GetInt64(0);
                if (!tagsByMovie.TryGetValue(movieId, out List<string>? list))
                    tagsByMovie[movieId] = list = [];
                list.Add(reader.GetString(1));
            }
        }

        var results = new List<DuplicateMergePreview>(groups.Count);
        foreach (DuplicateDeleteGroupCommand group in groups) {
            long[] movieIds = group.CandidateMovieIds.Append(group.KeepMovieId).Distinct().Order().ToArray();
            if (movieIds.Any(id => !existingMovies.Contains(id)))
                throw new KeyNotFoundException("重复组包含已不存在的影片，请重新扫描重复结果。");
            long[] deleteIds = group.CandidateMovieIds.Where(id => id != group.KeepMovieId).Distinct().Order().ToArray();
            if (deleteIds.Length == 0) throw new ArgumentException($"{group.GroupKey}: 没有待处理候选。");

            var states = new List<UserState>(movieIds.Length);
            foreach (long id in movieIds)
                if (statesByMovie.TryGetValue(id, out UserState? state)) states.Add(state);

            UserState keep = statesByMovie.TryGetValue(group.KeepMovieId, out UserState? keepState)
                ? keepState
                : new(group.KeepMovieId, false, 0, false, 0, null, null);
            bool favorite = states.Any(state => state.Favorite);
            var rated = states.Where(state => state.HasRating).Select(state => state.Rating).Distinct().Order().ToArray();
            bool ratingConflict = rated.Length > 1;
            double? rating = rated.Length == 1 ? rated[0] : keep.HasRating ? keep.Rating : null;
            string? ratingDetail = ratingConflict ? $"候选中存在多个评分：{string.Join(", ", rated.Select(value => value.ToString("0.##")))}；保留项当前评分为 {(keep.HasRating ? keep.Rating.ToString("0.##") : "未评分")}。" : null;
            long playCount = states.Sum(state => state.PlayCount);
            string? lastPlayed = states.Select(state => state.LastPlayedAt).Where(value => !string.IsNullOrWhiteSpace(value)).Order(StringComparer.Ordinal).LastOrDefault();
            var notes = states.Select(state => state.Notes?.Trim()).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
            bool notesConflict = notes.Length > 1;
            string? notesDetail = notesConflict ? "多个候选存在不同用户备注，不能静默合并。" : null;

            var tagSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (long id in movieIds) {
                if (tagsByMovie.TryGetValue(id, out List<string>? movieTags))
                    foreach (string tag in movieTags) tagSet.Add(tag);
            }
            List<string> tags = tagSet.Order(StringComparer.OrdinalIgnoreCase).ToList();

            var warnings = new List<string>();
            if (favorite && !keep.Favorite) warnings.Add("任一候选已收藏，保留项将设为收藏。");
            if (tags.Count > 0) warnings.Add("自定义标签将取并集并绑定到保留项。");
            if (playCount > keep.PlayCount) warnings.Add("播放次数将合并到保留项。");
            if (!string.IsNullOrWhiteSpace(lastPlayed) && lastPlayed != keep.LastPlayedAt) warnings.Add("最后播放时间将保留最新值。");
            results.Add(new(group.GroupKey, group.KeepMovieId, deleteIds, favorite && !keep.Favorite, rating, ratingConflict, ratingDetail,
                tags, playCount, lastPlayed, notesConflict, notesDetail, warnings));
        }
        return results;
    }

    private static DuplicateDeleteGroupCommand[] NormalizeGroups(IReadOnlyList<DuplicateDeleteGroupCommand> groups)
    {
        if (groups.Count == 0) throw new ArgumentException("请选择至少 1 个重复组。");
        var normalized = groups.Select(group => {
            if (group.KeepMovieId <= 0) throw new ArgumentException($"{group.GroupKey}: 必须选择保留项。");
            long[] ids = group.CandidateMovieIds.Distinct().Where(id => id > 0).ToArray();
            if (!ids.Contains(group.KeepMovieId)) throw new ArgumentException($"{group.GroupKey}: 保留项必须属于当前重复组。");
            if (ids.Length < 2) throw new ArgumentException($"{group.GroupKey}: 重复组至少需要 2 部影片。");
            return group with { CandidateMovieIds = ids };
        }).ToArray();
        if (normalized.SelectMany(group => group.CandidateMovieIds).Distinct().Count()
            != normalized.Sum(group => group.CandidateMovieIds.Count))
            throw new ArgumentException("一部影片不能同时出现在多个重复组或同时作为保留项和删除项。");
        if (normalized.Select(group => group.GroupKey).Distinct(StringComparer.Ordinal).Count() != normalized.Length)
            throw new ArgumentException("重复组标识必须唯一。");
        return normalized;
    }

    private static string Token(IReadOnlyList<DuplicateDeleteGroupCommand> groups, SafeDeletePreview safeDelete, IReadOnlyList<DuplicateMergePreview> merges)
    {
        string state = JsonSerializer.Serialize(new {
            groups = groups.Select(group => new { group.GroupKey, group.KeepMovieId, CandidateMovieIds = group.CandidateMovieIds.Order() }),
            safeDelete.ConfirmationToken,
            merges
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("lmm-duplicate-organizer|" + state))).ToLowerInvariant();
    }

    private static void VerifyToken(string expected, string supplied)
    {
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied ?? "")))
            throw new UnauthorizedAccessException("重复处理预览已变化，请重新预览。");
    }

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, mode, token,
            busyTimeoutOverrideMs: mode == SqliteOpenMode.ReadOnly ? null : 5000);
        return connection;
    }

    private static string? Text(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);

    private sealed record UserState(long MovieId, bool Favorite, double Rating, bool HasRating, long PlayCount, string? LastPlayedAt, string? Notes);
}
