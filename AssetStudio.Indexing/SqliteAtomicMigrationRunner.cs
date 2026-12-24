#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing;

public enum SqliteMigrationOutcome
{
    UpToDate,
    InitializedFresh,
    Migrated,
    RebuiltLegacy,
    ForwardCompatible,
    RebuiltFromFutureVersion
}

public enum SqliteFutureSchemaPolicy
{
    BackupAndThrow,
    BackupAndRebuild
}

public sealed record SqliteAtomicMigrationStep(
    int FromVersion,
    int ToVersion,
    string Description,
    Action<SqliteConnection, SqliteTransaction> Apply,
    bool RequiresForeignKeysDisabled = false,
    string? Checksum = null);

public sealed record SqliteAtomicMigrationResult(
    SqliteMigrationOutcome Outcome,
    int? InitialVersion,
    int FinalVersion,
    int AppliedStepCount,
    string? BackupPath,
    bool IntegrityVerified);

public sealed class SqliteSchemaVersionTooNewException : InvalidOperationException
{
    public SqliteSchemaVersionTooNewException(
        string databasePath,
        int databaseVersion,
        int supportedVersion,
        int? minCompatibleReaderVersion,
        string? backupPath)
        : base(BuildMessage(databasePath, databaseVersion, supportedVersion, minCompatibleReaderVersion, backupPath))
    {
        DatabasePath = databasePath;
        DatabaseVersion = databaseVersion;
        SupportedVersion = supportedVersion;
        MinCompatibleReaderVersion = minCompatibleReaderVersion;
        BackupPath = backupPath;
    }

    public string DatabasePath { get; }
    public int DatabaseVersion { get; }
    public int SupportedVersion { get; }
    public int? MinCompatibleReaderVersion { get; }
    public string? BackupPath { get; }

    private static string BuildMessage(
        string databasePath,
        int databaseVersion,
        int supportedVersion,
        int? minCompatibleReaderVersion,
        string? backupPath)
    {
        var minInfo = minCompatibleReaderVersion.HasValue
            ? $" (minimum compatible reader schema: v{minCompatibleReaderVersion.Value})"
            : string.Empty;
        var backupInfo = string.IsNullOrWhiteSpace(backupPath)
            ? string.Empty
            : $" A safety backup was preserved at '{backupPath}'.";
        return $"Database '{databasePath}' uses schema v{databaseVersion}, which is newer than this AssetStudio build supports (v{supportedVersion}){minInfo}.{backupInfo} Please upgrade AssetStudio before modifying this database.";
    }
}

public sealed class SqliteAtomicMigrationException : Exception
{
    public SqliteAtomicMigrationException(
        string databasePath,
        int? initialVersion,
        int targetVersion,
        string? backupPath,
        bool restoredFromBackup,
        Exception innerException)
        : base(BuildMessage(databasePath, initialVersion, targetVersion, backupPath, restoredFromBackup, innerException), innerException)
    {
        DatabasePath = databasePath;
        InitialVersion = initialVersion;
        TargetVersion = targetVersion;
        BackupPath = backupPath;
        RestoredFromBackup = restoredFromBackup;
    }

    public string DatabasePath { get; }
    public int? InitialVersion { get; }
    public int TargetVersion { get; }
    public string? BackupPath { get; }
    public bool RestoredFromBackup { get; }

    private static string BuildMessage(
        string databasePath,
        int? initialVersion,
        int targetVersion,
        string? backupPath,
        bool restoredFromBackup,
        Exception innerException)
    {
        var fromLabel = initialVersion.HasValue ? $"v{initialVersion.Value}" : "fresh";
        var restoreState = restoredFromBackup
            ? $" Original database was restored from backup '{backupPath}'."
            : (string.IsNullOrWhiteSpace(backupPath)
                ? " Transaction was rolled back."
                : $" Transaction was rolled back; pre-migration backup remains at '{backupPath}'.");
        return $"SQLite migration of '{databasePath}' ({fromLabel} -> v{targetVersion}) failed: {innerException.Message}.{restoreState}";
    }
}

public sealed class SqliteAtomicMigrationOptions
{
    public required string DatabasePath { get; init; }
    public required string DatabaseKind { get; init; }
    public required int TargetSchemaVersion { get; init; }
    public int MinCompatibleReaderVersion { get; init; }
    public string? BackupDirectory { get; init; }
    public int MaxRetainedBackups { get; init; } = 5;
    public string AppVersion { get; init; } = string.Empty;
    public int BusyTimeoutSeconds { get; init; } = 30;
    public int? InitialPageSizeBytes { get; init; }
    public SqliteFutureSchemaPolicy FutureVersionPolicy { get; init; } = SqliteFutureSchemaPolicy.BackupAndThrow;

