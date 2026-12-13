using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record OrphanMoviePreviewItemDto(
    long MovieId,
    string Code,
    string Title,
    long MediaFileId,
    string FilePath,
    long StaleLibraryId,
    bool WillRemoveMovie);

public sealed record OrphanMovieCleanupPreviewDto(
    long OrphanMovieCount,
    long OrphanFileCount,
    long TotalCount,
    string ConfirmationToken,
    IReadOnlyList<OrphanMoviePreviewItemDto> Items,
    string Message);

public sealed record OrphanMovieCleanupConfirmCommand(string? ConfirmationToken);

public sealed record OrphanMovieCleanupExecuteResultDto(
    long RemovedMovies,
    long RemovedFiles,
    long Removed,
    string Message);

/// <summary>
/// Safely previews and cleans database records that reference a deleted library
/// (MediaFiles.LibraryId IS NOT NULL AND NOT EXISTS in Libraries).
/// Never touches legacy/unassigned movies (MediaFiles.LibraryId IS NULL) and never touches disk files.
/// </summary>
public sealed class OrphanMovieCleanupService(string databasePath)
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> tokens = new(StringComparer.Ordinal);
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(15);

    private const string StaleLibraryFileCondition = """
        f.LibraryId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM Libraries l WHERE l.Id = f.LibraryId)
        """;

    private const string OrphanMovieCondition = """
        EXISTS (
            SELECT 1 FROM MediaFiles f
             WHERE f.MovieId = m.Id
               AND f.LibraryId IS NOT NULL
               AND NOT EXISTS (SELECT 1 FROM Libraries l WHERE l.Id = f.LibraryId)
        )
        AND NOT EXISTS (
            SELECT 1 FROM MediaFiles f
             WHERE f.MovieId = m.Id
               AND (f.LibraryId IS NULL OR EXISTS (SELECT 1 FROM Libraries l WHERE l.Id = f.LibraryId))
        )
        """;

    private async Task<SqliteConnection> OpenAsync(CancellationToken token)
    {
        var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync(token);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(token);
        return connection;
    }

    public async Task<long> CountOrphanMoviesAsync(CancellationToken token = default)
    {
        if (!File.Exists(databasePath)) return 0;
        await using SqliteConnection connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM Movies m WHERE {OrphanMovieCondition}";
        return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0);
    }

    public async Task<long> CountOrphanRecordsAsync(CancellationToken token = default)
    {
        if (!File.Exists(databasePath)) return 0;
        await using SqliteConnection connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT
              (SELECT COUNT(*) FROM Movies m WHERE {OrphanMovieCondition})
            + (SELECT COUNT(*) FROM MediaFiles f WHERE {StaleLibraryFileCondition})
            """;
        return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0);
    }

    public async Task<OrphanMovieCleanupPreviewDto> PreviewAsync(CancellationToken token = default)
    {
        PruneExpiredTokens();
        if (!File.Exists(databasePath)) {
            return new(0, 0, 0, "", [], "当前没有已删除媒体库的残留记录。");
        }
        await using SqliteConnection connection = await OpenAsync(token);
        long orphanMovies;
        long orphanFiles;
        await using (var counts = connection.CreateCommand()) {
            counts.CommandText = $"""
                SELECT
                  (SELECT COUNT(*) FROM Movies m WHERE {OrphanMovieCondition}),
                  (SELECT COUNT(*) FROM MediaFiles f WHERE {StaleLibraryFileCondition})
                """;
            await using var reader = await counts.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            orphanMovies = reader.GetInt64(0);
            orphanFiles = reader.GetInt64(1);
        }

        var items = new List<OrphanMoviePreviewItemDto>();
        if (orphanFiles > 0) {
            await using var list = connection.CreateCommand();
            list.CommandText = $"""
                SELECT m.Id, COALESCE(m.Code, ''), COALESCE(m.Title, ''), f.Id, COALESCE(f.FilePath, ''), f.LibraryId,
                       CASE WHEN NOT EXISTS (
                           SELECT 1 FROM MediaFiles other
                            WHERE other.MovieId = m.Id
                              AND (other.LibraryId IS NULL OR EXISTS (SELECT 1 FROM Libraries l2 WHERE l2.Id = other.LibraryId))
                       ) THEN 1 ELSE 0 END AS WillRemoveMovie
                  FROM MediaFiles f
                  JOIN Movies m ON m.Id = f.MovieId
                 WHERE {StaleLibraryFileCondition}
                 ORDER BY m.Id, f.Id
                 LIMIT 100
                """;
            await using var reader = await list.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) {
                items.Add(new(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt64(3),
                    reader.GetString(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6) == 1));
            }
        }

        string confirmToken = orphanFiles > 0 || orphanMovies > 0
            ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=')
            : "";
        if (!string.IsNullOrEmpty(confirmToken)) {
            tokens[confirmToken] = DateTimeOffset.UtcNow.Add(TokenLifetime);
        }

        string message = orphanFiles == 0 && orphanMovies == 0
            ? "当前没有已删除媒体库的残留记录。"
            : $"将清理 {orphanFiles} 条失效媒体文件记录与 {orphanMovies} 部无有效归属的残留影片记录（仅删软件数据库记录，绝不触碰硬盘文件，也不影响未归属历史影片）。";
        return new(orphanMovies, orphanFiles, orphanMovies + orphanFiles, confirmToken, items, message);
    }

    public async Task<OrphanMovieCleanupExecuteResultDto> ExecuteConfirmedAsync(string? confirmationToken, CancellationToken token = default)
    {
        PruneExpiredTokens();
        if (string.IsNullOrWhiteSpace(confirmationToken)
            || !tokens.TryRemove(confirmationToken.Trim(), out DateTimeOffset expiresAt)
            || expiresAt <= DateTimeOffset.UtcNow) {
            throw new UnauthorizedAccessException("请先预览已删除媒体库的残留记录，再使用本次确认令牌执行清理。");
        }
        return await ExecuteInternalAsync(token);
    }

    internal async Task<OrphanMovieCleanupExecuteResultDto> ExecuteInternalAsync(CancellationToken token = default)
    {
        if (!File.Exists(databasePath))
            return new(0, 0, 0, "数据库不存在，未执行清理。");

        await using SqliteConnection connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        // Identify strictly movies that ONLY have stale deleted-library files BEFORE deleting those MediaFiles.
        var orphanMovieIds = new List<long>();
        await using (var selectMovies = connection.CreateCommand()) {
            selectMovies.Transaction = (SqliteTransaction)transaction;
            selectMovies.CommandText = $"SELECT m.Id FROM Movies m WHERE {OrphanMovieCondition}";
            await using var reader = await selectMovies.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) {
                orphanMovieIds.Add(reader.GetInt64(0));
            }
        }

        long removedFiles;
        await using (var deleteFiles = connection.CreateCommand()) {
            deleteFiles.Transaction = (SqliteTransaction)transaction;
            deleteFiles.CommandText = $"""
                DELETE FROM MediaFiles
                 WHERE LibraryId IS NOT NULL
                   AND NOT EXISTS (SELECT 1 FROM Libraries l WHERE l.Id = MediaFiles.LibraryId)
                """;
            removedFiles = await deleteFiles.ExecuteNonQueryAsync(token);
        }

        long removedMovies = 0;
        if (orphanMovieIds.Count > 0) {
            foreach (long[] batch in orphanMovieIds.Chunk(200)) {
                await using var deleteMovies = connection.CreateCommand();
                deleteMovies.Transaction = (SqliteTransaction)transaction;
                string placeholders = string.Join(",", batch.Select((_, i) => $"$id{i}"));
                deleteMovies.CommandText = $"DELETE FROM Movies WHERE Id IN ({placeholders})";
                for (int i = 0; i < batch.Length; i++) {
                    deleteMovies.Parameters.AddWithValueSafe($"$id{i}", batch[i]);
                }
                removedMovies += await deleteMovies.ExecuteNonQueryAsync(token);
            }
        }

        await transaction.CommitAsync(token);
        if (removedMovies > 0 || removedFiles > 0) {
            LibraryCacheVersion.BumpMetadata();
        }
        return new(
            removedMovies,
            removedFiles,
            removedMovies + removedFiles,
            $"已清理 {removedFiles} 条失效文件记录与 {removedMovies} 部残留影片记录（仅清理软件数据库记录，未触碰任何源文件）。");
    }

    private void PruneExpiredTokens()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<string, DateTimeOffset> pair in tokens) {
            if (pair.Value <= now) tokens.TryRemove(pair.Key, out _);
        }
    }
}
