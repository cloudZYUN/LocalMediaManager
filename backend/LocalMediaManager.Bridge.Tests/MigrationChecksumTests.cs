using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class MigrationChecksumTests
{
    [Fact]
    public async Task OrphanSnapshotMigrationDetachesEvidenceFromTaskHistoryWithoutDroppingRows()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await ExecuteAsync(connection, """
            PRAGMA foreign_keys=ON;
            CREATE TABLE Tasks(Id INTEGER PRIMARY KEY AUTOINCREMENT,TaskType TEXT NOT NULL,Status TEXT NOT NULL);
            CREATE TABLE RetainedResources(Id INTEGER PRIMARY KEY);
            CREATE TABLE OrphanResourceScan(Id INTEGER PRIMARY KEY,LastTaskId INTEGER,CompletedTaskId INTEGER);
            INSERT INTO OrphanResourceScan VALUES(1,90,90);
            CREATE TABLE OrphanResourceScanItems(
                ScanTaskId INTEGER NOT NULL REFERENCES Tasks(Id) ON DELETE CASCADE,
                ResourceId INTEGER NOT NULL REFERENCES RetainedResources(Id) ON DELETE CASCADE,
                Classification TEXT NOT NULL,Reason TEXT NOT NULL,Size INTEGER NOT NULL,IdentityTicket TEXT,
                PRIMARY KEY(ScanTaskId,ResourceId));
            CREATE INDEX IX_OrphanResourceScanItems_Page ON OrphanResourceScanItems(ScanTaskId,Classification,ResourceId);
            CREATE TRIGGER OrphanResourceScan_KeepLatest BEFORE DELETE ON Tasks
            WHEN EXISTS(SELECT 1 FROM OrphanResourceScan WHERE CompletedTaskId=OLD.Id)
            BEGIN SELECT RAISE(ABORT,'Latest orphan resource snapshot is still in use'); END;
            INSERT INTO Tasks VALUES(90,'OrphanResourceScan','Completed');
            INSERT INTO RetainedResources VALUES(90);
            INSERT INTO OrphanResourceScanItems VALUES(90,90,'Confirmed','isolated evidence',12,'ticket');
            """);

        string migration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", "0028_OrphanScanSnapshotLifetime.sql"));
        await ExecuteAsync(connection, migration);
        await ExecuteAsync(connection, "DELETE FROM Tasks WHERE Id=90");

        Assert.Equal("1", await ScalarAsync(connection, "SELECT COUNT(*) FROM OrphanResourceScanItems WHERE ScanTaskId=90 AND ResourceId=90"));
        Assert.Equal("1", await ScalarAsync(connection, "SELECT COUNT(*) FROM RetainedResources WHERE Id=90"));
        Assert.Equal("90", await ScalarAsync(connection, "SELECT CompletedTaskId FROM OrphanResourceScan WHERE Id=1"));
        Assert.Equal("ok", await ScalarAsync(connection, "PRAGMA integrity_check"));
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check")));
    }

    [Theory]
    [InlineData("\n", "\r\n")]
    [InlineData("\r\n", "\n")]
    public async Task AppliedMigrationAcceptsEquivalentLineEndings(string recordedLineEnding, string fileLineEnding)
    {
        const string sql = "CREATE TABLE Sample(\n    Id INTEGER PRIMARY KEY\n);\n";
        await WithDatabaseAsync(async (connection, directory) => {
            string recordedSql = sql.Replace("\n", recordedLineEnding);
            await RecordMigrationAsync(connection, 14, Hash(recordedSql));
            await File.WriteAllTextAsync(Path.Combine(directory, "0014_Sample.sql"), sql.Replace("\n", fileLineEnding));

            IReadOnlyList<int> applied = await DatabaseUpgradeRunner.ApplyPendingAsync(connection, directory);

            Assert.Empty(applied);
        });
    }

    [Fact]
    public async Task AppliedMigrationStillRejectsSqlContentChanges()
    {
        const string original = "CREATE TABLE Sample(Id INTEGER PRIMARY KEY);\n";
        await WithDatabaseAsync(async (connection, directory) => {
            await RecordMigrationAsync(connection, 14, Hash(original));
            await File.WriteAllTextAsync(Path.Combine(directory, "0014_Sample.sql"),
                "CREATE TABLE Sample(Id TEXT PRIMARY KEY);\r\n");

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                DatabaseUpgradeRunner.ApplyPendingAsync(connection, directory));
        });
    }

    [Theory]
    [InlineData("1e9a4ddf3c8d13e876c16bc07aa47055f624e5e80f47bf40d5a36d990cb0c850")]
    [InlineData("4195bae9f21a0a72742388ab9f4b56b4eaf80e922a9a4286efb3902351ace89d")]
    public async Task Migration0024AcceptsOnlyConfirmedHistoricalChecksums(string checksum)
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-0024-compatibility-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data"));
        try {
            await DatabaseUpgradeRunner.InitializeFreshAsync(root);
            string database = Path.Combine(root, "data", "LocalMediaManager.db");
            await using (var connection = new SqliteConnection($"Data Source={database}")) {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM SchemaMigrations WHERE Version=25; UPDATE SchemaMigrations SET Checksum=$checksum WHERE Version=24; UPDATE DatabaseMetadata SET Value=$schema WHERE Key='SchemaVersion';";
                command.Parameters.AddWithValue("$checksum", checksum);
                command.Parameters.AddWithValue("$schema", checksum.StartsWith("4195", StringComparison.Ordinal) ? "24" : "23");
                await command.ExecuteNonQueryAsync();
            }
            DatabaseUpgradeReport report = await DatabaseUpgradeRunner.UpgradeAsync(root, confirm: true);
            Assert.Equal([25], report.AppliedVersions);
            await using var verify = new SqliteConnection($"Data Source={database};Mode=ReadOnly");
            await verify.OpenAsync();
            Assert.Equal("23", await ScalarAsync(verify, "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'"));
            Assert.Equal(2, Convert.ToInt32(await ScalarAsync(verify, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('IX_Movies_NormalizedCodeExpression','IX_MediaFiles_NormalizedFileHashExpression')")));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Migration0024RejectsUnknownChecksumWithoutWriting()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-0024-unknown-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data"));
        try {
            await DatabaseUpgradeRunner.InitializeFreshAsync(root);
            string database = Path.Combine(root, "data", "LocalMediaManager.db");
            await using (var connection = new SqliteConnection($"Data Source={database}")) {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE SchemaMigrations SET Checksum='aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa' WHERE Version=24";
                await command.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();
            string before = Convert.ToHexString(await File.ReadAllBytesAsync(database));
            await Assert.ThrowsAsync<InvalidDataException>(() => DatabaseUpgradeRunner.UpgradeAsync(root, confirm: true));
            string after = Convert.ToHexString(await File.ReadAllBytesAsync(database));
            Assert.Equal(before, after);
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NewMigrationStoresCanonicalLineEndingChecksum()
    {
        const string sql = "CREATE TABLE Sample(\n    Id INTEGER PRIMARY KEY\n);\n";
        await WithDatabaseAsync(async (connection, directory) => {
            await File.WriteAllTextAsync(Path.Combine(directory, "0014_Sample.sql"), sql.Replace("\n", "\r\n"));

            IReadOnlyList<int> applied = await DatabaseUpgradeRunner.ApplyPendingAsync(connection, directory);

            Assert.Equal([14], applied);
            Assert.Equal(Hash(sql), await ScalarAsync(connection, "SELECT Checksum FROM SchemaMigrations WHERE Version=14"));
        });
    }

    [Fact]
    public async Task RepeatedConfirmedUpgradeWithoutPendingMigrationsDoesNotCreateAnotherBackup()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-upgrade-noop-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            await DatabaseUpgradeRunner.InitializeFreshAsync(root);

            DatabaseUpgradeReport report = await DatabaseUpgradeRunner.UpgradeAsync(root, confirm: true);

            Assert.Equal("Completed", report.Status);
            Assert.NotNull(report.Backup);
            Assert.True(File.Exists(report.Backup));
            Assert.Empty(report.AppliedVersions);
            Assert.Equal("No pending migrations; verified pre-upgrade backup created.", report.Validation);
        } finally {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WalDatabaseCanBeOpenedRepeatedlyWithoutReapplyingMigrationsOrChangingData()
    {
        string fixtureRoot = Path.Combine(Path.GetTempPath(), "lmm-upgrade-wal-fixture", Guid.NewGuid().ToString("N"));
        string testRoot = Path.Combine(Path.GetTempPath(), "lmm-upgrade-wal-tests", Guid.NewGuid().ToString("N"));
        string fixtureDatabase = Path.Combine(fixtureRoot, "data", "LocalMediaManager.db");
        string testDataDirectory = Path.Combine(testRoot, "data");
        string testDatabase = Path.Combine(testDataDirectory, "LocalMediaManager.db");
        Directory.CreateDirectory(testDataDirectory);
        try {
            await DatabaseUpgradeRunner.InitializeFreshAsync(fixtureRoot);
            await using (var writer = new SqliteConnection($"Data Source={fixtureDatabase};Mode=ReadWrite")) {
                await writer.OpenAsync();
                await ExecuteAsync(writer, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
                await ExecuteAsync(writer, "INSERT OR REPLACE INTO DatabaseMetadata(Key,Value) VALUES('WalRecoveryProbe','preserved')");

                File.Copy(fixtureDatabase, testDatabase);
                File.Copy(fixtureDatabase + "-wal", testDatabase + "-wal");
            }
            SqliteConnection.ClearAllPools();

            Assert.True(File.Exists(testDatabase + "-wal"));
            for (int attempt = 0; attempt < 3; attempt++) {
                DatabaseUpgradeReport report = await DatabaseUpgradeRunner.UpgradeAsync(testRoot, confirm: true);
                Assert.Equal("Completed", report.Status);
                Assert.NotNull(report.Backup);
                Assert.True(File.Exists(report.Backup));
                Assert.Empty(report.AppliedVersions);
            }

            await using var verify = new SqliteConnection($"Data Source={testDatabase};Mode=ReadOnly");
            await verify.OpenAsync();
            Assert.Equal("preserved", await ScalarAsync(verify,
                "SELECT Value FROM DatabaseMetadata WHERE Key='WalRecoveryProbe'"));
            Assert.Equal("49", await ScalarAsync(verify,
                "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'"));
            Assert.Equal("49", await ScalarAsync(verify,
                "SELECT MAX(Version) FROM SchemaMigrations"));
            Assert.Equal(
                Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "migrations"), "*.sql").Length.ToString(),
                await ScalarAsync(verify, "SELECT COUNT(*) FROM SchemaMigrations"));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(fixtureRoot)) Directory.Delete(fixtureRoot, recursive: true);
            if (Directory.Exists(testRoot)) Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ConfirmedUpgradeFromSchema18CreatesBackupAndAppliesIdentityMigrations()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-upgrade-18-to-19-tests", Guid.NewGuid().ToString("N"));
        string dataDirectory = Path.Combine(root, "data");
        string database = Path.Combine(dataDirectory, "LocalMediaManager.db");
        Directory.CreateDirectory(dataDirectory);
        try {
            await using (var connection = new SqliteConnection($"Data Source={database}")) {
                await connection.OpenAsync();
                string migrations = Path.Combine(AppContext.BaseDirectory, "migrations");
                for (int version = 1; version <= 18; version++) {
                    string file = Directory.GetFiles(migrations, $"{version:0000}_*.sql").Single();
                    string sql = await File.ReadAllTextAsync(file);
                    await ExecuteAsync(connection, sql);
                    await RecordMigrationAsync(connection, version, MigrationChecksum.Canonical(sql));
                }
                await ExecuteAsync(connection, "INSERT INTO Libraries(Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType) VALUES('Existing',1,0,'now','now','Standard')");
            }
            SqliteConnection.ClearAllPools();

            DatabaseUpgradeReport report = await DatabaseUpgradeRunner.UpgradeAsync(root, confirm: true);

            Assert.Equal([19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49], report.AppliedVersions);
            Assert.NotNull(report.Backup);
            Assert.True(File.Exists(report.Backup));
            await using var verify = new SqliteConnection($"Data Source={database};Mode=ReadOnly");
            await verify.OpenAsync();
            Assert.Equal("LocalStorage", await ScalarAsync(verify, "SELECT SourceType FROM Libraries"));
            Assert.Equal("Online", await ScalarAsync(verify, "SELECT AvailabilityStatus FROM Libraries"));
            Assert.Equal("49", await ScalarAsync(verify, "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'"));
            Assert.Equal(string.Empty, await ScalarAsync(verify, "SELECT RenamedByLmm FROM MediaFiles LIMIT 1"));
        } finally {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CustomActorCategoriesMigrationPreservesExistingActorsAndSeedsDefaultCategories()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-0040-custom-actor-categories", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data"));
        try {
            await DatabaseUpgradeRunner.InitializeFreshAsync(root);
            string database = Path.Combine(root, "data", "LocalMediaManager.db");
            await using var verify = new SqliteConnection($"Data Source={database};Mode=ReadWrite");
            await verify.OpenAsync();

            Assert.Equal("49", await ScalarAsync(verify, "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'"));
            Assert.Equal("4", await ScalarAsync(verify, "SELECT COUNT(*) FROM ActorCategories"));
            Assert.Equal("国产网红 / 博主", await ScalarAsync(verify, "SELECT Name FROM ActorCategories WHERE SortOrder=0"));

            await ExecuteAsync(verify, """
                INSERT INTO Actors(Name,NormalizedName,CreatedAt,UpdatedAt)
                VALUES('Sample Scraper Actor','sample scraper actor','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z');
                """);
            Assert.Equal("Scraper", await ScalarAsync(verify, "SELECT Source FROM Actors WHERE Name='Sample Scraper Actor'"));
            Assert.Equal("Unknown", await ScalarAsync(verify, "SELECT AvatarFetchStatus FROM Actors WHERE Name='Sample Scraper Actor'"));
            Assert.Equal(string.Empty, await ScalarAsync(verify, "SELECT COALESCE(CategoryId,'') FROM Actors WHERE Name='Sample Scraper Actor'"));
            Assert.Equal("ok", await ScalarAsync(verify, "PRAGMA integrity_check"));
            Assert.Equal("0", await ScalarAsync(verify, "SELECT COUNT(*) FROM pragma_foreign_key_check"));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ActorAvatarFetchStateMigrationAddsColumnsAndPreservesActors()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-0041-actor-avatar-state", Guid.NewGuid().ToString("N"));
        string dataDirectory = Path.Combine(root, "data");
        string database = Path.Combine(dataDirectory, "LocalMediaManager.db");
        Directory.CreateDirectory(dataDirectory);
        try {
            await using (var connection = new SqliteConnection($"Data Source={database}")) {
                await connection.OpenAsync();
                string migrations = Path.Combine(AppContext.BaseDirectory, "migrations");
                for (int version = 1; version <= 40; version++) {
                    string file = Directory.GetFiles(migrations, $"{version:0000}_*.sql").Single();
                    string sql = await File.ReadAllTextAsync(file);
                    await ExecuteAsync(connection, sql);
                    await RecordMigrationAsync(connection, version, MigrationChecksum.Canonical(sql));
                }
                await ExecuteAsync(connection, """
                    INSERT INTO Actors(Name,NormalizedName,CreatedAt,UpdatedAt)
                    VALUES('Legacy Actor','legacy actor','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z');
                    """);
            }
            SqliteConnection.ClearAllPools();

            DatabaseUpgradeReport report = await DatabaseUpgradeRunner.UpgradeAsync(root, confirm: true);

            Assert.Equal([41, 42, 43, 44, 45, 46, 47, 48, 49], report.AppliedVersions);
            await using var verify = new SqliteConnection($"Data Source={database};Mode=ReadOnly");
            await verify.OpenAsync();
            Assert.Equal("49", await ScalarAsync(verify, "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'"));
            Assert.Equal("Unknown", await ScalarAsync(verify, "SELECT AvatarFetchStatus FROM Actors WHERE Name='Legacy Actor'"));
            Assert.Equal(string.Empty, await ScalarAsync(verify, "SELECT COALESCE(AvatarFetchReason,'') FROM Actors WHERE Name='Legacy Actor'"));
            Assert.Equal("ok", await ScalarAsync(verify, "PRAGMA integrity_check"));
            Assert.Equal("0", await ScalarAsync(verify, "SELECT COUNT(*) FROM pragma_foreign_key_check"));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FolderCollectionCoversMigrationCreatesTableAndPreservesData()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-0042-folder-collection-covers", Guid.NewGuid().ToString("N"));
        string dataDirectory = Path.Combine(root, "data");
        string database = Path.Combine(dataDirectory, "LocalMediaManager.db");
        Directory.CreateDirectory(dataDirectory);
        try {
            await using (var connection = new SqliteConnection($"Data Source={database}")) {
                await connection.OpenAsync();
                string migrations = Path.Combine(AppContext.BaseDirectory, "migrations");
                for (int version = 1; version <= 41; version++) {
                    string file = Directory.GetFiles(migrations, $"{version:0000}_*.sql").Single();
                    string sql = await File.ReadAllTextAsync(file);
                    await ExecuteAsync(connection, sql);
                    await RecordMigrationAsync(connection, version, MigrationChecksum.Canonical(sql));
                }
                await ExecuteAsync(connection, "INSERT INTO Libraries(Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType,IsFolder) VALUES('FolderLib',1,0,'now','now','Local',1)");
            }
            SqliteConnection.ClearAllPools();

            DatabaseUpgradeReport report = await DatabaseUpgradeRunner.UpgradeAsync(root, confirm: true);

            Assert.Equal([42, 43, 44, 45, 46, 47, 48, 49], report.AppliedVersions);
            await using var verify = new SqliteConnection($"Data Source={database};Mode=ReadOnly");
            await verify.OpenAsync();
            Assert.Equal("49", await ScalarAsync(verify, "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'"));
            Assert.Equal("1", await ScalarAsync(verify, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='FolderCollectionCovers'"));
            Assert.Equal("ok", await ScalarAsync(verify, "PRAGMA integrity_check"));
            Assert.Equal("0", await ScalarAsync(verify, "SELECT COUNT(*) FROM pragma_foreign_key_check"));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ActorProfileExtendedFieldsMigrationAddsColumnsAndPreservesActors()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-0043-actor-extended-fields", Guid.NewGuid().ToString("N"));
        string dataDirectory = Path.Combine(root, "data");
        string database = Path.Combine(dataDirectory, "LocalMediaManager.db");
        Directory.CreateDirectory(dataDirectory);
        try {
            await using (var connection = new SqliteConnection($"Data Source={database}")) {
                await connection.OpenAsync();
                string migrations = Path.Combine(AppContext.BaseDirectory, "migrations");
                for (int version = 1; version <= 42; version++) {
                    string file = Directory.GetFiles(migrations, $"{version:0000}_*.sql").Single();
                    string sql = await File.ReadAllTextAsync(file);
                    await ExecuteAsync(connection, sql);
                    await RecordMigrationAsync(connection, version, MigrationChecksum.Canonical(sql));
                }
                await ExecuteAsync(connection, """
                    INSERT INTO Actors(Name,NormalizedName,CreatedAt,UpdatedAt)
                    VALUES('Sample Actress','sample actress','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z');
                    """);
            }
            SqliteConnection.ClearAllPools();

            DatabaseUpgradeReport report = await DatabaseUpgradeRunner.UpgradeAsync(root, confirm: true);

            Assert.Equal([43, 44, 45, 46, 47, 48, 49], report.AppliedVersions);
            await using var verify = new SqliteConnection($"Data Source={database};Mode=ReadOnly");
            await verify.OpenAsync();
            Assert.Equal("49", await ScalarAsync(verify, "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'"));
            Assert.Equal("4", await ScalarAsync(verify,
                "SELECT COUNT(*) FROM pragma_table_info('Actors') WHERE name IN ('Measurements','BloodType','DebutDate','SourceUrl')"));
            Assert.Equal("Sample Actress", await ScalarAsync(verify, "SELECT Name FROM Actors WHERE Name='Sample Actress'"));
            Assert.Equal("ok", await ScalarAsync(verify, "PRAGMA integrity_check"));
            Assert.Equal("0", await ScalarAsync(verify, "SELECT COUNT(*) FROM pragma_foreign_key_check"));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ImportedReadOnlyLibraryMigrationAddsIsReadOnlySidecarAndPreservesLibraries()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-0044-imported-library", Guid.NewGuid().ToString("N"));
        string dataDirectory = Path.Combine(root, "data");
        string database = Path.Combine(dataDirectory, "LocalMediaManager.db");
        Directory.CreateDirectory(dataDirectory);
        try {
            await using (var connection = new SqliteConnection($"Data Source={database}")) {
                await connection.OpenAsync();
                string migrations = Path.Combine(AppContext.BaseDirectory, "migrations");
                for (int version = 1; version <= 43; version++) {
                    string file = Directory.GetFiles(migrations, $"{version:0000}_*.sql").Single();
                    string sql = await File.ReadAllTextAsync(file);
                    await ExecuteAsync(connection, sql);
                    await RecordMigrationAsync(connection, version, MigrationChecksum.Canonical(sql));
                }
                await ExecuteAsync(connection, "INSERT INTO Libraries(Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType,IsFolder) VALUES('ExistingStd',1,0,'now','now','Standard',0)");
            }
            SqliteConnection.ClearAllPools();

            DatabaseUpgradeReport report = await DatabaseUpgradeRunner.UpgradeAsync(root, confirm: true);

            Assert.Equal([44, 45, 46, 47, 48, 49], report.AppliedVersions);
            await using var verify = new SqliteConnection($"Data Source={database}");
            await verify.OpenAsync();
            Assert.Equal("49", await ScalarAsync(verify, "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'"));
            Assert.Equal("1", await ScalarAsync(verify, "SELECT COUNT(*) FROM pragma_table_info('Libraries') WHERE name='IsReadOnlySidecar'"));
            Assert.Equal("0", await ScalarAsync(verify, "SELECT IsReadOnlySidecar FROM Libraries WHERE Name='ExistingStd'"));
            await ExecuteAsync(verify, "INSERT INTO Libraries(Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType,IsFolder,IsReadOnlySidecar) VALUES('EmbyLib',1,1,'now','now','Local',0,1)");
            Assert.Equal("1", await ScalarAsync(verify, "SELECT IsReadOnlySidecar FROM Libraries WHERE Name='EmbyLib'"));
            await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(verify,
                "INSERT INTO Libraries(Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt,LibraryType,IsFolder,IsReadOnlySidecar) VALUES('BadLib',1,2,'now','now','Local',0,2)"));
            Assert.Equal("ok", await ScalarAsync(verify, "PRAGMA integrity_check"));
            Assert.Equal("0", await ScalarAsync(verify, "SELECT COUNT(*) FROM pragma_foreign_key_check"));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EntityFavoritesMigrationAddsUserEntityFavoritesTableAndRejectsUnsupportedTypes()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-0045-entity-favorites", Guid.NewGuid().ToString("N"));
        string dataDirectory = Path.Combine(root, "data");
        string database = Path.Combine(dataDirectory, "LocalMediaManager.db");
        Directory.CreateDirectory(dataDirectory);
        try {
            await using (var connection = new SqliteConnection($"Data Source={database}")) {
                await connection.OpenAsync();
                string migrations = Path.Combine(AppContext.BaseDirectory, "migrations");
                for (int version = 1; version <= 44; version++) {
                    string file = Directory.GetFiles(migrations, $"{version:0000}_*.sql").Single();
                    string sql = await File.ReadAllTextAsync(file);
                    await ExecuteAsync(connection, sql);
                    await RecordMigrationAsync(connection, version, MigrationChecksum.Canonical(sql));
                }
            }
            SqliteConnection.ClearAllPools();

            DatabaseUpgradeReport report = await DatabaseUpgradeRunner.UpgradeAsync(root, confirm: true);

            Assert.Equal([45, 46, 47, 48, 49], report.AppliedVersions);
            await using var verify = new SqliteConnection($"Data Source={database}");
            await verify.OpenAsync();
            Assert.Equal("49", await ScalarAsync(verify, "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'"));
            Assert.Equal("1", await ScalarAsync(verify, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='UserEntityFavorites'"));
            foreach (string validType in new[] { "actor", "genre", "studio", "director", "series" }) {
                await ExecuteAsync(verify, $"INSERT INTO UserEntityFavorites(EntityType,EntityId,CreatedAt) VALUES('{validType}',101,'2026-12-06T00:00:00Z')");
            }
            Assert.Equal("5", await ScalarAsync(verify, "SELECT COUNT(*) FROM UserEntityFavorites"));
            await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(verify,
                "INSERT INTO UserEntityFavorites(EntityType,EntityId,CreatedAt) VALUES('tag',101,'2026-12-06T00:00:00Z')"));
            Assert.Equal("ok", await ScalarAsync(verify, "PRAGMA integrity_check"));
            Assert.Equal("0", await ScalarAsync(verify, "SELECT COUNT(*) FROM pragma_foreign_key_check"));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SeriesFavoriteMigrationPreservesExistingFavoritesAndAllowsSeries()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-0046-series-favorites", Guid.NewGuid().ToString("N"));
        string dataDirectory = Path.Combine(root, "data");
        string database = Path.Combine(dataDirectory, "LocalMediaManager.db");
        Directory.CreateDirectory(dataDirectory);
        try {
            await using (var connection = new SqliteConnection($"Data Source={database}")) {
                await connection.OpenAsync();
                string migrations = Path.Combine(AppContext.BaseDirectory, "migrations");
                for (int version = 1; version <= 45; version++) {
                    string file = Directory.GetFiles(migrations, $"{version:0000}_*.sql").Single();
                    string sql = await File.ReadAllTextAsync(file);
                    await ExecuteAsync(connection, sql);
                    await RecordMigrationAsync(connection, version, MigrationChecksum.Canonical(sql));
                }
                await ExecuteAsync(connection, "INSERT INTO UserEntityFavorites(EntityType,EntityId,CreatedAt) VALUES('actor',7,'2026-12-01T00:00:00Z')");
            }
            SqliteConnection.ClearAllPools();

            DatabaseUpgradeReport report = await DatabaseUpgradeRunner.UpgradeAsync(root, confirm: true);
            Assert.Equal([46, 47, 48, 49], report.AppliedVersions);
            await using var verify = new SqliteConnection($"Data Source={database}");
            await verify.OpenAsync();
            Assert.Equal("49", await ScalarAsync(verify, "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'"));
            Assert.Equal("1", await ScalarAsync(verify, "SELECT COUNT(*) FROM UserEntityFavorites WHERE EntityType='actor' AND EntityId=7"));
            await ExecuteAsync(verify, "INSERT INTO UserEntityFavorites(EntityType,EntityId,CreatedAt) VALUES('series',88,'2026-12-06T00:00:00Z')");
            Assert.Equal("2", await ScalarAsync(verify, "SELECT COUNT(*) FROM UserEntityFavorites"));
            await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(verify,
                "INSERT INTO UserEntityFavorites(EntityType,EntityId,CreatedAt) VALUES('tag',88,'2026-12-06T00:00:00Z')"));
            Assert.Equal("ok", await ScalarAsync(verify, "PRAGMA integrity_check"));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task WithDatabaseAsync(Func<SqliteConnection, string, Task> action)
    {
        string directory = Path.Combine(Path.GetTempPath(), "lmm-migration-checksum-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await ExecuteAsync(connection, "CREATE TABLE SchemaMigrations(Version INTEGER PRIMARY KEY, Name TEXT NOT NULL, AppliedAt TEXT NOT NULL, Checksum TEXT NOT NULL);");
            await action(connection, directory);
        } finally {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task RecordMigrationAsync(SqliteConnection connection, int version, string checksum)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO SchemaMigrations(Version,Name,AppliedAt,Checksum) VALUES($version,'0014_Sample','now',$checksum)";
        command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$checksum", checksum);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync());
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

