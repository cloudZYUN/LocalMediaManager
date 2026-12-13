using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed partial class ImageWorkflowService
{
    private sealed record RepairImageRow(long Id, string Type, string Path, bool Protected, string Updated);

    private async Task<List<RepairImageRow>> RepairRowsAsync(long movieId, CancellationToken token, SqliteConnection? borrowed = null, SqliteTransaction? tx = null)
    {
        await using var owned = borrowed is null ? await OpenAsync(SqliteOpenMode.ReadOnly, token) : null;
        await using var read = (borrowed ?? owned!).CreateCommand(); read.Transaction = tx;
        read.CommandText = "SELECT Id,ImageType,COALESCE(FilePath,''),IsLocked=1 OR Ownership='User',UpdatedAt FROM Images WHERE MovieId=$id AND ImageType IN ('Poster','Fanart','BigPic','Thumbnail','Preview','ExtraPic') ORDER BY Id";
        read.Parameters.AddWithValueSafe("$id", movieId);
        var rows = new List<RepairImageRow>();
        await using var reader = await read.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) rows.Add(new(reader.GetInt64(0),
            reader.GetString(1) switch {
                "BigPic" or "Thumbnail" => "Fanart",
                "ExtraPic" => "Preview",
                var other => other,
            },
            reader.GetString(2), reader.GetBoolean(3), reader.GetString(4)));
        return rows;
    }

    private static async Task<bool> RepairFileValidAsync(string path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try {
            // Unlike File.Exists, distinguish denied access from a missing file.
            File.GetAttributes(path);
            return (await ImageFileValidator.ValidateAsync(path, null, token, verifyDecode: true)).Valid;
        } catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public async Task<string[]> MissingRepairImagesAsync(long movieId, CancellationToken token, bool includePreview = false)
    {
        var rows = await RepairRowsAsync(movieId, token);
        string[] checkTypes = includePreview ? ["Poster", "Fanart", "Preview"] : ["Poster", "Fanart"];
        var missing = new List<string>();
        foreach (string type in checkTypes) {
            bool valid = false;
            foreach (var row in rows.Where(row => row.Type == type))
                if (await RepairFileValidAsync(row.Path, token)) { valid = true; break; }
            if (!valid) missing.Add(type);
        }
        return missing.ToArray();
    }

    public async Task<bool> AttachRepairImageAsync(long movieId, string type, string path, string provider, CancellationToken token)
    {
        string normalizedType = type.Equals("ExtraPic", StringComparison.OrdinalIgnoreCase) ? "Preview" : type;
        if (normalizedType is not ("Poster" or "Fanart" or "Preview")) throw new ArgumentException("仅支持 Poster/Fanart/Preview 修复。");
        using var permit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [path], token);
        var before = (await RepairRowsAsync(movieId, token)).Where(row => row.Type == normalizedType).ToArray();
        foreach (var row in before) if (await RepairFileValidAsync(row.Path, token)) return false;
        if (before.Any(row => row.Protected)) throw new IOException($"{normalizedType} 为用户指定或锁定图片，请先核实原图片。");
        // All stat/decode/hash work precedes the short SQL-only transaction.
        var validation = await ImageFileValidator.ValidateAsync(path, null, token, verifyDecode: true);
        if (!validation.Valid) throw new IOException(validation.Error ?? "图片不可用。");
        await using var db = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using var tx = db.BeginTransaction(deferred: false);
        var current = (await RepairRowsAsync(movieId, token, db, tx)).Where(row => row.Type == normalizedType).ToArray();
        if (!before.SequenceEqual(current)) throw new IOException("图片关联已变化，请重试修复；当前图片未覆盖。");
        await using (var shared = db.CreateCommand()) {
            shared.Transaction = tx;
            shared.CommandText = "SELECT COUNT(*) FROM Images WHERE MovieId<>$id AND FilePath=$path";
            shared.Parameters.AddWithValueSafe("$id", movieId); shared.Parameters.AddWithValueSafe("$path", path);
            if (Convert.ToInt64(await shared.ExecuteScalarAsync(token)) > 0) throw new IOException("图片已被其他影片引用，不自动重新关联。");
        }
        bool isPrimary = !normalizedType.Equals("Preview", StringComparison.OrdinalIgnoreCase);
        await RegisterImageAsync(db, movieId, normalizedType, path, validation, "Provider", false, isPrimary, provider, token, tx);
        await tx.CommitAsync(token);
        await InvalidateMovieCacheAsync(movieId, token);
        return true;
    }

    public async Task<IReadOnlyList<string>> RecoverRepairImagesAsync(SyncMovie movie, CancellationToken token)
    {
        var notes = new List<string>();
        var rows = await RepairRowsAsync(movie.Id, token);
        foreach (var type in new[] { "Poster", "Fanart" }) {
            bool valid = false;
            foreach (var row in rows.Where(row => row.Type == type))
                if (await RepairFileValidAsync(row.Path, token)) { valid = true; break; }
            if (valid) continue;
            if (rows.Any(row => row.Type == type && row.Protected)) { notes.Add($"{type} 为用户指定或锁定图片，未替换。"); continue; }
            foreach (var candidate in await RepairCandidatesAsync(movie, type, token)) {
                if (HasRepairLink(candidate)) continue;
                if (await RepairFileValidAsync(candidate, token)) {
                    if (await AttachRepairImageAsync(movie.Id, type, candidate, "LocalRecovery", token)) notes.Add($"{type} 已恢复已有图片关联。");
                    break;
                }
            }
        }
        // Reuse existing invalidation even when originals are already healthy.
        // Only thumbnails are evicted; originals and NFO are never deleted.
        await InvalidateMovieCacheAsync(movie.Id, token);
        return notes;
    }

    private async Task<string[]> RepairCandidatesAsync(SyncMovie movie, string type, CancellationToken token)
    {
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var media = new HashSet<string>(paths.Comparer);
        var genericDirectories = new Dictionary<string, bool>(paths.Comparer);
        await using var db = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        await using (var read = db.CreateCommand()) {
            read.CommandText = "SELECT FilePath FROM MediaFiles WHERE MovieId=$id AND MediaType='Video'";
            read.Parameters.AddWithValueSafe("$id", movie.Id);
            await using var reader = await read.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) media.Add(Path.GetFullPath(reader.GetString(0)));
        }
        long codeCount = await ScalarLongAsync(db, "SELECT COUNT(*) FROM Movies WHERE Code=$code COLLATE NOCASE", token, ("$code", movie.Code));
        foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".webp" }) {
            // Exact configured naming only; an ambiguous shared code is not proof.
            if (!string.IsNullOrWhiteSpace(movie.Code) && codeCount == 1)
                paths.Add((await pathResolver.ResolveForMovieAsync(movie.Id, type, ext, cancellationToken: token)).FullPath);
            foreach (var video in media) {
                string directory = Path.GetDirectoryName(video)!;
                string stem = Path.GetFileNameWithoutExtension(video);
                string suffix = type.ToLowerInvariant();
                paths.Add(Path.Combine(directory, stem + "-" + suffix + ext));
                paths.Add(Path.Combine(directory, stem + "." + suffix + ext));
                if (type == "Poster") paths.Add(Path.Combine(directory, stem + ext));
                if (codeCount == 1 && System.Text.RegularExpressions.Regex.IsMatch(movie.Code, "^[A-Za-z0-9_-]+$")) {
                    paths.Add(Path.Combine(directory, movie.Code + "-" + suffix + ext));
                    paths.Add(Path.Combine(directory, movie.Code + "." + suffix + ext));
                }
                // Generic poster/fanart is safe only in a directory containing
                // exclusively this movie's registered videos, with no foreign refs.
                if (!genericDirectories.ContainsKey(directory) && Directory.Exists(directory)) {
                    var videos = Directory.EnumerateFiles(directory).Where(MediaFileExtensions.IsLibraryVideoFile).Take(201).ToArray();
                    string dirPrefix = directory + Path.DirectorySeparatorChar;
                    long foreign = await ScalarLongAsync(db, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId<>$id AND FilePath>=$dir AND FilePath<$dirUpper", token, ("$id", movie.Id), ("$dir", dirPrefix), ("$dirUpper", dirPrefix + "￿"));
                    genericDirectories[directory] = foreign == 0 && videos.Length is > 0 and <= 200 && videos.All(p => media.Contains(Path.GetFullPath(p)));
                }
                if (genericDirectories.GetValueOrDefault(directory)) paths.Add(Path.Combine(directory, suffix + ext));
            }
        }
        // Filter to physically existing files before running symlink or DB ownership checks.
        var existingPaths = paths.Where(File.Exists).ToArray();
        var safe = new List<string>(existingPaths.Length);
        foreach (var path in existingPaths) {
            if (await ScalarLongAsync(db, "SELECT COUNT(*) FROM Images WHERE MovieId<>$id AND FilePath=$path", token, ("$id", movie.Id), ("$path", path)) == 0) safe.Add(path);
        }
        return safe.ToArray();
    }

    private static bool HasRepairLink(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if (new FileInfo(current).LinkTarget is not null) return true;
        return false;
    }
}
