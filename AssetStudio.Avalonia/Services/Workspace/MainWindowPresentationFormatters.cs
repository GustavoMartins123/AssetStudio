#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Workspace;

/// <summary>
/// Pure Avalonia-free domain/formatting helpers and headless fallbacks used by <see cref="MainWindowViewModel"/>
/// so the root ViewModel stays focused on composed child ViewModels, observable state, commands, and availability.
/// </summary>
public static class MainWindowPresentationFormatters
{
    public static AssetListViewMode ParseAssetListViewMode(string? modeKey)
    {
        return string.Equals(modeKey?.Trim(), "gallery", StringComparison.OrdinalIgnoreCase)
            ? AssetListViewMode.Gallery
            : AssetListViewMode.Table;
    }

    public static AssetGalleryTileSize ParseGalleryTileSize(string? sizeKey)
    {
        return sizeKey?.Trim().ToLowerInvariant() switch
        {
            "s" or "small" => AssetGalleryTileSize.Small,
            "l" or "large" => AssetGalleryTileSize.Large,
            _ => AssetGalleryTileSize.Medium
        };
    }

    public static ReferencesTypeFilter ParseReferencesTypeFilter(string? filterKey)
    {
        return filterKey?.Trim().ToLowerInvariant() switch
        {
            "textures" => ReferencesTypeFilter.Textures,
            "materials" => ReferencesTypeFilter.Materials,
            "meshes" => ReferencesTypeFilter.Meshes,
            "animations" => ReferencesTypeFilter.Animations,
            "objects" => ReferencesTypeFilter.Objects,
            _ => ReferencesTypeFilter.All
        };
    }

    public static WorkspaceRightTab ToWorkspaceRightTab(RightPanelTab tab)
    {
        return tab switch
        {
            RightPanelTab.Dump => WorkspaceRightTab.Dump,
            RightPanelTab.References => WorkspaceRightTab.References,
            RightPanelTab.Script => WorkspaceRightTab.Script,
            _ => WorkspaceRightTab.Preview
        };
    }

    public static RightPanelTab ToRightPanelTab(WorkspaceRightTab tab)
    {
        return tab switch
        {
            WorkspaceRightTab.Dump => RightPanelTab.Dump,
            WorkspaceRightTab.References => RightPanelTab.References,
            WorkspaceRightTab.Script => RightPanelTab.Script,
            _ => RightPanelTab.Preview
        };
    }

    public static AssetNavigationEntry? ToAssetNavigationEntry(WorkspaceTabHistoryEntry? entry)
    {
        if (entry == null || !entry.HasIdentity)
        {
            return null;
        }

        var assetType = Enum.IsDefined(typeof(ClassIDType), entry.AssetTypeId)
            ? (ClassIDType)entry.AssetTypeId
            : ClassIDType.UnknownType;
        var typeName = !string.IsNullOrWhiteSpace(entry.TypeName)
            ? entry.TypeName
            : AssetItem.GetCachedTypeString(assetType);

        var nav = new AssetNavigationEntry
        {
            AssetUniqueId = entry.AssetUniqueId,
            Name = entry.Name,
            AssetType = assetType,
            TypeName = typeName,
            PathId = entry.PathId,
            SerializedFileName = entry.SerializedFileName
        };

        return nav.IsValid ? nav : null;
    }

