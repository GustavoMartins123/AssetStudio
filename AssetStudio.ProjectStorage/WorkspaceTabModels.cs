#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.ProjectStorage;

public enum WorkspaceTabContentKind
{
    Empty = 0,
    Asset = 1,
    Scene3D = 2,
    SceneHierarchyNode = 3
}

public sealed class WorkspaceTabScene3DState
{
    public string SceneTitle { get; set; } = string.Empty;
    public string SceneSerializedFileName { get; set; } = string.Empty;
    public string SceneSourcePath { get; set; } = string.Empty;
    public string SceneCacheKey { get; set; } = string.Empty;
    public string TargetNodeName { get; set; } = string.Empty;
    public long TargetNodePathId { get; set; }
    public bool EntireScene { get; set; } = true;

    public bool HasCameraPose { get; set; }
    public float CameraPosX { get; set; }
    public float CameraPosY { get; set; }
    public float CameraPosZ { get; set; }
    public float CameraYaw { get; set; }
    public float CameraPitch { get; set; }
    public double CameraMoveSpeed { get; set; } = 8.0;
    public bool IsFreeCameraEnabled { get; set; } = true;
    public bool IsWalkModeEnabled { get; set; }
    public bool IsThirdPersonWalkCamera { get; set; } = true;
    public string SelectedCameraLabel { get; set; } = string.Empty;

    public bool IsShaderViewEnabled { get; set; }
    public int SelectedDisplayModeIndex { get; set; }
    public bool UseSceneLights { get; set; } = true;
    public bool ShowRenderers { get; set; } = true;
    public bool ShowColliders { get; set; }
    public bool ShowTriggers { get; set; } = true;
    public bool ShowInactiveObjects { get; set; }
    public uint VisibleLayerMask { get; set; } = uint.MaxValue;
    public int SelectedMeshDebugModeIndex { get; set; }
    public bool ShowVolumeOverlay { get; set; }
    public bool ShowCameraOverlay { get; set; }
    public bool ShowLightOverlay { get; set; }
    public bool EnableShadows { get; set; } = true;
    public bool EnableSkybox { get; set; } = true;
    public bool EnableSceneFog { get; set; } = true;
    public bool Uses2DRenderer { get; set; }

    public bool HasIdentity =>
        !string.IsNullOrWhiteSpace(SceneCacheKey)
        || !string.IsNullOrWhiteSpace(SceneSerializedFileName)
        || !string.IsNullOrWhiteSpace(SceneSourcePath)
        || !string.IsNullOrWhiteSpace(SceneTitle)
        || TargetNodePathId != 0;

    public WorkspaceTabScene3DState Normalize()
    {
        var hasValidPose = HasCameraPose
            && float.IsFinite(CameraPosX)
            && float.IsFinite(CameraPosY)
            && float.IsFinite(CameraPosZ)
            && float.IsFinite(CameraYaw)
            && float.IsFinite(CameraPitch);

        var normalizedMoveSpeed = double.IsFinite(CameraMoveSpeed)
            ? Math.Clamp(CameraMoveSpeed, 0.5, 200.0)
            : 8.0;

        return new WorkspaceTabScene3DState
        {
            SceneTitle = (SceneTitle ?? string.Empty).Trim(),
            SceneSerializedFileName = (SceneSerializedFileName ?? string.Empty).Trim(),
            SceneSourcePath = (SceneSourcePath ?? string.Empty).Trim(),
            SceneCacheKey = (SceneCacheKey ?? string.Empty).Trim(),
            TargetNodeName = (TargetNodeName ?? string.Empty).Trim(),
            TargetNodePathId = TargetNodePathId,
            EntireScene = EntireScene,
            HasCameraPose = hasValidPose,
            CameraPosX = hasValidPose ? CameraPosX : 0f,
            CameraPosY = hasValidPose ? CameraPosY : 0f,
            CameraPosZ = hasValidPose ? CameraPosZ : 0f,
            CameraYaw = hasValidPose ? CameraYaw : 0f,
            CameraPitch = hasValidPose ? CameraPitch : 0f,
            CameraMoveSpeed = normalizedMoveSpeed,
            IsFreeCameraEnabled = IsFreeCameraEnabled,
            IsWalkModeEnabled = IsWalkModeEnabled,
            IsThirdPersonWalkCamera = IsThirdPersonWalkCamera,
            SelectedCameraLabel = (SelectedCameraLabel ?? string.Empty).Trim(),
            IsShaderViewEnabled = IsShaderViewEnabled,
            SelectedDisplayModeIndex = Math.Clamp(SelectedDisplayModeIndex, 0, 4),
            UseSceneLights = UseSceneLights,
            ShowRenderers = ShowRenderers,
            ShowColliders = ShowColliders,
            ShowTriggers = ShowTriggers,
            ShowInactiveObjects = ShowInactiveObjects,
            VisibleLayerMask = VisibleLayerMask,
            SelectedMeshDebugModeIndex = Math.Clamp(SelectedMeshDebugModeIndex, 0, 3),
            ShowVolumeOverlay = ShowVolumeOverlay,
            ShowCameraOverlay = ShowCameraOverlay,
            ShowLightOverlay = ShowLightOverlay,
            EnableShadows = EnableShadows,
            EnableSkybox = EnableSkybox,
            EnableSceneFog = EnableSceneFog,
            Uses2DRenderer = Uses2DRenderer
        };
    }

