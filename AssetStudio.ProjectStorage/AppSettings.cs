using System;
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
        catch
        {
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
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }
}
