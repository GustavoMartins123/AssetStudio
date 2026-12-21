using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.ProjectStorage;

public sealed class AppSettings
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AssetStudio",
        "avalonia-settings.json");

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
    public Dictionary<string, string> CustomKeyboardShortcuts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool CheckForUpdatesOnStartup { get; set; } = true;
    public bool AutoDownloadUpdates { get; set; } = false;
    public bool IncludePrereleaseUpdates { get; set; } = false;
    public string SkippedUpdateVersion { get; set; } = string.Empty;
    public DateTime? LastUpdateCheckUtc { get; set; }

    public static AppSettings Load()
    {
        return ProjectManagerStore.Shared.LoadGlobalSettings();
    }

    internal static AppSettings LoadLegacyJson()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to load legacy app settings from '{SettingsPath}': {ex.Message}");
        }

        return new AppSettings();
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

            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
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