    public static WorkspaceTabContext BuildSceneHierarchyTabContext(
        GameObjectNode selectedNode,
        SceneHierarchyViewMode activeHierarchyMode,
        string? searchQuery)
    {
        ArgumentNullException.ThrowIfNull(selectedNode);

        var sceneRoot = selectedNode;
        while (sceneRoot.Parent != null && sceneRoot.Parent is not SceneProjectGroup)
        {
            sceneRoot = sceneRoot.Parent;
        }

        if (selectedNode.IsLazySceneRoot || (selectedNode.Parent is null or SceneProjectGroup && selectedNode.GameObject == null))
        {
            var sceneTitle = !string.IsNullOrWhiteSpace(selectedNode.LazyScene?.Name)
                ? selectedNode.LazyScene!.Name
                : (selectedNode.Name ?? string.Empty);
            var sceneState = new WorkspaceTabScene3DState
            {
                SceneTitle = sceneTitle,
                SceneSerializedFileName = selectedNode.LazyScene?.SerializedFileName ?? selectedNode.CachedSerializedFileName ?? string.Empty,
                SceneSourcePath = !string.IsNullOrWhiteSpace(selectedNode.LazyScene?.OriginalPath)
                    ? selectedNode.LazyScene!.OriginalPath
                    : (selectedNode.LazyScene?.ScenePath ?? string.Empty),
                TargetNodeName = selectedNode.Name ?? string.Empty,
                EntireScene = true
            };
            return new WorkspaceTabContext
            {
                ContentKind = WorkspaceTabContentKind.Scene3D,
                Title = sceneTitle,
                Subtitle = "Scene 3D",
                Scene3DState = sceneState,
                ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
                ActiveRightTab = WorkspaceRightTab.Preview,
                SearchQuery = searchQuery ?? string.Empty
            };
        }

        var nodePathId = selectedNode.GameObject?.m_PathID ?? selectedNode.CachedGameObjectPathId;
        var serializedFileName = selectedNode.GameObject?.assetsFile?.fileName
            ?? selectedNode.CachedSerializedFileName
            ?? sceneRoot.LazyScene?.SerializedFileName
            ?? string.Empty;
        var sceneName = sceneRoot.LazyScene?.Name ?? sceneRoot.Name ?? string.Empty;

        return new WorkspaceTabContext
        {
            ContentKind = WorkspaceTabContentKind.SceneHierarchyNode,
            Title = selectedNode.Name ?? sceneName,
            Subtitle = !string.IsNullOrWhiteSpace(sceneName) ? $"Scene Hierarchy • {sceneName}" : "Scene Hierarchy",
            HierarchyNodeName = selectedNode.Name ?? string.Empty,
            HierarchyNodePathId = nodePathId,
            HierarchySceneFileName = serializedFileName,
            HierarchyViewMode = activeHierarchyMode.ToString(),
            ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = searchQuery ?? string.Empty
        };
    }

    public static WorkspaceTabContext BuildAssetTabContext(
        AssetItem selected,
        RightPanelTab activeRightTab,
        WorkspaceLeftTab activeLeftTab,
        string? searchQuery)
    {
        ArgumentNullException.ThrowIfNull(selected);

        var uniqueId = selected.Handle != null && !string.IsNullOrWhiteSpace(selected.Handle.UniqueID)
            ? selected.Handle.UniqueID
            : (selected.UniqueID ?? string.Empty);
        var serializedFile = selected.SourceFile?.fileName ?? selected.Handle?.SerializedFileName ?? string.Empty;
        var typeName = !string.IsNullOrWhiteSpace(selected.DisplayType)
            ? selected.DisplayType
            : AssetItem.GetCachedTypeString(selected.Type);

        return new WorkspaceTabContext
        {
            ContentKind = WorkspaceTabContentKind.Asset,
            Title = selected.Name ?? string.Empty,
            Subtitle = WorkspaceTabPersistenceService.BuildSubtitle(typeName, serializedFile),
            AssetUniqueId = uniqueId,
            PathId = selected.PathID,
            AssetType = typeName,
            AssetTypeId = (int)selected.Type,
            SerializedFileName = serializedFile,
            ActiveRightTab = ToWorkspaceRightTab(activeRightTab),
            ActiveLeftTab = activeLeftTab,
            SearchQuery = searchQuery ?? string.Empty
        };
    }

    public static void CaptureScene3DViewSettings(Scene3DPreviewViewModel source, WorkspaceTabScene3DState target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        target.CameraMoveSpeed = source.CameraMoveSpeed;
        target.IsFreeCameraEnabled = source.IsFreeCameraEnabled;
        target.IsWalkModeEnabled = source.IsWalkModeEnabled;
        target.IsThirdPersonWalkCamera = source.IsThirdPersonWalkCamera;
        target.SelectedCameraLabel = source.IsStudioCamera
            ? string.Empty
            : (source.SelectedCamera?.Label ?? string.Empty);
        target.IsShaderViewEnabled = source.UseOriginalShaders;
        target.SelectedDisplayModeIndex = source.SelectedDisplayModeIndex;
        target.UseSceneLights = source.UseSceneLights;
        target.ShowRenderers = source.ShowRenderers;
        target.ShowColliders = source.ShowColliders;
        target.ShowTriggers = source.ShowTriggers;
        target.ShowInactiveObjects = source.ShowInactiveObjects;
        target.VisibleLayerMask = source.VisibleLayerMask;
        target.SelectedMeshDebugModeIndex = source.SelectedMeshDebugModeIndex;
        target.ShowVolumeOverlay = source.ShowVolumeOverlay;
        target.ShowCameraOverlay = source.ShowCameraOverlay;
        target.ShowLightOverlay = source.ShowLightOverlay;
    }

    public static void ApplyScene3DViewSettings(
        Scene3DPreviewViewModel destination,
        WorkspaceTabScene3DState state,
        bool includeWalkMode = true)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(state);

