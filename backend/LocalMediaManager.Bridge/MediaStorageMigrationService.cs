using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

/// <summary>Copies only LMM-managed resources when the MediaStorage root changes.</summary>
internal sealed class MediaStorageMigrationService
{
    private static readonly HashSet<string> ManagedSubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt"
    };

    private sealed record PathRow(string Table, string KeyColumn, string Column, long Id, string Path);

    public async Task MigrateAsync(SqliteConnection connection, SqliteTransaction transaction, string oldRoot, string newRoot, CancellationToken token)
    {
        oldRoot = NormalizeRoot(oldRoot);
        newRoot = NormalizeRoot(newRoot);
        if (string.Equals(oldRoot, newRoot, StringComparison.OrdinalIgnoreCase)) return;
        List<PathRow> rows = await ReadRowsAsync(connection, transaction, oldRoot, token);
        List<string> subtitleFiles = ReadManagedSubtitleFiles(oldRoot);
        var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (PathRow row in rows)
                await CopyVerifiedAsync(row.Path, Destination(oldRoot, newRoot, row.Path), created, token);
            foreach (string subtitlePath in subtitleFiles)
                await CopyVerifiedAsync(subtitlePath, Destination(oldRoot, newRoot, subtitlePath), created, token);
            foreach (PathRow row in rows)
                await UpdateAsync(connection, transaction, row, Destination(oldRoot, newRoot, row.Path), token);
        }
        catch
        {
            foreach (string path in created.OrderByDescending(value => value.Length))
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
            throw;
        }
    }

    private static List<string> ReadManagedSubtitleFiles(string root)
    {
        var files = new List<string>();
        if (!Directory.Exists(root)) return files;
        IEnumerable<DirectoryInfo> movieDirs;
        try { movieDirs = new DirectoryInfo(root).EnumerateDirectories(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return files; }

        foreach (DirectoryInfo movieDir in movieDirs)
        {
            if (movieDir.Name.StartsWith('.')) continue;
            if ((movieDir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            AddManagedSubtitleFiles(movieDir, files);
            DirectoryInfo subDir = new(Path.Combine(movieDir.FullName, "subtitles"));
            if (subDir.Exists && (subDir.Attributes & FileAttributes.ReparsePoint) == 0)
                AddManagedSubtitleFiles(subDir, files);
        }
        return files;
    }

    private static void AddManagedSubtitleFiles(DirectoryInfo directory, List<string> files)
    {
        try
        {
            foreach (FileInfo file in directory.EnumerateFiles())
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LinkTarget is not null) continue;
                if (!ManagedSubtitleExtensions.Contains(file.Extension)) continue;
                files.Add(file.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<List<PathRow>> ReadRowsAsync(SqliteConnection connection, SqliteTransaction transaction, string root, CancellationToken token)
    {
        var rows = new List<PathRow>();
        await ReadTableAsync("Movies", "Id", "NfoPath");
        await ReadTableAsync("Images", "Id", "FilePath");
        await ReadTableAsync("NfoDocuments", "Id", "FilePath");
        await ReadTableAsync("ImageCacheEntries", "Id", "CachePath");
        await ReadTableAsync("ImageCacheEntries", "Id", "SourceImagePath");
        await ReadTableAsync("GeneratedCoverInfo", "MovieId", "GeneratedCoverPath");
        return rows;

        async Task ReadTableAsync(string table, string keyColumn, string column)
        {
            if (!await TableExistsAsync(table)) return;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT {keyColumn}, {column} FROM {table} WHERE trim(COALESCE({column},''))<>''";
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                if (reader.IsDBNull(1)) continue;
                string path = reader.GetString(1);
                if (IsUnderRoot(path, root)) rows.Add(new(table, keyColumn, column, reader.GetInt64(0), path));
            }
        }

        Task<bool> TableExistsAsync(string table) => SqlitePriority.TableExistsAsync(connection, table, token, transaction);
    }

    private static async Task UpdateAsync(SqliteConnection connection, SqliteTransaction transaction, PathRow row, string destination, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE {row.Table} SET {row.Column}=$path WHERE {row.KeyColumn}=$id AND {row.Column}=$old";
        command.Parameters.AddWithValueSafe("$path", destination);
        command.Parameters.AddWithValueSafe("$old", row.Path);
        command.Parameters.AddWithValueSafe("$id", row.Id);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task CopyVerifiedAsync(string source, string destination, ISet<string> created, CancellationToken token)
    {
        if (!File.Exists(source)) throw new FileNotFoundException($"媒体资源迁移源文件不存在：{source}", source);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination))
        {
            if (!FilesEqual(source, destination)) throw new IOException($"媒体资源迁移目标已存在且内容不同：{destination}");
            return;
        }
        await using (FileStream input = File.OpenRead(source))
        await using (FileStream output = File.Create(destination))
            await input.CopyToAsync(output, token);
        if (!FilesEqual(source, destination)) throw new IOException($"媒体资源迁移校验失败：{source}");
        created.Add(destination);
    }

    private static bool FilesEqual(string left, string right)
    {
        FileInfo leftInfo = new(left);
        FileInfo rightInfo = new(right);
        if (leftInfo.Length != rightInfo.Length) return false;
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(File.ReadAllBytes(left)), SHA256.HashData(File.ReadAllBytes(right)));
    }

    private static string Destination(string oldRoot, string newRoot, string path) => Path.Combine(newRoot, Path.GetRelativePath(oldRoot, Path.GetFullPath(path)));

    private static bool IsUnderRoot(string path, string root)
    {
        try
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string NormalizeRoot(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
