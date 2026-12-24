#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using AssetStudio.Storage;

namespace AssetStudio.Avalonia.Services.Settings;

public sealed class SettingsCoordinator
{
    private readonly ProjectManagerStore? _store;
    private int _lazyLruEvictScheduled;

    public SettingsCoordinator(ProjectManagerStore? store = null)
    {
        _store = store;
    }

    private ProjectManagerStore ResolveStore(ProjectManagerStore? overrideStore = null)
        => overrideStore ?? _store ?? ProjectManagerStore.Shared;

    public AppSettings LoadSettings(ProjectLaunchContext? projectContext = null, ProjectManagerStore? store = null)
    {
        AppSettings loaded;
        try
        {
            loaded = projectContext != null
                ? projectContext.Store.LoadProjectSettings(projectContext.Project)
                : ResolveStore(store).LoadGlobalSettings();
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to load settings, using defaults: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            loaded = new AppSettings();
        }

        ApplyStorageSettings(loaded);
        return loaded;
    }

    public AppSettings EnsureMigratedGlobalSettings(ProjectManagerStore? store = null)
    {
        AppSettings loaded = ResolveStore(store).LoadGlobalSettings();
        ApplyStorageSettings(loaded);
        return loaded;
    }

    public static void ApplyStorageSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        try
        {
            TempStorageRouter.Default.Configure(settings.ToStorageBudgetOptions());
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to apply storage configuration from settings: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public void SaveSettings(
        AppSettings settings,
        WindowOptionsViewModel? options = null,
        ProjectLaunchContext? projectContext = null,
        ProjectManagerStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        options?.ApplyToSettings(settings);
        try
        {
            if (projectContext != null)
            {
                projectContext.Store.SaveProjectSettings(projectContext.Project.Id, settings);
            }
            else
            {
                var activeStore = ResolveStore(store);
                var latestGlobal = activeStore.LoadGlobalSettings();
                settings.CheckForUpdatesOnStartup = latestGlobal.CheckForUpdatesOnStartup;
                settings.AutoDownloadUpdates = latestGlobal.AutoDownloadUpdates;
                settings.IncludePrereleaseUpdates = latestGlobal.IncludePrereleaseUpdates;
                settings.SkippedUpdateVersion = latestGlobal.SkippedUpdateVersion;
                settings.LastUpdateCheckUtc = latestGlobal.LastUpdateCheckUtc;
                activeStore.SaveGlobalSettings(settings);
            }
            ApplyStorageSettings(settings);
        }
        catch (Exception ex)
        {
            var storeKind = projectContext != null ? $"project '{projectContext.Project.Id}'" : "global";
            Logger.Error($"Failed to save {storeKind} settings: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}", ex);
            DiagnosticExceptionClassifier.MarkRecorded(ex);
        }
    }

    public IReadOnlyList<ManagedProject> GetRecentProjects(int maxCount = 10, ProjectManagerStore? store = null)
    {
        if (maxCount <= 0)
        {
            return Array.Empty<ManagedProject>();
        }

        try
        {
            var projects = ResolveStore(store).GetProjects();
            return projects.Count <= maxCount
                ? projects
                : projects.Take(maxCount).ToArray();
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to load recent projects list: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return Array.Empty<ManagedProject>();
        }
    }

    public void TouchRecentProject(ProjectLaunchContext? projectContext)
    {
        if (projectContext == null || string.IsNullOrWhiteSpace(projectContext.Project.Id))
        {
            return;
        }

        try
        {
            projectContext.Store.TouchProject(projectContext.Project.Id);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to update recent project timestamp for '{projectContext.Project.Id}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public void TouchRecentProject(string projectId, ProjectManagerStore? store = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return;
        }

        try
        {
            ResolveStore(store).TouchProject(projectId);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to update recent project timestamp for '{projectId}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public void SaveLoadFolderPreference(
        AppSettings settings,
        string? path,
        WindowOptionsViewModel? options = null,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var normalized = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        if (!string.Equals(settings.LoadFolderPath, normalized, StringComparison.Ordinal))
        {
            settings.LoadFolderPath = normalized;
            SaveSettings(settings, options, projectContext);
        }
    }

    public void SaveExportFolderPreference(
        AppSettings settings,
        string? folderPath,
        WindowOptionsViewModel? options = null,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return;
        }

        if (!string.Equals(settings.ExportFolderPath, folderPath, StringComparison.Ordinal))
        {
            settings.ExportFolderPath = folderPath;
            SaveSettings(settings, options, projectContext);
        }
    }

    public void ApplyUnityVersionOptions(
        AssetsManager assetsManager,
        WindowOptionsViewModel options,
        AppSettings settings,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);

        assetsManager.SpecifyUnityVersion = options.SpecifyUnityVersion?.Trim() ?? string.Empty;
        assetsManager.AutoLoadCatalogDependencies = options.AutoLoadCatalogDependencies;
        assetsManager.AutoLoadExternalDependencies = options.AutoLoadExternalDependencies;
        if (settings.SpecifyUnityVersion != assetsManager.SpecifyUnityVersion)
        {
            settings.SpecifyUnityVersion = assetsManager.SpecifyUnityVersion;
            SaveSettings(settings, options, projectContext);
        }
    }

