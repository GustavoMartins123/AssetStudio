using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetStudio.Storage;

namespace AssetStudio.ProjectStorage;

public sealed class AppSettings
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AssetStudio",
        "avalonia-settings.json");

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true
    };

    public string LoadFolderPath { get; set; } = string.Empty;
    public string ExportFolderPath { get; set; } = string.Empty;
    public string ProjectRoot { get; set; } = string.Empty;
    public string SpecifyUnityVersion { get; set; } = string.Empty;
    public bool ShowErrorMessage { get; set; } = false;
    public bool DisplayAll { get; set; } = false;
    public bool DisplayInfo { get; set; } = true;
    public bool EnablePreview { get; set; } = true;
    public bool UseDiskDecompressionCache { get; set; } = true;
    public bool AutoLoadCatalogDependencies { get; set; } = true;
    public bool AutoLoadExternalDependencies { get; set; } = true;
    public double AvatarPreviewBoneScale { get; set; } = 1.0;
    public double AvatarPreviewMeshDensityPercent { get; set; } = 100.0;
    public string ModelPreviewViewPreset { get; set; } = "Auto";
    public bool ModelPreviewShowMesh { get; set; } = true;
    public bool ModelPreviewUseTextures { get; set; } = true;
    public bool ModelPreviewShowSkeleton { get; set; } = true;
    public bool ModelPreviewSkeletonXRay { get; set; } = true;
    public int ModelPreviewWireframeMode { get; set; } = 0;
    public ExportOptionsState ExportOptions { get; set; } = new();
    [JsonIgnore]
    public bool CombineMeshes
    {
        get => (ExportOptions ??= new ExportOptionsState()).CombineMeshes;
        set => (ExportOptions ??= new ExportOptionsState()).CombineMeshes = value;
    }
    public string SelectedTheme { get; set; } = "Default";
    public string PreferredCulture { get; set; } = "en-US";
    public string? GraphicsRenderer { get; set; }
    public string? ShaderTranslation { get; set; }
    public Dictionary<string, string> CustomKeyboardShortcuts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool CheckForUpdatesOnStartup { get; set; } = true;
    public bool AutoDownloadUpdates { get; set; } = false;
    public bool IncludePrereleaseUpdates { get; set; } = false;
    public string SkippedUpdateVersion { get; set; } = string.Empty;
    public DateTime? LastUpdateCheckUtc { get; set; }
    public long DiskCacheBudgetBytes { get; set; } = 0L;
    public List<string> ConfiguredTempDirectories { get; set; } = new();
    public string? PrimaryCacheDirectory { get; set; }
    public bool EnableAutomaticCacheCleanup { get; set; } = true;
    public bool EnableAutoTempSpillover { get; set; } = true;

    public StorageBudgetOptions ToStorageBudgetOptions()
    {
        var defaults = StorageBudgetOptions.Default;
        long totalBudget = DiskCacheBudgetBytes > 0 ? DiskCacheBudgetBytes : 0L;

        long decompressedBytes = 0L;
        long indexBytes = 0L;
        long previewBytes = 0L;
        long thumbnailBytes = 0L;
        long shaderBytes = 0L;
        long tempBytes = 0L;
        long minFreeSpaceSafetyMarginBytes = 0L;

        if (totalBudget > 0)
        {
            decompressedBytes = (long)((decimal)totalBudget * 3m / 8m);
            indexBytes = (long)((decimal)totalBudget * 3m / 16m);
            previewBytes = (long)((decimal)totalBudget / 8m);
            thumbnailBytes = (long)((decimal)totalBudget / 8m);
            shaderBytes = (long)((decimal)totalBudget / 8m);
            long allocated = decompressedBytes + indexBytes + previewBytes + thumbnailBytes + shaderBytes;
            tempBytes = Math.Max(0L, totalBudget - allocated);
            minFreeSpaceSafetyMarginBytes = defaults.MinFreeSpaceSafetyMarginBytes;
        }

        var tempDirs = new List<string>();
        if (ConfiguredTempDirectories != null)
        {
            foreach (var dir in ConfiguredTempDirectories)
            {
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    tempDirs.Add(dir.Trim());
                }
            }
        }

        return defaults with
        {
            MaxTotalDiskCacheBytes = totalBudget,
            DecompressedCacheBytes = decompressedBytes,
            IndexCacheBytes = indexBytes,
            PreviewCacheBytes = previewBytes,
            ThumbnailCacheBytes = thumbnailBytes,
            ShaderCacheBytes = shaderBytes,
            TempCacheBytes = tempBytes,
            MinFreeSpaceSafetyMarginBytes = minFreeSpaceSafetyMarginBytes,
            PrimaryCacheRoot = string.IsNullOrWhiteSpace(PrimaryCacheDirectory) ? null : PrimaryCacheDirectory.Trim(),
            ConfiguredTempDirectories = tempDirs.ToArray(),
            EnableAutomaticCleanup = EnableAutomaticCacheCleanup,
            EnableAutoTempSpillover = EnableAutoTempSpillover
        };
    }

    public static AppSettings Load()
    {
        return ProjectManagerStore.Shared.LoadGlobalSettings();
    }

    internal static AppSettings LoadLegacyJson()
    {
        if (!File.Exists(SettingsPath))
        {
            return new AppSettings();
        }

        string json;
        try
        {
            json = File.ReadAllText(SettingsPath);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to read legacy app settings from '{SettingsPath}': {ex.Message}");
            return new AppSettings();
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return new AppSettings();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<AppSettings>(json);
            if (parsed != null)
            {
                return parsed;
            }

            var backupPath = WorkspaceProductivityStore.TryPreserveBackupFile(SettingsPath, "corrupt");
            Logger.Warning(backupPath != null
                ? $"Legacy app settings file '{SettingsPath}' deserialized to null; preserved backup at '{backupPath}' and returned defaults."
                : $"Legacy app settings file '{SettingsPath}' deserialized to null; failed to create backup and returned defaults.");
            return new AppSettings();
        }
        catch (Exception ex)
        {
            var backupPath = WorkspaceProductivityStore.TryPreserveBackupFile(SettingsPath, "corrupt");
            Logger.Warning(backupPath != null
                ? $"Failed to load legacy app settings from '{SettingsPath}'; preserved backup at '{backupPath}' and returned defaults: {ex.Message}"
                : $"Failed to load legacy app settings from '{SettingsPath}'; failed to create backup and returned defaults: {ex.Message}");
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(this, IndentedJsonOptions);
            var tempPath = SettingsPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fs))
                {
                    writer.Write(json);
                    writer.Flush();
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempPath, SettingsPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                    {
                        Logger.Warning($"Failed to delete temporary app settings file '{tempPath}': {cleanupEx.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to save app settings to '{SettingsPath}': {ex.Message}");
        }
    }
}
