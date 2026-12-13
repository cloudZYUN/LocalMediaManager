using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed partial class SafeDeleteWorkflowService
{
    // Called in the final short SQL transaction BEFORE the movie cascade. No
    // filesystem calls: preserve authoritative resource provenance for scanning.
    private Task RetainMovieResourcesAsync(SqliteConnection db, SqliteTransaction tx,
        long taskId, SafeDeleteMoviePreview item, CancellationToken token) =>
        RetainMovieResourcesAsync(db, tx, taskId, item.MovieId, token, includeMetadataSnapshot: !autoCleanupManagedResources);

    internal static async Task RetainMovieResourcesAsync(SqliteConnection db, SqliteTransaction tx,
        long? sourceTaskId, long movieId, CancellationToken token, bool includeMetadataSnapshot = true)
    {
        if (movieId <= 0 || !await HasTableAsync(db, "RetainedResources", token, tx)) return;
        object taskParam = (object?)sourceTaskId ?? DBNull.Value;
        foreach (var source in new[] {
            ("Images", "FilePath", "ImageType", "FileHash", "COALESCE(FileSize,0)"),
            ("NfoDocuments", "FilePath", "'NFO'", "FileHash", "0"),
            ("ImageCacheEntries", "CachePath", "'Thumbnail'", "FileHash", "COALESCE(FileSize,0)"),
            ("GeneratedCoverInfo", "GeneratedCoverPath", "'GeneratedCover'", "NULL", "0"),
            ("Movies", "NfoPath", "'NFO'", "NULL", "0"),
            ("MediaFiles", "FilePath", "MediaType", "FileHash", "COALESCE(FileSize,0)") }) {
            if (!await HasTableAsync(db, source.Item1, token, tx)) continue;
            await using var read = db.CreateCommand(); read.Transaction = tx;
            string owner = source.Item1 == "Movies" ? "Id" : "MovieId";
            string filter = source.Item1 == "MediaFiles" ? " AND MediaType<>'Video'" : "";
            read.CommandText = $"SELECT {source.Item2},{source.Item3},{source.Item4},{source.Item5} FROM {source.Item1} WHERE {owner}=$movie AND {source.Item2} IS NOT NULL AND {source.Item2}<>''{filter}";
            read.Parameters.AddWithValueSafe("$movie", movieId);
            var resources = new List<(string Path,string Kind,string? Hash,long Bytes)>();
            await using (var rows = await read.ExecuteReaderAsync(token))
                while(await rows.ReadAsync(token)) resources.Add((rows.GetString(0), rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetString(2), rows.GetInt64(3)));
            if (resources.Count == 0) continue;
            // Reuse one prepared statement per source table instead of creating
            // a command for every retained image/cache row.
            await using var save = db.CreateCommand(); save.Transaction = tx;
            save.CommandText = """
                INSERT INTO RetainedResources(OriginalMovieId,SourceTaskId,Kind,Path,PathKey,ExpectedHash,Size,UpdatedAt)
                VALUES($movie,$task,$kind,$path,$key,$hash,$size,$at)
                ON CONFLICT(PathKey) DO UPDATE SET OriginalMovieId=excluded.OriginalMovieId,
                  SourceTaskId=COALESCE(excluded.SourceTaskId,RetainedResources.SourceTaskId),
                  ExpectedHash=COALESCE(NULLIF(excluded.ExpectedHash,''),RetainedResources.ExpectedHash),
                  Classification='PendingScan',ScanTaskId=NULL,UpdatedAt=excluded.UpdatedAt
                """;
            var pMovie = save.Parameters.Add("$movie", SqliteType.Integer);
            var pTask = save.Parameters.Add("$task", SqliteType.Integer);
            var pKind = save.Parameters.Add("$kind", SqliteType.Text);
            var pPath = save.Parameters.Add("$path", SqliteType.Text);
            var pKey = save.Parameters.Add("$key", SqliteType.Text);
            var pHash = save.Parameters.Add("$hash", SqliteType.Text);
            var pSize = save.Parameters.Add("$size", SqliteType.Integer);
            var pAt = save.Parameters.Add("$at", SqliteType.Text);
            pMovie.Value = movieId; pTask.Value = taskParam; pAt.Value = Now();
            foreach (var resource in resources) {
                pKind.Value = resource.Kind; pPath.Value = resource.Path;
                pKey.Value = ReferenceKey(resource.Path);
                pHash.Value = (object?)resource.Hash ?? DBNull.Value;
                pSize.Value = resource.Bytes;
                await save.ExecuteNonQueryAsync(token);
            }
        }
        if (!includeMetadataSnapshot) return;
        await using var metadata = db.CreateCommand(); metadata.Transaction = tx;
        metadata.CommandText = """
            INSERT INTO RetainedResources(OriginalMovieId,SourceTaskId,Kind,PathKey,MetadataJson,UpdatedAt)
            SELECT Id,$task,'Metadata','metadata:'||Id,
              json_object('code',Code,'title',Title,'originalTitle',OriginalTitle,'description',Description,
                          'releaseDate',ReleaseDate,'durationSeconds',DurationSeconds,'providerRating',ProviderRating,
                          'actors',(SELECT json_group_array(ActorId) FROM MovieActors WHERE MovieId=Movies.Id),
                          'tags',(SELECT json_group_array(TagId) FROM MovieTags WHERE MovieId=Movies.Id)),$at
            FROM Movies WHERE Id=$movie
            ON CONFLICT(PathKey) DO UPDATE SET MetadataJson=excluded.MetadataJson,
              SourceTaskId=COALESCE(excluded.SourceTaskId,RetainedResources.SourceTaskId),
              Classification='PendingScan',ScanTaskId=NULL,UpdatedAt=excluded.UpdatedAt
            """;
        metadata.Parameters.AddWithValueSafe("$movie", movieId); metadata.Parameters.AddWithValueSafe("$task", taskParam); metadata.Parameters.AddWithValueSafe("$at", Now());
        await metadata.ExecuteNonQueryAsync(token);
    }

    internal static async Task RetainFileResourceAsync(SqliteConnection db, SqliteTransaction? tx,
        long? originalMovieId, string kind, string path, string? hash, long size, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path) || !await HasTableAsync(db, "RetainedResources", token, tx)) return;
        await using var save = db.CreateCommand();
        save.Transaction = tx;
        save.CommandText = """
            INSERT INTO RetainedResources(OriginalMovieId,SourceTaskId,Kind,Path,PathKey,ExpectedHash,Size,UpdatedAt)
            VALUES($movie,NULL,$kind,$path,$key,$hash,$size,$at)
            ON CONFLICT(PathKey) DO UPDATE SET OriginalMovieId=COALESCE(excluded.OriginalMovieId,RetainedResources.OriginalMovieId),
              ExpectedHash=COALESCE(NULLIF(excluded.ExpectedHash,''),RetainedResources.ExpectedHash),
              Size=CASE WHEN excluded.Size>0 THEN excluded.Size ELSE RetainedResources.Size END,
              Classification='PendingScan',ScanTaskId=NULL,UpdatedAt=excluded.UpdatedAt
            """;
        save.Parameters.AddWithValueSafe("$movie", (object?)originalMovieId ?? DBNull.Value);
        save.Parameters.AddWithValueSafe("$kind", kind);
        save.Parameters.AddWithValueSafe("$path", path);
        save.Parameters.AddWithValueSafe("$key", ReferenceKey(path));
        save.Parameters.AddWithValueSafe("$hash", (object?)hash ?? DBNull.Value);
        save.Parameters.AddWithValueSafe("$size", Math.Max(0, size));
        save.Parameters.AddWithValueSafe("$at", Now());
        await save.ExecuteNonQueryAsync(token);
    }

    internal static async Task<int> RetainActorResourcesAsync(SqliteConnection db, SqliteTransaction tx,
        IReadOnlyList<long> actorIds, CancellationToken token)
    {
        if (actorIds.Count == 0 || !await HasTableAsync(db, "RetainedResources", token, tx)) return 0;
        long[] ids = actorIds.Distinct().Where(id => id > 0).ToArray();
        if (ids.Length == 0) return 0;

        string idsJson = System.Text.Json.JsonSerializer.Serialize(ids);
        string at = Now();
        int retained = 0;

        foreach (var source in new[] {
            ("Images", "FilePath", "ImageType", "FileHash", "COALESCE(FileSize,0)"),
            ("ImageCacheEntries", "CachePath", "'Thumbnail'", "FileHash", "COALESCE(FileSize,0)") }) {
            if (!await HasTableAsync(db, source.Item1, token, tx)) continue;
            await using var read = db.CreateCommand();
            read.Transaction = tx;
            read.CommandText = $"""
                SELECT {source.Item2}, {source.Item3}, {source.Item4}, {source.Item5}
                  FROM {source.Item1}
                 WHERE ActorId IN (SELECT value FROM json_each($ids))
                   AND {source.Item2} IS NOT NULL
                   AND trim({source.Item2})<>''
                """;
            read.Parameters.AddWithValueSafe("$ids", idsJson);
            var resources = new List<(string Path, string Kind, string? Hash, long Bytes)>();
            await using (var rows = await read.ExecuteReaderAsync(token)) {
                while (await rows.ReadAsync(token))
                    resources.Add((rows.GetString(0), rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetString(2), rows.GetInt64(3)));
            }
            if (resources.Count == 0) continue;

            await using var save = db.CreateCommand();
            save.Transaction = tx;
            save.CommandText = """
                INSERT INTO RetainedResources(OriginalMovieId,SourceTaskId,Kind,Path,PathKey,ExpectedHash,Size,UpdatedAt)
                VALUES(NULL,NULL,$kind,$path,$key,$hash,$size,$at)
                ON CONFLICT(PathKey) DO UPDATE SET
                  OriginalMovieId=COALESCE(RetainedResources.OriginalMovieId, excluded.OriginalMovieId),
                  ExpectedHash=COALESCE(NULLIF(excluded.ExpectedHash,''),RetainedResources.ExpectedHash),
                  Size=CASE WHEN excluded.Size>0 THEN excluded.Size ELSE RetainedResources.Size END,
                  Classification='PendingScan',ScanTaskId=NULL,UpdatedAt=excluded.UpdatedAt
                """;
            var pKind = save.Parameters.Add("$kind", SqliteType.Text);
            var pPath = save.Parameters.Add("$path", SqliteType.Text);
            var pKey = save.Parameters.Add("$key", SqliteType.Text);
            var pHash = save.Parameters.Add("$hash", SqliteType.Text);
            var pSize = save.Parameters.Add("$size", SqliteType.Integer);
            var pAt = save.Parameters.Add("$at", SqliteType.Text);
            pAt.Value = at;
            foreach (var resource in resources) {
                pKind.Value = resource.Kind;
                pPath.Value = resource.Path;
                pKey.Value = ReferenceKey(resource.Path);
                pHash.Value = (object?)resource.Hash ?? DBNull.Value;
                pSize.Value = Math.Max(0, resource.Bytes);
                await save.ExecuteNonQueryAsync(token);
                retained++;
            }
        }
        return retained;
    }

    internal static async Task MarkOrphanScanStaleAsync(SqliteConnection db, SqliteTransaction? tx, CancellationToken token)
    {
        if (!await HasTableAsync(db, "OrphanResourceScan", token, tx)) return;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE OrphanResourceScan SET IsStale=1,Revision=Revision+1 WHERE Id=1";
        await cmd.ExecuteNonQueryAsync(token);
    }
}
