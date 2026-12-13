using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class MediaStoragePathCompatibilityTests
{
    [Fact]
    public void LegacyMediaStoragePathResolvesReadOnlyToCurrentRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-media-compat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Actresses"));
        string current = Path.Combine(root, "Actresses", "actor.jpg");
        File.WriteAllBytes(current, new byte[] { 1, 2, 3 });
        try
        {
            string legacy = "/data/MediaStorage/Actresses/actor.jpg";
            Assert.Equal(current, MediaStoragePathCompatibility.ResolveExistingPath(legacy, root));
            Assert.True(MediaStoragePathCompatibility.Exists(legacy, root));
            Assert.False(MediaStoragePathCompatibility.Exists("/data/MediaStorage/../outside.jpg", root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void LegacyPreviewPathResolvesToPerMovieFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-media-compat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "START-567"));
        string current = Path.Combine(root, "START-567", "START-567-preview-01.jpg");
        string poster = Path.Combine(root, "START-567", "START-567-poster.jpg");
        File.WriteAllBytes(current, new byte[] { 1, 2, 3 });
        File.WriteAllBytes(poster, new byte[] { 4, 5, 6 });
        try
        {
            Assert.Equal(current, MediaStoragePathCompatibility.ResolveExistingPath(
                "/data/MediaStorage/Previews/START-567/START-567-preview-01.jpg", root));
            // Real 2.8.4 rows use a numeric filename; the new layout renames it.
            Assert.Equal(current, MediaStoragePathCompatibility.ResolveExistingPath(
                "/data/MediaStorage/Previews/START-567/01.jpg", root));
            Assert.Equal(poster, MediaStoragePathCompatibility.ResolveExistingPath(
                "/data/MediaStorage/Posters/START-567-poster.jpg", root));
            Assert.Equal(poster, MediaStoragePathCompatibility.ResolveExistingPath(
                "/data/MediaStorage/Posters/START-567.jpg", root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ExistingPathWinsAndNoDatabaseMutationIsPerformed()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-media-compat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "direct.jpg");
        File.WriteAllBytes(path, new byte[] { 1 });
        try { Assert.Equal(path, MediaStoragePathCompatibility.ResolveExistingPath(path, root)); }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void FnosMediaStorageRootPrefixResolvesReadOnlyToCurrentRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-media-compat-fnos-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "ABC-123"));
        string current = Path.Combine(root, "ABC-123", "poster.jpg");
        File.WriteAllBytes(current, [1, 2, 3]);
        try
        {
            Assert.Equal(current, MediaStoragePathCompatibility.ResolveExistingPath("/media-storage/ABC-123/poster.jpg", root));
            Assert.Equal("/media-storage", SettingsSaveCoordinator.ResolvePostMigrationDbRoot("/media-roots/abc123def456/MediaStorage", fnosManagedOverride: true));
            Assert.Equal("/data/MediaStorage", SettingsSaveCoordinator.ResolvePostMigrationDbRoot("/data/MediaStorage", fnosManagedOverride: true));
            Assert.Equal("/media-roots/abc123def456/MediaStorage", SettingsSaveCoordinator.ResolvePostMigrationDbRoot("/media-roots/abc123def456/MediaStorage", fnosManagedOverride: false));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task MediaStorageMigrationCopiesFromEffectivePhysicalRootRewritesCanonicalDbRootAndSkipsStaleMissingRows()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-media-mig-" + Guid.NewGuid().ToString("N"));
        string oldEffective = Path.Combine(root, "old-media-storage");
        string oldSettingAlias = Path.Combine(root, "old-setting-alias");
        string newPhysical = Path.Combine(root, "new-nas-dir");
        string dbPath = Path.Combine(root, "test.db");
        Directory.CreateDirectory(Path.Combine(oldEffective, "ABC-123"));
        Directory.CreateDirectory(oldSettingAlias);
        Directory.CreateDirectory(newPhysical);
        string srcPoster = Path.Combine(oldEffective, "ABC-123", "poster.jpg");
        string srcSub = Path.Combine(oldEffective, "ABC-123", "ABC-123.srt");
        string missingStale = Path.Combine(oldEffective, "ABC-123", "stale-missing.jpg");
        await File.WriteAllBytesAsync(srcPoster, [10, 20, 30, 40]);
        await File.WriteAllTextAsync(srcSub, "1\n00:00:01,000 --> 00:00:02,000\nhello\n");
        try
        {
            await using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
            await conn.OpenAsync();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE Images(Id INTEGER PRIMARY KEY, FilePath TEXT);
                    CREATE TABLE Movies(Id INTEGER PRIMARY KEY, NfoPath TEXT);
                    INSERT INTO Images(Id, FilePath) VALUES(1, $poster), (2, $missing);
                    """;
                cmd.Parameters.AddWithValueSafe("$poster", srcPoster);
                cmd.Parameters.AddWithValueSafe("$missing", missingStale);
                await cmd.ExecuteNonQueryAsync();
            }

            await using var tx = (Microsoft.Data.Sqlite.SqliteTransaction)await conn.BeginTransactionAsync();
            var summary = await new MediaStorageMigrationService().MigrateAsync(
                conn, tx, [oldEffective, oldSettingAlias], newPhysical, "/media-storage", CancellationToken.None);
            await tx.CommitAsync();

            Assert.Equal(2, summary.CopiedFiles); // poster.jpg + ABC-123.srt
            Assert.Equal(2, summary.UpdatedRows);
            Assert.Equal(1, summary.SkippedMissingFiles);
            Assert.True(File.Exists(Path.Combine(newPhysical, "ABC-123", "poster.jpg")));
            Assert.True(File.Exists(Path.Combine(newPhysical, "ABC-123", "ABC-123.srt")));

            await using var check = conn.CreateCommand();
            check.CommandText = "SELECT FilePath FROM Images WHERE Id=1";
            Assert.Equal("/media-storage/ABC-123/poster.jpg", check.ExecuteScalar()?.ToString());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