    public WorkspaceTabScene3DState Clone()
    {
        return new WorkspaceTabScene3DState
        {
            SceneTitle = SceneTitle,
            SceneSerializedFileName = SceneSerializedFileName,
            SceneSourcePath = SceneSourcePath,
            SceneCacheKey = SceneCacheKey,
            TargetNodeName = TargetNodeName,
            TargetNodePathId = TargetNodePathId,
            EntireScene = EntireScene,
            HasCameraPose = HasCameraPose,
            CameraPosX = CameraPosX,
            CameraPosY = CameraPosY,
            CameraPosZ = CameraPosZ,
            CameraYaw = CameraYaw,
            CameraPitch = CameraPitch,
            CameraMoveSpeed = CameraMoveSpeed,
            IsFreeCameraEnabled = IsFreeCameraEnabled,
            IsWalkModeEnabled = IsWalkModeEnabled,
            IsThirdPersonWalkCamera = IsThirdPersonWalkCamera,
            SelectedCameraLabel = SelectedCameraLabel,
            IsShaderViewEnabled = IsShaderViewEnabled,
            SelectedDisplayModeIndex = SelectedDisplayModeIndex,
            UseSceneLights = UseSceneLights,
            ShowRenderers = ShowRenderers,
            ShowColliders = ShowColliders,
            ShowTriggers = ShowTriggers,
            ShowInactiveObjects = ShowInactiveObjects,
            VisibleLayerMask = VisibleLayerMask,
            SelectedMeshDebugModeIndex = SelectedMeshDebugModeIndex,
            ShowVolumeOverlay = ShowVolumeOverlay,
            ShowCameraOverlay = ShowCameraOverlay,
            ShowLightOverlay = ShowLightOverlay,
            EnableShadows = EnableShadows,
            EnableSkybox = EnableSkybox,
            EnableSceneFog = EnableSceneFog,
            Uses2DRenderer = Uses2DRenderer
        };
    }
}

public sealed class WorkspaceTabHistoryEntry
{
    public string AssetUniqueId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public int AssetTypeId { get; set; }
    public long PathId { get; set; }
    public string SerializedFileName { get; set; } = string.Empty;

    public bool HasIdentity => !string.IsNullOrWhiteSpace(AssetUniqueId) || PathId != 0;

    public WorkspaceTabHistoryEntry Normalize()
    {
        return new WorkspaceTabHistoryEntry
        {
            AssetUniqueId = (AssetUniqueId ?? string.Empty).Trim(),
            Name = (Name ?? string.Empty).Trim(),
            TypeName = (TypeName ?? string.Empty).Trim(),
            AssetTypeId = AssetTypeId,
            PathId = PathId,
            SerializedFileName = (SerializedFileName ?? string.Empty).Trim()
        };
    }

