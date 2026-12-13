using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

internal sealed class MediaDeletionConflictException(string message) : IOException(message);

// All cooperating Server processes use the same DB-adjacent admission lock.
// Shared permits cover file mutation through reference registration/rollback.
// The exclusive permit only drains in-flight writers while a durable fence is
// installed. It NEVER spans deletion IO or a wait for SQLite inside file IO.
internal static class MediaMutationGuard
{
    [DllImport("libc", SetLastError = true)] private static extern int flock(int fd, int operation);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool LockFileEx(IntPtr handle, uint flags, uint reserved, uint low, uint high, ref Overlapped offset);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UnlockFileEx(IntPtr handle, uint reserved, uint low, uint high, ref Overlapped offset);
    [StructLayout(LayoutKind.Sequential)] private struct Overlapped { public IntPtr Internal, InternalHigh; public uint Offset, OffsetHigh; public IntPtr Event; }

    internal static async Task<IDisposable> EnterAsync(string database, long? movieId, IEnumerable<string?> paths, CancellationToken token)
    {
        string?[] targets = paths.ToArray();
        IDisposable global = await AdmissionAsync(database, false, token);
        IDisposable? scoped = null;
        try {
            scoped = await ScopeAsync(database, movieId, targets, false, token);
            await CheckAsync(database, movieId, targets, token);
            return new Permits([global, scoped]);
        } catch { scoped?.Dispose(); global.Dispose(); throw; }
    }

    // Reuse the existing OS-lock mechanism, narrowed to the selected resources.
    // Unrelated downloads/generation may retain their shared global permit.
    internal static Task<IDisposable> DeletionAdmissionAsync(string database, long movieId, IEnumerable<string?> paths, CancellationToken token) =>
        ScopeAsync(database, movieId > 0 ? [movieId] : [], paths, true, token);

    internal static Task<IDisposable> DeletionAdmissionBatchAsync(string database, IEnumerable<long> movieIds, IEnumerable<string?> paths, CancellationToken token) =>
        ScopeAsync(database, movieIds, paths, true, token);

    private static Task<IDisposable> ScopeAsync(string database, long? movieId, IEnumerable<string?> paths, bool exclusive, CancellationToken token) =>
        ScopeAsync(database, movieId is > 0 ? [movieId.Value] : [], paths, exclusive, token);

    private static async Task<IDisposable> ScopeAsync(string database, IEnumerable<long> movieIds, IEnumerable<string?> paths, bool exclusive, CancellationToken token)
    {
        var keys = paths.Where(p => !string.IsNullOrWhiteSpace(p)).SelectMany(p => Aliases(p!)).Select(p => "path:" + (OperatingSystem.IsWindows() ? p.ToUpperInvariant() : p)).ToList();
        foreach (long movieId in movieIds) if (movieId > 0) keys.Add("movie:" + movieId);
        string directory = Path.GetFullPath(database) + ".delete-scopes";
        Directory.CreateDirectory(directory);
        // Hash keys onto 512 fixed reusable lock buckets (sorted ascending to prevent
        // deadlock) so long-running NAS installs never leak unbounded .delete-scopes files.
        string[] locks = keys
            .Select(static key => {
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
                return (hash[0] | (hash[1] << 8)) & 0x1FF;
            })
            .Distinct()
            .Order()
            .Select(bucket => Path.Combine(directory, $"bucket-{bucket:x3}")).ToArray();
        long deadline = Environment.TickCount64 + (exclusive ? 250 : 30_000);
        while (true) {
            var acquired = new List<IDisposable>();
            try {
                foreach (string path in locks) acquired.Add(await AdmissionAsync(path, exclusive, token, 0));
                return new Permits(acquired);
            } catch (MediaDeletionConflictException) {
                foreach (var permit in acquired.AsEnumerable().Reverse()) permit.Dispose();
                if (Environment.TickCount64 >= deadline) throw new MediaDeletionConflictException("选中的影片或视频文件正在写入，请稍后重试原删除任务。");
                await Task.Delay(10, token);
            } catch {
                foreach (var permit in acquired.AsEnumerable().Reverse()) permit.Dispose();
                throw;
            }
        }
    }

