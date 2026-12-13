using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed partial class SafeDeleteWorkflowService
{
    private sealed record DuplicateUserState(bool Favorite, double Rating, bool HasRating, long PlayCount,
        string? LastPlayedAt, string? Notes);

    private static async Task ValidateDuplicateKeeperAsync(SqliteConnection db, SqliteTransaction? tx,
        long taskId, DuplicateMergeItemPlan plan, CancellationToken token)
    {
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT COUNT(*) FROM Movies m JOIN DeleteProtections p ON p.MovieId=m.Id
            WHERE m.Id=$keep AND p.TaskId=$task AND p.ProtectionKey='duplicate-keeper:'||$task||':'||$keep
            """;
        command.Parameters.AddWithValueSafe("$keep", plan.KeepMovieId);
        command.Parameters.AddWithValueSafe("$task", taskId);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(token)) != 1)
            throw new IOException("保留影片或持久保护已改变，重复删除任务不能继续；原始影片不会在本次操作中删除。");
    }

    private static async Task<(DuplicateUserState Keep, DuplicateUserState Source)> ValidateDuplicateMergeStateAsync(
        SqliteConnection db, SqliteTransaction? tx, long taskId, DuplicateMergeItemPlan plan, CancellationToken token)
    {
        await ValidateDuplicateKeeperAsync(db, tx, taskId, plan, token);
        var states = new Dictionary<long, DuplicateUserState>();
        await using (var command = db.CreateCommand()) {
            command.Transaction = tx;
            command.CommandText = """
                SELECT m.Id,COALESCE(s.IsFavorite,0),COALESCE(s.UserRating,0),
                       COALESCE(s.HasUserRating,CASE WHEN COALESCE(s.UserRating,0)>0 THEN 1 ELSE 0 END),
                       COALESCE(s.PlayCount,0),s.LastPlayedAt,s.Notes
                FROM Movies m LEFT JOIN UserMovieState s ON s.MovieId=m.Id
                WHERE m.Id IN ($keep,$source)
                """;
            command.Parameters.AddWithValueSafe("$keep", plan.KeepMovieId);
            command.Parameters.AddWithValueSafe("$source", plan.SourceMovieId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                states[reader.GetInt64(0)] = new(reader.GetInt64(1) != 0, reader.GetDouble(2), reader.GetInt64(3) != 0,
                    reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6));
        }
        if (!states.TryGetValue(plan.KeepMovieId, out var keep) || !states.TryGetValue(plan.SourceMovieId, out var source))
            throw new IOException("重复影片范围发生变化，任务不能继续。");
        if (keep.HasRating && source.HasRating && keep.Rating != source.Rating)
            throw new IOException("保留影片与待删除影片的手动评分冲突；影片记录和删除收据已保留，请先解决冲突再重试原任务。");
        if (!string.IsNullOrWhiteSpace(keep.Notes) && !string.IsNullOrWhiteSpace(source.Notes)
            && !string.Equals(keep.Notes.Trim(), source.Notes.Trim(), StringComparison.Ordinal))
            throw new IOException("保留影片与待删除影片的用户备注冲突；影片记录和删除收据已保留，请先解决冲突再重试原任务。");
        return (keep, source);
    }

    private static async Task ApplyDuplicateMergeAsync(SqliteConnection db, SqliteTransaction tx,
        long taskId, DuplicateMergeItemPlan plan, CancellationToken token)
    {
        var (keep, source) = await ValidateDuplicateMergeStateAsync(db, tx, taskId, plan, token);
        string now = DateTimeOffset.UtcNow.ToString("O");
        bool hasExclusions = await SqlitePriority.TableExistsAsync(db, "MovieTagExclusions", token, tx);
        await using (var tags = db.CreateCommand()) {
            tags.Transaction = tx;
            tags.CommandText = hasExclusions
                ? """
                    INSERT OR IGNORE INTO MovieTags(MovieId,TagId,CreatedAt)
                    SELECT $keep,mt.TagId,$at
                      FROM MovieTags mt
                     WHERE mt.MovieId=$source
                       AND NOT EXISTS(SELECT 1 FROM MovieTagExclusions e WHERE e.MovieId=$keep AND e.TagId=mt.TagId)
                    """
                : """
                    INSERT OR IGNORE INTO MovieTags(MovieId,TagId,CreatedAt)
                    SELECT $keep,TagId,$at FROM MovieTags WHERE MovieId=$source
                    """;
            tags.Parameters.AddWithValueSafe("$keep", plan.KeepMovieId);
            tags.Parameters.AddWithValueSafe("$source", plan.SourceMovieId);
            tags.Parameters.AddWithValueSafe("$at", now);
            await tags.ExecuteNonQueryAsync(token);
        }
        await using (var state = db.CreateCommand()) {
            state.Transaction = tx;
            state.CommandText = """
                INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,HasUserRating,PlayCount,LastPlayedAt,
                    LastPositionSeconds,Notes,UpdatedAt)
                VALUES($keep,$favorite,$rating,$rated,$play,$last,0,$notes,$at)
                ON CONFLICT(MovieId) DO UPDATE SET
                    IsFavorite=$favorite,UserRating=$rating,HasUserRating=$rated,
                    PlayCount=$play,LastPlayedAt=$last,Notes=$notes,UpdatedAt=$at
                """;
            state.Parameters.AddWithValueSafe("$keep", plan.KeepMovieId);
            state.Parameters.AddWithValueSafe("$favorite", keep.Favorite || source.Favorite ? 1 : 0);
            state.Parameters.AddWithValueSafe("$rating", keep.HasRating ? keep.Rating : source.HasRating ? source.Rating : 0);
            state.Parameters.AddWithValueSafe("$rated", keep.HasRating || source.HasRating ? 1 : 0);
            state.Parameters.AddWithValueSafe("$play", checked(keep.PlayCount + source.PlayCount));
            string? last = string.CompareOrdinal(keep.LastPlayedAt, source.LastPlayedAt) >= 0 ? keep.LastPlayedAt : source.LastPlayedAt;
            state.Parameters.AddWithValueSafe("$last", (object?)last ?? DBNull.Value);
            state.Parameters.AddWithValueSafe("$notes", (object?)(string.IsNullOrWhiteSpace(keep.Notes) ? source.Notes : keep.Notes) ?? DBNull.Value);
            state.Parameters.AddWithValueSafe("$at", now);
            await state.ExecuteNonQueryAsync(token);
        }
        await using (var history = db.CreateCommand()) {
            history.Transaction = tx;
            history.CommandText = "UPDATE PlayHistory SET MovieId=$keep,MediaFileId=NULL WHERE MovieId=$source";
            history.Parameters.AddWithValueSafe("$keep", plan.KeepMovieId);
            history.Parameters.AddWithValueSafe("$source", plan.SourceMovieId);
            await history.ExecuteNonQueryAsync(token);
        }
        await using (var audit = db.CreateCommand()) {
            audit.Transaction = tx;
            audit.CommandText = """
                INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt)
                VALUES('DuplicateMerge','Movie',$keep,NULL,$after,$at)
                """;
            audit.Parameters.AddWithValueSafe("$keep", plan.KeepMovieId);
            audit.Parameters.AddWithValueSafe("$after", JsonSerializer.Serialize(plan));
            audit.Parameters.AddWithValueSafe("$at", now);
            await audit.ExecuteNonQueryAsync(token);
        }
    }

    private static async Task ReleaseDuplicateKeeperIfFinishedAsync(SqliteConnection db, SqliteTransaction tx,
        long taskId, long keeperId, IReadOnlyList<DuplicateMergeItemPlan> plans, CancellationToken token)
    {
        long[] sourceIds = plans.Where(plan => plan.KeepMovieId == keeperId).Select(plan => plan.SourceMovieId).ToArray();
        await using var remaining = db.CreateCommand();
        remaining.Transaction = tx;
        remaining.CommandText = "SELECT COUNT(*) FROM Movies WHERE Id IN (SELECT value FROM json_each($sources))";
        remaining.Parameters.AddWithValueSafe("$sources", JsonSerializer.Serialize(sourceIds));
        if (Convert.ToInt64(await remaining.ExecuteScalarAsync(token)) != 0) return;
        await using var release = db.CreateCommand();
        release.Transaction = tx;
        release.CommandText = """
            DELETE FROM DeleteProtections
            WHERE MovieId=$keep AND TaskId=$task AND ProtectionKey='duplicate-keeper:'||$task||':'||$keep
            """;
        release.Parameters.AddWithValueSafe("$keep", keeperId);
        release.Parameters.AddWithValueSafe("$task", taskId);
        if (await release.ExecuteNonQueryAsync(token) != 1)
            throw new IOException("保留影片保护无法解除，重复删除结果回滚。");
    }
}
