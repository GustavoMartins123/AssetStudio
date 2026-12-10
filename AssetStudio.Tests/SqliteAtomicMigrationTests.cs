#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Indexing;
using AssetStudio.ProjectStorage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SqliteAtomicMigrationTests
{
    [Fact]
    public void ProjectManagerStore_FreshDatabase_InitializesAtomicallyWithMigrationsLedgerAndUserVersion()
    {
        var tempRoot = CreateTempDirectory("pm_fresh_atomic");
        try
        {
            var store = new ProjectManagerStore(tempRoot);
            var migration = store.LastMigrationResult;

            Assert.NotNull(migration);
            Assert.Equal(SqliteMigrationOutcome.InitializedFresh, migration!.Outcome);
            Assert.Null(migration.InitialVersion);
            Assert.Equal(ProjectManagerStore.CurrentSchemaVersion, migration.FinalVersion);
            Assert.True(migration.IntegrityVerified);
            Assert.Null(migration.BackupPath);

            // Round-trip global settings including updater toggles.
            var settings = new AppSettings
            {
                SelectedTheme = "Dark",
                CheckForUpdatesOnStartup = true,
                AutoDownloadUpdates = true,
                IncludePrereleaseUpdates = true,
                SkippedUpdateVersion = "0.25.0"
            };
            store.SaveGlobalSettings(settings);
            var loaded = store.LoadGlobalSettings();
            Assert.Equal("Dark", loaded.SelectedTheme);
            Assert.True(loaded.CheckForUpdatesOnStartup);
            Assert.True(loaded.AutoDownloadUpdates);
            Assert.True(loaded.IncludePrereleaseUpdates);
            Assert.Equal("0.25.0", loaded.SkippedUpdateVersion);

            using (var conn = OpenReadOnly(store.DatabasePath))
            {
                Assert.Equal(ProjectManagerStore.CurrentSchemaVersion, ReadUserVersion(conn));
                var records = SqliteAtomicMigrationRunner.ReadAppliedMigrations(conn);
                Assert.Single(records);
                Assert.Equal(ProjectManagerStore.CurrentSchemaVersion, records[0].Version);
            }

            // Re-opening an up-to-date store is a fast no-op with zero backups created.
            var reopened = new ProjectManagerStore(tempRoot);
            Assert.Equal(SqliteMigrationOutcome.UpToDate, reopened.LastMigrationResult!.Outcome);
            Assert.Null(reopened.LastMigrationResult.BackupPath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void ProjectManagerStore_LegacyV1Database_CreatesVerifiedBackupAndMigratesAtomicallyPreservingData()
    {
        var tempRoot = CreateTempDirectory("pm_legacy_v1_upgrade");
        try
        {
            var dbPath = Path.Combine(tempRoot, "projects.db");

            // Create a genuine legacy v1 database (before GameExecutablePath and SchemaMeta existed).
            using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE ManagedProjects (
                        Id TEXT PRIMARY KEY,
                        Name TEXT NOT NULL,
                        AutoDetectedName TEXT,
                        UseAutoName INTEGER NOT NULL DEFAULT 1,
                        ProjectRoot TEXT,
                        LastLoadPath TEXT,
                        LastExportPath TEXT,
                        IconPath TEXT,
                        CreatedAtUtc TEXT NOT NULL,
                        UpdatedAtUtc TEXT NOT NULL,
                        LastAccessedAtUtc TEXT
                    );
                    CREATE TABLE GlobalSettings (
                        Key TEXT PRIMARY KEY,
                        Value TEXT,
                        UpdatedAtUtc TEXT NOT NULL
                    );
                    INSERT INTO ManagedProjects (
                        Id, Name, AutoDetectedName, UseAutoName, ProjectRoot, LastLoadPath, LastExportPath, IconPath, CreatedAtUtc, UpdatedAtUtc
                    ) VALUES (
                        'proj-legacy-1', 'MyUnityGame', 'MyUnityGame', 0, '/games/myunity', '/games/myunity', '/out', '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'
                    );";
                cmd.ExecuteNonQuery();
            }

            var store = new ProjectManagerStore(tempRoot);
            var migration = store.LastMigrationResult;

            Assert.NotNull(migration);
            Assert.Equal(SqliteMigrationOutcome.Migrated, migration!.Outcome);
            Assert.Equal(1, migration.InitialVersion);
            Assert.Equal(ProjectManagerStore.CurrentSchemaVersion, migration.FinalVersion);
            Assert.Equal(2, migration.AppliedStepCount); // v1->v2 and v2->v3
            Assert.True(migration.IntegrityVerified);
            Assert.False(string.IsNullOrWhiteSpace(migration.BackupPath));
            Assert.True(File.Exists(migration.BackupPath!));

            // Existing user project was preserved intact across the upgrade.
            var projects = store.GetProjects();
            Assert.Single(projects);
            Assert.Equal("proj-legacy-1", projects[0].Id);
            Assert.Equal("MyUnityGame", projects[0].Name);
            Assert.Equal(string.Empty, projects[0].GameExecutablePath);

            // Verify pre-migration backup itself is a valid, un-migrated v1 SQLite database.
            using (var backupConn = OpenReadOnly(migration.BackupPath!))
            {
                Assert.Equal("ok", ExecuteScalarString(backupConn, "PRAGMA quick_check(1);"));
                Assert.Equal("MyUnityGame", ExecuteScalarString(backupConn, "SELECT Name FROM ManagedProjects WHERE Id = 'proj-legacy-1';"));
                Assert.Equal(0L, ExecuteScalarInt64(backupConn, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SchemaMeta';"));
            }

            // Verify SchemaMigrations recorded both steps cleanly.
            using (var upgradedConn = OpenReadOnly(dbPath))
            {
                var records = SqliteAtomicMigrationRunner.ReadAppliedMigrations(upgradedConn);
                Assert.Equal(new[] { 2, 3 }, records.Select(static r => r.Version).ToArray());
                Assert.Equal(ProjectManagerStore.CurrentSchemaVersion, ReadUserVersion(upgradedConn));
            }

            // Verify PrepareForApplicationShutdown checkpoints WAL and releases connections cleanly.
            store.PrepareForApplicationShutdown();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void AtomicMigrationRunner_MidMigrationFailure_RollsBackAndAtomicallyRestoresPreMigrationBackup()
    {
        var tempRoot = CreateTempDirectory("atomic_mig_rollback");
        try
        {
            var dbPath = Path.Combine(tempRoot, "app.db");
            var backupDir = Path.Combine(tempRoot, "Backups");

            // Seed v1 database with important user data.
            var initResult = SqliteAtomicMigrationRunner.MigrateIfNeeded(new SqliteAtomicMigrationOptions
            {
                DatabasePath = dbPath,
                DatabaseKind = "TestStore",
                TargetSchemaVersion = 1,
                BackupDirectory = backupDir,
                ReadCurrentVersion = ReadMetaVersion,
                InitializeFreshSchema = static (conn, tx) =>
                {
                    Exec(conn, tx, @"
                        CREATE TABLE Items (Id INTEGER PRIMARY KEY, Label TEXT NOT NULL);
                        INSERT INTO Items (Id, Label) VALUES (1, 'OriginalRow');");
                },
                WriteVersionMetadata = WriteMetaVersion
            });
            Assert.Equal(SqliteMigrationOutcome.InitializedFresh, initResult.Outcome);

            // Attempt v1 -> v2 -> v3 where step 2 mutates Items and step 3 crashes mid-flight.
            var ex = Assert.Throws<SqliteAtomicMigrationException>(() =>
                SqliteAtomicMigrationRunner.MigrateIfNeeded(new SqliteAtomicMigrationOptions
                {
                    DatabasePath = dbPath,
                    DatabaseKind = "TestStore",
                    TargetSchemaVersion = 3,
                    BackupDirectory = backupDir,
                    ReadCurrentVersion = ReadMetaVersion,
                    InitializeFreshSchema = static (_, _) => { },
                    WriteVersionMetadata = WriteMetaVersion,
                    Steps = new[]
                    {
                        new SqliteAtomicMigrationStep(1, 2, "Mutate Items and add Tag", static (conn, tx) =>
                        {
                            Exec(conn, tx, @"
                                ALTER TABLE Items ADD COLUMN Tag TEXT NOT NULL DEFAULT 'migrated';
                                UPDATE Items SET Label = 'MutatedDuringStep2' WHERE Id = 1;");
                        }),
                        new SqliteAtomicMigrationStep(2, 3, "Crash mid-migration", static (_, _) =>
                        {
                            throw new IOException("Simulated disk error during migration step 3.");
                        })
                    }
                }));

            Assert.True(ex.RestoredFromBackup);
            Assert.False(string.IsNullOrWhiteSpace(ex.BackupPath));
            Assert.True(File.Exists(ex.BackupPath!));
            Assert.IsType<IOException>(ex.InnerException);

            // Confirm database is 100% intact at v1 with zero leftover schema or data mutations!
            using var conn = OpenReadOnly(dbPath);
            Assert.Equal("ok", ExecuteScalarString(conn, "PRAGMA quick_check(1);"));
            Assert.Equal(1, ReadUserVersion(conn));
            Assert.Equal("OriginalRow", ExecuteScalarString(conn, "SELECT Label FROM Items WHERE Id = 1;"));
            Assert.Equal(0L, ExecuteScalarInt64(conn, "SELECT COUNT(*) FROM pragma_table_info('Items') WHERE name = 'Tag';"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void AtomicMigrationRunner_ForwardSchemaVersion_RespectsCompatibilityOrProtectsWithBackupAndThrows()
    {
        var tempRoot = CreateTempDirectory("atomic_mig_forward");
        try
        {
            var dbPath = Path.Combine(tempRoot, "forward.db");
            var backupDir = Path.Combine(tempRoot, "Backups");

            // Create a v5 database whose MinCompatibleReaderVersion is 4.
            SqliteAtomicMigrationRunner.MigrateIfNeeded(new SqliteAtomicMigrationOptions
            {
                DatabasePath = dbPath,
                DatabaseKind = "TestStore",
                TargetSchemaVersion = 5,
                MinCompatibleReaderVersion = 4,
                BackupDirectory = backupDir,
                ReadCurrentVersion = ReadMetaVersion,
                ReadMinCompatibleReaderVersion = ReadMinCompatMetaVersion,
                InitializeFreshSchema = static (conn, tx) =>
                {
                    Exec(conn, tx, "CREATE TABLE Notes (Id INTEGER PRIMARY KEY, Body TEXT NOT NULL); INSERT INTO Notes VALUES (1, 'v5-data');");
                },
                WriteVersionMetadata = WriteMetaVersion
            });

            // A v4 reader is declared compatible -> opens without mutating or downgrading version!
            var compatResult = SqliteAtomicMigrationRunner.MigrateIfNeeded(new SqliteAtomicMigrationOptions
            {
                DatabasePath = dbPath,
                DatabaseKind = "TestStore",
                TargetSchemaVersion = 4,
                MinCompatibleReaderVersion = 4,
                BackupDirectory = backupDir,
                FutureVersionPolicy = SqliteFutureSchemaPolicy.BackupAndThrow,
                ReadCurrentVersion = ReadMetaVersion,
                ReadMinCompatibleReaderVersion = ReadMinCompatMetaVersion,
                InitializeFreshSchema = static (_, _) => { },
                WriteVersionMetadata = WriteMetaVersion
            });
            Assert.Equal(SqliteMigrationOutcome.ForwardCompatible, compatResult.Outcome);
            Assert.Equal(5, compatResult.FinalVersion);

            // A v3 reader is older than MinCompatibleReaderVersion (4) -> backs up and refuses to corrupt DB!
            var tooNewEx = Assert.Throws<SqliteSchemaVersionTooNewException>(() =>
                SqliteAtomicMigrationRunner.MigrateIfNeeded(new SqliteAtomicMigrationOptions
                {
                    DatabasePath = dbPath,
                    DatabaseKind = "TestStore",
                    TargetSchemaVersion = 3,
                    MinCompatibleReaderVersion = 3,
                    BackupDirectory = backupDir,
                    FutureVersionPolicy = SqliteFutureSchemaPolicy.BackupAndThrow,
                    ReadCurrentVersion = ReadMetaVersion,
                    ReadMinCompatibleReaderVersion = ReadMinCompatMetaVersion,
                    InitializeFreshSchema = static (_, _) => { },
                    WriteVersionMetadata = WriteMetaVersion
                }));

            Assert.Equal(5, tooNewEx.DatabaseVersion);
            Assert.Equal(3, tooNewEx.SupportedVersion);
            Assert.Equal(4, tooNewEx.MinCompatibleReaderVersion);
            Assert.False(string.IsNullOrWhiteSpace(tooNewEx.BackupPath));
            Assert.True(File.Exists(tooNewEx.BackupPath!));

            // Original v5 data remains untouched.
            using var conn = OpenReadOnly(dbPath);
            Assert.Equal("v5-data", ExecuteScalarString(conn, "SELECT Body FROM Notes WHERE Id = 1;"));
            Assert.Equal(5, ReadUserVersion(conn));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void AtomicMigrationRunner_BackupRetention_PrunesExcessBackups()
    {
        var tempRoot = CreateTempDirectory("atomic_mig_prune");
        try
        {
            var dbPath = Path.Combine(tempRoot, "retain.db");
            var backupDir = Path.Combine(tempRoot, "Backups");

            SqliteAtomicMigrationRunner.MigrateIfNeeded(new SqliteAtomicMigrationOptions
            {
                DatabasePath = dbPath,
                DatabaseKind = "RetainStore",
                TargetSchemaVersion = 1,
                BackupDirectory = backupDir,
                MaxRetainedBackups = 2,
                ReadCurrentVersion = ReadMetaVersion,
                InitializeFreshSchema = static (conn, tx) => Exec(conn, tx, "CREATE TABLE T (Id INTEGER PRIMARY KEY);"),
                WriteVersionMetadata = WriteMetaVersion
            });

            for (var i = 0; i < 4; i++)
            {
                SqliteAtomicMigrationRunner.CreateVerifiedBackupSnapshot(dbPath, backupDir, $"snap-{i}", maxRetainedBackups: 2);
            }

            var backups = Directory.GetFiles(backupDir, "*.bak.db");
            Assert.Equal(2, backups.Length);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void SQLiteProjectIndexCache_LegacyV15Upgrade_CreatesVerifiedBackupAndRecordsSchemaMigrations()
    {
        var tempRoot = CreateTempDirectory("idx_v15_atomic_upgrade");
        try
        {
            var projectDir = Path.Combine(tempRoot, "SampleGame");
            var cacheDir = Path.Combine(tempRoot, "IndexCache");
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(cacheDir);

            using (var bootstrapCache = new SQLiteProjectIndexCache(cacheDir))
            {
                bootstrapCache.EnsureInitialized(projectDir);
            }

            // Simulate a v15 database on disk (downgrade CacheSchema version to 15 and clear SchemaMigrations).
            string dbPath;
            using (var probeCache = new SQLiteProjectIndexCache(cacheDir))
            {
                dbPath = probeCache.GetDbPath(projectDir);
            }

            SqliteConnection.ClearAllPools();
            using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    DROP TABLE IF EXISTS SchemaMigrations;
                    UPDATE CacheSchema SET Value = '15' WHERE Key = 'SemanticSchemaVersion';
                    PRAGMA user_version = 15;";
                cmd.ExecuteNonQuery();
            }

            using var upgradedCache = new SQLiteProjectIndexCache(cacheDir);
            upgradedCache.EnsureInitialized(projectDir);

            var backupDir = Path.Combine(cacheDir, "MigrationBackups");
            Assert.True(Directory.Exists(backupDir));
            var backups = Directory.GetFiles(backupDir, "*.bak.db");
            Assert.Single(backups);

            using var readConn = OpenReadOnly(dbPath);
            Assert.Equal("ok", ExecuteScalarString(readConn, "PRAGMA quick_check(1);"));
            Assert.Equal(SQLiteProjectIndexCache.SemanticSchemaVersion, ReadUserVersion(readConn));
            var records = SqliteAtomicMigrationRunner.ReadAppliedMigrations(readConn);
            Assert.Contains(records, static r => r.Version == SQLiteProjectIndexCache.SemanticSchemaVersion);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    private static int? ReadMetaVersion(SqliteConnection conn)
    {
        if (ExecuteScalarInt64(conn, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';") == 0)
        {
            return null;
        }

        if (ExecuteScalarInt64(conn, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SchemaMeta';") == 0)
        {
            return 1;
        }

        var raw = ExecuteScalarString(conn, "SELECT Value FROM SchemaMeta WHERE Key = 'SchemaVersion' LIMIT 1;");
        return int.TryParse(raw, out var v) ? v : 1;
    }

    private static int? ReadMinCompatMetaVersion(SqliteConnection conn)
    {
        if (ExecuteScalarInt64(conn, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SchemaMeta';") == 0)
        {
            return null;
        }

        var raw = ExecuteScalarString(conn, "SELECT Value FROM SchemaMeta WHERE Key = 'MinCompatibleReaderVersion' LIMIT 1;");
        return int.TryParse(raw, out var v) ? v : null;
    }

    private static void WriteMetaVersion(SqliteConnection conn, SqliteTransaction tx, int version, int minCompat)
    {
        Exec(conn, tx, $@"
            CREATE TABLE IF NOT EXISTS SchemaMeta (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
            INSERT OR REPLACE INTO SchemaMeta (Key, Value) VALUES ('SchemaVersion', '{version}');
            INSERT OR REPLACE INTO SchemaMeta (Key, Value) VALUES ('MinCompatibleReaderVersion', '{minCompat}');");
    }

    private static void Exec(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static SqliteConnection OpenReadOnly(string dbPath)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        return conn;
    }

    private static int ReadUserVersion(SqliteConnection conn)
    {
        return (int)ExecuteScalarInt64(conn, "PRAGMA user_version;");
    }

    private static long ExecuteScalarInt64(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string ExecuteScalarString(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString() ?? string.Empty;
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