    public WorkspaceTabHistoryEntry Clone()
    {
        return new WorkspaceTabHistoryEntry
        {
            AssetUniqueId = AssetUniqueId,
            Name = Name,
            TypeName = TypeName,
            AssetTypeId = AssetTypeId,
            PathId = PathId,
            SerializedFileName = SerializedFileName
        };
    }
}

public sealed class WorkspaceTabContext
{
    public string TabId { get; set; } = string.Empty;
    public WorkspaceTabContentKind ContentKind { get; set; } = WorkspaceTabContentKind.Empty;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string AssetUniqueId { get; set; } = string.Empty;
    public long PathId { get; set; }
    public string AssetType { get; set; } = string.Empty;
    public int AssetTypeId { get; set; }
    public string SerializedFileName { get; set; } = string.Empty;
    public WorkspaceTabScene3DState? Scene3DState { get; set; }
    public WorkspaceTabExtendedState? ExtendedState { get; set; }
    public string HierarchyNodeName { get; set; } = string.Empty;
    public long HierarchyNodePathId { get; set; }
    public string HierarchySceneFileName { get; set; } = string.Empty;
    public string HierarchyViewMode { get; set; } = string.Empty;
    public WorkspaceRightTab ActiveRightTab { get; set; } = WorkspaceRightTab.Preview;
    public WorkspaceLeftTab ActiveLeftTab { get; set; } = WorkspaceLeftTab.AssetList;
    public string SearchQuery { get; set; } = string.Empty;
    public bool IsPinned { get; set; }
    public bool IsActive { get; set; }
    public List<WorkspaceTabHistoryEntry> BackHistory { get; set; } = new();
    public List<WorkspaceTabHistoryEntry> ForwardHistory { get; set; } = new();
    public DateTime OpenedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastActivatedUtc { get; set; } = DateTime.UtcNow;

    public bool HasAsset => !string.IsNullOrWhiteSpace(AssetUniqueId) || PathId != 0;
    public bool HasScene3D => Scene3DState is { HasIdentity: true };
    public bool HasSceneHierarchyNode =>
        !string.IsNullOrWhiteSpace(HierarchyNodeName)
        || HierarchyNodePathId != 0
        || !string.IsNullOrWhiteSpace(HierarchySceneFileName);
    public bool HasContent => HasAsset || HasScene3D || HasSceneHierarchyNode;

