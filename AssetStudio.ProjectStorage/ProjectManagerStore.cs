using AssetStudio;
using AssetStudio.Storage;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkiaSharp;

namespace AssetStudio.ProjectStorage;

public sealed class ManagedProject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string AutoDetectedName { get; set; } = string.Empty;
    public bool UseAutoName { get; set; } = true;
    public string ProjectRoot { get; set; } = string.Empty;
    public string LastLoadPath { get; set; } = string.Empty;
    public string LastExportPath { get; set; } = string.Empty;
    public string IconPath { get; set; } = string.Empty;
    public string GameExecutablePath { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastAccessedAtUtc { get; set; }
    public ManagedProjectStats Stats { get; set; } = new();
    public bool AllowAutoIl2CppDumper { get; set; }
    public string? Il2CppDumperPath { get; set; }
    public ProjectAnalysisSummary AnalysisSummary { get; set; } = new();

    public string PendingIconSourcePath { get; set; } = string.Empty;

    public string DisplayName
    {
        get
        {
            if (UseAutoName && !string.IsNullOrWhiteSpace(AutoDetectedName))
            {
                return AutoDetectedName;
            }

            if (!string.IsNullOrWhiteSpace(Name))
            {
                return Name;
            }

            if (!string.IsNullOrWhiteSpace(ProjectRoot))
            {
                return Path.GetFileName(ProjectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }

            return "Untitled project";
        }
    }

    public ManagedProject Clone()
    {
        return new ManagedProject
        {
            Id = Id,
            Name = Name,
            AutoDetectedName = AutoDetectedName,
            UseAutoName = UseAutoName,
            ProjectRoot = ProjectRoot,
            LastLoadPath = LastLoadPath,
            LastExportPath = LastExportPath,
            IconPath = IconPath,
            GameExecutablePath = GameExecutablePath,
            CreatedAtUtc = CreatedAtUtc,
            UpdatedAtUtc = UpdatedAtUtc,
            LastAccessedAtUtc = LastAccessedAtUtc,
            Stats = Stats.Clone(),
            AllowAutoIl2CppDumper = AllowAutoIl2CppDumper,
            Il2CppDumperPath = Il2CppDumperPath,
            AnalysisSummary = AnalysisSummary.Clone()
        };
    }
}

public sealed class ManagedProjectStats
{
    public int TotalFiles { get; set; }
    public long TotalBytes { get; set; }
    public int UnityBundleCount { get; set; }
    public int SerializedFileCount { get; set; }
    public int ResourceFileCount { get; set; }
    public int AssetCount { get; set; }
    public int ExportableAssetCount { get; set; }
    public string LastScanSignature { get; set; } = string.Empty;
    public DateTime? LastScannedAtUtc { get; set; }

    public ManagedProjectStats Clone()
    {
        return new ManagedProjectStats
        {
            TotalFiles = TotalFiles,
            TotalBytes = TotalBytes,
            UnityBundleCount = UnityBundleCount,
            SerializedFileCount = SerializedFileCount,
            ResourceFileCount = ResourceFileCount,
            AssetCount = AssetCount,
            ExportableAssetCount = ExportableAssetCount,
            LastScanSignature = LastScanSignature,
            LastScannedAtUtc = LastScannedAtUtc
        };
    }
}

public sealed class ProjectLaunchContext
{
    public ProjectLaunchContext(ProjectManagerStore store, ManagedProject project, AppSettings settings)
    {
        Store = store;
        Project = project;
        Settings = settings;
    }

    public ProjectManagerStore Store { get; }
    public ManagedProject Project { get; }
    public AppSettings Settings { get; }
}

public sealed class ProjectRemovalCleanup
{
    public string ProjectId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ProjectRoot { get; init; } = string.Empty;
    public string IconPath { get; init; } = string.Empty;
    public string IconSourcePath { get; init; } = string.Empty;
    public IReadOnlyList<string> StoredIconPaths { get; init; } = Array.Empty<string>();
}

public sealed class ProjectManagerStore : IDisposable
{
    private const string AppSettingsJsonKey = "app_settings_json";
    private const string ProjectAnalysisJsonKey = "project_analysis_json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions AnalysisJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
    public const int CurrentSchemaVersion = 3;
    public const int MinCompatibleReaderSchemaVersion = 2;

    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".ico", ".bmp", ".webp" };

    private static readonly Lazy<ProjectManagerStore> s_shared = new(() => new ProjectManagerStore());

    public static ProjectManagerStore Shared => s_shared.Value;

    private readonly string _baseDirectory;
    private readonly string _dbPath;
    private readonly string _iconsDirectory;
    private readonly string _corruptSettingsBackupsDirectory;
    private readonly string _migrationBackupsDirectory;
    private readonly Lazy<SQLiteProjectIndexCache> _indexCache;
    private readonly Lazy<ProjectAnalysisService> _analysisService;
    private readonly object _initLock = new();
    private bool _initialized;
    private int _disposed;
    private SqliteAtomicMigrationResult? _lastMigrationResult;

    public ProjectManagerStore()
        : this(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AssetStudio",
                "ProjectManager"),
            indexCacheFactory: static () => new SQLiteProjectIndexCache(),
            analysisServiceFactory: static () => ProjectAnalysisService.Shared)
    {
    }

    internal ProjectManagerStore(
        string baseDirectory,
        SQLiteProjectIndexCache? indexCache = null,
        ProjectAnalysisService? analysisService = null)
        : this(
            baseDirectory,
            indexCacheFactory: indexCache != null ? () => indexCache : null,
            analysisServiceFactory: analysisService != null ? () => analysisService : null)
    {
    }

    private ProjectManagerStore(
        string baseDirectory,
        Func<SQLiteProjectIndexCache>? indexCacheFactory,
        Func<ProjectAnalysisService>? analysisServiceFactory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            throw new ArgumentException("Base directory must not be empty.", nameof(baseDirectory));
        }

        _baseDirectory = Path.GetFullPath(baseDirectory);
        _iconsDirectory = Path.Combine(_baseDirectory, "Icons");
        _corruptSettingsBackupsDirectory = Path.Combine(_baseDirectory, "CorruptSettingsBackups");
        _migrationBackupsDirectory = Path.Combine(_baseDirectory, "MigrationBackups");
        _dbPath = Path.Combine(_baseDirectory, "projects.db");
        _indexCache = new Lazy<SQLiteProjectIndexCache>(
            indexCacheFactory ?? (() => new SQLiteProjectIndexCache(Path.Combine(_baseDirectory, "IndexCache"))));
        _analysisService = new Lazy<ProjectAnalysisService>(
            analysisServiceFactory ?? (() => new ProjectAnalysisService(Path.Combine(_baseDirectory, "ProjectAnalysis"))));
    }

    internal ProjectAnalysisService AnalysisService => _analysisService.Value;

    public SqliteAtomicMigrationResult? LastMigrationResult
    {
        get
        {
            EnsureInitialized();
            return _lastMigrationResult;
        }
    }

    public string MigrationBackupsDirectory => _migrationBackupsDirectory;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _initialized))
        {
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureInitialized();
        }, cancellationToken);
    }

    private void EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized))
        {
            return;
        }

        lock (_initLock)
        {
            if (_initialized)
            {
                return;
            }

            InitializeDatabase();
            Volatile.Write(ref _initialized, true);
        }
    }

    public void PrepareForApplicationShutdown()
    {
        if (_indexCache.IsValueCreated)
        {
            try
            {
                _indexCache.Value.PrepareForShutdown();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write);
                Logger.Warning(
                    $"[{classified.Code}] Failed to prepare SQLite index cache for shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        if (Volatile.Read(ref _initialized) || File.Exists(_dbPath + "-wal") || File.Exists(_dbPath + "-shm"))
        {
            CheckpointWalAndClearPoolForDb(_dbPath, busyTimeoutSeconds: 0);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        PrepareForApplicationShutdown();
        if (_indexCache.IsValueCreated)
        {
            try
            {
                _indexCache.Value.Dispose();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write);
                Logger.Warning(
                    $"[{classified.Code}] Failed to dispose SQLite index cache: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }

    private static void CheckpointWalAndClearPoolForDb(string dbPath, int busyTimeoutSeconds = 5)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            return;
        }

        var fullPath = Path.GetFullPath(dbPath);
        if (File.Exists(fullPath))
        {
            try
            {
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = fullPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                    DefaultTimeout = busyTimeoutSeconds
                };
                using var conn = new SqliteConnection(csb.ToString());
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: fullPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to checkpoint WAL for '{fullPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        try
        {
            using var pooledConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                Pooling = true
            }.ToString());
            SqliteConnection.ClearPool(pooledConn);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: fullPath);
            Logger.Warning(
                $"[{classified.Code}] Failed to clear SQLite connection pool for '{fullPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public string DatabasePath => _dbPath;
    public string IconsDirectory => _iconsDirectory;

    private SqliteConnection CreateConnection(bool skipCheck = false)
    {
        if (!skipCheck)
        {
            EnsureInitialized();
        }
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Pooling = false
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeDatabase()
    {
        Directory.CreateDirectory(_baseDirectory);
        var options = new SqliteAtomicMigrationOptions
        {
            DatabasePath = _dbPath,
            DatabaseKind = "ProjectManager",
            TargetSchemaVersion = CurrentSchemaVersion,
            MinCompatibleReaderVersion = MinCompatibleReaderSchemaVersion,
            BackupDirectory = _migrationBackupsDirectory,
            MaxRetainedBackups = 5,
            FutureVersionPolicy = SqliteFutureSchemaPolicy.BackupAndThrow,
            ValidateForeignKeysAfterDisabledMigration = true,
            ReadCurrentVersion = ReadProjectManagerSchemaVersion,
            ReadMinCompatibleReaderVersion = ReadProjectManagerMinCompatibleReaderVersion,
            InitializeFreshSchema = static (conn, tx) =>
            {
                CreateBaselineTables(conn, tx);
                EnsureManagedProjectsGameExecutableColumn(conn, tx);
                CreateV3SchemaMetadataAndIndexes(conn, tx);
            },
            WriteVersionMetadata = WriteProjectManagerVersionMetadata,
            Steps = new[]
            {
                new SqliteAtomicMigrationStep(
                    FromVersion: 1,
                    ToVersion: 2,
                    Description: "Add GameExecutablePath column to ManagedProjects",
                    Apply: static (conn, tx) =>
                    {
                        CreateBaselineTables(conn, tx);
                        EnsureManagedProjectsGameExecutableColumn(conn, tx);
                    }),
                new SqliteAtomicMigrationStep(
                    FromVersion: 2,
                    ToVersion: 3,
                    Description: "Add SchemaMeta table and ManagedProjectSettings key index",
                    Apply: static (conn, tx) =>
                    {
                        CreateBaselineTables(conn, tx);
                        EnsureManagedProjectsGameExecutableColumn(conn, tx);
                        CreateV3SchemaMetadataAndIndexes(conn, tx);
                    })
            }
        };

        _lastMigrationResult = SqliteAtomicMigrationRunner.MigrateIfNeeded(options);
    }

    private static int? ReadProjectManagerSchemaVersion(SqliteConnection conn)
    {
        using (var tableCountCmd = conn.CreateCommand())
        {
            tableCountCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
            if (Convert.ToInt32(tableCountCmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
            {
                return null;
            }
        }

        if (TableExists(conn, "SchemaMeta"))
        {
            using var metaCmd = conn.CreateCommand();
            metaCmd.CommandText = "SELECT Value FROM SchemaMeta WHERE Key = 'SchemaVersion' LIMIT 1;";
            var raw = metaCmd.ExecuteScalar()?.ToString();
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                return parsed;
            }
        }

        if (TableExists(conn, "ManagedProjects"))
        {
            return HasTableColumn(conn, "ManagedProjects", "GameExecutablePath") ? 2 : 1;
        }

        using var uvCmd = conn.CreateCommand();
        uvCmd.CommandText = "PRAGMA user_version;";
        var userVer = Convert.ToInt32(uvCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        return userVer > 0 ? userVer : 1;
    }

    private static int? ReadProjectManagerMinCompatibleReaderVersion(SqliteConnection conn)
    {
        if (!TableExists(conn, "SchemaMeta"))
        {
            return null;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM SchemaMeta WHERE Key = 'MinCompatibleReaderVersion' LIMIT 1;";
        var raw = cmd.ExecuteScalar()?.ToString();
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static void WriteProjectManagerVersionMetadata(SqliteConnection conn, SqliteTransaction tx, int version, int minCompatibleReaderVersion)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS SchemaMeta (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL
            );
            INSERT OR REPLACE INTO SchemaMeta (Key, Value, UpdatedAtUtc) VALUES ('SchemaVersion', @ver, @now);
            INSERT OR REPLACE INTO SchemaMeta (Key, Value, UpdatedAtUtc) VALUES ('MinCompatibleReaderVersion', @minVer, @now);";
        cmd.Parameters.AddWithValue("@ver", version.ToString(CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@minVer", minCompatibleReaderVersion.ToString(CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@now", ToDb(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
    }

    private static void CreateBaselineTables(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS ManagedProjects (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                AutoDetectedName TEXT,
                UseAutoName INTEGER NOT NULL DEFAULT 1,
                ProjectRoot TEXT,
                LastLoadPath TEXT,
                LastExportPath TEXT,
                IconPath TEXT,
                GameExecutablePath TEXT NOT NULL DEFAULT '',
                CreatedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                LastAccessedAtUtc TEXT
            );

            CREATE TABLE IF NOT EXISTS ManagedProjectStats (
                ProjectId TEXT PRIMARY KEY REFERENCES ManagedProjects(Id) ON DELETE CASCADE,
                TotalFiles INTEGER NOT NULL DEFAULT 0,
                TotalBytes INTEGER NOT NULL DEFAULT 0,
                UnityBundleCount INTEGER NOT NULL DEFAULT 0,
                SerializedFileCount INTEGER NOT NULL DEFAULT 0,
                ResourceFileCount INTEGER NOT NULL DEFAULT 0,
                AssetCount INTEGER NOT NULL DEFAULT 0,
                ExportableAssetCount INTEGER NOT NULL DEFAULT 0,
                LastScanSignature TEXT,
                LastScannedAtUtc TEXT
            );

            CREATE TABLE IF NOT EXISTS ManagedProjectSettings (
                ProjectId TEXT NOT NULL REFERENCES ManagedProjects(Id) ON DELETE CASCADE,
                Key TEXT NOT NULL,
                Value TEXT,
                UpdatedAtUtc TEXT NOT NULL,
                PRIMARY KEY (ProjectId, Key)
            );

            CREATE TABLE IF NOT EXISTS ManagedProjectIcons (
                ProjectId TEXT PRIMARY KEY REFERENCES ManagedProjects(Id) ON DELETE CASCADE,
                SourcePath TEXT,
                StoredFileName TEXT NOT NULL,
                ContentHash TEXT,
                Width INTEGER,
                Height INTEGER,
                UpdatedAtUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS GlobalSettings (
                Key TEXT PRIMARY KEY,
                Value TEXT,
                UpdatedAtUtc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_managed_projects_root ON ManagedProjects(ProjectRoot);
            CREATE INDEX IF NOT EXISTS idx_managed_projects_last_accessed ON ManagedProjects(LastAccessedAtUtc);
        ";
        cmd.ExecuteNonQuery();
    }

    private static void CreateV3SchemaMetadataAndIndexes(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS SchemaMeta (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_managed_project_settings_key ON ManagedProjectSettings(Key);";
        cmd.ExecuteNonQuery();
    }

    private static bool TableExists(SqliteConnection conn, string tableName, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name;";
        cmd.Parameters.AddWithValue("@name", tableName);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static bool HasTableColumn(SqliteConnection conn, string tableName, string columnName, SqliteTransaction? tx = null)
    {
        using var pragmaCmd = conn.CreateCommand();
        pragmaCmd.Transaction = tx;
        pragmaCmd.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = pragmaCmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.FieldCount > 1 && string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void EnsureManagedProjectsGameExecutableColumn(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        if (!HasTableColumn(conn, "ManagedProjects", "GameExecutablePath", tx))
        {
            using var alterCmd = conn.CreateCommand();
            alterCmd.Transaction = tx;
            alterCmd.CommandText = "ALTER TABLE ManagedProjects ADD COLUMN GameExecutablePath TEXT NOT NULL DEFAULT '';";
            alterCmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<ManagedProject> GetProjects()
    {
        var projects = new List<ManagedProject>();
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT
                p.Id,
                p.Name,
                p.AutoDetectedName,
                p.UseAutoName,
                p.ProjectRoot,
                p.LastLoadPath,
                p.LastExportPath,
                p.IconPath,
                p.CreatedAtUtc,
                p.UpdatedAtUtc,
                p.LastAccessedAtUtc,
                s.TotalFiles,
                s.TotalBytes,
                s.UnityBundleCount,
                s.SerializedFileCount,
                s.ResourceFileCount,
                s.AssetCount,
                s.ExportableAssetCount,
                s.LastScanSignature,
                s.LastScannedAtUtc,
                a.Value,
                p.GameExecutablePath
            FROM ManagedProjects p
            LEFT JOIN ManagedProjectStats s ON s.ProjectId = p.Id
            LEFT JOIN ManagedProjectSettings a ON a.ProjectId = p.Id AND a.Key = 'project_analysis_json'
            ORDER BY
                CASE WHEN p.LastAccessedAtUtc IS NULL THEN 1 ELSE 0 END,
                p.LastAccessedAtUtc DESC,
                p.CreatedAtUtc DESC";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            projects.Add(ReadProject(reader, _corruptSettingsBackupsDirectory));
        }

        return projects;
    }

    public ManagedProject? GetProject(string projectId)
    {
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT
                p.Id,
                p.Name,
                p.AutoDetectedName,
                p.UseAutoName,
                p.ProjectRoot,
                p.LastLoadPath,
                p.LastExportPath,
                p.IconPath,
                p.CreatedAtUtc,
                p.UpdatedAtUtc,
                p.LastAccessedAtUtc,
                s.TotalFiles,
                s.TotalBytes,
                s.UnityBundleCount,
                s.SerializedFileCount,
                s.ResourceFileCount,
                s.AssetCount,
                s.ExportableAssetCount,
                s.LastScanSignature,
                s.LastScannedAtUtc,
                a.Value,
                p.GameExecutablePath
            FROM ManagedProjects p
            LEFT JOIN ManagedProjectStats s ON s.ProjectId = p.Id
            LEFT JOIN ManagedProjectSettings a ON a.ProjectId = p.Id AND a.Key = 'project_analysis_json'
            WHERE p.Id = @id
            LIMIT 1";
        cmd.Parameters.AddWithValue("@id", projectId);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadProject(reader, _corruptSettingsBackupsDirectory) : null;
    }

    internal ProjectIndexingState? LoadLatestIndexingState(string projectRoot)
    {
        return _indexCache.Value.LoadLatestIndexingState(projectRoot);
    }

    public ProjectAnalysisReport? LoadCachedProjectAnalysisReport(string projectRoot)
    {
        return _analysisService.Value.TryLoadCachedReport(projectRoot);
    }

    public void SaveProjectAnalysisPreferences(string projectId, bool allowAutoIl2CppDumper, string? il2CppDumperPath)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return;
        }

        var now = DateTime.UtcNow;
        var existing = DeserializeAnalysisMetadata(
            GetProjectSetting(projectId, ProjectAnalysisJsonKey),
            _corruptSettingsBackupsDirectory,
            $"project-{projectId}-analysis") ?? new StoredProjectAnalysisMetadata();
        existing.AllowAutoIl2CppDumper = allowAutoIl2CppDumper;
        existing.Il2CppDumperPath = string.IsNullOrWhiteSpace(il2CppDumperPath) ? null : il2CppDumperPath.Trim();

        using var conn = CreateConnection();
        using var transaction = conn.BeginTransaction();
        UpsertProjectAnalysisMetadata(conn, transaction, projectId, existing, now);
        transaction.Commit();
    }

    public void SaveProjectAnalysisReport(string projectId, ProjectAnalysisReport report)
    {
        if (string.IsNullOrWhiteSpace(projectId) || report == null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var existing = DeserializeAnalysisMetadata(
            GetProjectSetting(projectId, ProjectAnalysisJsonKey),
            _corruptSettingsBackupsDirectory,
            $"project-{projectId}-analysis") ?? new StoredProjectAnalysisMetadata();
        existing.AnalysisSummary = ProjectAnalysisSummary.FromReport(report);

        using var conn = CreateConnection();
        using var transaction = conn.BeginTransaction();
        UpsertProjectAnalysisMetadata(conn, transaction, projectId, existing, now);
        transaction.Commit();
    }

    public void SaveProjectAnalysisReportByRoot(string projectRoot, ProjectAnalysisReport report)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || report == null)
        {
            return;
        }

        var targetHash = ProjectRuntimeDetector.ComputeProjectHash(projectRoot);
        foreach (var project in GetProjects())
        {
            if (string.IsNullOrWhiteSpace(project.ProjectRoot))
            {
                continue;
            }

            if (string.Equals(ProjectRuntimeDetector.ComputeProjectHash(project.ProjectRoot), targetHash, StringComparison.OrdinalIgnoreCase))
            {
                SaveProjectAnalysisReport(project.Id, report);
            }
        }
    }

    public void SaveProject(ManagedProject project)
    {
        if (string.IsNullOrWhiteSpace(project.Id))
        {
            project.Id = Guid.NewGuid().ToString("N");
        }

        var now = DateTime.UtcNow;
        if (project.CreatedAtUtc == default)
        {
            project.CreatedAtUtc = now;
        }
        project.UpdatedAtUtc = now;

        var storedIcon = ResolveProjectIcon(project);
        if (storedIcon != null)
        {
            project.IconPath = storedIcon.StoredPath;
            if (string.IsNullOrWhiteSpace(project.GameExecutablePath)
                && IsExistingExecutableFile(storedIcon.SourcePath))
            {
                project.GameExecutablePath = Path.GetFullPath(storedIcon.SourcePath);
            }
        }

        if (string.IsNullOrWhiteSpace(project.GameExecutablePath)
            && !string.IsNullOrWhiteSpace(project.ProjectRoot)
            && Directory.Exists(project.ProjectRoot))
        {
            var autoExe = FindExecutableNearProjectRoot(project.ProjectRoot, project.DisplayName);
            if (!string.IsNullOrWhiteSpace(autoExe))
            {
                project.GameExecutablePath = autoExe;
            }
        }

        using var conn = CreateConnection();
        using var transaction = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO ManagedProjects (
                    Id, Name, AutoDetectedName, UseAutoName, ProjectRoot, LastLoadPath, LastExportPath,
                    IconPath, GameExecutablePath, CreatedAtUtc, UpdatedAtUtc, LastAccessedAtUtc
                )
                VALUES (
                    @id, @name, @autoName, @useAutoName, @projectRoot, @lastLoadPath, @lastExportPath,
                    @iconPath, @gameExecutablePath, @createdAt, @updatedAt, @lastAccessed
                )
                ON CONFLICT(Id) DO UPDATE SET
                    Name = excluded.Name,
                    AutoDetectedName = excluded.AutoDetectedName,
                    UseAutoName = excluded.UseAutoName,
                    ProjectRoot = excluded.ProjectRoot,
                    LastLoadPath = excluded.LastLoadPath,
                    LastExportPath = excluded.LastExportPath,
                    IconPath = excluded.IconPath,
                    GameExecutablePath = CASE
                        WHEN excluded.GameExecutablePath <> '' THEN excluded.GameExecutablePath
                        ELSE ManagedProjects.GameExecutablePath
                    END,
                    UpdatedAtUtc = excluded.UpdatedAtUtc,
                    LastAccessedAtUtc = excluded.LastAccessedAtUtc";
            AddProjectParameters(cmd, project);
            cmd.ExecuteNonQuery();
        }

        UpsertStats(conn, transaction, project.Id, project.Stats);
        UpsertProjectAnalysisMetadata(conn, transaction, project.Id, project, now);

        if (storedIcon != null)
        {
            using var iconCmd = conn.CreateCommand();
            iconCmd.Transaction = transaction;
            iconCmd.CommandText = @"
                INSERT INTO ManagedProjectIcons (
                    ProjectId, SourcePath, StoredFileName, ContentHash, Width, Height, UpdatedAtUtc
                )
                VALUES (@projectId, @sourcePath, @storedFileName, @hash, @width, @height, @updatedAt)
                ON CONFLICT(ProjectId) DO UPDATE SET
                    SourcePath = excluded.SourcePath,
                    StoredFileName = excluded.StoredFileName,
                    ContentHash = excluded.ContentHash,
                    Width = excluded.Width,
                    Height = excluded.Height,
                    UpdatedAtUtc = excluded.UpdatedAtUtc";
            iconCmd.Parameters.AddWithValue("@projectId", project.Id);
            iconCmd.Parameters.AddWithValue("@sourcePath", storedIcon.SourcePath);
            iconCmd.Parameters.AddWithValue("@storedFileName", Path.GetFileName(storedIcon.StoredPath));
            iconCmd.Parameters.AddWithValue("@hash", storedIcon.Hash);
            iconCmd.Parameters.AddWithValue("@width", storedIcon.Width > 0 ? storedIcon.Width : DBNull.Value);
            iconCmd.Parameters.AddWithValue("@height", storedIcon.Height > 0 ? storedIcon.Height : DBNull.Value);
            iconCmd.Parameters.AddWithValue("@updatedAt", ToDb(now));
            iconCmd.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public void RemoveProject(string projectId)
    {
        var cleanup = RemoveProjectEntry(projectId);
        CleanupRemovedProject(cleanup);
    }

    public ProjectRemovalCleanup? RemoveProjectEntry(string projectId)
    {
        var project = GetProject(projectId);
        if (project == null)
        {
            return null;
        }

        var iconSourcePath = GetProjectIconSourcePath(projectId);
        var storedIconPaths = GetStoredIconFilesForProject(projectId).ToArray();

        using var conn = CreateConnection();
        using var transaction = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM ManagedProjects WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", projectId);
        cmd.ExecuteNonQuery();
        transaction.Commit();

        return new ProjectRemovalCleanup
        {
            ProjectId = projectId,
            DisplayName = project.DisplayName,
            ProjectRoot = project.ProjectRoot,
            IconPath = project.IconPath,
            IconSourcePath = iconSourcePath,
            StoredIconPaths = storedIconPaths
        };
    }

    public void CleanupRemovedProject(ProjectRemovalCleanup? cleanup)
    {
        if (cleanup == null)
        {
            return;
        }

        DeleteDecompressedCacheFolder(cleanup.ProjectRoot);
        DeletePreviewCacheFolder(cleanup.ProjectRoot);
        DeleteStoredIcon(cleanup.IconPath);
        foreach (var path in cleanup.StoredIconPaths)
        {
            DeleteStoredIcon(path);
        }

        DeleteStoredIconFilesForProject(cleanup.ProjectId);
        DeleteExecutableIconPreview(cleanup.IconSourcePath);

        try
        {
            _indexCache.Value.DeleteIndexCache(cleanup.ProjectRoot);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: cleanup.ProjectRoot);
            Logger.Warning(
                $"[{classified.Code}] Failed to delete SQLite index cache for '{cleanup.ProjectRoot}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }

        try
        {
            _analysisService.Value.DeleteProjectAnalysisCache(cleanup.ProjectRoot);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: cleanup.ProjectRoot);
            Logger.Warning(
                $"[{classified.Code}] Failed to delete analysis cache for '{cleanup.ProjectRoot}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public void TouchProject(string projectId)
    {
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE ManagedProjects SET LastAccessedAtUtc = @now, UpdatedAtUtc = @now WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", projectId);
        cmd.Parameters.AddWithValue("@now", ToDb(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
    }

    public AppSettings LoadGlobalSettings()
    {
        var json = GetGlobalSetting(AppSettingsJsonKey);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var backupPath = PreserveCorruptJsonSettingBackup(_corruptSettingsBackupsDirectory, "global-app-settings", json);
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: _dbPath);
                Logger.Warning(backupPath != null
                    ? $"[{classified.Code}] Corrupt global settings JSON in '{_dbPath}'; preserved backup at '{backupPath}' and returned defaults: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}"
                    : $"[{classified.Code}] Corrupt global settings JSON in '{_dbPath}'; failed to preserve backup and returned defaults: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                return new AppSettings();
            }
        }

        var migrated = AppSettings.LoadLegacyJson();
        SaveGlobalSettings(migrated);
        return migrated;
    }

    public void SaveGlobalSettings(AppSettings settings)
    {
        SaveGlobalSetting(AppSettingsJsonKey, JsonSerializer.Serialize(settings, JsonOptions));
    }

    public AppSettings LoadProjectSettings(ManagedProject project)
    {
        var settings = LoadGlobalSettings();
        var json = GetProjectSetting(project.Id, AppSettingsJsonKey);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                settings = JsonSerializer.Deserialize<AppSettings>(json) ?? settings;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var backupPath = PreserveCorruptJsonSettingBackup(_corruptSettingsBackupsDirectory, $"project-{project.Id}-app-settings", json);
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: _dbPath);
                Logger.Warning(backupPath != null
                    ? $"[{classified.Code}] Corrupt project settings JSON for '{project.Id}' in '{_dbPath}'; preserved backup at '{backupPath}' and fell back to global settings: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}"
                    : $"[{classified.Code}] Corrupt project settings JSON for '{project.Id}' in '{_dbPath}'; failed to preserve backup and fell back to global settings: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        settings.ProjectRoot = project.ProjectRoot ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(project.LastLoadPath))
        {
            settings.LoadFolderPath = project.LastLoadPath;
        }
        else if (!string.IsNullOrWhiteSpace(project.ProjectRoot))
        {
            settings.LoadFolderPath = project.ProjectRoot;
        }

        if (!string.IsNullOrWhiteSpace(project.LastExportPath))
        {
            settings.ExportFolderPath = project.LastExportPath;
        }

        return settings;
    }

    public void SaveProjectSettings(string projectId, AppSettings settings)
    {
        var now = DateTime.UtcNow;
        using var conn = CreateConnection();
        using var transaction = conn.BeginTransaction();
        using (var settingsCmd = conn.CreateCommand())
        {
            settingsCmd.Transaction = transaction;
            settingsCmd.CommandText = @"
                INSERT INTO ManagedProjectSettings (ProjectId, Key, Value, UpdatedAtUtc)
                VALUES (@projectId, @key, @value, @updatedAt)
                ON CONFLICT(ProjectId, Key) DO UPDATE SET
                    Value = excluded.Value,
                    UpdatedAtUtc = excluded.UpdatedAtUtc";
            settingsCmd.Parameters.AddWithValue("@projectId", projectId);
            settingsCmd.Parameters.AddWithValue("@key", AppSettingsJsonKey);
            settingsCmd.Parameters.AddWithValue("@value", JsonSerializer.Serialize(settings, JsonOptions));
            settingsCmd.Parameters.AddWithValue("@updatedAt", ToDb(now));
            settingsCmd.ExecuteNonQuery();
        }

        using (var projectCmd = conn.CreateCommand())
        {
            projectCmd.Transaction = transaction;
            projectCmd.CommandText = @"
                UPDATE ManagedProjects
                SET ProjectRoot = @projectRoot,
                    LastLoadPath = @lastLoadPath,
                    LastExportPath = @lastExportPath,
                    UpdatedAtUtc = @updatedAt
                WHERE Id = @projectId";
            projectCmd.Parameters.AddWithValue("@projectId", projectId);
            projectCmd.Parameters.AddWithValue("@projectRoot", settings.ProjectRoot ?? string.Empty);
            projectCmd.Parameters.AddWithValue("@lastLoadPath", settings.LoadFolderPath ?? string.Empty);
            projectCmd.Parameters.AddWithValue("@lastExportPath", settings.ExportFolderPath ?? string.Empty);
            projectCmd.Parameters.AddWithValue("@updatedAt", ToDb(now));
            projectCmd.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public void UpdateProjectAfterLoad(
        string projectId,
        ProjectScanResult? scanResult,
        string? scanSignature,
        string? autoDetectedName,
        int assetCount,
        int exportableAssetCount)
    {
        var project = GetProject(projectId);
        if (project == null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(autoDetectedName))
        {
            project.AutoDetectedName = autoDetectedName.Trim();
        }

        if (scanResult != null)
        {
            project.Stats.TotalFiles = scanResult.TotalFiles;
            project.Stats.TotalBytes = scanResult.TotalBytes;
            project.Stats.UnityBundleCount = scanResult.UnityBundleCount;
            project.Stats.SerializedFileCount = scanResult.SerializedFileCount;
            project.Stats.ResourceFileCount = scanResult.ResourceFileCount;
            project.Stats.LastScanSignature = scanSignature ?? string.Empty;
            project.Stats.LastScannedAtUtc = DateTime.UtcNow;
        }

        project.Stats.AssetCount = assetCount;
        project.Stats.ExportableAssetCount = exportableAssetCount;
        project.UpdatedAtUtc = DateTime.UtcNow;

        using var conn = CreateConnection();
        using var transaction = conn.BeginTransaction();
        using (var projectCmd = conn.CreateCommand())
        {
            projectCmd.Transaction = transaction;
            projectCmd.CommandText = @"
                UPDATE ManagedProjects
                SET AutoDetectedName = @autoDetectedName,
                    UpdatedAtUtc = @updatedAt
                WHERE Id = @projectId";
            projectCmd.Parameters.AddWithValue("@projectId", projectId);
            projectCmd.Parameters.AddWithValue("@autoDetectedName", project.AutoDetectedName ?? string.Empty);
            projectCmd.Parameters.AddWithValue("@updatedAt", ToDb(project.UpdatedAtUtc));
            projectCmd.ExecuteNonQuery();
        }
        UpsertStats(conn, transaction, project.Id, project.Stats);
        transaction.Commit();
    }

    public string? TryFindProjectIcon(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
        {
            return null;
        }

        var normalizedRoot = Path.GetFullPath(projectRoot);
        var rootName = Path.GetFileName(normalizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var commonDirectories = new List<string> { normalizedRoot };

        if (!string.IsNullOrWhiteSpace(rootName))
        {
            commonDirectories.Add(Path.Combine(normalizedRoot, rootName + "_Data"));
            commonDirectories.Add(Path.Combine(normalizedRoot, rootName + "_Data", "Resources"));
        }

        commonDirectories.Add(Path.Combine(normalizedRoot, "Data"));
        commonDirectories.Add(Path.Combine(normalizedRoot, "Data", "Resources"));
        commonDirectories.Add(Path.Combine(normalizedRoot, "Assets"));
        commonDirectories.Add(Path.Combine(normalizedRoot, "ProjectSettings"));

        foreach (var directory in commonDirectories.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var directMatch = FindIconInDirectory(directory, recursive: false, maxFiles: 200);
            if (directMatch != null)
            {
                return directMatch;
            }
        }

        var executable = TryFindProjectExecutable(normalizedRoot, rootName);
        if (executable != null)
        {
            var previewIcon = TryCreateExecutableIconPreview(executable);
            if (previewIcon != null)
            {
                return previewIcon;
            }
        }

        return FindIconInDirectory(normalizedRoot, recursive: true, maxFiles: 5000);
    }

    public string? TryCreateExecutableIconPreview(string executablePath)
    {
        if (!OperatingSystem.IsWindows()
            || string.IsNullOrWhiteSpace(executablePath)
            || !File.Exists(executablePath)
            || !string.Equals(Path.GetExtension(executablePath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var hash = ComputeFileHash(executablePath);
            var previewPath = Path.Combine(_iconsDirectory, "detected-" + hash[..Math.Min(hash.Length, 16)] + ".png");
            if (File.Exists(previewPath))
            {
                return previewPath;
            }

            Directory.CreateDirectory(_iconsDirectory);
            return TryExtractExecutableIconToPng(executablePath, previewPath) ? previewPath : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: executablePath);
            Logger.Warning(
                $"[{classified.Code}] Failed to create executable icon preview for '{executablePath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return null;
        }
    }

    private static ManagedProject ReadProject(SqliteDataReader reader, string? corruptBackupsDirectory = null)
    {
        var project = new ManagedProject
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            AutoDetectedName = GetNullableString(reader, 2),
            UseAutoName = reader.GetInt32(3) != 0,
            ProjectRoot = GetNullableString(reader, 4),
            LastLoadPath = GetNullableString(reader, 5),
            LastExportPath = GetNullableString(reader, 6),
            IconPath = GetNullableString(reader, 7),
            CreatedAtUtc = ParseDbDate(reader.GetString(8)) ?? DateTime.UtcNow,
            UpdatedAtUtc = ParseDbDate(reader.GetString(9)) ?? DateTime.UtcNow,
            LastAccessedAtUtc = reader.IsDBNull(10) ? null : ParseDbDate(reader.GetString(10)),
            Stats = new ManagedProjectStats
            {
                TotalFiles = reader.IsDBNull(11) ? 0 : reader.GetInt32(11),
                TotalBytes = reader.IsDBNull(12) ? 0 : reader.GetInt64(12),
                UnityBundleCount = reader.IsDBNull(13) ? 0 : reader.GetInt32(13),
                SerializedFileCount = reader.IsDBNull(14) ? 0 : reader.GetInt32(14),
                ResourceFileCount = reader.IsDBNull(15) ? 0 : reader.GetInt32(15),
                AssetCount = reader.IsDBNull(16) ? 0 : reader.GetInt32(16),
                ExportableAssetCount = reader.IsDBNull(17) ? 0 : reader.GetInt32(17),
                LastScanSignature = GetNullableString(reader, 18),
                LastScannedAtUtc = reader.IsDBNull(19) ? null : ParseDbDate(reader.GetString(19))
            }
        };

        if (reader.FieldCount > 20 && !reader.IsDBNull(20))
        {
            ApplyStoredAnalysisMetadata(project, reader.GetString(20), corruptBackupsDirectory);
        }

        if (reader.FieldCount > 21)
        {
            project.GameExecutablePath = GetNullableString(reader, 21);
        }

        return project;
    }

    private static void UpsertProjectAnalysisMetadata(
        SqliteConnection conn,
        SqliteTransaction transaction,
        string projectId,
        ManagedProject project,
        DateTime now)
    {
        var dto = new StoredProjectAnalysisMetadata
        {
            AllowAutoIl2CppDumper = project.AllowAutoIl2CppDumper,
            Il2CppDumperPath = string.IsNullOrWhiteSpace(project.Il2CppDumperPath) ? null : project.Il2CppDumperPath.Trim(),
            AnalysisSummary = project.AnalysisSummary?.Clone() ?? new ProjectAnalysisSummary()
        };
        UpsertProjectAnalysisMetadata(conn, transaction, projectId, dto, now);
    }

    private static void UpsertProjectAnalysisMetadata(
        SqliteConnection conn,
        SqliteTransaction transaction,
        string projectId,
        StoredProjectAnalysisMetadata metadata,
        DateTime now)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = @"
            INSERT INTO ManagedProjectSettings (ProjectId, Key, Value, UpdatedAtUtc)
            VALUES (@projectId, @key, @value, @updatedAt)
            ON CONFLICT(ProjectId, Key) DO UPDATE SET
                Value = excluded.Value,
                UpdatedAtUtc = excluded.UpdatedAtUtc";
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@key", ProjectAnalysisJsonKey);
        cmd.Parameters.AddWithValue("@value", JsonSerializer.Serialize(metadata, AnalysisJsonOptions));
        cmd.Parameters.AddWithValue("@updatedAt", ToDb(now));
        cmd.ExecuteNonQuery();
    }

    private static void ApplyStoredAnalysisMetadata(ManagedProject project, string? json, string? corruptBackupsDirectory = null)
    {
        var metadata = DeserializeAnalysisMetadata(json, corruptBackupsDirectory, $"project-{project.Id}-analysis");
        if (metadata == null)
        {
            return;
        }

        project.AllowAutoIl2CppDumper = metadata.AllowAutoIl2CppDumper;
        project.Il2CppDumperPath = string.IsNullOrWhiteSpace(metadata.Il2CppDumperPath)
            ? null
            : metadata.Il2CppDumperPath.Trim();
        project.AnalysisSummary = metadata.AnalysisSummary?.Clone() ?? new ProjectAnalysisSummary();
    }

    private static StoredProjectAnalysisMetadata? DeserializeAnalysisMetadata(
        string? json,
        string? corruptBackupsDirectory = null,
        string? settingName = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StoredProjectAnalysisMetadata>(json, AnalysisJsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var label = string.IsNullOrWhiteSpace(settingName) ? "project-analysis" : settingName;
            var backupPath = !string.IsNullOrWhiteSpace(corruptBackupsDirectory)
                ? PreserveCorruptJsonSettingBackup(corruptBackupsDirectory, label, json)
                : null;
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read);
            Logger.Warning(backupPath != null
                ? $"[{classified.Code}] Corrupt analysis metadata JSON for '{label}'; preserved backup at '{backupPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}"
                : $"[{classified.Code}] Corrupt analysis metadata JSON for '{label}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return null;
        }
    }

    private static string? PreserveCorruptJsonSettingBackup(string backupDirectory, string settingName, string content)
    {
        try
        {
            Directory.CreateDirectory(backupDirectory);
            var safeName = string.Concat(settingName.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
            var bytes = Encoding.UTF8.GetBytes(content);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes))[..16];
            var targetPath = Path.Combine(backupDirectory, $"{safeName}.{hash}.corrupt.bak");
            if (File.Exists(targetPath))
            {
                return targetPath;
            }

            var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tempPath, bytes);
                File.Move(tempPath, targetPath, overwrite: false);
                return targetPath;
            }
            catch (IOException) when (File.Exists(targetPath))
            {
                return targetPath;
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (Exception cleanupEx) when (cleanupEx is not OperationCanceledException)
                    {
                        Logger.Warning(
                            $"Failed to remove temporary backup file '{tempPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(cleanupEx)}");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(
                $"Failed to preserve corrupt setting backup for '{settingName}' in '{backupDirectory}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return null;
        }
    }

    private sealed class StoredProjectAnalysisMetadata
    {
        public bool AllowAutoIl2CppDumper { get; set; }
        public string? Il2CppDumperPath { get; set; }
        public ProjectAnalysisSummary? AnalysisSummary { get; set; }
    }

    private void AddProjectParameters(SqliteCommand cmd, ManagedProject project)
    {
        cmd.Parameters.AddWithValue("@id", project.Id);
        cmd.Parameters.AddWithValue("@name", project.Name ?? string.Empty);
        cmd.Parameters.AddWithValue("@autoName", project.AutoDetectedName ?? string.Empty);
        cmd.Parameters.AddWithValue("@useAutoName", project.UseAutoName ? 1 : 0);
        cmd.Parameters.AddWithValue("@projectRoot", project.ProjectRoot ?? string.Empty);
        cmd.Parameters.AddWithValue("@lastLoadPath", project.LastLoadPath ?? string.Empty);
        cmd.Parameters.AddWithValue("@lastExportPath", project.LastExportPath ?? string.Empty);
        cmd.Parameters.AddWithValue("@iconPath", project.IconPath ?? string.Empty);
        cmd.Parameters.AddWithValue("@gameExecutablePath", project.GameExecutablePath ?? string.Empty);
        cmd.Parameters.AddWithValue("@createdAt", ToDb(project.CreatedAtUtc));
        cmd.Parameters.AddWithValue("@updatedAt", ToDb(project.UpdatedAtUtc));
        cmd.Parameters.AddWithValue("@lastAccessed", project.LastAccessedAtUtc.HasValue ? ToDb(project.LastAccessedAtUtc.Value) : DBNull.Value);
    }

    private static void UpsertStats(SqliteConnection conn, SqliteTransaction transaction, string projectId, ManagedProjectStats stats)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = @"
            INSERT INTO ManagedProjectStats (
                ProjectId, TotalFiles, TotalBytes, UnityBundleCount, SerializedFileCount,
                ResourceFileCount, AssetCount, ExportableAssetCount, LastScanSignature, LastScannedAtUtc
            )
            VALUES (
                @projectId, @totalFiles, @totalBytes, @unityBundleCount, @serializedFileCount,
                @resourceFileCount, @assetCount, @exportableAssetCount, @lastScanSignature, @lastScannedAt
            )
            ON CONFLICT(ProjectId) DO UPDATE SET
                TotalFiles = excluded.TotalFiles,
                TotalBytes = excluded.TotalBytes,
                UnityBundleCount = excluded.UnityBundleCount,
                SerializedFileCount = excluded.SerializedFileCount,
                ResourceFileCount = excluded.ResourceFileCount,
                AssetCount = excluded.AssetCount,
                ExportableAssetCount = excluded.ExportableAssetCount,
                LastScanSignature = excluded.LastScanSignature,
                LastScannedAtUtc = excluded.LastScannedAtUtc";
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@totalFiles", stats.TotalFiles);
        cmd.Parameters.AddWithValue("@totalBytes", stats.TotalBytes);
        cmd.Parameters.AddWithValue("@unityBundleCount", stats.UnityBundleCount);
        cmd.Parameters.AddWithValue("@serializedFileCount", stats.SerializedFileCount);
        cmd.Parameters.AddWithValue("@resourceFileCount", stats.ResourceFileCount);
        cmd.Parameters.AddWithValue("@assetCount", stats.AssetCount);
        cmd.Parameters.AddWithValue("@exportableAssetCount", stats.ExportableAssetCount);
        cmd.Parameters.AddWithValue("@lastScanSignature", stats.LastScanSignature ?? string.Empty);
        cmd.Parameters.AddWithValue("@lastScannedAt", stats.LastScannedAtUtc.HasValue ? ToDb(stats.LastScannedAtUtc.Value) : DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private StoredProjectIcon? ResolveProjectIcon(ManagedProject project)
    {
        var sourcePath = project.PendingIconSourcePath;
        if (string.IsNullOrWhiteSpace(sourcePath)
            && string.IsNullOrWhiteSpace(project.IconPath)
            && !string.IsNullOrWhiteSpace(project.ProjectRoot))
        {
            sourcePath = TryFindProjectIcon(project.ProjectRoot) ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return null;
        }

        if (string.Equals(Path.GetExtension(sourcePath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return TryExtractExecutableIconToStore(project.Id, sourcePath);
        }

        return CopyIconToStore(project.Id, sourcePath);
    }

    private StoredProjectIcon? TryExtractExecutableIconToStore(string projectId, string executablePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        Directory.CreateDirectory(_iconsDirectory);
        var storedPath = Path.Combine(_iconsDirectory, projectId + ".png");
        if (!TryExtractExecutableIconToPng(executablePath, storedPath))
        {
            return null;
        }

        var icon = new StoredProjectIcon
        {
            SourcePath = executablePath,
            StoredPath = storedPath,
            Hash = ComputeFileHash(storedPath)
        };

        try
        {
            var imageInfo = SKBitmap.DecodeBounds(storedPath);
            if (imageInfo.Width > 0 && imageInfo.Height > 0)
            {
                icon.Width = imageInfo.Width;
                icon.Height = imageInfo.Height;
            }
        }
        catch
        {
        }

        return icon;
    }

    private StoredProjectIcon CopyIconToStore(string projectId, string sourcePath)
    {
        var extension = Path.GetExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(extension) || !ImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            extension = ".png";
        }

        Directory.CreateDirectory(_iconsDirectory);
        var storedPath = Path.Combine(_iconsDirectory, projectId + extension.ToLowerInvariant());
        var fullStoredPath = Path.GetFullPath(storedPath);
        var fullSourcePath = Path.GetFullPath(sourcePath);
        if (!string.Equals(fullStoredPath, fullSourcePath, StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(sourcePath, storedPath, overwrite: true);
        }

        var icon = new StoredProjectIcon
        {
            SourcePath = sourcePath,
            StoredPath = storedPath,
            Hash = ComputeFileHash(storedPath)
        };

        try
        {
            var imageInfo = SKBitmap.DecodeBounds(storedPath);
            if (imageInfo.Width > 0 && imageInfo.Height > 0)
            {
                icon.Width = imageInfo.Width;
                icon.Height = imageInfo.Height;
            }
        }
        catch
        {
        }

        return icon;
    }

    private void DeleteStoredIcon(string iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath))
        {
            return;
        }

        try
        {
            var fullIconPath = Path.GetFullPath(iconPath);
            var fullIconDirectory = Path.GetFullPath(_iconsDirectory);
            if (fullIconPath.StartsWith(fullIconDirectory, StringComparison.OrdinalIgnoreCase) && File.Exists(fullIconPath))
            {
                File.Delete(fullIconPath);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: iconPath);
            Logger.Warning(
                $"[{classified.Code}] Failed to delete stored icon '{iconPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private void DeleteStoredIconFilesForProject(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return;
        }

        try
        {
            if (!Directory.Exists(_iconsDirectory))
            {
                return;
            }

            foreach (var path in Directory.EnumerateFiles(_iconsDirectory, projectId + ".*", SearchOption.TopDirectoryOnly))
            {
                DeleteStoredIcon(path);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: _iconsDirectory);
            Logger.Warning(
                $"[{classified.Code}] Failed to delete stored icon files for project '{projectId}' in '{_iconsDirectory}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private IEnumerable<string> GetStoredIconFilesForProject(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return Array.Empty<string>();
        }

        try
        {
            if (!Directory.Exists(_iconsDirectory))
            {
                return Array.Empty<string>();
            }

            return Directory.EnumerateFiles(_iconsDirectory, projectId + ".*", SearchOption.TopDirectoryOnly).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: _iconsDirectory);
            Logger.Warning(
                $"[{classified.Code}] Failed to enumerate stored icon files for project '{projectId}' in '{_iconsDirectory}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return Array.Empty<string>();
        }
    }

    private void DeleteExecutableIconPreview(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)
            || !string.Equals(Path.GetExtension(sourcePath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            if (!File.Exists(sourcePath))
            {
                return;
            }

            var hash = ComputeFileHash(sourcePath);
            var previewPath = Path.Combine(_iconsDirectory, "detected-" + hash[..Math.Min(hash.Length, 16)] + ".png");
            DeleteStoredIcon(previewPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: sourcePath);
            Logger.Warning(
                $"[{classified.Code}] Failed to remove executable icon preview for '{sourcePath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private string GetProjectIconSourcePath(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return string.Empty;
        }

        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT SourcePath FROM ManagedProjectIcons WHERE ProjectId = @projectId LIMIT 1";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            return cmd.ExecuteScalar() as string ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: _dbPath);
            Logger.Warning(
                $"[{classified.Code}] Failed to read icon source path for project '{projectId}' from '{_dbPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return string.Empty;
        }
    }

    public string? ResolveProjectExecutablePath(ManagedProject? project, string? fallbackRoot = null)
    {
        if (project != null && IsExistingExecutableFile(project.GameExecutablePath))
        {
            return Path.GetFullPath(project.GameExecutablePath);
        }

        if (project != null && !string.IsNullOrWhiteSpace(project.Id))
        {
            var iconSource = GetProjectIconSourcePath(project.Id);
            if (IsExistingExecutableFile(iconSource))
            {
                var fullIconExe = Path.GetFullPath(iconSource);
                project.GameExecutablePath = fullIconExe;
                SaveProjectExecutablePath(project.Id, fullIconExe);
                return fullIconExe;
            }
        }

        var detected = FindExecutableNearProjectRoot(project?.ProjectRoot, project?.DisplayName)
            ?? FindExecutableNearProjectRoot(fallbackRoot, null);
        if (!string.IsNullOrWhiteSpace(detected))
        {
            if (project != null && !string.IsNullOrWhiteSpace(project.Id))
            {
                project.GameExecutablePath = detected;
                SaveProjectExecutablePath(project.Id, detected);
            }
            return detected;
        }

        return null;
    }

    public string? ResolveProjectExecutablePathByRoot(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return null;
        }

        ManagedProject? matched = FindManagedProjectMatchingPath(projectRoot);
        if (matched != null)
        {
            return ResolveProjectExecutablePath(matched, projectRoot);
        }

        return FindExecutableNearProjectRoot(projectRoot, null);
    }

    public void SaveProjectExecutablePath(string projectId, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(projectId) || !IsExistingExecutableFile(executablePath))
        {
            return;
        }

        try
        {
            var fullExe = Path.GetFullPath(executablePath);
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE ManagedProjects
                SET GameExecutablePath = @gameExecutablePath,
                    UpdatedAtUtc = @updatedAt
                WHERE Id = @id";
            cmd.Parameters.AddWithValue("@gameExecutablePath", fullExe);
            cmd.Parameters.AddWithValue("@updatedAt", ToDb(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("@id", projectId);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: _dbPath);
            Logger.Warning(
                $"[{classified.Code}] Failed to persist executable path '{executablePath}' for project '{projectId}' in '{_dbPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public void SaveProjectExecutablePathByRoot(string? projectRoot, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !IsExistingExecutableFile(executablePath))
        {
            return;
        }

        var matched = FindManagedProjectMatchingPath(projectRoot);
        if (matched != null)
        {
            matched.GameExecutablePath = Path.GetFullPath(executablePath);
            SaveProjectExecutablePath(matched.Id, matched.GameExecutablePath);
        }
    }

    private ManagedProject? FindManagedProjectMatchingPath(string path)
    {
        try
        {
            var normalizedTarget = NormalizeDirectoryPath(path);
            if (string.IsNullOrWhiteSpace(normalizedTarget))
            {
                return null;
            }

            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            ManagedProject? bestPrefixMatch = null;
            int bestPrefixLength = -1;

            foreach (var project in GetProjects())
            {
                foreach (var candidateRoot in new[] { project.ProjectRoot, project.LastLoadPath })
                {
                    var normalizedCandidate = NormalizeDirectoryPath(candidateRoot);
                    if (string.IsNullOrWhiteSpace(normalizedCandidate))
                    {
                        continue;
                    }

                    if (string.Equals(normalizedTarget, normalizedCandidate, comparison))
                    {
                        return project;
                    }

                    if ((normalizedTarget.StartsWith(normalizedCandidate + Path.DirectorySeparatorChar, comparison)
                            || normalizedCandidate.StartsWith(normalizedTarget + Path.DirectorySeparatorChar, comparison))
                        && normalizedCandidate.Length > bestPrefixLength)
                    {
                        bestPrefixLength = normalizedCandidate.Length;
                        bestPrefixMatch = project;
                    }
                }
            }

            return bestPrefixMatch;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: path);
            Logger.Warning(
                $"[{classified.Code}] Failed to match managed project for path '{path}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return null;
        }
    }

    private static string NormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full))
            {
                full = Path.GetDirectoryName(full) ?? full;
            }
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsExistingExecutableFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private static string? FindExecutableNearProjectRoot(string? rootPath, string? preferredName)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return null;
        }

        var candidateDirs = new List<string>(3);
        var gameDir = GameCaptureTarget.TryFindGameDirectoryFromPath(rootPath);
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            candidateDirs.Add(gameDir);
        }

        var normalizedRoot = NormalizeDirectoryPath(rootPath);
        if (!string.IsNullOrWhiteSpace(normalizedRoot)
            && Directory.Exists(normalizedRoot)
            && !candidateDirs.Contains(normalizedRoot, StringComparer.OrdinalIgnoreCase))
        {
            candidateDirs.Add(normalizedRoot);
        }

        foreach (var dir in candidateDirs)
        {
            var found = OperatingSystem.IsWindows()
                ? TryFindProjectExecutable(dir, preferredName ?? Path.GetFileName(dir))
                : GameCaptureTarget.TryFindGameExecutableInDirectory(dir);
            if (IsExistingExecutableFile(found))
            {
                return Path.GetFullPath(found!);
            }
        }

        return null;
    }

    private static void DeleteDecompressedCacheFolder(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return;
        }

        try
        {
            var cacheRoot = DecompressedBundleCache.GetDefaultCacheBaseDirectory();
            var candidateKeys = new HashSet<string>(StringComparer.Ordinal);
            var legacyKey = GetFolderCacheKey(projectRoot);
            if (!string.IsNullOrWhiteSpace(legacyKey))
            {
                candidateKeys.Add(legacyKey);
            }

            var scopeKeyByPlatform = SQLiteProjectIndexCache.GetDecompressedBundleScopeKey(projectRoot, !OperatingSystem.IsWindows());
            if (!string.IsNullOrWhiteSpace(scopeKeyByPlatform))
            {
                candidateKeys.Add(scopeKeyByPlatform);
            }

            var scopeKeyByIndex = SQLiteProjectIndexCache.GetDecompressedBundleScopeKey(projectRoot, OperatingSystem.IsLinux());
            if (!string.IsNullOrWhiteSpace(scopeKeyByIndex))
            {
                candidateKeys.Add(scopeKeyByIndex);
            }

            foreach (var key in candidateKeys)
            {
                DeleteDirectoryInsideRoot(cacheRoot, Path.Combine(cacheRoot, key));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: projectRoot);
            Logger.Warning(
                $"[{classified.Code}] Failed to delete decompressed cache folder for '{projectRoot}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private static void DeletePreviewCacheFolder(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return;
        }

        try
        {
            var cacheRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AssetStudio",
                "PreviewCache");
            var targetDirectory = Path.Combine(cacheRoot, GetFolderCacheKey(projectRoot));
            DeleteDirectoryInsideRoot(cacheRoot, targetDirectory);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: projectRoot);
            Logger.Warning(
                $"[{classified.Code}] Failed to delete preview cache folder for '{projectRoot}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private static void DeleteDirectoryInsideRoot(string rootDirectory, string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || string.IsNullOrWhiteSpace(targetDirectory))
        {
            return;
        }

        try
        {
            var normalizedRoot = StoragePathProtection.NormalizeFullPath(rootDirectory);
            var normalizedTarget = StoragePathProtection.NormalizeFullPath(targetDirectory);
            var protectedRoots = BuildProtectedStorageRoots();

            if (!StoragePathProtection.IsStrictlyInsideRoot(normalizedRoot, normalizedTarget)
                || StoragePathProtection.HasReparsePointInChain(normalizedRoot, normalizedTarget)
                || StoragePathProtection.IsProtectedPath(normalizedTarget, protectedRoots)
                || StoragePathProtection.ContainsProtectedDescendant(normalizedTarget, protectedRoots))
            {
                Logger.Warning($"Refused to delete unsafe or protected directory '{targetDirectory}' relative to '{rootDirectory}'.");
                return;
            }

            if (Directory.Exists(normalizedTarget))
            {
                Directory.Delete(normalizedTarget, recursive: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: targetDirectory);
            Logger.Warning(
                $"[{classified.Code}] Failed to delete directory '{targetDirectory}' inside '{rootDirectory}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private static IReadOnlyList<string> BuildProtectedStorageRoots()
    {
        var roots = new List<string>(TempStorageRouter.Default.GetProtectedRoots());
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var localAssetStudio = Path.Combine(localAppData, "AssetStudio");
            roots.Add(Path.Combine(localAssetStudio, "ProjectManager"));
            roots.Add(Path.Combine(localAssetStudio, "Icons"));
            roots.Add(Path.Combine(localAssetStudio, "MigrationBackups"));
            roots.Add(Path.Combine(localAssetStudio, "CorruptSettingsBackups"));
        }

        var roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(roamingAppData))
        {
            var roamingAssetStudio = Path.Combine(roamingAppData, "AssetStudio");
            roots.Add(Path.Combine(roamingAssetStudio, "ProjectManager"));
            roots.Add(Path.Combine(roamingAssetStudio, "Icons"));
            roots.Add(Path.Combine(roamingAssetStudio, "MigrationBackups"));
            roots.Add(Path.Combine(roamingAssetStudio, "CorruptSettingsBackups"));
        }

        return roots;
    }

    private static string GetFolderCacheKey(string folderPath)
    {
        return SQLiteProjectIndexCache.GetFolderCacheKey(folderPath);
    }

    private string? FindIconInDirectory(string directory, bool recursive, int maxFiles)
    {
        try
        {
            var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var best = Directory.EnumerateFiles(directory, "*.*", option)
                .Take(maxFiles)
                .Where(IsIconCandidate)
                .OrderBy(GetIconCandidateScore)
                .FirstOrDefault();
            return best;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryFindProjectExecutable(string projectRoot, string? rootName)
    {
        try
        {
            var executables = Directory.EnumerateFiles(projectRoot, "*.exe", SearchOption.TopDirectoryOnly)
                .Where(path => !Path.GetFileName(path).StartsWith("UnityCrashHandler", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => GetExecutableCandidateScore(path, rootName))
                .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ToList();

            return executables.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static int GetExecutableCandidateScore(string path, string? rootName)
    {
        var fileName = Path.GetFileNameWithoutExtension(path);
        if (!string.IsNullOrWhiteSpace(rootName))
        {
            if (string.Equals(fileName, rootName, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            if (fileName.Contains(rootName, StringComparison.OrdinalIgnoreCase)
                || rootName.Contains(fileName, StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
        }

        return 10;
    }

    private static bool IsIconCandidate(string path)
    {
        var extension = Path.GetExtension(path);
        if (!ImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        return name.Contains("icon", StringComparison.Ordinal)
            || name.Contains("logo", StringComparison.Ordinal)
            || name.Contains("app", StringComparison.Ordinal);
    }

    private static int GetIconCandidateScore(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (name is "icon" or "app_icon" or "appicon" or "game_icon" or "gameicon")
        {
            return 0;
        }

        if (name.Contains("icon", StringComparison.Ordinal))
        {
            return 1;
        }

        if (name.Contains("logo", StringComparison.Ordinal))
        {
            return 2;
        }

        return 3;
    }

    private static bool TryExtractExecutableIconToPng(string executablePath, string outputPngPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var icons = new IntPtr[1];
        var ids = new uint[1];
        var extracted = PrivateExtractIcons(executablePath, 0, 256, 256, icons, ids, 1, 0);
        if ((extracted == 0 || icons[0] == IntPtr.Zero)
            && PrivateExtractIcons(executablePath, 0, 64, 64, icons, ids, 1, 0) == 0)
        {
            return false;
        }

        var hIcon = icons[0];
        if (hIcon == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return TrySaveHiconAsPng(hIcon, outputPngPath);
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static bool TrySaveHiconAsPng(IntPtr hIcon, string outputPngPath)
    {
        if (!GetIconInfo(hIcon, out var iconInfo))
        {
            return false;
        }

        try
        {
            var bitmapHandle = iconInfo.hbmColor != IntPtr.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
            if (bitmapHandle == IntPtr.Zero)
            {
                return false;
            }

            if (GetObject(bitmapHandle, Marshal.SizeOf<NativeBitmap>(), out var bitmap) == 0)
            {
                return false;
            }

            var width = bitmap.bmWidth;
            var height = iconInfo.hbmColor != IntPtr.Zero ? bitmap.bmHeight : bitmap.bmHeight / 2;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            var pixels = new byte[width * height * 4];
            var info = new BitmapInfo
            {
                bmiHeader = new BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb,
                    biSizeImage = (uint)pixels.Length
                }
            };

            var hdc = CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                if (GetDIBits(hdc, bitmapHandle, 0, (uint)height, pixels, ref info, DibRgbColors) == 0)
                {
                    return false;
                }
            }
            finally
            {
                DeleteDC(hdc);
            }

            EnsureVisibleAlpha(pixels);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPngPath)!);
            using var image = AssetStudio.ImageExtensions.CreateBgraUnpremulBitmap(pixels, width, height);
            if (image == null)
            {
                return false;
            }
            using var file = File.Create(outputPngPath);
            image.WriteToStream(file, ImageFormat.Png);
            return true;
        }
        finally
        {
            if (iconInfo.hbmColor != IntPtr.Zero)
            {
                DeleteObject(iconInfo.hbmColor);
            }
            if (iconInfo.hbmMask != IntPtr.Zero)
            {
                DeleteObject(iconInfo.hbmMask);
            }
        }
    }

    private static void EnsureVisibleAlpha(byte[] bgraPixels)
    {
        var hasAlpha = false;
        for (int i = 3; i < bgraPixels.Length; i += 4)
        {
            if (bgraPixels[i] != 0)
            {
                hasAlpha = true;
                break;
            }
        }

        if (hasAlpha)
        {
            return;
        }

        for (int i = 3; i < bgraPixels.Length; i += 4)
        {
            bgraPixels[i] = 255;
        }
    }

    private string? GetGlobalSetting(string key)
    {
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM GlobalSettings WHERE Key = @key LIMIT 1";
        cmd.Parameters.AddWithValue("@key", key);
        return cmd.ExecuteScalar() as string;
    }

    private void SaveGlobalSetting(string key, string value)
    {
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO GlobalSettings (Key, Value, UpdatedAtUtc)
            VALUES (@key, @value, @updatedAt)
            ON CONFLICT(Key) DO UPDATE SET
                Value = excluded.Value,
                UpdatedAtUtc = excluded.UpdatedAtUtc";
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", value);
        cmd.Parameters.AddWithValue("@updatedAt", ToDb(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
    }

    private string? GetProjectSetting(string projectId, string key)
    {
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM ManagedProjectSettings WHERE ProjectId = @projectId AND Key = @key LIMIT 1";
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@key", key);
        return cmd.ExecuteScalar() as string;
    }

    private static string ComputeFileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string GetNullableString(SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);
    }

    private static string ToDb(DateTime value)
    {
        return value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }

    private static DateTime? ParseDbDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed.ToUniversalTime();
        }

        return null;
    }

    private sealed class StoredProjectIcon
    {
        public string SourcePath { get; init; } = string.Empty;
        public string StoredPath { get; init; } = string.Empty;
        public string Hash { get; init; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private const uint BiRgb = 0;
    private const uint DibRgbColors = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader bmiHeader;
    }

    [DllImport("User32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PrivateExtractIcons(
        string szFileName,
        int nIconIndex,
        int cxIcon,
        int cyIcon,
        [Out] IntPtr[] phicon,
        [Out] uint[] piconid,
        uint nIcons,
        uint flags);

    [DllImport("User32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr hIcon, out IconInfo piconinfo);

    [DllImport("User32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("Gdi32.dll", SetLastError = true)]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, out NativeBitmap lpvObject);

    [DllImport("Gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("Gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("Gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbm,
        uint start,
        uint cLines,
        byte[] lpvBits,
        ref BitmapInfo lpbmi,
        uint usage);

    [DllImport("Gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