    public required Func<SqliteConnection, int?> ReadCurrentVersion { get; init; }
    public Func<SqliteConnection, int?>? ReadMinCompatibleReaderVersion { get; init; }
    public required Action<SqliteConnection, SqliteTransaction> InitializeFreshSchema { get; init; }
    public required Action<SqliteConnection, SqliteTransaction, int, int> WriteVersionMetadata { get; init; }
    public IReadOnlyList<SqliteAtomicMigrationStep> Steps { get; init; } = Array.Empty<SqliteAtomicMigrationStep>();
    public Action<SqliteConnection, SqliteTransaction, int>? RebuildLegacyOrIncompatibleSchema { get; init; }
    public Func<SqliteConnection, int, bool>? CanUpgradeIncrementally { get; init; }
    public Action<SqliteConnection, SqliteTransaction>? PostEnsureSchema { get; init; }
    public bool ValidateForeignKeysAfterDisabledMigration { get; init; } = true;
}

/// <summary>
/// Versioned SQLite migration coordinator.
/// Creates a verified online backup before upgrading, executes steps inside a single immediate
/// SQLite transaction, records applied steps in <c>SchemaMigrations</c>, validates
/// <c>PRAGMA quick_check(1)</c>, and restores the pre-migration backup if anything fails.
/// </summary>
public static class SqliteAtomicMigrationRunner
{
    public const string MigrationsTableName = "SchemaMigrations";

    public static SqliteAtomicMigrationResult MigrateIfNeeded(SqliteAtomicMigrationOptions options)
    {
        return MigrateIfNeededCore(existingConnection: null, options);
    }

    internal static SqliteAtomicMigrationResult MigrateIfNeeded(
        SqliteConnection existingConnection,
        SqliteAtomicMigrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(existingConnection);
        return MigrateIfNeededCore(existingConnection, options);
    }

