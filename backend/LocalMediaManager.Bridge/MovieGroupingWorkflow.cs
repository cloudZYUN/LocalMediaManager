using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record MovieGroupCommand(IReadOnlyList<long> MovieIds, long? CanonicalMovieId = null);
public sealed record MovieGroupMember(long MovieId, string? Code, string? Title, int SortOrder);
public sealed record MovieGroupDto(long Id, long CanonicalMovieId, IReadOnlyList<MovieGroupMember> Members);
public sealed record MovieGroupMutationResult(bool Changed, long GroupId, long AuditId, string Message);

/// <summary>
/// Stores an explicit presentation group without merging Movie rows or touching
/// media paths.  Folder libraries are intentionally rejected: their files are
/// independent by path and must never participate in standard-library grouping.
/// </summary>
public sealed class MovieGroupingWorkflowService(string databasePath)
{
    public async Task<IReadOnlyList<MovieGroupDto>> ReadAsync(long? movieId = null)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT g.Id,g.CanonicalMovieId,m.Id,m.Code,m.Title,gm.SortOrder
            FROM MovieGroups g JOIN MovieGroupMembers gm ON gm.GroupId=g.Id
            JOIN Movies m ON m.Id=gm.MovieId
            WHERE g.Id IN (SELECT gm2.GroupId FROM MovieGroupMembers gm2{(movieId is null ? "" : " WHERE gm2.MovieId=$movie")})
            ORDER BY g.Id,gm.SortOrder,gm.MovieId
            """;
        if (movieId is not null) command.Parameters.AddWithValueSafe("$movie", movieId.Value);
        var groups = new Dictionary<long, (long Canonical, List<MovieGroupMember> Members)>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
            long groupId = reader.GetInt64(0);
            if (!groups.TryGetValue(groupId, out var value)) value = (reader.GetInt64(1), []);
            value.Members.Add(new(reader.GetInt64(2), Text(reader, 3), Text(reader, 4), reader.GetInt32(5)));
            groups[groupId] = value;
        }
        return groups.Select(item => new MovieGroupDto(item.Key, item.Value.Canonical, item.Value.Members)).ToArray();
    }

    public Task<MovieGroupMutationResult> CreateAsync(MovieGroupCommand command) => MutateAsync(null, command, false);

    public Task<MovieGroupMutationResult> AddAsync(long groupId, MovieGroupCommand command) => MutateAsync(groupId, command, true);

    public async Task<MovieGroupMutationResult> RemoveAsync(long groupId, long movieId)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        long count = await ScalarAsync(connection, transaction, "SELECT COUNT(*) FROM MovieGroupMembers WHERE GroupId=$group", ("$group", groupId));
        if (count == 0) throw new KeyNotFoundException("影片分组不存在。");
        long member = await ScalarAsync(connection, transaction, "SELECT COUNT(*) FROM MovieGroupMembers WHERE GroupId=$group AND MovieId=$movie", ("$group", groupId), ("$movie", movieId));
        if (member == 0) throw new KeyNotFoundException("影片不在该分组中。");
        if (count <= 2) {
            await ExecuteAsync(connection, transaction, "DELETE FROM MovieGroups WHERE Id=$group", ("$group", groupId));
        } else {
            long order = await ScalarAsync(connection, transaction, "SELECT SortOrder FROM MovieGroupMembers WHERE GroupId=$group AND MovieId=$movie", ("$group", groupId), ("$movie", movieId));
            await ExecuteAsync(connection, transaction, "DELETE FROM MovieGroupMembers WHERE GroupId=$group AND MovieId=$movie", ("$group", groupId), ("$movie", movieId));
            await ExecuteAsync(connection, transaction, "UPDATE MovieGroupMembers SET SortOrder=SortOrder-1 WHERE GroupId=$group AND SortOrder>$order", ("$group", groupId), ("$order", order));
            await ExecuteAsync(connection, transaction, """
                UPDATE MovieGroups
                   SET CanonicalMovieId=(SELECT MovieId FROM MovieGroupMembers WHERE GroupId=$group ORDER BY SortOrder,MovieId LIMIT 1),
                       UpdatedAt=$at
                 WHERE Id=$group AND CanonicalMovieId=$movie
                """, ("$group", groupId), ("$movie", movieId), ("$at", Now()));
        }
        long audit = await AuditAsync(connection, transaction, "MovieGroupRemove", groupId, new { groupId, movieId });
        await transaction.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        return new(true, groupId, audit, count <= 2 ? "影片分组已解除。影片和文件均保留。" : "影片已从分组中解除。影片和文件均保留。");
    }

    public async Task<MovieGroupMutationResult> DeleteAsync(long groupId)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        long count = await ScalarAsync(connection, transaction, "SELECT COUNT(*) FROM MovieGroupMembers WHERE GroupId=$group", ("$group", groupId));
        if (count == 0) throw new KeyNotFoundException("影片分组不存在。");
        await ExecuteAsync(connection, transaction, "DELETE FROM MovieGroups WHERE Id=$group", ("$group", groupId));
        long audit = await AuditAsync(connection, transaction, "MovieGroupDelete", groupId, new { groupId, count });
        await transaction.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        return new(true, groupId, audit, "影片分组已删除；影片和实体文件均保留。");
    }

    private async Task<MovieGroupMutationResult> MutateAsync(long? groupId, MovieGroupCommand command, bool append)
    {
        long[] movies = command.MovieIds.Distinct().Where(id => id > 0).ToArray();
        if (movies.Length == 0 || (!append && movies.Length < 2) || movies.Length > 100) throw new ArgumentException("影片分组必须包含 2 到 100 部影片。");
        long canonical = command.CanonicalMovieId.GetValueOrDefault(movies[0]);
        if (!movies.Contains(canonical)) throw new ArgumentException("主影片必须属于本次分组。");
        await using SqliteConnection connection = await OpenAsync();
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        await EnsureStandardMoviesAsync(connection, transaction, movies);
        long target = groupId ?? 0;
        if (append) {
            if (await ScalarAsync(connection, transaction, "SELECT COUNT(*) FROM MovieGroups WHERE Id=$group", ("$group", groupId!.Value)) == 0) throw new KeyNotFoundException("影片分组不存在。");
            target = groupId.Value;
        } else {
            await using SqliteCommand insert = connection.CreateCommand(); insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = "INSERT INTO MovieGroups(CanonicalMovieId,CreatedAt,UpdatedAt) VALUES($canonical,$at,$at); SELECT last_insert_rowid();";
            insert.Parameters.AddWithValueSafe("$canonical", canonical); insert.Parameters.AddWithValueSafe("$at", Now()); target = Convert.ToInt64(await insert.ExecuteScalarAsync());
        }
        foreach (long movie in movies) {
            long existing = await ScalarAsync(connection, transaction, "SELECT COUNT(*) FROM MovieGroupMembers WHERE MovieId=$movie", ("$movie", movie));
            if (existing > 0) throw new InvalidOperationException($"影片 {movie} 已属于其他影片分组，请先解除后再关联。");
            long order = await ScalarAsync(connection, transaction, "SELECT COALESCE(MAX(SortOrder)+1,0) FROM MovieGroupMembers WHERE GroupId=$group", ("$group", target));
            await ExecuteAsync(connection, transaction, "INSERT INTO MovieGroupMembers(GroupId,MovieId,SortOrder,CreatedAt) VALUES($group,$movie,$order,$at)", ("$group", target), ("$movie", movie), ("$order", order), ("$at", Now()));
        }
        await ExecuteAsync(connection, transaction, "UPDATE MovieGroups SET UpdatedAt=$at WHERE Id=$group", ("$at", Now()), ("$group", target));
        long audit = await AuditAsync(connection, transaction, append ? "MovieGroupAdd" : "MovieGroupCreate", target, new { GroupId = target, MovieIds = movies, CanonicalMovieId = canonical });
        await transaction.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        return new(true, target, audit, append ? "影片已加入分组；原影片和文件均保留。" : "影片分组已创建；原影片和文件均保留。");
    }

    private static async Task EnsureStandardMoviesAsync(SqliteConnection connection, SqliteTransaction transaction, IEnumerable<long> movieIds)
    {
        foreach (long movie in movieIds) {
            await using SqliteCommand command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = """
                SELECT COUNT(*) FROM Movies m
                 WHERE m.Id=$movie
                   AND EXISTS(
                       SELECT 1 FROM MediaFiles f
                       JOIN Libraries l ON l.Id=f.LibraryId
                      WHERE f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                        AND COALESCE(f.ExistsState,'')<>'Missing' AND l.IsEnabled=1
                        AND l.LibraryType='Standard' AND COALESCE(l.IsFolder,0)=0)
                   AND NOT EXISTS(
                       SELECT 1 FROM MediaFiles f
                       JOIN Libraries l ON l.Id=f.LibraryId
                      WHERE f.MovieId=m.Id AND (COALESCE(l.IsFolder,0)=1 OR l.LibraryType<>'Standard'))
                """;
            command.Parameters.AddWithValueSafe("$movie", movie);
            if (Convert.ToInt64(await command.ExecuteScalarAsync()) != 1) throw new InvalidOperationException("仅启用中的标准在库影片可以参与手动聚合（缺失或文件夹媒体库影片不可加入）。");
        }
    }

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync();
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, mode);
        return connection;
    }
    private static string? Text(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static async Task<long> ScalarAsync(SqliteConnection c, SqliteTransaction t, string sql, params (string, object?)[] args) { await using var cmd=c.CreateCommand();cmd.Transaction=t;cmd.CommandText=sql;foreach(var (name,value) in args)cmd.Parameters.AddWithValueSafe(name,value??DBNull.Value);return Convert.ToInt64(await cmd.ExecuteScalarAsync()); }
    private static async Task ExecuteAsync(SqliteConnection c, SqliteTransaction t, string sql, params (string, object?)[] args) { await using var cmd=c.CreateCommand();cmd.Transaction=t;cmd.CommandText=sql;foreach(var (name,value) in args)cmd.Parameters.AddWithValueSafe(name,value??DBNull.Value);await cmd.ExecuteNonQueryAsync(); }
    private static async Task<long> AuditAsync(SqliteConnection c, SqliteTransaction t, string operation, long id, object after) { await using var cmd=c.CreateCommand();cmd.Transaction=t;cmd.CommandText="INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt) VALUES($op,'MovieGroup',$id,NULL,$after,$at); SELECT last_insert_rowid();";cmd.Parameters.AddWithValueSafe("$op",operation);cmd.Parameters.AddWithValueSafe("$id",id);cmd.Parameters.AddWithValueSafe("$after",JsonSerializer.Serialize(after));cmd.Parameters.AddWithValueSafe("$at",Now());return Convert.ToInt64(await cmd.ExecuteScalarAsync()); }
}