    public WorkspaceTabContext Normalize()
    {
        var now = DateTime.UtcNow;
        var opened = NormalizeUtc(OpenedUtc, now);
        var lastActivated = NormalizeUtc(LastActivatedUtc, opened);

        var back = new List<WorkspaceTabHistoryEntry>(BackHistory?.Count ?? 0);
        if (BackHistory != null)
        {
            for (var i = 0; i < BackHistory.Count; i++)
            {
                var entry = BackHistory[i];
                if (entry != null)
                {
                    var normalizedEntry = entry.Normalize();
                    if (normalizedEntry.HasIdentity)
                    {
                        back.Add(normalizedEntry);
                    }
                }
            }
        }

        var forward = new List<WorkspaceTabHistoryEntry>(ForwardHistory?.Count ?? 0);
        if (ForwardHistory != null)
        {
            for (var i = 0; i < ForwardHistory.Count; i++)
            {
                var entry = ForwardHistory[i];
                if (entry != null)
                {
                    var normalizedEntry = entry.Normalize();
                    if (normalizedEntry.HasIdentity)
                    {
                        forward.Add(normalizedEntry);
                    }
                }
            }
        }

        var cleanAssetUniqueId = (AssetUniqueId ?? string.Empty).Trim();
        var hasAsset = !string.IsNullOrWhiteSpace(cleanAssetUniqueId) || PathId != 0;

        var normalizedScene3D = Scene3DState?.Normalize();
        if (normalizedScene3D != null && !normalizedScene3D.HasIdentity)
        {
            normalizedScene3D = null;
        }
        var hasScene3D = normalizedScene3D != null;

        var cleanHierarchyNodeName = (HierarchyNodeName ?? string.Empty).Trim();
        var cleanHierarchySceneFileName = (HierarchySceneFileName ?? string.Empty).Trim();
        var cleanHierarchyViewMode = (HierarchyViewMode ?? string.Empty).Trim();
        var hasHierarchy = !string.IsNullOrWhiteSpace(cleanHierarchyNodeName)
            || HierarchyNodePathId != 0
            || !string.IsNullOrWhiteSpace(cleanHierarchySceneFileName);

        var requestedKind = Enum.IsDefined(ContentKind) ? ContentKind : WorkspaceTabContentKind.Empty;
        WorkspaceTabContentKind resolvedKind;
        switch (requestedKind)
        {
            case WorkspaceTabContentKind.Scene3D when hasScene3D:
                resolvedKind = WorkspaceTabContentKind.Scene3D;
                break;
            case WorkspaceTabContentKind.SceneHierarchyNode when hasHierarchy:
                resolvedKind = WorkspaceTabContentKind.SceneHierarchyNode;
                break;
            case WorkspaceTabContentKind.Asset when hasAsset:
                resolvedKind = WorkspaceTabContentKind.Asset;
                break;
            default:
                if (hasScene3D)
                {
                    resolvedKind = WorkspaceTabContentKind.Scene3D;
                }
                else if (hasHierarchy)
                {
                    resolvedKind = WorkspaceTabContentKind.SceneHierarchyNode;
                }
                else if (hasAsset)
                {
                    resolvedKind = WorkspaceTabContentKind.Asset;
                }
                else
                {
                    resolvedKind = WorkspaceTabContentKind.Empty;
                }
                break;
        }

        return new WorkspaceTabContext
        {
            TabId = string.IsNullOrWhiteSpace(TabId) ? Guid.NewGuid().ToString("N") : TabId.Trim(),
            ContentKind = resolvedKind,
            Title = (Title ?? string.Empty).Trim(),
            Subtitle = (Subtitle ?? string.Empty).Trim(),
            AssetUniqueId = cleanAssetUniqueId,
            PathId = PathId,
            AssetType = (AssetType ?? string.Empty).Trim(),
            AssetTypeId = AssetTypeId,
            SerializedFileName = (SerializedFileName ?? string.Empty).Trim(),
            Scene3DState = normalizedScene3D,
            ExtendedState = ExtendedState?.Normalize(),
            HierarchyNodeName = cleanHierarchyNodeName,
            HierarchyNodePathId = HierarchyNodePathId,
            HierarchySceneFileName = cleanHierarchySceneFileName,
            HierarchyViewMode = cleanHierarchyViewMode,
            ActiveRightTab = Enum.IsDefined(ActiveRightTab) ? ActiveRightTab : WorkspaceRightTab.Preview,
            ActiveLeftTab = Enum.IsDefined(ActiveLeftTab) ? ActiveLeftTab : WorkspaceLeftTab.AssetList,
            SearchQuery = SearchQuery ?? string.Empty,
            IsPinned = IsPinned,
            IsActive = IsActive,
            BackHistory = back,
            ForwardHistory = forward,
            OpenedUtc = opened,
            LastActivatedUtc = lastActivated
        };
    }