    private sealed class Permits(IReadOnlyList<IDisposable> permits) : IDisposable
    {
        private int disposed;
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) foreach (var permit in permits.Reverse()) permit.Dispose(); }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> HasDeleteProtectionsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object MountsCacheLock = new();
    private static string? cachedMountsRaw;
    private static (string HostRoot, string MountRoot)[] cachedMounts = [];

    internal static async Task CheckAsync(string database, long? movieId, IEnumerable<string?> paths, CancellationToken token)
    {
        string fullDb = Path.GetFullPath(database);
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private }.ToString());
        await db.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(db, SqliteOpenMode.ReadOnly, token);
        await CheckCoreAsync(db, fullDb, movieId, paths, token);
    }

    internal static async Task CheckBatchMoviesAsync(string database, IEnumerable<long> movieIds, IEnumerable<string?> paths, CancellationToken token)
    {
        string fullDb = Path.GetFullPath(database);
        long[] ids = movieIds.Where(id => id > 0).Distinct().ToArray();
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private }.ToString());
        await db.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(db, SqliteOpenMode.ReadOnly, token);
        await using var query = db.CreateCommand();
        if (!HasDeleteProtectionsCache.TryGetValue(fullDb, out bool hasTable) || !hasTable) {
            query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='DeleteProtections'";
            hasTable = Convert.ToInt64(await query.ExecuteScalarAsync(token)) > 0;
            if (hasTable) HasDeleteProtectionsCache[fullDb] = true;
            else return;
        }
        if (ids.Length > 0) {
            string idsJson = JsonSerializer.Serialize(ids);
            query.CommandText = "SELECT COUNT(*) FROM DeleteProtections WHERE MovieId IN (SELECT value FROM json_each($ids))";
            query.Parameters.AddWithValueSafe("$ids", idsJson);
            if (Convert.ToInt64(await query.ExecuteScalarAsync(token)) > 0)
                throw new MediaDeletionConflictException("影片存在未完成的删除任务，禁止修改；请继续或重试原删除任务。");
            query.CommandText = "SELECT COUNT(*) FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))";
            if (Convert.ToInt64(await query.ExecuteScalarAsync(token)) != ids.Length)
                throw new MediaDeletionConflictException("影片已不存在，禁止旧任务继续生成、覆盖或登记资源。");
        }
        foreach (string[] aliasChunk in paths.Where(p => !string.IsNullOrWhiteSpace(p)).SelectMany(p => Aliases(p!)).Distinct(StringComparer.Ordinal).Chunk(500)) {
            query.Parameters.Clear();
            query.CommandText = "SELECT COUNT(*) FROM DeleteProtectedPaths WHERE Path IN (SELECT value FROM json_each($paths))";
            query.Parameters.AddWithValueSafe("$paths", JsonSerializer.Serialize(aliasChunk));
            if (Convert.ToInt64(await query.ExecuteScalarAsync(token)) > 0)
                throw new MediaDeletionConflictException("文件受删除任务保护，禁止新增引用、覆盖或移动。");
        }
    }

    internal static async Task CheckCoreAsync(SqliteConnection db, string fullDb, long? movieId, IEnumerable<string?> paths, CancellationToken token)
    {
        await using var query = db.CreateCommand();
        if (!HasDeleteProtectionsCache.TryGetValue(fullDb, out bool hasTable) || !hasTable) {
            query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='DeleteProtections'";
            hasTable = Convert.ToInt64(await query.ExecuteScalarAsync(token)) > 0;
            if (hasTable) HasDeleteProtectionsCache[fullDb] = true;
            else return;
        }
        query.CommandText = "SELECT COUNT(*) FROM DeleteProtections WHERE MovieId=$movie";
        query.Parameters.AddWithValueSafe("$movie", movieId ?? -1);
        if (Convert.ToInt64(await query.ExecuteScalarAsync(token)) > 0) throw new MediaDeletionConflictException("影片存在未完成的删除任务，禁止修改；请继续或重试原删除任务。");
        if (movieId is > 0) {
            query.CommandText = "SELECT COUNT(*) FROM Movies WHERE Id=$movie";
            if (Convert.ToInt64(await query.ExecuteScalarAsync(token)) == 0)
                throw new MediaDeletionConflictException("影片已不存在，禁止旧任务继续生成、覆盖或登记资源。");
        }
        string[] aliases = paths.Where(p => !string.IsNullOrWhiteSpace(p)).SelectMany(p => Aliases(p!)).Distinct(StringComparer.Ordinal).ToArray();
        if (aliases.Length > 0) {
            query.Parameters.Clear();
            query.CommandText = "SELECT COUNT(*) FROM DeleteProtectedPaths WHERE Path IN (SELECT value FROM json_each($paths))";
            query.Parameters.AddWithValueSafe("$paths", JsonSerializer.Serialize(aliases));
            if (Convert.ToInt64(await query.ExecuteScalarAsync(token)) > 0) throw new MediaDeletionConflictException("文件受删除任务保护，禁止新增引用、覆盖或移动。");
        }
    }

    private static (string HostRoot, string MountRoot)[] ReadMounts()
    {
        string? raw = Environment.GetEnvironmentVariable("LMM_FNOS_MEDIA_MOUNTS");
        if (string.IsNullOrWhiteSpace(raw)) return [];
        lock (MountsCacheLock) {
            if (string.Equals(cachedMountsRaw, raw, StringComparison.Ordinal)) return cachedMounts;
            var list = new List<(string HostRoot, string MountRoot)>();
            using var map = JsonDocument.Parse(raw);
            foreach (var pair in map.RootElement.EnumerateObject()) {
                string? mount = pair.Value.GetString()?.TrimEnd('/');
                string root = pair.Name.TrimEnd('/');
                if (!string.IsNullOrWhiteSpace(mount) && !string.IsNullOrWhiteSpace(root))
                    list.Add((root, mount));
            }
            cachedMounts = list.ToArray();
            cachedMountsRaw = raw;
            return cachedMounts;
        }
    }

    internal static string ResolveHostPath(string path)
    {
        (string HostRoot, string MountRoot)[] mounts = ReadMounts();
        foreach ((string hostRoot, string mountRoot) in mounts) {
            if (path.StartsWith(mountRoot + "/", StringComparison.Ordinal))
                return Path.GetFullPath(hostRoot + path[mountRoot.Length..]);
        }
        return Path.GetFullPath(path);
    }

    internal static IEnumerable<string> Aliases(string path)
    {
        string full = Path.GetFullPath(path);
        yield return full;
        (string HostRoot, string MountRoot)[] mounts = ReadMounts();
        if (mounts.Length == 0) yield break;
        string host = full;
        foreach ((string hostRoot, string mountRoot) in mounts) {
            if (full.StartsWith(mountRoot + "/", StringComparison.Ordinal)) { host = Path.GetFullPath(hostRoot + full[mountRoot.Length..]); break; }
        }
        yield return host;
        foreach ((string hostRoot, string mountRoot) in mounts) {
            if (host.StartsWith(hostRoot + "/", StringComparison.Ordinal)) yield return mountRoot + host[hostRoot.Length..];
        }
    }

    internal static async Task<IDisposable> AdmissionAsync(string database, bool exclusive, CancellationToken token, int waitMs = 30_000)
    {
        string admissionPath = Path.GetFullPath(database) + ".delete-admission";
        // Program takes the startup admission before the migration layer has
        // created the data directory on a fresh install. Never let a missing
        // parent directory prevent the Bridge from booting.
        Directory.CreateDirectory(Path.GetDirectoryName(admissionPath)!);
        var stream = new FileStream(admissionPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        try {
            long deadline = Environment.TickCount64 + waitMs;
            while (true) {
                token.ThrowIfCancellationRequested();
                bool locked;
                if (OperatingSystem.IsLinux()) {
                    locked = flock(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), (exclusive ? 2 : 1) | 4) == 0;
                    if (!locked && Marshal.GetLastPInvokeError() is not (11 or 4)) throw new IOException("无法取得媒体写入保护锁。", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
                } else if (OperatingSystem.IsWindows()) {
                    var position = new Overlapped();
                    locked = LockFileEx(stream.SafeFileHandle.DangerousGetHandle(), exclusive ? 3u : 1u, 0, 1, 0, ref position);
                    if (!locked && Marshal.GetLastPInvokeError() != 33) throw new IOException("无法取得媒体写入保护锁。", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
                } else throw new PlatformNotSupportedException("当前平台未验证媒体删除保护锁。");
                if (locked) return new Permit(stream);
                if (Environment.TickCount64 >= deadline) throw new MediaDeletionConflictException("等待已有媒体写入结束超时；未执行删除，可重试原任务。");
                await Task.Delay(25, token);
            }
        } catch { stream.Dispose(); throw; }
    }

    private sealed class Permit(FileStream stream) : IDisposable
    {
        private int disposed;
        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            if (OperatingSystem.IsLinux()) flock(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), 8);
            else { var position = new Overlapped(); UnlockFileEx(stream.SafeFileHandle.DangerousGetHandle(), 0, 1, 0, ref position); }
            stream.Dispose();
        }
    }
}
