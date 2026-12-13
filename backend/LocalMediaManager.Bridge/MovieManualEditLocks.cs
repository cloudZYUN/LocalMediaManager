using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

/// <summary>
/// Shared guard helpers so every metadata, image, tag, organizer and NFO write
/// path honors MovieManualEdits, locked/user Images and MovieTagExclusions identically.
/// </summary>
internal static class MovieManualEditLocks
{
    internal static async Task<HashSet<string>> ReadLockedFieldsAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        long movieId,
        CancellationToken token = default)
    {
        var locks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (movieId <= 0 || !await SqlitePriority.TableExistsAsync(connection, "MovieManualEdits", token, transaction as SqliteTransaction))
            return locks;
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = "SELECT DISTINCT FieldName FROM MovieManualEdits WHERE MovieId=$id";
        command.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            if (!reader.IsDBNull(0)) locks.Add(reader.GetString(0));
        }
        return locks;
    }

    internal static async Task<HashSet<string>> ReadProtectedMovieImageTypesAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        long movieId,
        CancellationToken token = default)
    {
        var protectedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (movieId <= 0 || !await SqlitePriority.TableExistsAsync(connection, "Images", token, transaction as SqliteTransaction))
            return protectedTypes;
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = "SELECT DISTINCT ImageType FROM Images WHERE MovieId=$movie AND ActorId IS NULL AND (IsLocked=1 OR Ownership='User')";
        command.Parameters.AddWithValueSafe("$movie", movieId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            if (!reader.IsDBNull(0))
                protectedTypes.Add(MediaStoragePathResolver.NormalizeResourceType(reader.GetString(0)));
        }
        return protectedTypes;
    }

    internal static async Task<HashSet<string>> ReadProtectedMovieImageTypesAsync(
        string databasePath,
        long movieId,
        CancellationToken token = default)
    {
        var protectedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (movieId <= 0 || string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
            return protectedTypes;
        try {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private,
            }.ToString());
            await connection.OpenAsync(token);
            return await ReadProtectedMovieImageTypesAsync(connection, null, movieId, token);
        } catch (SqliteException) {
            return protectedTypes;
        }
    }

    internal static async Task<bool> HasProtectedActorAvatarAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        long actorId,
        CancellationToken token = default)
    {
        if (actorId <= 0 || !await SqlitePriority.TableExistsAsync(connection, "Images", token, transaction as SqliteTransaction))
            return false;
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = "SELECT COUNT(*) FROM Images WHERE MovieId IS NULL AND ActorId=$actor AND ImageType='ActorAvatar' AND (IsLocked=1 OR Ownership='User')";
        command.Parameters.AddWithValueSafe("$actor", actorId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0L) > 0;
    }

    internal static async Task<HashSet<long>> ReadExcludedTagIdsAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        long movieId,
        CancellationToken token = default)
    {
        var excluded = new HashSet<long>();
        if (movieId <= 0 || !await SqlitePriority.TableExistsAsync(connection, "MovieTagExclusions", token, transaction as SqliteTransaction))
            return excluded;
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = "SELECT TagId FROM MovieTagExclusions WHERE MovieId=$id";
        command.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) excluded.Add(reader.GetInt64(0));
        return excluded;
    }

    internal static bool IsLocked(IReadOnlySet<string> lockedFields, string fieldName)
    {
        if (lockedFields.Contains(fieldName)) return true;
        return fieldName switch {
            "Duration" or "DurationSeconds" => lockedFields.Contains("Duration") || lockedFields.Contains("DurationSeconds"),
            "Rating" or "ProviderRating" => lockedFields.Contains("Rating") || lockedFields.Contains("ProviderRating"),
            _ => false,
        };
    }
}