    public WorkspaceTabContext Clone()
    {
        var back = new List<WorkspaceTabHistoryEntry>(BackHistory?.Count ?? 0);
        if (BackHistory != null)
        {
            for (var i = 0; i < BackHistory.Count; i++)
            {
                if (BackHistory[i] != null)
                {
                    back.Add(BackHistory[i].Clone());
                }
            }
        }

        var forward = new List<WorkspaceTabHistoryEntry>(ForwardHistory?.Count ?? 0);
        if (ForwardHistory != null)
        {
            for (var i = 0; i < ForwardHistory.Count; i++)
            {
                if (ForwardHistory[i] != null)
                {
                    forward.Add(ForwardHistory[i].Clone());
                }
            }
        }

        return new WorkspaceTabContext
        {
            TabId = TabId,
            ContentKind = Enum.IsDefined(ContentKind) ? ContentKind : WorkspaceTabContentKind.Empty,
            Title = Title,
            Subtitle = Subtitle,
            AssetUniqueId = AssetUniqueId,
            PathId = PathId,
            AssetType = AssetType,
            AssetTypeId = AssetTypeId,
            SerializedFileName = SerializedFileName,
            Scene3DState = Scene3DState?.Clone(),
            ExtendedState = ExtendedState?.Clone(),
            HierarchyNodeName = HierarchyNodeName,
            HierarchyNodePathId = HierarchyNodePathId,
            HierarchySceneFileName = HierarchySceneFileName,
            HierarchyViewMode = HierarchyViewMode,
            ActiveRightTab = Enum.IsDefined(ActiveRightTab) ? ActiveRightTab : WorkspaceRightTab.Preview,
            ActiveLeftTab = Enum.IsDefined(ActiveLeftTab) ? ActiveLeftTab : WorkspaceLeftTab.AssetList,
            SearchQuery = SearchQuery,
            IsPinned = IsPinned,
            IsActive = IsActive,
            BackHistory = back,
            ForwardHistory = forward,
            OpenedUtc = OpenedUtc,
            LastActivatedUtc = LastActivatedUtc
        };
    }

    internal static DateTime NormalizeUtc(DateTime value, DateTime fallbackUtc)
    {
        if (value == default)
        {
            return fallbackUtc;
        }

        return value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
    }
}

public sealed class ProjectWorkspaceTabsState
{
    public string ProjectKey { get; set; } = string.Empty;
    public string ActiveTabId { get; set; } = string.Empty;
    public List<WorkspaceTabContext> Tabs { get; set; } = new();
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public ProjectWorkspaceTabsState Normalize()
    {
        var normalized = new ProjectWorkspaceTabsState
        {
            ProjectKey = WorkspaceProductivityStore.NormalizeProjectKey(ProjectKey),
            UpdatedUtc = WorkspaceTabContext.NormalizeUtc(UpdatedUtc, DateTime.UtcNow)
        };

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Tabs != null)
        {
            for (var i = 0; i < Tabs.Count; i++)
            {
                var raw = Tabs[i];
                if (raw == null)
                {
                    continue;
                }

                var clean = raw.Normalize();
                if (!seenIds.Add(clean.TabId))
                {
                    clean.TabId = Guid.NewGuid().ToString("N");
                    seenIds.Add(clean.TabId);
                }

                normalized.Tabs.Add(clean);
            }
        }

        var desiredActiveId = (ActiveTabId ?? string.Empty).Trim();
        var activeIndex = -1;
        if (!string.IsNullOrEmpty(desiredActiveId))
        {
            for (var i = 0; i < normalized.Tabs.Count; i++)
            {
                if (string.Equals(normalized.Tabs[i].TabId, desiredActiveId, StringComparison.OrdinalIgnoreCase))
                {
                    activeIndex = i;
                    break;
                }
            }
        }

        if (activeIndex < 0)
        {
            for (var i = 0; i < normalized.Tabs.Count; i++)
            {
                if (normalized.Tabs[i].IsActive)
                {
                    activeIndex = i;
                    break;
                }
            }
        }

        if (activeIndex < 0 && normalized.Tabs.Count > 0)
        {
            activeIndex = 0;
        }

        for (var i = 0; i < normalized.Tabs.Count; i++)
        {
            normalized.Tabs[i].IsActive = i == activeIndex;
        }

        normalized.ActiveTabId = activeIndex >= 0 ? normalized.Tabs[activeIndex].TabId : string.Empty;
        return normalized;
    }

    public ProjectWorkspaceTabsState Clone()
    {
        var clone = new ProjectWorkspaceTabsState
        {
            ProjectKey = ProjectKey,
            ActiveTabId = ActiveTabId,
            UpdatedUtc = UpdatedUtc,
            Tabs = new List<WorkspaceTabContext>(Tabs?.Count ?? 0)
        };

        if (Tabs != null)
        {
            for (var i = 0; i < Tabs.Count; i++)
            {
                if (Tabs[i] != null)
                {
                    clone.Tabs.Add(Tabs[i].Clone());
                }
            }
        }

        return clone;
    }
}