        if (destination.IsShaderViewAvailable)
        {
            destination.UseOriginalShaders = state.IsShaderViewEnabled;
        }
        else if (!state.IsShaderViewEnabled)
        {
            destination.UseOriginalShaders = false;
        }

        destination.SelectedDisplayModeIndex = state.SelectedDisplayModeIndex;
        destination.UseSceneLights = state.UseSceneLights;
        destination.ShowRenderers = state.ShowRenderers;
        destination.ShowColliders = state.ShowColliders;
        destination.ShowTriggers = state.ShowTriggers;
        destination.ShowInactiveObjects = state.ShowInactiveObjects;
        destination.ShowVolumeOverlay = state.ShowVolumeOverlay;
        destination.ShowCameraOverlay = state.ShowCameraOverlay;
        destination.ShowLightOverlay = state.ShowLightOverlay;
        destination.SelectedMeshDebugModeIndex = state.SelectedMeshDebugModeIndex;
        destination.IsFreeCameraEnabled = state.IsFreeCameraEnabled;
        destination.IsThirdPersonWalkCamera = state.IsThirdPersonWalkCamera;
        destination.CameraMoveSpeed = state.CameraMoveSpeed;

        if (destination.LayerFilters.Count > 0)
        {
            for (var i = 0; i < destination.LayerFilters.Count; i++)
            {
                var layer = destination.LayerFilters[i];
                var bit = 1u << (layer.Layer & 31);
                layer.IsVisible = (state.VisibleLayerMask & bit) != 0;
            }
        }

        if (!string.IsNullOrWhiteSpace(state.SelectedCameraLabel))
        {
            for (var i = 0; i < destination.CameraChoices.Count; i++)
            {
                var choice = destination.CameraChoices[i];
                if (string.Equals(choice.Label, state.SelectedCameraLabel, StringComparison.OrdinalIgnoreCase))
                {
                    destination.SelectedCamera = choice;
                    break;
                }
            }
        }