    public bool ApplyDisplayAllOption(
        AppSettings settings,
        WindowOptionsViewModel options,
        AssetsManager assetsManager,
        bool displayAllEnabled,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(assetsManager);

        settings.DisplayAll = displayAllEnabled;
        SaveSettings(settings, options, projectContext);
        return assetsManager.assetsFileList.Count > 0
            || (assetsManager.LazyLoading && assetsManager.ProjectIndex.Count > 0);
    }

    public void ApplyEnablePreviewOption(
        AppSettings settings,
        WindowOptionsViewModel options,
        bool enablePreviewEnabled,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);

        settings.EnablePreview = enablePreviewEnabled;
        SaveSettings(settings, options, projectContext);
    }

    public void ApplyDisplayInfoOption(
        AppSettings settings,
        WindowOptionsViewModel options,
        bool showInfo,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);

        settings.DisplayInfo = showInfo;
        SaveSettings(settings, options, projectContext);
    }

    public string ApplyDiskDecompressionCacheOption(
        AppSettings settings,
        WindowOptionsViewModel options,
        AssetsManager assetsManager,
        bool enabled,
        string? cacheFolderPath,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(assetsManager);

        settings.UseDiskDecompressionCache = enabled;
        SaveSettings(settings, options, projectContext);

        if (assetsManager.LazyLoading)
        {
            assetsManager.DecompressionCache = enabled && !string.IsNullOrWhiteSpace(cacheFolderPath)
                ? new DecompressedBundleCache(gameScopePath: cacheFolderPath)
                : null;
            assetsManager.InstanceCacheDirectory = string.Empty;
            if (!ActiveSessionRegistry.HasOtherActiveSessionsForAssetsManager(assetsManager))
            {
                BundleFile.CacheDirectory = string.Empty;
            }
        }
        else
        {
            assetsManager.DecompressionCache = null;
        }

        return enabled
            ? "Disk decompression cache (Lazy Mode) enabled."
            : "Disk decompression cache (Lazy Mode) disabled.";
    }

    public string ApplyAutoLoadCatalogDependenciesOption(
        AppSettings settings,
        WindowOptionsViewModel options,
        AssetsManager assetsManager,
        bool enabled,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(assetsManager);

        settings.AutoLoadCatalogDependencies = enabled;
        assetsManager.AutoLoadCatalogDependencies = enabled;
        SaveSettings(settings, options, projectContext);
        return enabled
            ? "Auto-load Addressables catalog dependencies enabled."
            : "Auto-load Addressables catalog dependencies disabled.";
    }

    public string ApplyAutoLoadExternalDependenciesOption(
        AppSettings settings,
        WindowOptionsViewModel options,
        AssetsManager assetsManager,
        bool enabled,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(assetsManager);

        settings.AutoLoadExternalDependencies = enabled;
        assetsManager.AutoLoadExternalDependencies = enabled;
        SaveSettings(settings, options, projectContext);
        return enabled
            ? "Auto-load .assets external dependencies (cascade) enabled."
            : "Auto-load .assets external dependencies (cascade) disabled.";
    }

    public void ApplyShowErrorMessageOption(
        AppSettings settings,
        WindowOptionsViewModel options,
        bool showErrorMessage,
        Action<bool> applyLoggerShowErrorMessage,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(applyLoggerShowErrorMessage);

        applyLoggerShowErrorMessage(showErrorMessage);
        settings.ShowErrorMessage = showErrorMessage;
        SaveSettings(settings, options, projectContext);
    }

    public string ApplyProjectRoot(
        AssetsManager assetsManager,
        AppSettings settings,
        WindowOptionsViewModel options,
        string selectedFolder,
        Action<string>? saveLoadFolder = null,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);

        assetsManager.ProjectRoot = selectedFolder;
        saveLoadFolder?.Invoke(assetsManager.ProjectRoot);
        settings.ProjectRoot = assetsManager.ProjectRoot;
        SaveSettings(settings, options, projectContext);
        return $"Project root set to: {assetsManager.ProjectRoot}";
    }

    public async Task<(bool Saved, string? StatusMessage)> ShowAndApplyExportOptionsAsync(
        AppSettings settings,
        ExportOptionsState exportOptions,
        WindowOptionsViewModel options,
        IDialogService dialogService,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(exportOptions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(dialogService);

        settings.ExportOptions.CopyFrom(exportOptions);
        var saved = await dialogService.ShowExportOptionsAsync(settings);
        if (!saved)
        {
            return (false, null);
        }

        exportOptions.CopyFrom(settings.ExportOptions);
        SaveSettings(settings, options, projectContext);
        return (true, "Export options updated.");
    }

    public void ApplyPreviewPreferences(
        AppSettings settings,
        WindowOptionsViewModel? options,
        string? viewPreset = null,
        bool? showMesh = null,
        bool? useTextures = null,
        bool? showSkeleton = null,
        bool? skeletonXRay = null,
        int? wireframeMode = null,
        double? avatarBoneScale = null,
        double? avatarMeshDensityPercent = null,
        ProjectLaunchContext? projectContext = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (viewPreset != null)
        {
            settings.ModelPreviewViewPreset = viewPreset;
        }

        if (showMesh.HasValue)
        {
            settings.ModelPreviewShowMesh = showMesh.Value;
        }

        if (useTextures.HasValue)
        {
            settings.ModelPreviewUseTextures = useTextures.Value;
        }

        if (showSkeleton.HasValue)
        {
            settings.ModelPreviewShowSkeleton = showSkeleton.Value;
        }

        if (skeletonXRay.HasValue)
        {
            settings.ModelPreviewSkeletonXRay = skeletonXRay.Value;
        }

        if (wireframeMode.HasValue)
        {
            settings.ModelPreviewWireframeMode = wireframeMode.Value;
        }

        if (avatarBoneScale.HasValue)
        {
            settings.AvatarPreviewBoneScale = avatarBoneScale.Value;
        }

        if (avatarMeshDensityPercent.HasValue)
        {
            settings.AvatarPreviewMeshDensityPercent = avatarMeshDensityPercent.Value;
        }

        SaveSettings(settings, options, projectContext);
    }

    public static bool ShouldShowPreviewInfoOverlay(bool displayInfoEnabled, string? previewInfoText)
    {
        return displayInfoEnabled && !string.IsNullOrWhiteSpace(previewInfoText);
    }

    public void ScheduleLazyLruEviction(
        AssetsManager assetsManager,
        Func<long> readPreviewVersion,
        bool keepAtLeastOne)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(readPreviewVersion);

        if (!assetsManager.LazyLoading)
        {
            return;
        }

        var scheduledVersion = readPreviewVersion();
        if (Interlocked.Exchange(ref _lazyLruEvictScheduled, 1) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var effectiveKeepAtLeastOne = keepAtLeastOne
                    || readPreviewVersion() != scheduledVersion;
                if (assetsManager.LazyLoading)
                {
                    assetsManager.LruCache.EvictToBudget(keepAtLeastOne: effectiveKeepAtLeastOne);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Lazy LRU eviction failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
            finally
            {
                Interlocked.Exchange(ref _lazyLruEvictScheduled, 0);
            }
        });
    }
}