    private static SqliteAtomicMigrationResult MigrateIfNeededCore(
        SqliteConnection? existingConnection,
        SqliteAtomicMigrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.DatabasePath))
        {
            throw new ArgumentException("Database path must not be empty.", nameof(options));
        }

        if (options.TargetSchemaVersion <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TargetSchemaVersion must be positive.");
        }

        var dbPath = Path.GetFullPath(options.DatabasePath);
        var dbDir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dbDir))
        {
            Directory.CreateDirectory(dbDir);
        }

        var minCompatibleReader = options.MinCompatibleReaderVersion > 0
            ? Math.Min(options.MinCompatibleReaderVersion, options.TargetSchemaVersion)
            : options.TargetSchemaVersion;

        var isNewOrEmpty = !File.Exists(dbPath) || new FileInfo(dbPath).Length == 0;
        var backupDir = string.IsNullOrWhiteSpace(options.BackupDirectory)
            ? Path.Combine(dbDir ?? AppContext.BaseDirectory, "MigrationBackups")
            : Path.GetFullPath(options.BackupDirectory);

        string? createdBackupPath = null;
        int? initialVersion = null;
        var ownsConnection = existingConnection == null;
        SqliteConnection? conn = existingConnection;

        try
        {
            if (conn == null)
            {
                conn = OpenMigrationConnection(dbPath, options.BusyTimeoutSeconds, isNewOrEmpty ? options.InitialPageSizeBytes : null);
            }
            else if (isNewOrEmpty && options.InitialPageSizeBytes is >= 512)
            {
                using var pageCmd = conn.CreateCommand();
                pageCmd.CommandText = $"PRAGMA page_size = {options.InitialPageSizeBytes.Value};";
                pageCmd.ExecuteNonQuery();
            }

            initialVersion = options.ReadCurrentVersion(conn);

            if (initialVersion == options.TargetSchemaVersion)
            {
                EnsureWalAndBasePragmasIfNeeded(conn);
                EnsureLedgerAndPostEnsureOnUpToDate(conn, options, minCompatibleReader);
                return new SqliteAtomicMigrationResult(
                    Outcome: SqliteMigrationOutcome.UpToDate,
                    InitialVersion: initialVersion,
                    FinalVersion: options.TargetSchemaVersion,
                    AppliedStepCount: 0,
                    BackupPath: null,
                    IntegrityVerified: true);
            }

            ConfigureBasePragmas(conn);

            // Fresh database initialization (single transaction, no backup needed).
            if (initialVersion == null)
            {
                using (var tx = conn.BeginTransaction(deferred: false))
                {
                    EnsureMigrationsTable(conn, tx);
                    options.InitializeFreshSchema(conn, tx);
                    options.PostEnsureSchema?.Invoke(conn, tx);
                    options.WriteVersionMetadata(conn, tx, options.TargetSchemaVersion, minCompatibleReader);
                    SetUserVersion(conn, tx, options.TargetSchemaVersion);
                    RecordMigrationRow(
                        conn,
                        tx,
                        version: options.TargetSchemaVersion,
                        description: $"Initialize {options.DatabaseKind} schema v{options.TargetSchemaVersion}",
                        appVersion: options.AppVersion,
                        checksum: ComputeChecksum($"init:{options.DatabaseKind}:{options.TargetSchemaVersion}"),
                        backupPath: string.Empty);
                    tx.Commit();
                }

                VerifyQuickCheckOrThrow(conn, dbPath);
                return new SqliteAtomicMigrationResult(
                    Outcome: SqliteMigrationOutcome.InitializedFresh,
                    InitialVersion: null,
                    FinalVersion: options.TargetSchemaVersion,
                    AppliedStepCount: 1,
                    BackupPath: null,
                    IntegrityVerified: true);
            }

            var currentVersion = initialVersion.Value;

            // Forward / newer schema version (e.g., user rolled back to an older version of AssetStudio).
            if (currentVersion > options.TargetSchemaVersion)
            {
                var recordedMinCompatible = options.ReadMinCompatibleReaderVersion?.Invoke(conn);
                if (recordedMinCompatible.HasValue && recordedMinCompatible.Value <= options.TargetSchemaVersion)
                {
                    return new SqliteAtomicMigrationResult(
                        Outcome: SqliteMigrationOutcome.ForwardCompatible,
                        InitialVersion: currentVersion,
                        FinalVersion: currentVersion,
                        AppliedStepCount: 0,
                        BackupPath: null,
                        IntegrityVerified: true);
                }

                    createdBackupPath = CreateVerifiedPreMigrationBackup(
                        conn,
                        dbPath,
                        backupDir,
                        currentVersion,
                        options.TargetSchemaVersion,
                        options.MaxRetainedBackups,
                        options.BusyTimeoutSeconds);

                if (options.FutureVersionPolicy == SqliteFutureSchemaPolicy.BackupAndThrow
                    || options.RebuildLegacyOrIncompatibleSchema == null)
                {
                    throw new SqliteSchemaVersionTooNewException(
                        dbPath,
                        currentVersion,
                        options.TargetSchemaVersion,
                        recordedMinCompatible,
                        createdBackupPath);
                }

                ExecuteRebuildTransaction(
                    conn,
                    options,
                    currentVersion,
                    minCompatibleReader,
                    createdBackupPath,
                    $"Rebuild {options.DatabaseKind} from incompatible future schema v{currentVersion} to v{options.TargetSchemaVersion}");

                VerifyQuickCheckOrThrow(conn, dbPath);
                return new SqliteAtomicMigrationResult(
                    Outcome: SqliteMigrationOutcome.RebuiltFromFutureVersion,
                    InitialVersion: currentVersion,
                    FinalVersion: options.TargetSchemaVersion,
                    AppliedStepCount: 1,
                    BackupPath: createdBackupPath,
                    IntegrityVerified: true);
            }

            // Upgrade path (currentVersion < TargetSchemaVersion):
            // 1. Always create and verify a consistent backup BEFORE mutating the database.
            createdBackupPath = CreateVerifiedPreMigrationBackup(
                conn,
                dbPath,
                backupDir,
                currentVersion,
                options.TargetSchemaVersion,
                options.MaxRetainedBackups,
                options.BusyTimeoutSeconds);

            var canUpgradeIncrementally = options.CanUpgradeIncrementally == null || options.CanUpgradeIncrementally(conn, currentVersion);
            var plannedSteps = canUpgradeIncrementally
                ? ResolveMigrationPlan(options.Steps, currentVersion, options.TargetSchemaVersion)
                : null;

            if (plannedSteps == null)
            {
                if (options.RebuildLegacyOrIncompatibleSchema == null)
                {
                    throw new InvalidOperationException(
                        $"No migration path found for {options.DatabaseKind} from v{currentVersion} to v{options.TargetSchemaVersion}.");
                }

                ExecuteRebuildTransaction(
                    conn,
                    options,
                    currentVersion,
                    minCompatibleReader,
                    createdBackupPath,
                    $"Rebuild legacy {options.DatabaseKind} schema from v{currentVersion} to v{options.TargetSchemaVersion}");

                VerifyQuickCheckOrThrow(conn, dbPath);
                return new SqliteAtomicMigrationResult(
                    Outcome: SqliteMigrationOutcome.RebuiltLegacy,
                    InitialVersion: currentVersion,
                    FinalVersion: options.TargetSchemaVersion,
                    AppliedStepCount: 1,
                    BackupPath: createdBackupPath,
                    IntegrityVerified: true);
            }

            var needsFkOff = plannedSteps.Any(static s => s.RequiresForeignKeysDisabled);
            if (needsFkOff)
            {
                SetForeignKeys(conn, enabled: false);
            }

            try
            {
                using (var tx = conn.BeginTransaction(deferred: false))
                {
                    EnsureMigrationsTable(conn, tx);

                    foreach (var step in plannedSteps)
                    {
                        step.Apply(conn, tx);
                        var checksum = string.IsNullOrWhiteSpace(step.Checksum)
                            ? ComputeChecksum($"{options.DatabaseKind}:{step.FromVersion}->{step.ToVersion}:{step.Description}")
                            : step.Checksum;
                        RecordMigrationRow(
                            conn,
                            tx,
                            version: step.ToVersion,
                            description: step.Description,
                            appVersion: options.AppVersion,
                            checksum: checksum,
                            backupPath: createdBackupPath ?? string.Empty);
                    }

                    options.PostEnsureSchema?.Invoke(conn, tx);
                    options.WriteVersionMetadata(conn, tx, options.TargetSchemaVersion, minCompatibleReader);
                    SetUserVersion(conn, tx, options.TargetSchemaVersion);

                    if (needsFkOff && options.ValidateForeignKeysAfterDisabledMigration)
                    {
                        VerifyForeignKeysOrThrow(conn, tx, dbPath);
                    }

                    tx.Commit();
                }
            }
            finally
            {
                if (needsFkOff)
                {
                    SetForeignKeys(conn, enabled: true);
                }
            }

            VerifyQuickCheckOrThrow(conn, dbPath);

            return new SqliteAtomicMigrationResult(
                Outcome: SqliteMigrationOutcome.Migrated,
                InitialVersion: currentVersion,
                FinalVersion: options.TargetSchemaVersion,
                AppliedStepCount: plannedSteps.Count,
                BackupPath: createdBackupPath,
                IntegrityVerified: true);
        }
        catch (SqliteSchemaVersionTooNewException)
        {
            if (ownsConnection)
            {
                DisposeConnectionQuietly(conn);
            }
            conn = null;
            throw;
        }
        catch (Exception ex)
        {
            if (ownsConnection || (!string.IsNullOrWhiteSpace(createdBackupPath) && File.Exists(createdBackupPath)))
            {
                DisposeConnectionQuietly(conn);
                conn = null;
            }

            var restored = false;
            if (!string.IsNullOrWhiteSpace(createdBackupPath) && File.Exists(createdBackupPath))
            {
                restored = TryRestoreBackupAtomically(createdBackupPath, dbPath);
            }

            throw new SqliteAtomicMigrationException(
                dbPath,
                initialVersion,
                options.TargetSchemaVersion,
                createdBackupPath,
                restored,
                ex);
        }
        finally
        {
            if (ownsConnection)
            {
                DisposeConnectionQuietly(conn);
            }
        }
    }

    public static string CreateVerifiedBackupSnapshot(
        string databasePath,
        string backupDirectory,
        string label = "manual",
        int maxRetainedBackups = 5)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path must not be empty.", nameof(databasePath));
        }

        var fullDbPath = Path.GetFullPath(databasePath);
        if (!File.Exists(fullDbPath))
        {
            throw new FileNotFoundException("SQLite database file not found for backup.", fullDbPath);
        }

        using var conn = OpenMigrationConnection(fullDbPath, busyTimeoutSeconds: 30, pageSizeBytes: null);
        return CreateVerifiedPreMigrationBackup(conn, fullDbPath, Path.GetFullPath(backupDirectory), label, maxRetainedBackups, restoreBusyTimeoutSeconds: 30);
    }

    public static void CheckpointWalAndClearPools(string databasePath, int busyTimeoutSeconds = 10)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            return;
        }

        var fullPath = Path.GetFullPath(databasePath);
        if (File.Exists(fullPath))
        {
            try
            {
                using var conn = OpenMigrationConnection(fullPath, busyTimeoutSeconds, pageSizeBytes: null);
                TryCheckpointWalTruncateWithPassiveFallback(conn, Math.Max(5, busyTimeoutSeconds));
            }
            catch
            {
            }
        }

        ClearPoolsForDatabase(fullPath);
    }

    public static IReadOnlyList<SqliteMigrationRecord> ReadAppliedMigrations(SqliteConnection conn)
    {
        ArgumentNullException.ThrowIfNull(conn);
        var records = new List<SqliteMigrationRecord>();

        using (var existsCmd = conn.CreateCommand())
        {
            existsCmd.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{MigrationsTableName}';";
            if (Convert.ToInt64(existsCmd.ExecuteScalar()) == 0)
            {
                return records;
            }
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT Version, Description, AppliedAtUtc, AppVersion, Checksum, BackupPath
            FROM {MigrationsTableName}
            ORDER BY Version ASC;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            records.Add(new SqliteMigrationRecord(
                Version: reader.GetInt32(0),
                Description: reader.GetString(1),
                AppliedAtUtc: reader.GetString(2),
                AppVersion: reader.GetString(3),
                Checksum: reader.GetString(4),
                BackupPath: reader.GetString(5)));
        }

        return records;
    }

    private static void ExecuteRebuildTransaction(
        SqliteConnection conn,
        SqliteAtomicMigrationOptions options,
        int currentVersion,
        int minCompatibleReader,
        string? backupPath,
        string description)
    {
        SetForeignKeys(conn, enabled: false);
        try
        {
            using var tx = conn.BeginTransaction(deferred: false);
            options.RebuildLegacyOrIncompatibleSchema!(conn, tx, currentVersion);
            EnsureMigrationsTable(conn, tx);
            options.PostEnsureSchema?.Invoke(conn, tx);
            options.WriteVersionMetadata(conn, tx, options.TargetSchemaVersion, minCompatibleReader);
            SetUserVersion(conn, tx, options.TargetSchemaVersion);
            RecordMigrationRow(
                conn,
                tx,
                version: options.TargetSchemaVersion,
                description: description,
                appVersion: options.AppVersion,
                checksum: ComputeChecksum($"rebuild:{options.DatabaseKind}:{currentVersion}->{options.TargetSchemaVersion}"),
                backupPath: backupPath ?? string.Empty);
            tx.Commit();
        }
        finally
        {
            SetForeignKeys(conn, enabled: true);
        }
    }

    private static void EnsureLedgerAndPostEnsureOnUpToDate(
        SqliteConnection conn,
        SqliteAtomicMigrationOptions options,
        int minCompatibleReader)
    {
        var hasMigrationsTable = TableExists(conn, MigrationsTableName);
        var userVersion = ReadUserVersion(conn);
        if (hasMigrationsTable && userVersion == options.TargetSchemaVersion && options.PostEnsureSchema == null)
        {
            return;
        }

        using var tx = conn.BeginTransaction(deferred: false);
        if (!hasMigrationsTable)
        {
            EnsureMigrationsTable(conn, tx);
            RecordMigrationRow(
                conn,
                tx,
                version: options.TargetSchemaVersion,
                description: $"Adopted existing {options.DatabaseKind} schema v{options.TargetSchemaVersion}",
                appVersion: options.AppVersion,
                checksum: ComputeChecksum($"adopt:{options.DatabaseKind}:{options.TargetSchemaVersion}"),
                backupPath: string.Empty);
        }

        options.PostEnsureSchema?.Invoke(conn, tx);

        if (userVersion != options.TargetSchemaVersion)
        {
            options.WriteVersionMetadata(conn, tx, options.TargetSchemaVersion, minCompatibleReader);
            SetUserVersion(conn, tx, options.TargetSchemaVersion);
        }

        tx.Commit();
    }

    private static List<SqliteAtomicMigrationStep>? ResolveMigrationPlan(
        IReadOnlyList<SqliteAtomicMigrationStep> steps,
        int startVersion,
        int targetVersion)
    {
        if (steps == null || steps.Count == 0)
        {
            return null;
        }

        var ordered = steps.OrderBy(static s => s.FromVersion).ThenByDescending(static s => s.ToVersion).ToList();
        var plan = new List<SqliteAtomicMigrationStep>();
        var visited = new HashSet<int>();
        var cursor = startVersion;

        while (cursor < targetVersion)
        {
            if (!visited.Add(cursor))
            {
                return null;
            }

            var next = ordered.FirstOrDefault(s =>
                s.FromVersion == cursor
                && s.ToVersion > cursor
                && s.ToVersion <= targetVersion);
            if (next == null)
            {
                return null;
            }

            plan.Add(next);
            cursor = next.ToVersion;
        }

        return plan;
    }

    private static string CreateVerifiedPreMigrationBackup(
        SqliteConnection sourceConn,
        string sourceDbPath,
        string backupDirectory,
        int fromVersion,
        int toVersion,
        int maxRetainedBackups,
        int restoreBusyTimeoutSeconds)
    {
        var label = $"v{fromVersion}-to-v{toVersion}";
        return CreateVerifiedPreMigrationBackup(sourceConn, sourceDbPath, backupDirectory, label, maxRetainedBackups, restoreBusyTimeoutSeconds);
    }

    private static string CreateVerifiedPreMigrationBackup(
        SqliteConnection sourceConn,
        string sourceDbPath,
        string backupDirectory,
        string label,
        int maxRetainedBackups,
        int restoreBusyTimeoutSeconds)
    {
        string targetBackupDir = backupDirectory;
        try
        {
            Directory.CreateDirectory(targetBackupDir);
            EnsureSufficientDiskSpaceForBackup(sourceDbPath, targetBackupDir);
        }
        catch (IOException)
        {
            long requiredBytes = EstimateRequiredBackupBytes(sourceDbPath);
            string alternateDir = AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(
                requiredBytes: requiredBytes,
                subFolder: "MigrationBackups",
                requireFreeSpace: true);
            Directory.CreateDirectory(alternateDir);
            EnsureSufficientDiskSpaceForBackup(sourceDbPath, alternateDir);
            targetBackupDir = alternateDir;
        }

        TryCheckpointWalTruncateWithPassiveFallback(sourceConn, Math.Max(5, restoreBusyTimeoutSeconds));

        var safeDbName = Path.GetFileNameWithoutExtension(sourceDbPath);
        if (string.IsNullOrWhiteSpace(safeDbName))
        {
            safeDbName = "database";
        }

        var safeLabel = SanitizeFileToken(label);
        var timestamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);
        var uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
        var finalBackupPath = Path.Combine(targetBackupDir, $"{safeDbName}.{safeLabel}.{timestamp}.{uniqueSuffix}.bak.db");
        var tempBackupPath = finalBackupPath + ".tmp";

        try
        {
            var backupConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = tempBackupPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            using (var backupConn = new SqliteConnection(backupConnStr))
            {
                backupConn.Open();
                sourceConn.BackupDatabase(backupConn);
            }

            // Verify backup integrity on a fresh read-only connection before committing the rename.
            var verifyConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = tempBackupPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            using (var verifyConn = new SqliteConnection(verifyConnStr))
            {
                verifyConn.Open();
                VerifyQuickCheckOrThrow(verifyConn, tempBackupPath);
            }

            File.Move(tempBackupPath, finalBackupPath, overwrite: true);
            PruneOldBackups(targetBackupDir, $"{safeDbName}.", Math.Max(1, maxRetainedBackups));
            return finalBackupPath;
        }
        catch
        {
            TryDeleteFileQuietly(tempBackupPath);
            TryDeleteFileQuietly(tempBackupPath + "-wal");
            TryDeleteFileQuietly(tempBackupPath + "-shm");
            TryDeleteFileQuietly(tempBackupPath + "-journal");
            throw;
        }
    }

    private static long EstimateRequiredBackupBytes(string sourceDbPath)
    {
        long sourceBytes = 0;
        try
        {
            if (File.Exists(sourceDbPath))
            {
                sourceBytes += new FileInfo(sourceDbPath).Length;
            }

            var walPath = sourceDbPath + "-wal";
            if (File.Exists(walPath))
            {
                sourceBytes += new FileInfo(walPath).Length;
            }
        }
        catch
        {
        }

        long marginBytes = Math.Max(4L * 1024 * 1024, sourceBytes / 10);
        return sourceBytes > long.MaxValue - marginBytes ? long.MaxValue : sourceBytes + marginBytes;
    }

    private static bool TryRestoreBackupAtomically(string backupPath, string targetDbPath)
    {
        var tempRestorePath = targetDbPath + $".restore.{Guid.NewGuid():N}.tmp";
        try
        {
            ClearPoolsForDatabase(targetDbPath);

            using (var source = new FileStream(backupPath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 131072,
                Options = FileOptions.SequentialScan
            }))
            using (var dest = new FileStream(tempRestorePath, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 131072,
                Options = FileOptions.SequentialScan
            }))
            {
                source.CopyTo(dest, 131072);
                dest.Flush(flushToDisk: true);
            }

            TryDeleteFileQuietly(targetDbPath + "-wal");
            TryDeleteFileQuietly(targetDbPath + "-shm");
            TryDeleteFileQuietly(targetDbPath + "-journal");

            File.Move(tempRestorePath, targetDbPath, overwrite: true);

            var verifyConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = targetDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();
            using var verifyConn = new SqliteConnection(verifyConnStr);
            verifyConn.Open();
            VerifyQuickCheckOrThrow(verifyConn, targetDbPath);
            return true;
        }
        catch
        {
            TryDeleteFileQuietly(tempRestorePath);
            return false;
        }
    }

    private static SqliteConnection OpenMigrationConnection(string dbPath, int busyTimeoutSeconds, int? pageSizeBytes)
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = Math.Max(5, busyTimeoutSeconds),
            Pooling = false
        }.ToString();

        var conn = new SqliteConnection(connStr);
        conn.Open();

        if (pageSizeBytes.HasValue && pageSizeBytes.Value >= 512)
        {
            using var pageCmd = conn.CreateCommand();
            pageCmd.CommandText = $"PRAGMA page_size = {pageSizeBytes.Value};";
            pageCmd.ExecuteNonQuery();
        }

        return conn;
    }

    private static void EnsureSufficientDiskSpaceForBackup(string sourceDbPath, string backupDirectory)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(backupDirectory));
            if (string.IsNullOrEmpty(root))
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return;
            }

            long sourceBytes = 0;
            if (File.Exists(sourceDbPath))
            {
                sourceBytes += new FileInfo(sourceDbPath).Length;
            }

            var walPath = sourceDbPath + "-wal";
            if (File.Exists(walPath))
            {
                sourceBytes += new FileInfo(walPath).Length;
            }

            var marginBytes = Math.Max(4L * 1024 * 1024, sourceBytes / 10);
            var requiredBytes = sourceBytes + marginBytes;
            if (drive.AvailableFreeSpace < requiredBytes)
            {
                throw new IOException(
                    $"Insufficient disk space for SQLite backup in '{backupDirectory}'. Available: {drive.AvailableFreeSpace:N0} bytes, required: {requiredBytes:N0} bytes.");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch
        {
            // Ignore DriveInfo probing failures on virtual/UNC paths and let SQLite report any real write error.
        }
    }

    private static void TryCheckpointWalTruncateWithPassiveFallback(SqliteConnection conn, int restoreBusyTimeoutSeconds)
    {
        var originalBusyTimeoutMs = Math.Max(0, restoreBusyTimeoutSeconds) * 1000;
        var busyTimeoutReset = false;
        var fallbackToPassive = false;
        try
        {
            using (var readTimeoutCmd = conn.CreateCommand())
            {
                readTimeoutCmd.CommandText = "PRAGMA busy_timeout;";
                var rawTimeout = readTimeoutCmd.ExecuteScalar();
                if (rawTimeout != null && rawTimeout != DBNull.Value)
                {
                    originalBusyTimeoutMs = Math.Max(0, Convert.ToInt32(rawTimeout, CultureInfo.InvariantCulture));
                }
            }

            using (var timeoutCmd = conn.CreateCommand())
            {
                timeoutCmd.CommandText = "PRAGMA busy_timeout = 0;";
                timeoutCmd.ExecuteNonQuery();
                busyTimeoutReset = true;
            }

            using var checkpointCmd = conn.CreateCommand();
            checkpointCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var reader = checkpointCmd.ExecuteReader();
            if (reader.Read() && reader.FieldCount > 0 && !reader.IsDBNull(0) && reader.GetInt32(0) != 0)
            {
                fallbackToPassive = true;
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            fallbackToPassive = true;
        }
        catch
        {
            // BackupDatabase still captures a consistent snapshot even if WAL checkpoint is busy.
        }
        finally
        {
            if (busyTimeoutReset && conn.State == ConnectionState.Open)
            {
                try
                {
                    using var restoreCmd = conn.CreateCommand();
                    restoreCmd.CommandText = $"PRAGMA busy_timeout = {originalBusyTimeoutMs};";
                    restoreCmd.ExecuteNonQuery();
                }
                catch
                {
                }
            }
        }

        if (fallbackToPassive && conn.State == ConnectionState.Open)
        {
            try
            {
                using var passiveCmd = conn.CreateCommand();
                passiveCmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
                passiveCmd.ExecuteNonQuery();
            }
            catch
            {
            }
        }
    }

    private static void EnsureWalAndBasePragmasIfNeeded(SqliteConnection conn)
    {
        using var modeCmd = conn.CreateCommand();
        modeCmd.CommandText = "PRAGMA journal_mode;";
        var mode = modeCmd.ExecuteScalar()?.ToString();
        if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            ConfigureBasePragmas(conn);
            return;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;";
        cmd.ExecuteNonQuery();
    }

    private static void ConfigureBasePragmas(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;";
        cmd.ExecuteNonQuery();
    }

    private static void SetForeignKeys(SqliteConnection conn, bool enabled)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = enabled ? "PRAGMA foreign_keys = ON;" : "PRAGMA foreign_keys = OFF;";
        cmd.ExecuteNonQuery();
    }

    private static void VerifyForeignKeysOrThrow(SqliteConnection conn, SqliteTransaction tx, string dbPath)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA foreign_key_check;";
        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            var table = reader.IsDBNull(0) ? "unknown" : reader.GetString(0);
            var rowId = reader.IsDBNull(1) ? "null" : reader.GetValue(1)?.ToString();
            var parent = reader.IsDBNull(2) ? "unknown" : reader.GetString(2);
            throw new InvalidDataException(
                $"Foreign key check failed on '{dbPath}' after migration (table={table}, rowId={rowId}, parent={parent}).");
        }
    }

    private static void VerifyQuickCheckOrThrow(SqliteConnection conn, string dbPath)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check(1);";
        var result = cmd.ExecuteScalar()?.ToString();
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"SQLite integrity verification failed for '{dbPath}': {result ?? "(empty)"}");
        }
    }

    private static void EnsureMigrationsTable(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"
            CREATE TABLE IF NOT EXISTS {MigrationsTableName} (
                Version INTEGER PRIMARY KEY,
                Description TEXT NOT NULL,
                AppliedAtUtc TEXT NOT NULL,
                AppVersion TEXT NOT NULL DEFAULT '',
                Checksum TEXT NOT NULL DEFAULT '',
                BackupPath TEXT NOT NULL DEFAULT ''
            );";
        cmd.ExecuteNonQuery();
    }

    private static void RecordMigrationRow(
        SqliteConnection conn,
        SqliteTransaction tx,
        int version,
        string description,
        string appVersion,
        string checksum,
        string backupPath)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"
            INSERT OR REPLACE INTO {MigrationsTableName} (
                Version, Description, AppliedAtUtc, AppVersion, Checksum, BackupPath
            )
            VALUES (@version, @description, @appliedAt, @appVersion, @checksum, @backupPath);";
        cmd.Parameters.AddWithValue("@version", version);
        cmd.Parameters.AddWithValue("@description", description ?? string.Empty);
        cmd.Parameters.AddWithValue("@appliedAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@appVersion", appVersion ?? string.Empty);
        cmd.Parameters.AddWithValue("@checksum", checksum ?? string.Empty);
        cmd.Parameters.AddWithValue("@backupPath", backupPath ?? string.Empty);
        cmd.ExecuteNonQuery();
    }

    private static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name;";
        cmd.Parameters.AddWithValue("@name", tableName);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    private static int ReadUserVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void SetUserVersion(SqliteConnection conn, SqliteTransaction tx, int version)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA user_version = {version.ToString(CultureInfo.InvariantCulture)};";
        cmd.ExecuteNonQuery();
    }

    private static string ComputeChecksum(string input)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..16];
    }

    private static string SanitizeFileToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "mig";
        }

        var sb = new StringBuilder(token.Length);
        foreach (var ch in token)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_');
        }

        return sb.ToString();
    }

    private static void PruneOldBackups(string backupDirectory, string filePrefix, int maxRetainedBackups)
    {
        try
        {
            var backups = new DirectoryInfo(backupDirectory)
                .GetFiles($"{filePrefix}*.bak.db")
                .OrderByDescending(static f => f.CreationTimeUtc)
                .ThenByDescending(static f => f.Name, StringComparer.Ordinal)
                .Skip(maxRetainedBackups)
                .ToList();

            foreach (var stale in backups)
            {
                TryDeleteFileQuietly(stale.FullName);
            }
        }
        catch
        {
        }
    }

    private static void ClearPoolsForDatabase(string dbPath)
    {
        try
        {
            SQLiteProjectIndexCache.ClearStaticReadPoolsForDb(dbPath);

            using (var c1 = new SqliteConnection($"Data Source={dbPath}"))
            {
                SqliteConnection.ClearPool(c1);
            }

            using (var c2 = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString()))
            {
                SqliteConnection.ClearPool(c2);
            }

            using (var c3 = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = true,
                DefaultTimeout = 5
            }.ToString()))
            {
                SqliteConnection.ClearPool(c3);
            }

            using (var c4 = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true
            }.ToString()))
            {
                SqliteConnection.ClearPool(c4);
            }

            using (var c5 = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
                DefaultTimeout = 60
            }.ToString()))
            {
                SqliteConnection.ClearPool(c5);
            }

            using (var c6 = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = true
            }.ToString()))
            {
                SqliteConnection.ClearPool(c6);
            }

            using (var c7 = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = true,
                DefaultTimeout = 60
            }.ToString()))
            {
                SqliteConnection.ClearPool(c7);
            }
        }
        catch
        {
        }
    }

    private static void DisposeConnectionQuietly(SqliteConnection? conn)
    {
        if (conn == null)
        {
            return;
        }

        try
        {
            conn.Dispose();
        }
        catch
        {
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}

public sealed record SqliteMigrationRecord(
    int Version,
    string Description,
    string AppliedAtUtc,
    string AppVersion,
    string Checksum,
    string BackupPath);