        if (includeWalkMode)
        {
            destination.IsWalkModeEnabled = state.IsWalkModeEnabled;
        }
    }

    public static void SyncPreviewNavigationFromTab(
        PreviewSessionViewModel previewSession,
        WorkspaceTabItemViewModel? tab)
    {
        ArgumentNullException.ThrowIfNull(previewSession);
        previewSession.ClearNavigationHistory();
        if (tab == null)
        {
            return;
        }

        var current = tab.CreateCurrentHistoryEntry();
        var back = tab.BackHistory;
        var forward = tab.ForwardHistory;
        if (current == null && back.Count == 0 && forward.Count == 0)
        {
            return;
        }

        var capacity = Math.Max(1, previewSession.NavigationHistory.Capacity);
        var forwardBudget = Math.Min(forward.Count, Math.Max(0, (capacity - 1) / 2));
        var backBudget = Math.Min(back.Count, Math.Max(0, capacity - 1 - forwardBudget));
        var backStart = back.Count - backBudget;

        for (var i = backStart; i < back.Count; i++)
        {
            previewSession.RecordNavigation(ToAssetNavigationEntry(back[i]));
        }

        if (current != null)
        {
            previewSession.RecordNavigation(ToAssetNavigationEntry(current));
        }

        var pushedForward = 0;
        for (var i = 0; i < forwardBudget; i++)
        {
            var forwardEntry = forward[forward.Count - 1 - i];
            if (previewSession.RecordNavigation(ToAssetNavigationEntry(forwardEntry)))
            {
                pushedForward++;
            }
        }

        for (var i = 0; i < pushedForward; i++)
        {
            previewSession.TryNavigateBack(out _);
        }
    }

    public static string ResolveIndexingTaskDetail(IndexingProgressViewModel progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return !string.IsNullOrWhiteSpace(progress.DetailStatusText)
            ? progress.DetailStatusText
            : progress.CurrentFileName;
    }

    public static string ResolveIndexingFailureReason(IndexingProgressViewModel progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (!string.IsNullOrWhiteSpace(progress.DetailStatusText))
        {
            return progress.DetailStatusText;
        }

        if (!string.IsNullOrWhiteSpace(progress.PrimaryStatusText))
        {
            return progress.PrimaryStatusText;
        }

        return "Indexing failed.";
    }

    public static (string Title, string Detail) ResolveExportTaskPresentation(ExportViewModel export)
    {
        ArgumentNullException.ThrowIfNull(export);
        var title = export.ActiveMode == ExportOperationMode.ExtractBundle
            ? "Extracting bundle files"
            : "Exporting assets";
        var detail = !string.IsNullOrWhiteSpace(export.CurrentItemName)
            ? $"{export.CompletedCount:N0}/{export.TotalCount:N0} • {export.CurrentItemName}"
            : export.StatusText;
        return (title, detail);
    }

    public static DecryptionDialogContext BuildDecryptionDialogContext(ProjectSessionViewModel projectSession)
    {
        ArgumentNullException.ThrowIfNull(projectSession);
        var catalogHints = projectSession.CurrentAnalysisResult?.DecryptionHints?.Hints;
        var barriers = CatalogHintBarriers.Select(catalogHints);

        return new DecryptionDialogContext(
            IsInitialLoadPrompt: false,
            ProjectRoot: projectSession.ProjectFolderPath,
            ReadableAssetFileCount: projectSession.ReadableAssetFileCount,
            EncryptedFileCount: projectSession.EncryptedFileCount,
            CoveragePercent: projectSession.CoveragePercent,
            DetectedBarriers: barriers,
            CatalogHints: catalogHints);
    }

    public static string BuildSuggestedModelExportFileName(
        MeshPreviewViewModel meshPreview,
        PreviewSessionViewModel previewSession)
    {
        ArgumentNullException.ThrowIfNull(meshPreview);
        ArgumentNullException.ThrowIfNull(previewSession);

        var baseName = !string.IsNullOrWhiteSpace(meshPreview.ActiveMeshName)
            ? meshPreview.ActiveMeshName
            : !string.IsNullOrWhiteSpace(meshPreview.ActiveAvatarName)
                ? meshPreview.ActiveAvatarName
                : previewSession.ActiveAsset?.Name ?? "model";
        return AssetExportService.FixFileName(baseName) + ".glb";
    }

    public static string BuildSuggestedScriptExportFileName(PreviewSessionViewModel previewSession)
    {
        ArgumentNullException.ThrowIfNull(previewSession);
        var baseName = !string.IsNullOrWhiteSpace(previewSession.ScriptClassName)
            ? previewSession.ScriptClassName
            : (!string.IsNullOrWhiteSpace(previewSession.ScriptTitle) ? previewSession.ScriptTitle : "Script");
        return AssetExportService.FixFileName(baseName) + ".cs";
    }

    public static int ComputeSteppedAnimationFrame(int currentFrame, int totalFrames, int delta, bool isLooping)
    {
        if (totalFrames <= 0)
        {
            return 0;
        }

        if (delta < 0)
        {
            return currentFrame > 0
                ? currentFrame - 1
                : (isLooping ? totalFrames - 1 : 0);
        }

        return currentFrame + 1 < totalFrames
            ? currentFrame + 1
            : (isLooping ? 0 : totalFrames - 1);
    }

    public static string BuildAboutMessage()
    {
        return $"AssetStudio {AppVersionInfo.PrefixedDisplayVersion}\nhttps://github.com/GustavoMartins123/AssetStudio";
    }

    public sealed class HeadlessNoOpDialogService : IDialogService
    {
        public static readonly HeadlessNoOpDialogService Instance = new();

        public Task<IReadOnlyList<string>> PickOpenFilesAsync(FilePickerRequest request)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        public Task<string?> PickOpenFolderAsync(FolderPickerRequest request)
            => Task.FromResult<string?>(null);

        public Task<string?> PickSaveFileAsync(SaveFilePickerRequest request)
            => Task.FromResult<string?>(null);

        public Task ShowMessageAsync(string title, string message)
            => Task.CompletedTask;

        public Task ShowErrorAsync(string title, string message)
            => Task.CompletedTask;

        public Task<bool> ConfirmAsync(string title, string message)
            => Task.FromResult(false);

        public Task<RiskyLoadChoice> ShowRiskyLoadDialogAsync(string title, string message)
            => Task.FromResult(RiskyLoadChoice.Cancel);

        public Task<MemoryPressureResult> ShowMemoryPressureDialogAsync(string title, string message)
            => Task.FromResult(MemoryPressureResult.Continue);

        public Task<bool> ShowExportOptionsAsync(AppSettings settings)
            => Task.FromResult(false);

        public Task<ProjectManagerDialogResult?> ShowProjectManagerAsync(string? activeProjectPath)
            => Task.FromResult<ProjectManagerDialogResult?>(null);

        public Task<SceneExportDialogResult?> ShowSceneExportDialogAsync(SceneExportDialogRequest request)
            => Task.FromResult<SceneExportDialogResult?>(null);

        public Task<bool> CopyTextToClipboardAsync(string text)
            => Task.FromResult(false);

        public Task<bool> OpenPathInExplorerAsync(string path)
            => Task.FromResult(false);

        public Task<bool> OpenUrlAsync(string url)
            => Task.FromResult(false);
    }
}
