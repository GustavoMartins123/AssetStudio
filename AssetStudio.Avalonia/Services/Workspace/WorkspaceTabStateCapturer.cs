#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.Services.Workspace;

public readonly record struct WorkspaceTabExtendedScrollOffsets(
    double AssetListY,
    double SceneTreeY,
    double ContainerTreeY,
    double AssetClassesY,
    double GalleryY,
    double TextDumpY,
    double ScriptY,
    double ReferencesY);

public readonly record struct WorkspaceTabAssetCameraCapture(
    bool HasOrbit,
    float Yaw,
    float Pitch,
    float Distance,
    float TargetX,
    float TargetY,
    float TargetZ,
    float FieldOfViewDegrees,
    bool HasLegacyMatrices,
    float[]? ViewMatrix16,
    float[]? ModelMatrix16);

public readonly record struct WorkspaceTab2DViewportCapture(
    bool HasViewport,
    double PanX,
    double PanY,
    double Zoom);

public readonly record struct WorkspaceTabTransformCapture(
    int FocusedSubMeshIndex,
    string? GizmoMode,
    string? GizmoSpace,
    IReadOnlyList<string>? PendingTransformOverrideKeys);

public sealed record PendingDeferredScrollRestore(
    string TabId,
    ExecutionContextToken ExpectedToken,
    WorkspaceTabScrollState ScrollState);

public sealed class PendingPostLoadTabRestore
{
    public PendingPostLoadTabRestore(
        string tabId,
        ExecutionContextToken expectedToken,
        WorkspaceTabExtendedState extendedState)
    {
        TabId = string.IsNullOrWhiteSpace(tabId) ? string.Empty : tabId.Trim();
        ExpectedToken = expectedToken;
        ExtendedState = (extendedState ?? throw new ArgumentNullException(nameof(extendedState))).Clone();
    }

    public string TabId { get; }
    public ExecutionContextToken ExpectedToken { get; }
    public WorkspaceTabExtendedState ExtendedState { get; }
    public bool IsApplied { get; internal set; }

    public bool HasDeferredPreviewWork
    {
        get
        {
            var cam = ExtendedState.OrbitCamera;
            var tr = ExtendedState.Transform;
            var anim = ExtendedState.Animation;
            var vis = ExtendedState.Visualization;
            var panels = ExtendedState.Panels;
            var spec = ExtendedState.PreviewSpecific;

            return cam.HasOrbit
                || cam.HasLegacyMatrices
                || cam.HasShaderCamera
                || cam.HasTextureViewport
                || cam.HasUiViewport
                || cam.HasLive2DViewport
                || cam.HasParticleCamera
                || tr.FocusedSubMeshIndex >= 0
                || !string.IsNullOrWhiteSpace(tr.GizmoMode)
                || !string.IsNullOrWhiteSpace(tr.GizmoSpace)
                || tr.PendingTransformOverrideKeys.Count > 0
                || !string.IsNullOrWhiteSpace(anim.ActiveClipUniqueId)
                || !string.IsNullOrWhiteSpace(anim.SelectedCandidateKey)
                || anim.CurrentTimeSeconds > 0.0
                || anim.IsPlaying
                || !string.IsNullOrWhiteSpace(anim.Scene3DAnimationChoiceKey)
                || anim.Scene3DAnimationTimeSeconds > 0.0
                || anim.MediaPositionSeconds > 0.0
                || anim.ParticleTimeSeconds > 0.0
                || anim.BlendShapeWeights.Count > 0
                || vis.MaterialSlotTintOverrides.Count > 0
                || vis.TextureChannelsMask != 0x0F
                || vis.TextureMipIndex > 0
                || vis.TextureArraySliceIndex > 0
                || !string.IsNullOrWhiteSpace(panels.ActiveDockedEditorKind)
                || !string.IsNullOrWhiteSpace(spec.ComputeShaderSelectedKernel)
                || spec.ComputeShaderActiveViewTab != 0
                || !string.IsNullOrWhiteSpace(spec.UiCanvasSelectedElementId)
                || !string.IsNullOrWhiteSpace(spec.Live2DSelectedModelId)
                || !string.IsNullOrWhiteSpace(spec.Live2DSelectedMotion)
                || !string.IsNullOrWhiteSpace(spec.Live2DSelectedExpression);
        }
    }
}

/// <summary>
/// Pure Avalonia-free capture and restore engine coordinating all 13 Requirement 41 per-tab
/// preserved state categories, bidirectional hierarchy/container expansion diffing,
/// post-layout deferred scroll restoration, and token-guarded post-load preview restoration.
/// </summary>
public sealed class WorkspaceTabStateCapturer
{
    public WorkspaceTabExtendedState CaptureExtendedState(
        IWorkspaceTabHost host,
        WorkspaceTabItemViewModel tab,
        IReadOnlyList<GameObjectNode> sceneRoots)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(tab);

        var viewModel = host.ViewModel;
        var assetList = viewModel.AssetList;
        var sceneHierarchy = viewModel.SceneHierarchy;
        var meshPreview = viewModel.MeshPreview;
        var previewSession = viewModel.PreviewSession;
        var scene3D = viewModel.Scene3DPreview;
        var mediaPlayback = viewModel.MediaPlayback;
        var uiCanvas = viewModel.UiCanvasPreview;
        var live2D = viewModel.Live2DPreview;
        var particles = viewModel.ParticleSystemPreview;
        var layout = viewModel.WorkspaceLayout;

        var scroll = CaptureScrollState(host);
        var orbitCamera = CaptureCameraState(host, uiCanvas, live2D, particles);
        var transform = CaptureTransformState(host, scene3D);
        var animation = CaptureAnimationState(meshPreview, previewSession, scene3D, mediaPlayback, particles);
        var visualization = CaptureVisualizationState(meshPreview, previewSession, scene3D);
        var inspector = CaptureInspectorState(host, assetList, sceneHierarchy, previewSession, sceneRoots);
        var panels = CapturePanelState(host, layout, previewSession, meshPreview);
        var previewSpecific = CapturePreviewSpecificState(previewSession, uiCanvas, live2D, particles);

        return new WorkspaceTabExtendedState
        {
            Scroll = scroll,
            OrbitCamera = orbitCamera,
            Transform = transform,
            Animation = animation,
            Visualization = visualization,
            Inspector = inspector,
            Panels = panels,
            PreviewSpecific = previewSpecific
        }.Normalize();
    }

    public void SyncExtendedStateToTabScope(
        WorkspaceTabScope tabScope,
        WorkspaceTabItemViewModel tab,
        WorkspaceTabExtendedState extendedState)
    {
        ArgumentNullException.ThrowIfNull(tabScope);
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(extendedState);

        if (tabScope.IsDisposed)
        {
            return;
        }

        tabScope.SelectedAssetUniqueId = string.IsNullOrWhiteSpace(tab.AssetUniqueId) ? null : tab.AssetUniqueId;
        tabScope.SelectedAssetPathId = tab.PathId;
        tabScope.AssetListScrollOffset = extendedState.Scroll.AssetListY;
        tabScope.SceneTreeScrollOffset = extendedState.Scroll.SceneTreeY;
        tabScope.ContainerTreeScrollOffset = extendedState.Scroll.ContainerTreeY;

        tabScope.ExpandedHierarchyNodeIds.Clear();
        var expandedIds = extendedState.Inspector.ExpandedHierarchyNodeIds;
        for (var i = 0; i < expandedIds.Count; i++)
        {
            tabScope.ExpandedHierarchyNodeIds.Add(expandedIds[i]);
        }

        var cameraState = new WorkspaceTabCameraState
        {
            FieldOfViewDegrees = extendedState.OrbitCamera.FieldOfViewDegrees
        };

        if (tab.Scene3DState is { HasIdentity: true } scene3D)
        {
            cameraState.Scene3DState = scene3D.Clone();
            cameraState.HasPose = scene3D.HasCameraPose;
            cameraState.PositionX = scene3D.CameraPosX;
            cameraState.PositionY = scene3D.CameraPosY;
            cameraState.PositionZ = scene3D.CameraPosZ;
            cameraState.Yaw = scene3D.CameraYaw;
            cameraState.Pitch = scene3D.CameraPitch;
            cameraState.MoveSpeed = scene3D.CameraMoveSpeed;
            cameraState.IsFreeCameraEnabled = scene3D.IsFreeCameraEnabled;
        }
        else if (extendedState.OrbitCamera.HasOrbit)
        {
            cameraState.HasPose = true;
            cameraState.PositionX = extendedState.OrbitCamera.TargetX;
            cameraState.PositionY = extendedState.OrbitCamera.TargetY;
            cameraState.PositionZ = extendedState.OrbitCamera.TargetZ;
            cameraState.Yaw = extendedState.OrbitCamera.Yaw;
            cameraState.Pitch = extendedState.OrbitCamera.Pitch;
        }

        tabScope.CameraState = cameraState;

        var animState = new WorkspaceTabAnimationState
        {
            ActiveClipUniqueId = extendedState.Animation.ActiveClipUniqueId,
            CurrentTimeSeconds = extendedState.Animation.CurrentTimeSeconds,
            PlaybackSpeed = extendedState.Animation.PlaybackSpeed,
            IsPlaying = extendedState.Animation.IsPlaying,
            IsLooping = extendedState.Animation.IsLooping
        };
        foreach (var kv in extendedState.Animation.BlendShapeWeights)
        {
            animState.BlendShapeWeights[kv.Key] = kv.Value;
        }

        tabScope.AnimationState = animState;

        var inspectorState = new WorkspaceTabInspectorState
        {
            ActiveLeftTab = tab.ActiveLeftTab,
            ActiveRightTab = tab.ActiveRightTab,
            SearchQuery = tab.SearchQuery,
            SortColumn = extendedState.Inspector.SortColumn,
            SortDescending = extendedState.Inspector.SortDescending,
            IsPreviewInfoExpanded = extendedState.Panels.IsPreviewInfoExpanded
        };
        for (var i = 0; i < extendedState.Inspector.SelectedClassTypes.Count; i++)
        {
            var rawType = extendedState.Inspector.SelectedClassTypes[i];
            if (Enum.IsDefined(typeof(ClassIDType), rawType))
            {
                inspectorState.SelectedClassTypes.Add((ClassIDType)rawType);
            }
        }

        for (var i = 0; i < extendedState.Inspector.ExpandedInspectorSections.Count; i++)
        {
            inspectorState.ExpandedInspectorSections.Add(extendedState.Inspector.ExpandedInspectorSections[i]);
        }

        tabScope.InspectorState = inspectorState;
        tabScope.ActiveDockedEditorKind = extendedState.Panels.ActiveDockedEditorKind;
        tabScope.ActiveDockedEditorTargetId = extendedState.Panels.ActiveDockedEditorTargetId;
        tabScope.HasUnsavedDockedEditorChanges = extendedState.Panels.HasUnsavedDockedEditorChanges;
    }

    public bool RestoreImmediateState(
        IWorkspaceTabHost host,
        WorkspaceTabItemViewModel tab,
        WorkspaceTabScope? tabScope,
        WorkspaceTabStateSnapshot? savedSnapshot,
        WorkspaceTabExtendedState? extendedState,
        IReadOnlyList<GameObjectNode> sceneRoots)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(tab);

        var viewModel = host.ViewModel;
        var assetList = viewModel.AssetList;
        var sceneHierarchy = viewModel.SceneHierarchy;
        var previewSession = viewModel.PreviewSession;
        var meshPreview = viewModel.MeshPreview;
        var scene3D = viewModel.Scene3DPreview;
        var mediaPlayback = viewModel.MediaPlayback;
        var uiCanvas = viewModel.UiCanvasPreview;
        var particles = viewModel.ParticleSystemPreview;

        var needsFilterRefresh = false;

        if (savedSnapshot != null)
        {
            tabScope?.RestoreSnapshot(savedSnapshot);
        }

        if (extendedState != null)
        {
            var inspector = extendedState.Inspector;
            var panels = extendedState.Panels;
            var vis = extendedState.Visualization;
            var anim = extendedState.Animation;
            var spec = extendedState.PreviewSpecific;

            // Category 1 & 11: Type filter, sort, class filter override, view mode, gallery tile size.
            var savedTypes = new HashSet<ClassIDType>();
            for (var i = 0; i < inspector.SelectedClassTypes.Count; i++)
            {
                var raw = inspector.SelectedClassTypes[i];
                if (Enum.IsDefined(typeof(ClassIDType), raw))
                {
                    savedTypes.Add((ClassIDType)raw);
                }
            }

            var currentMatchesSavedTypes = savedTypes.Count == 0
                ? assetList.IsAllTypesSelected
                : (!assetList.IsAllTypesSelected
                    && assetList.SelectedClassTypes.Count == savedTypes.Count
                    && assetList.SelectedClassTypes.SetEquals(savedTypes));

            if (!currentMatchesSavedTypes)
            {
                host.ApplyTypeFilterSelection(savedTypes);
                needsFilterRefresh = true;
            }

            if (!string.Equals(assetList.SortColumn, inspector.SortColumn, StringComparison.Ordinal)
                || assetList.SortDescending != inspector.SortDescending)
            {
                assetList.SortColumn = inspector.SortColumn;
                assetList.SortDescending = inspector.SortDescending;
                needsFilterRefresh = true;
            }

            var targetClassOverride = ResolveAssetClassItem(assetList.AllAssetClasses, inspector.ClassFilterOverrideKey);
            if (!Equals(assetList.ClassFilterOverride, targetClassOverride))
            {
                assetList.ClassFilterOverride = targetClassOverride;
                needsFilterRefresh = true;
            }

            var desiredViewMode = inspector.AssetListViewMode == 1 ? AssetListViewMode.Gallery : AssetListViewMode.Table;
            if (assetList.ViewMode != desiredViewMode)
            {
                assetList.ViewMode = desiredViewMode;
            }

            var desiredTileSize = Enum.IsDefined(typeof(AssetGalleryTileSize), inspector.GalleryTileSize)
                ? (AssetGalleryTileSize)inspector.GalleryTileSize
                : AssetGalleryTileSize.Medium;
            if (assetList.GalleryTileSize != desiredTileSize)
            {
                assetList.GalleryTileSize = desiredTileSize;
            }

            // Category 3: Hierarchy mode & scene tree search state (preserved across all tab kinds).
            var modeText = !string.IsNullOrWhiteSpace(inspector.HierarchyViewMode)
                ? inspector.HierarchyViewMode
                : tab.HierarchyViewMode;
            if (!string.IsNullOrWhiteSpace(modeText)
                && Enum.TryParse<SceneHierarchyViewMode>(modeText, ignoreCase: true, out var parsedMode)
                && sceneHierarchy.ActiveMode != parsedMode)
            {
                sceneHierarchy.SetActiveMode(parsedMode);
            }

            if (!string.Equals(sceneHierarchy.SearchQuery, inspector.SceneTreeSearchQuery, StringComparison.Ordinal))
            {
                sceneHierarchy.SearchQuery = inspector.SceneTreeSearchQuery;
            }

            host.RestoreSceneTreeSearchState(inspector.SceneTreeSearchQuery, inspector.NextGameObjectSearchIndex);

            // Category 11: Inspector / MonoBehaviour / References / Script filters and options.
            previewSession.IsMonoBehaviourJsonMode = inspector.MonoBehaviourIsJsonMode;
            if (!string.Equals(previewSession.MonoBehaviourFilterText, inspector.MonoBehaviourFilterText, StringComparison.Ordinal))
            {
                previewSession.MonoBehaviourFilterText = inspector.MonoBehaviourFilterText;
            }

            if (!string.Equals(previewSession.InspectorFilterText, inspector.InspectorFilterText, StringComparison.Ordinal))
            {
                previewSession.InspectorFilterText = inspector.InspectorFilterText;
            }

            if (!string.Equals(previewSession.ReferencesFilterText, inspector.ReferencesFilterText, StringComparison.Ordinal))
            {
                previewSession.ReferencesFilterText = inspector.ReferencesFilterText;
            }

            var desiredRefFilter = Enum.IsDefined(typeof(ReferencesTypeFilter), inspector.ReferencesTypeFilter)
                ? (ReferencesTypeFilter)inspector.ReferencesTypeFilter
                : ReferencesTypeFilter.All;
            if (previewSession.ActiveReferencesTypeFilter != desiredRefFilter)
            {
                previewSession.ActiveReferencesTypeFilter = desiredRefFilter;
            }

            if (!string.Equals(previewSession.ScriptSearchText, inspector.ScriptSearchText, StringComparison.Ordinal))
            {
                previewSession.ScriptSearchText = inspector.ScriptSearchText;
            }

            previewSession.IsScriptWordWrapEnabled = inspector.ScriptWordWrap;

            if (!string.IsNullOrWhiteSpace(inspector.SelectedAssemblyTypeName))
            {
                var matchedType = FindAssemblyTypeByName(previewSession, inspector.SelectedAssemblyTypeName);
                if (matchedType != null)
                {
                    previewSession.SelectedAssemblyType = matchedType;
                }
            }

            host.RestoreExpandedInspectorSections(inspector.ExpandedInspectorSections);

            if (!string.IsNullOrWhiteSpace(inspector.SelectedAssetClassKey))
            {
                host.RestoreSelectedAssetClassKey(inspector.SelectedAssetClassKey);
            }

            // Category 12: Panel states.
            viewModel.WorkspaceLayout.SyncFromExternalViewState(
                showPreviewInfoBar: panels.IsPreviewInfoExpanded,
                showAssemblyExplorer: panels.IsAssemblyExplorerVisible,
                leftPaneWidthRatio: panels.LeftPaneWidthRatio,
                persist: false);
            if (viewModel.WorkspaceLayout.ShowLeftPane != panels.ShowLeftPane)
            {
                viewModel.WorkspaceLayout.ShowLeftPane = panels.ShowLeftPane;
            }

            previewSession.IsInfoExpanded = panels.IsPreviewInfoExpanded;
            meshPreview.IsControlsExpanded = panels.IsMeshControlsExpanded;
            meshPreview.IsBlendShapesExpanded = panels.IsBlendShapesExpanded;
            previewSession.IsVisualReferencesExpanded = panels.IsVisualReferencesExpanded;
            previewSession.IsAssemblyExplorerVisible = panels.IsAssemblyExplorerVisible;
            host.ApplyTabPanelState(panels);

            // Category 10: Visualization settings (per-tab ViewModel state; never clobbers global AppSettings).
            meshPreview.WireframeMode = vis.WireframeMode;
            meshPreview.ShadeMode = vis.ShadeMode;
            meshPreview.NormalMode = vis.NormalMode;
            meshPreview.ShowMesh = vis.ShowMesh;
            meshPreview.UseTextures = vis.UseTextures;
            meshPreview.ShowSkeleton = vis.ShowSkeleton;
            meshPreview.SkeletonXRay = vis.SkeletonXRay;
            var preset = (MeshPreviewViewPreset)vis.ViewPreset;
            meshPreview.ViewPreset = Enum.IsDefined(preset) ? preset : MeshPreviewViewPreset.Auto;
            meshPreview.BoneScale = vis.BoneScale;
            meshPreview.MeshDensityPercent = vis.MeshDensityPercent;
            meshPreview.ShowFullModelGroup = vis.ShowFullModelGroup;
            meshPreview.IncludeInactiveFullObjectParts = vis.IncludeInactiveFullObjectParts;

            previewSession.ChannelMask = (PreviewChannelMask)(vis.TextureChannelsMask & 0x0F);
            var desiredTextMode = Enum.IsDefined(typeof(TextAssetDisplayMode), vis.TextAssetDisplayMode)
                ? (TextAssetDisplayMode)vis.TextAssetDisplayMode
                : TextAssetDisplayMode.Cards;
            previewSession.DialogueDisplayMode = desiredTextMode;

            scene3D.EnableShadows = vis.Scene3DEnableShadows;
            scene3D.EnableSkybox = vis.Scene3DEnableSkybox;
            scene3D.EnableSceneFog = vis.Scene3DEnableSceneFog;
            host.ApplyTabVisualizationState(vis);

            // Category 7 & 8: Animation & media playback preferences.
            meshPreview.IsLooping = anim.IsLooping;
            if (double.IsFinite(anim.PlaybackSpeed) && anim.PlaybackSpeed > 0.0)
            {
                meshPreview.SetPlaybackSpeed(anim.PlaybackSpeed);
            }

            mediaPlayback.SetLooping(anim.MediaIsLooping);
            mediaPlayback.SetMuted(anim.MediaIsMuted);
            mediaPlayback.SetVolume(anim.MediaVolume);

            particles.IsLooping = anim.ParticleIsLooping;
            particles.PlaybackSpeed = anim.ParticlePlaybackSpeed;

            // Category 13: Preview-specific flags.
            var desiredComputeTab = Enum.IsDefined(typeof(ComputeShaderViewTab), spec.ComputeShaderActiveViewTab)
                ? (ComputeShaderViewTab)spec.ComputeShaderActiveViewTab
                : ComputeShaderViewTab.Bindings;
            previewSession.ComputeShaderPreview.ActiveViewTab = desiredComputeTab;
            uiCanvas.ShowBounds = spec.UiCanvasShowBounds;
            uiCanvas.ShowAnchors = spec.UiCanvasShowAnchors;
            uiCanvas.ShowInactive = spec.UiCanvasShowInactive;
            particles.ShowGrid = spec.UiCanvasShowGrid;

            // Category 4: Bidirectional hierarchy and container node expansion diffing (collapses nodes not in target set!).
            RestoreExpandedHierarchyNodes(sceneRoots, inspector.ExpandedHierarchyNodeIds);
            RestoreExpandedContainerNodes(sceneHierarchy.ContainerNodes, inspector.ExpandedContainerNodePaths);

            if (!string.IsNullOrWhiteSpace(inspector.SelectedContainerPath))
            {
                var containerNode = FindContainerNodeByPath(sceneHierarchy.ContainerNodes, inspector.SelectedContainerPath);
                if (containerNode != null)
                {
                    sceneHierarchy.SelectedContainerNode = containerNode;
                    host.SelectContainerTreeNode(containerNode, scrollIntoView: false);
                }
            }
            else if (sceneHierarchy.SelectedContainerNode != null)
            {
                sceneHierarchy.SelectedContainerNode = null;
                host.SelectContainerTreeNode(null, scrollIntoView: false);
            }

            if (inspector.MultiSelectedAssetKeys.Count > 0)
            {
                host.RestoreMultiSelectedAssetKeys(inspector.MultiSelectedAssetKeys);
            }
        }
        else if (savedSnapshot != null)
        {
            var savedTypes = savedSnapshot.InspectorState.SelectedClassTypes;
            var currentMatchesSavedTypes = savedTypes.Count == 0
                ? assetList.IsAllTypesSelected
                : (!assetList.IsAllTypesSelected
                    && assetList.SelectedClassTypes.Count == savedTypes.Count
                    && assetList.SelectedClassTypes.SetEquals(savedTypes));

            if (!currentMatchesSavedTypes)
            {
                host.ApplyTypeFilterSelection(savedTypes);
                needsFilterRefresh = true;
            }

            if (!string.Equals(assetList.SortColumn, savedSnapshot.InspectorState.SortColumn, StringComparison.Ordinal)
                || assetList.SortDescending != savedSnapshot.InspectorState.SortDescending)
            {
                assetList.SortColumn = savedSnapshot.InspectorState.SortColumn;
                assetList.SortDescending = savedSnapshot.InspectorState.SortDescending;
                needsFilterRefresh = true;
            }

            viewModel.WorkspaceLayout.SyncFromExternalViewState(
                showPreviewInfoBar: savedSnapshot.InspectorState.IsPreviewInfoExpanded,
                persist: false);

            meshPreview.IsLooping = savedSnapshot.AnimationState.IsLooping;
            if (double.IsFinite(savedSnapshot.AnimationState.PlaybackSpeed) && savedSnapshot.AnimationState.PlaybackSpeed > 0.0)
            {
                meshPreview.SetPlaybackSpeed(savedSnapshot.AnimationState.PlaybackSpeed);
            }

            RestoreExpandedHierarchyNodes(sceneRoots, savedSnapshot.ExpandedHierarchyNodeIds);
            host.RestoreExpandedInspectorSections(savedSnapshot.InspectorState.ExpandedInspectorSections.ToArray());
        }

        var desiredSearch = tab.SearchQuery ?? string.Empty;
        var currentSearch = host.GetCurrentSearchBoxText();
        if (!string.Equals(currentSearch, desiredSearch, StringComparison.Ordinal))
        {
            assetList.SearchText = desiredSearch;
            host.SetSearchBoxText(desiredSearch, cancelDebounce: true);
            needsFilterRefresh = true;
        }

        return needsFilterRefresh;
    }

    public void ScheduleDeferredScrollRestore(
        IUiDispatcher uiDispatcher,
        IWorkspaceTabHost host,
        PendingDeferredScrollRestore pending,
        Func<ExecutionContextToken, bool> isTokenCurrent)
    {
        ArgumentNullException.ThrowIfNull(uiDispatcher);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(isTokenCurrent);

        var scroll = pending.ScrollState.Clone();
        var token = pending.ExpectedToken;

        uiDispatcher.Post(() =>
        {
            if (host.IsClosingOrClosed || !isTokenCurrent(token))
            {
                return;
            }

            host.RestoreExtendedScrollOffsets(new WorkspaceTabExtendedScrollOffsets(
                AssetListY: scroll.AssetListY,
                SceneTreeY: scroll.SceneTreeY,
                ContainerTreeY: scroll.ContainerTreeY,
                AssetClassesY: scroll.AssetClassesY,
                GalleryY: scroll.GalleryY,
                TextDumpY: scroll.TextDumpY,
                ScriptY: scroll.ScriptY,
                ReferencesY: scroll.ReferencesY));
        }, UiDispatchPriority.Render);
    }

    public bool ApplyPendingPostLoadState(
        IWorkspaceTabHost host,
        PendingPostLoadTabRestore pending,
        bool markApplied = true)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(pending);

        if (host.IsClosingOrClosed)
        {
            return false;
        }

        var viewModel = host.ViewModel;
        var meshPreview = viewModel.MeshPreview;
        var previewSession = viewModel.PreviewSession;
        var scene3D = viewModel.Scene3DPreview;
        var mediaPlayback = viewModel.MediaPlayback;
        var uiCanvas = viewModel.UiCanvasPreview;
        var live2D = viewModel.Live2DPreview;
        var particles = viewModel.ParticleSystemPreview;

        var state = pending.ExtendedState;
        var cam = state.OrbitCamera;
        var tr = state.Transform;
        var anim = state.Animation;
        var vis = state.Visualization;
        var panels = state.Panels;
        var spec = state.PreviewSpecific;

        var hasUnmetTarget = previewSession.IsLoading || scene3D.IsLoading;

        // Category 5: Single-asset 3D orbit camera, legacy matrices, shader camera, and 2D/UI/Live2D/Particle viewports.
        if (cam.HasOrbit || cam.HasLegacyMatrices)
        {
            if (!host.TryRestoreAssetCameraState(new WorkspaceTabAssetCameraCapture(
                HasOrbit: cam.HasOrbit,
                Yaw: cam.Yaw,
                Pitch: cam.Pitch,
                Distance: cam.Distance,
                TargetX: cam.TargetX,
                TargetY: cam.TargetY,
                TargetZ: cam.TargetZ,
                FieldOfViewDegrees: cam.FieldOfViewDegrees,
                HasLegacyMatrices: cam.HasLegacyMatrices,
                ViewMatrix16: CloneFloatArray(cam.ViewMatrix16),
                ModelMatrix16: CloneFloatArray(cam.ModelMatrix16))))
            {
                hasUnmetTarget = true;
            }
        }

        if (cam.HasShaderCamera)
        {
            if (!host.TryRestoreShaderPreviewCamera(
                cam.ShaderCameraYaw,
                cam.ShaderCameraPitch,
                cam.ShaderCameraDistance,
                cam.ShaderCameraPanX,
                cam.ShaderCameraPanY))
            {
                hasUnmetTarget = true;
            }
        }

        if (cam.HasTextureViewport)
        {
            if (!host.TryRestoreTextureViewport(new WorkspaceTab2DViewportCapture(
                HasViewport: true,
                PanX: cam.TexturePanX,
                PanY: cam.TexturePanY,
                Zoom: cam.TextureZoom)))
            {
                hasUnmetTarget = true;
            }
        }

        if (cam.HasUiViewport)
        {
            if (uiCanvas.IsActive)
            {
                uiCanvas.PanX = cam.UiPanX;
                uiCanvas.PanY = cam.UiPanY;
                uiCanvas.Zoom = cam.UiZoom;
            }
            else
            {
                hasUnmetTarget = true;
            }
        }

        if (cam.HasLive2DViewport)
        {
            if (!host.TryRestoreLive2DViewport(new WorkspaceTab2DViewportCapture(
                HasViewport: true,
                PanX: cam.Live2DPanX,
                PanY: cam.Live2DPanY,
                Zoom: cam.Live2DZoom)))
            {
                if (live2D.IsActive)
                {
                    live2D.SetViewport((float)cam.Live2DPanX, (float)cam.Live2DPanY, cam.Live2DZoom);
                }
                else
                {
                    hasUnmetTarget = true;
                }
            }
        }

        if (cam.HasParticleCamera)
        {
            if (particles.IsActive)
            {
                particles.Camera.YawDeg = cam.ParticleYaw;
                particles.Camera.PitchDeg = cam.ParticlePitch;
                particles.Camera.Distance = cam.ParticleDistance;
                particles.Camera.Target = new global::System.Numerics.Vector3(cam.ParticlePanX, cam.ParticlePanY, cam.ParticleTargetZ);
            }
            else
            {
                hasUnmetTarget = true;
            }
        }

        // Category 6: Transforms, focused submesh, gizmo mode/space, pending transform override keys.
        if (tr.FocusedSubMeshIndex >= 0
            || !string.IsNullOrWhiteSpace(tr.GizmoMode)
            || !string.IsNullOrWhiteSpace(tr.GizmoSpace)
            || tr.PendingTransformOverrideKeys.Count > 0)
        {
            host.RestoreTransformState(new WorkspaceTabTransformCapture(
                FocusedSubMeshIndex: tr.FocusedSubMeshIndex,
                GizmoMode: tr.GizmoMode,
                GizmoSpace: tr.GizmoSpace,
                PendingTransformOverrideKeys: tr.PendingTransformOverrideKeys.Count > 0
                    ? tr.PendingTransformOverrideKeys.ToArray()
                    : Array.Empty<string>()));
        }

        // Category 13: Selected preview candidate.
        if (!string.IsNullOrWhiteSpace(anim.SelectedCandidateKey))
        {
            if (!host.TryRestorePreviewCandidate(anim.SelectedCandidateKey))
            {
                if (previewSession.PreviewCandidates.Count > 0)
                {
                    var candidate = FindCandidateByKey(previewSession.PreviewCandidates, anim.SelectedCandidateKey);
                    if (candidate != null)
                    {
                        previewSession.SelectedPreviewCandidate = candidate;
                    }
                }
                else
                {
                    hasUnmetTarget = true;
                }
            }
        }

        // Category 7 & 8: Active animation clip, playback time, play/pause, Scene3D anim, media, particles.
        var hostRestoredAnimation = host.TryRestoreActiveAnimationState(anim.Clone());
        if (!hostRestoredAnimation)
        {
            if (!string.IsNullOrWhiteSpace(anim.ActiveClipUniqueId))
            {
                if (meshPreview.AvailableAnimations.Count > 0)
                {
                    var clipCandidate = FindAnimationCandidate(meshPreview.AvailableAnimations, anim.ActiveClipUniqueId);
                    if (clipCandidate != null)
                    {
                        meshPreview.SelectedAnimation = clipCandidate;
                    }
                }
                else
                {
                    hasUnmetTarget = true;
                }
            }

            meshPreview.IsLooping = anim.IsLooping;
            if (double.IsFinite(anim.PlaybackSpeed) && anim.PlaybackSpeed > 0.0)
            {
                meshPreview.SetPlaybackSpeed(anim.PlaybackSpeed);
            }

            if (meshPreview.IsAnimationLoaded)
            {
                meshPreview.Seek(anim.CurrentTimeSeconds);
                if (anim.IsPlaying)
                {
                    meshPreview.Play();
                }
                else
                {
                    meshPreview.Pause();
                }
            }
            else if (anim.CurrentTimeSeconds > 0.0)
            {
                hasUnmetTarget = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(anim.Scene3DAnimationChoiceKey))
        {
            if (scene3D.AnimationChoices.Count > 0)
            {
                for (var i = 0; i < scene3D.AnimationChoices.Count; i++)
                {
                    var choice = scene3D.AnimationChoices[i];
                    if (string.Equals(choice.Name, anim.Scene3DAnimationChoiceKey, StringComparison.OrdinalIgnoreCase))
                    {
                        scene3D.SelectedAnimationChoice = choice;
                        break;
                    }
                }
            }
            else
            {
                hasUnmetTarget = true;
            }
        }

        if (anim.Scene3DAnimationTimeSeconds > 0.0)
        {
            if (scene3D.IsSceneModeActive)
            {
                scene3D.SetAnimationPosition(anim.Scene3DAnimationTimeSeconds);
            }
            else
            {
                hasUnmetTarget = true;
            }
        }

        mediaPlayback.SetLooping(anim.MediaIsLooping);
        mediaPlayback.SetMuted(anim.MediaIsMuted);
        mediaPlayback.SetVolume(anim.MediaVolume);
        if (anim.MediaPositionSeconds > 0.0)
        {
            if (!host.TryRestoreMediaPosition(anim.MediaPositionSeconds))
            {
                if (mediaPlayback.MediaKind != ActiveMediaKind.None)
                {
                    mediaPlayback.UpdatePosition(anim.MediaPositionSeconds);
                }
                else
                {
                    hasUnmetTarget = true;
                }
            }
        }

        if (particles.IsActive)
        {
            particles.IsLooping = anim.ParticleIsLooping;
            particles.PlaybackSpeed = anim.ParticlePlaybackSpeed;
            if (anim.ParticleTimeSeconds > 0.0)
            {
                particles.CurrentTimeSeconds = anim.ParticleTimeSeconds;
            }

            particles.IsPlaying = anim.ParticleIsPlaying;
        }
        else if (anim.ParticleTimeSeconds > 0.0)
        {
            hasUnmetTarget = true;
        }

        // Category 9: BlendShape weights (explicitly resets non-overridden channels back to defaults!).
        if (meshPreview.BlendShapes.Count > 0)
        {
            for (var i = 0; i < meshPreview.BlendShapes.Count; i++)
            {
                var channel = meshPreview.BlendShapes[i];
                if (!string.IsNullOrEmpty(channel.ChannelName)
                    && anim.BlendShapeWeights.TryGetValue(channel.ChannelName, out var savedWeight))
                {
                    channel.Weight = savedWeight;
                }
                else if (!string.IsNullOrEmpty(channel.DisplayName)
                    && anim.BlendShapeWeights.TryGetValue(channel.DisplayName, out var displayWeight))
                {
                    channel.Weight = displayWeight;
                }
                else if (Math.Abs(channel.Weight - channel.DefaultWeight) > 1e-4)
                {
                    channel.Weight = channel.DefaultWeight;
                }
            }

            if (anim.BlendShapeWeights.Count > 0)
            {
                host.ApplyRestoredBlendShapeWeights(anim.BlendShapeWeights);
            }
        }
        else if (anim.BlendShapeWeights.Count > 0)
        {
            hasUnmetTarget = true;
        }

        // Category 10: Material slot tint overrides, texture channels, mip, and array slice.
        if (meshPreview.MaterialSlots.Count > 0)
        {
            for (var i = 0; i < meshPreview.MaterialSlots.Count; i++)
            {
                var slot = meshPreview.MaterialSlots[i];
                if (vis.MaterialSlotTintOverrides.TryGetValue(slot.SlotIndex, out var rgba)
                    && rgba is { Length: >= 4 })
                {
                    slot.CurrentColor = new global::OpenTK.Mathematics.Vector4(rgba[0], rgba[1], rgba[2], rgba[3]);
                }
                else
                {
                    slot.CurrentColor = slot.BaseColor;
                }
            }

            if (vis.MaterialSlotTintOverrides.Count > 0)
            {
                host.ApplyRestoredMaterialSlotTints(vis.MaterialSlotTintOverrides);
            }
        }
        else if (vis.MaterialSlotTintOverrides.Count > 0)
        {
            hasUnmetTarget = true;
        }

        previewSession.ChannelMask = (PreviewChannelMask)(vis.TextureChannelsMask & 0x0F);
        if (vis.TextureMipIndex > 0)
        {
            if (previewSession.TextureMipmap.IsVisible && previewSession.TextureMipmap.MipCount > 0)
            {
                previewSession.TextureMipmap.MipIndex = Math.Clamp(vis.TextureMipIndex, 0, previewSession.TextureMipmap.MaxMipIndex);
            }
            else
            {
                hasUnmetTarget = true;
            }
        }
        else if (previewSession.TextureMipmap.IsVisible && previewSession.TextureMipmap.MipCount > 0)
        {
            previewSession.TextureMipmap.MipIndex = Math.Clamp(vis.TextureMipIndex, 0, previewSession.TextureMipmap.MaxMipIndex);
        }

        if (vis.TextureArraySliceIndex > 0)
        {
            if (previewSession.TextureArraySlice.IsVisible && previewSession.TextureArraySlice.SliceCount > 0)
            {
                previewSession.TextureArraySlice.SliceIndex = Math.Clamp(vis.TextureArraySliceIndex, 0, previewSession.TextureArraySlice.MaxSliceIndex);
            }
            else
            {
                hasUnmetTarget = true;
            }
        }
        else if (previewSession.TextureArraySlice.IsVisible && previewSession.TextureArraySlice.SliceCount > 0)
        {
            previewSession.TextureArraySlice.SliceIndex = Math.Clamp(vis.TextureArraySliceIndex, 0, previewSession.TextureArraySlice.MaxSliceIndex);
        }

        host.ApplyTabVisualizationState(vis);

        // Category 13: ComputeShader, UI Canvas, Live2D preview-specific selections.
        var computeVm = previewSession.ComputeShaderPreview;
        if (computeVm.HasReport)
        {
            var desiredComputeTab = Enum.IsDefined(typeof(ComputeShaderViewTab), spec.ComputeShaderActiveViewTab)
                ? (ComputeShaderViewTab)spec.ComputeShaderActiveViewTab
                : ComputeShaderViewTab.Bindings;
            computeVm.ActiveViewTab = desiredComputeTab;
            if (!string.IsNullOrWhiteSpace(spec.ComputeShaderSelectedKernel))
            {
                for (var i = 0; i < computeVm.KernelParents.Count; i++)
                {
                    var kp = computeVm.KernelParents[i];
                    if (string.Equals(kp.Name, spec.ComputeShaderSelectedKernel, StringComparison.OrdinalIgnoreCase))
                    {
                        computeVm.SelectedKernelParent = kp;
                        break;
                    }
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(spec.ComputeShaderSelectedKernel))
        {
            hasUnmetTarget = true;
        }

        if (uiCanvas.IsActive)
        {
            uiCanvas.ShowBounds = spec.UiCanvasShowBounds;
            uiCanvas.ShowAnchors = spec.UiCanvasShowAnchors;
            uiCanvas.ShowInactive = spec.UiCanvasShowInactive;
            if (!string.IsNullOrWhiteSpace(spec.UiCanvasSelectedElementId))
            {
                var matchedRow = FindUiCanvasRow(uiCanvas.HierarchyRows, spec.UiCanvasSelectedElementId);
                if (matchedRow != null)
                {
                    uiCanvas.SelectedNodeRow = matchedRow;
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(spec.UiCanvasSelectedElementId))
        {
            hasUnmetTarget = true;
        }

        if (live2D.IsActive)
        {
            if (!string.IsNullOrWhiteSpace(spec.Live2DSelectedModelId))
            {
                var modelOpt = FindLive2DOption(live2D.ModelOptions, spec.Live2DSelectedModelId);
                if (modelOpt != null)
                {
                    live2D.SelectedModelOption = modelOpt;
                }
            }

            if (!string.IsNullOrWhiteSpace(spec.Live2DSelectedExpression))
            {
                var expOpt = FindLive2DOption(live2D.ExpressionOptions, spec.Live2DSelectedExpression);
                if (expOpt != null)
                {
                    live2D.SelectedExpressionOption = expOpt;
                }
            }

            if (!string.IsNullOrWhiteSpace(spec.Live2DSelectedMotion))
            {
                var motOpt = FindLive2DOption(live2D.MotionOptions, spec.Live2DSelectedMotion);
                if (motOpt != null)
                {
                    live2D.SelectedMotionOption = motOpt;
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(spec.Live2DSelectedModelId)
            || !string.IsNullOrWhiteSpace(spec.Live2DSelectedExpression)
            || !string.IsNullOrWhiteSpace(spec.Live2DSelectedMotion))
        {
            hasUnmetTarget = true;
        }

        // Category 12: Restore docked editor metadata if present.
        if (!string.IsNullOrWhiteSpace(panels.ActiveDockedEditorKind))
        {
            host.TryRestoreDockedEditor(new WorkspaceTabDockedEditorMetadata(
                panels.ActiveDockedEditorKind,
                panels.ActiveDockedEditorTargetId,
                panels.HasUnsavedDockedEditorChanges));
        }

        var fullyApplied = !hasUnmetTarget;
        if (markApplied && fullyApplied)
        {
            pending.IsApplied = true;
        }

        return fullyApplied;
    }

    public static List<string> CollectExpandedHierarchyNodeIds(IReadOnlyList<GameObjectNode>? roots)
    {
        var expanded = new List<string>();
        if (roots == null || roots.Count == 0)
        {
            return expanded;
        }

        var visited = new HashSet<GameObjectNode>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<GameObjectNode>(roots.Count);
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            if (roots[i] != null)
            {
                stack.Push(roots[i]);
            }
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current) || current.IsPlaceholder)
            {
                continue;
            }

            if (current.IsLazySceneRoot && !current.IsSceneLoaded)
            {
                continue;
            }

            if (current.IsExpanded)
            {
                var key = BuildHierarchyNodeKey(current);
                if (!string.IsNullOrEmpty(key))
                {
                    expanded.Add(key);
                }

                var children = current.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    stack.Push(children[i]);
                }
            }
        }

        return expanded;
    }

    public static void RestoreExpandedHierarchyNodes(
        IReadOnlyList<GameObjectNode>? roots,
        IReadOnlyCollection<string>? expandedIds)
    {
        if (roots == null || roots.Count == 0)
        {
            return;
        }

        var targetSet = expandedIds is { Count: > 0 }
            ? new HashSet<string>(expandedIds, StringComparer.Ordinal)
            : null;

        var visited = new HashSet<GameObjectNode>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<GameObjectNode>(roots.Count);
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            if (roots[i] != null)
            {
                stack.Push(roots[i]);
            }
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current) || current.IsPlaceholder)
            {
                continue;
            }

            if (current.IsLazySceneRoot && !current.IsSceneLoaded)
            {
                continue;
            }

            var key = BuildHierarchyNodeKey(current);
            var shouldExpand = targetSet != null && !string.IsNullOrEmpty(key) && targetSet.Contains(key);
            var wasExpanded = current.IsExpanded;

            if (wasExpanded || shouldExpand)
            {
                var children = current.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    stack.Push(children[i]);
                }
            }

            if (wasExpanded != shouldExpand)
            {
                current.IsExpanded = shouldExpand;
            }
        }
    }

    public static List<string> CollectExpandedContainerNodePaths(IReadOnlyList<ContainerTreeNode>? roots)
    {
        var expanded = new List<string>();
        if (roots == null || roots.Count == 0)
        {
            return expanded;
        }

        var visited = new HashSet<ContainerTreeNode>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<ContainerTreeNode>(roots.Count);
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            if (roots[i] != null)
            {
                stack.Push(roots[i]);
            }
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current) || !current.IsFolder || !current.IsExpanded)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(current.FullPath))
            {
                expanded.Add(current.FullPath);
            }

            var children = current.Children;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                if (children[i].IsFolder && children[i].IsExpanded)
                {
                    stack.Push(children[i]);
                }
            }
        }

        return expanded;
    }

    public static void RestoreExpandedContainerNodes(
        IReadOnlyList<ContainerTreeNode>? roots,
        IReadOnlyCollection<string>? expandedPaths)
    {
        if (roots == null || roots.Count == 0)
        {
            return;
        }

        var targetSet = expandedPaths is { Count: > 0 }
            ? new HashSet<string>(expandedPaths, StringComparer.OrdinalIgnoreCase)
            : null;

        var visited = new HashSet<ContainerTreeNode>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<ContainerTreeNode>(roots.Count);
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            if (roots[i] != null)
            {
                stack.Push(roots[i]);
            }
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current) || !current.IsFolder)
            {
                continue;
            }

            var shouldExpand = targetSet != null
                && !string.IsNullOrWhiteSpace(current.FullPath)
                && targetSet.Contains(current.FullPath);
            var wasExpanded = current.IsExpanded;

            if (shouldExpand)
            {
                if (!wasExpanded)
                {
                    current.IsExpanded = true;
                }

                var children = current.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    if (children[i].IsFolder)
                    {
                        stack.Push(children[i]);
                    }
                }
            }
            else if (wasExpanded)
            {
                var children = current.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    if (children[i].IsFolder && children[i].IsExpanded)
                    {
                        stack.Push(children[i]);
                    }
                }

                current.IsExpanded = false;
            }
        }
    }

    public static string BuildHierarchyNodeKey(GameObjectNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (node.LazyScene != null)
        {
            var cacheKey = SQLiteProjectIndexCache.BuildSceneCacheKey(node.LazyScene);
            if (!string.IsNullOrEmpty(cacheKey))
            {
                return "scene:" + cacheKey;
            }
        }

        var pathId = node.GameObject?.m_PathID ?? node.CachedGameObjectPathId;
        var fileName = node.GameObject?.assetsFile?.fileName ?? node.CachedSerializedFileName ?? string.Empty;
        if (pathId != 0)
        {
            return $"{fileName}#{pathId.ToString(CultureInfo.InvariantCulture)}";
        }

        return string.IsNullOrWhiteSpace(node.Name) ? string.Empty : "node:" + node.Name;
    }

    public static string? BuildAssetClassKey(AssetClassItem? item)
    {
        if (item == null)
        {
            return null;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{item.ClassID}|{item.Name}|{item.UnityVersion}|{item.SourceFile}|{item.SourceKind}");
    }

    public static string? BuildPreviewCandidateKey(PreviewCandidateItem? candidate)
    {
        if (candidate == null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(candidate.ModelGroupId))
        {
            return "group:" + candidate.ModelGroupId.Trim();
        }

        if (candidate.AnimationClip != null && candidate.AnimationClip.assetsFile != null)
        {
            return "clip:" + AssetHandle.BuildUniqueID(candidate.AnimationClip.assetsFile, candidate.AnimationClip.m_PathID);
        }

        if (!string.IsNullOrWhiteSpace(candidate.MeshId))
        {
            return "mesh:" + candidate.MeshId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(candidate.AvatarId))
        {
            return "avatar:" + candidate.AvatarId.Trim();
        }

        return string.IsNullOrWhiteSpace(candidate.Label) ? null : "label:" + candidate.Label.Trim();
    }

    public static string? ResolveActiveClipIdentifier(MeshPreviewViewModel meshPreview)
    {
        ArgumentNullException.ThrowIfNull(meshPreview);

        var clip = meshPreview.SelectedAnimation?.AnimationClip;
        if (clip != null && clip.assetsFile != null)
        {
            return AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        }

        if (!string.IsNullOrWhiteSpace(meshPreview.ActiveClipName))
        {
            return meshPreview.ActiveClipName;
        }

        return null;
    }

    private static WorkspaceTabScrollState CaptureScrollState(IWorkspaceTabHost host)
    {
        var offsets = host.CaptureExtendedScrollOffsets();
        return new WorkspaceTabScrollState
        {
            AssetListY = offsets.AssetListY,
            SceneTreeY = offsets.SceneTreeY,
            ContainerTreeY = offsets.ContainerTreeY,
            AssetClassesY = offsets.AssetClassesY,
            GalleryY = offsets.GalleryY,
            TextDumpY = offsets.TextDumpY,
            ScriptY = offsets.ScriptY,
            ReferencesY = offsets.ReferencesY
        };
    }

    private static WorkspaceTabOrbitCameraState CaptureCameraState(
        IWorkspaceTabHost host,
        UiCanvasPreviewViewModel uiCanvas,
        Live2DPreviewViewModel live2D,
        ParticleSystemPreviewViewModel particles)
    {
        var state = new WorkspaceTabOrbitCameraState();

        if (host.TryCaptureAssetCameraState(out var assetCam))
        {
            state.HasOrbit = assetCam.HasOrbit;
            state.Yaw = assetCam.Yaw;
            state.Pitch = assetCam.Pitch;
            state.Distance = assetCam.Distance;
            state.TargetX = assetCam.TargetX;
            state.TargetY = assetCam.TargetY;
            state.TargetZ = assetCam.TargetZ;
            state.FieldOfViewDegrees = assetCam.FieldOfViewDegrees;
            state.HasLegacyMatrices = assetCam.HasLegacyMatrices;
            state.ViewMatrix16 = CloneFloatArray(assetCam.ViewMatrix16);
            state.ModelMatrix16 = CloneFloatArray(assetCam.ModelMatrix16);
        }

        if (host.TryCaptureShaderPreviewCamera(out var sYaw, out var sPitch, out var sDist, out var sPanX, out var sPanY))
        {
            state.HasShaderCamera = true;
            state.ShaderCameraYaw = sYaw;
            state.ShaderCameraPitch = sPitch;
            state.ShaderCameraDistance = sDist;
            state.ShaderCameraPanX = sPanX;
            state.ShaderCameraPanY = sPanY;
        }

        if (host.TryCaptureTextureViewport(out var texVp) && texVp.HasViewport)
        {
            state.HasTextureViewport = true;
            state.TexturePanX = texVp.PanX;
            state.TexturePanY = texVp.PanY;
            state.TextureZoom = texVp.Zoom;
        }

        if (uiCanvas.IsActive)
        {
            state.HasUiViewport = true;
            state.UiPanX = uiCanvas.PanX;
            state.UiPanY = uiCanvas.PanY;
            state.UiZoom = uiCanvas.Zoom;
        }

        if (host.TryCaptureLive2DViewport(out var l2dVp) && l2dVp.HasViewport)
        {
            state.HasLive2DViewport = true;
            state.Live2DPanX = (float)l2dVp.PanX;
            state.Live2DPanY = (float)l2dVp.PanY;
            state.Live2DZoom = l2dVp.Zoom;
        }
        else if (live2D.IsActive)
        {
            state.HasLive2DViewport = true;
            state.Live2DZoom = live2D.Zoom;
        }

        if (particles.IsActive)
        {
            state.HasParticleCamera = true;
            state.ParticleYaw = particles.Camera.YawDeg;
            state.ParticlePitch = particles.Camera.PitchDeg;
            state.ParticleDistance = particles.Camera.Distance;
            state.ParticlePanX = particles.Camera.Target.X;
            state.ParticlePanY = particles.Camera.Target.Y;
            state.ParticleTargetZ = particles.Camera.Target.Z;
        }

        return state;
    }

    private static WorkspaceTabTransformState CaptureTransformState(
        IWorkspaceTabHost host,
        Scene3DPreviewViewModel scene3D)
    {
        var captured = host.CaptureTransformState();
        var gizmoSpace = !string.IsNullOrWhiteSpace(captured.GizmoSpace)
            ? captured.GizmoSpace!
            : (scene3D.IsTransformGizmoActive
                ? (scene3D.IsGizmoLocalSpace ? "Local" : "World")
                : string.Empty);

        var overrideKeys = captured.PendingTransformOverrideKeys != null
            ? new List<string>(captured.PendingTransformOverrideKeys)
            : new List<string>();

        return new WorkspaceTabTransformState
        {
            FocusedSubMeshIndex = captured.FocusedSubMeshIndex,
            GizmoMode = captured.GizmoMode ?? string.Empty,
            GizmoSpace = gizmoSpace,
            PendingTransformOverrideKeys = overrideKeys
        };
    }

    private static WorkspaceTabAnimationSnapshotState CaptureAnimationState(
        MeshPreviewViewModel meshPreview,
        PreviewSessionViewModel previewSession,
        Scene3DPreviewViewModel scene3D,
        MediaPlaybackViewModel mediaPlayback,
        ParticleSystemPreviewViewModel particles)
    {
        var state = new WorkspaceTabAnimationSnapshotState
        {
            ActiveClipUniqueId = ResolveActiveClipIdentifier(meshPreview),
            SelectedCandidateKey = BuildPreviewCandidateKey(previewSession.SelectedPreviewCandidate),
            CurrentTimeSeconds = meshPreview.CurrentTimeSeconds,
            PlaybackSpeed = meshPreview.PlaybackSpeed,
            IsPlaying = meshPreview.IsPlaying,
            IsLooping = meshPreview.IsLooping,
            Scene3DAnimationChoiceKey = scene3D.SelectedAnimationChoice?.Name,
            Scene3DAnimationTimeSeconds = scene3D.AnimationPosition,
            MediaPositionSeconds = mediaPlayback.PositionSeconds,
            MediaVolume = mediaPlayback.Volume,
            MediaIsMuted = mediaPlayback.IsMuted,
            MediaIsLooping = mediaPlayback.IsLooping,
            ParticleTimeSeconds = particles.CurrentTimeSeconds,
            ParticleIsPlaying = particles.IsPlaying,
            ParticleIsLooping = particles.IsLooping,
            ParticlePlaybackSpeed = particles.PlaybackSpeed
        };

        for (var i = 0; i < meshPreview.BlendShapes.Count; i++)
        {
            var channel = meshPreview.BlendShapes[i];
            if (Math.Abs(channel.Weight - channel.DefaultWeight) > 1e-4 && !string.IsNullOrEmpty(channel.ChannelName))
            {
                state.BlendShapeWeights[channel.ChannelName] = (float)channel.Weight;
            }
        }

        return state;
    }

    private static WorkspaceTabVisualizationState CaptureVisualizationState(
        MeshPreviewViewModel meshPreview,
        PreviewSessionViewModel previewSession,
        Scene3DPreviewViewModel scene3D)
    {
        var state = new WorkspaceTabVisualizationState
        {
            WireframeMode = meshPreview.WireframeMode,
            ShadeMode = meshPreview.ShadeMode,
            NormalMode = meshPreview.NormalMode,
            ShowMesh = meshPreview.ShowMesh,
            UseTextures = meshPreview.UseTextures,
            ShowSkeleton = meshPreview.ShowSkeleton,
            SkeletonXRay = meshPreview.SkeletonXRay,
            ViewPreset = (int)meshPreview.ViewPreset,
            BoneScale = meshPreview.BoneScale,
            MeshDensityPercent = meshPreview.MeshDensityPercent,
            ShowFullModelGroup = meshPreview.ShowFullModelGroup,
            IncludeInactiveFullObjectParts = meshPreview.IncludeInactiveFullObjectParts,
            TextureChannelsMask = (int)previewSession.ChannelMask,
            TextureMipIndex = previewSession.TextureMipmap.MipIndex,
            TextureArraySliceIndex = previewSession.TextureArraySlice.SliceIndex,
            TextAssetDisplayMode = (int)previewSession.DialogueDisplayMode,
            Scene3DEnableShadows = scene3D.EnableShadows,
            Scene3DEnableSkybox = scene3D.EnableSkybox,
            Scene3DEnableSceneFog = scene3D.EnableSceneFog,
            Scene3DUses2DRenderer = scene3D.Uses2DRenderer
        };

        for (var i = 0; i < meshPreview.MaterialSlots.Count; i++)
        {
            var slot = meshPreview.MaterialSlots[i];
            var cur = slot.CurrentColor;
            var baseCol = slot.BaseColor;
            if (MathF.Abs(cur.X - baseCol.X) > 1e-4f
                || MathF.Abs(cur.Y - baseCol.Y) > 1e-4f
                || MathF.Abs(cur.Z - baseCol.Z) > 1e-4f
                || MathF.Abs(cur.W - baseCol.W) > 1e-4f)
            {
                state.MaterialSlotTintOverrides[slot.SlotIndex] = new[] { cur.X, cur.Y, cur.Z, cur.W };
            }
        }

        return state;
    }

    private static WorkspaceTabInspectorExtendedState CaptureInspectorState(
        IWorkspaceTabHost host,
        AssetListViewModel assetList,
        SceneHierarchyViewModel sceneHierarchy,
        PreviewSessionViewModel previewSession,
        IReadOnlyList<GameObjectNode> sceneRoots)
    {
        var selectedTypes = new List<int>();
        if (!assetList.IsAllTypesSelected)
        {
            foreach (var classType in assetList.SelectedClassTypes)
            {
                selectedTypes.Add((int)classType);
            }

            selectedTypes.Sort();
        }

        var hostMultiSelected = host.CaptureMultiSelectedAssetKeys();
        var multiSelected = new List<string>();
        if (hostMultiSelected is { Count: > 0 })
        {
            multiSelected.AddRange(hostMultiSelected);
        }
        else if (assetList.SelectedItems.Count > 0)
        {
            for (var i = 0; i < assetList.SelectedItems.Count; i++)
            {
                var key = WorkspaceCoordinator.ResolveCanonicalAssetUniqueId(assetList.SelectedItems[i]);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    multiSelected.Add(key);
                }
            }
        }

        var expandedSections = host.CaptureExpandedInspectorSections();
        var selectedClassKey = host.GetSelectedAssetClassKey()
            ?? BuildAssetClassKey(assetList.ClassFilterOverride);
        var selectedContainerPath = host.GetSelectedContainerTreeNode()?.FullPath
            ?? sceneHierarchy.SelectedContainerNode?.FullPath;

        return new WorkspaceTabInspectorExtendedState
        {
            SortColumn = assetList.SortColumn,
            SortDescending = assetList.SortDescending,
            SelectedClassTypes = selectedTypes,
            ClassFilterOverrideKey = BuildAssetClassKey(assetList.ClassFilterOverride),
            AssetListViewMode = (int)assetList.ViewMode,
            GalleryTileSize = (int)assetList.GalleryTileSize,
            SceneTreeSearchQuery = sceneHierarchy.SearchQuery ?? string.Empty,
            NextGameObjectSearchIndex = host.GetSceneTreeNextSearchMatchIndex(),
            HierarchyViewMode = sceneHierarchy.ActiveMode.ToString(),
            MonoBehaviourIsJsonMode = previewSession.IsMonoBehaviourJsonMode,
            MonoBehaviourFilterText = previewSession.MonoBehaviourFilterText ?? string.Empty,
            InspectorFilterText = previewSession.InspectorFilterText ?? string.Empty,
            ReferencesFilterText = previewSession.ReferencesFilterText ?? string.Empty,
            ReferencesTypeFilter = (int)previewSession.ActiveReferencesTypeFilter,
            ScriptSearchText = previewSession.ScriptSearchText ?? string.Empty,
            ScriptWordWrap = previewSession.IsScriptWordWrapEnabled,
            SelectedAssemblyTypeName = previewSession.SelectedAssemblyType?.FullName,
            ExpandedInspectorSections = expandedSections != null ? new List<string>(expandedSections) : new List<string>(),
            ExpandedHierarchyNodeIds = CollectExpandedHierarchyNodeIds(sceneRoots),
            ExpandedContainerNodePaths = CollectExpandedContainerNodePaths(sceneHierarchy.ContainerNodes),
            SelectedAssetClassKey = selectedClassKey,
            SelectedContainerPath = selectedContainerPath,
            MultiSelectedAssetKeys = multiSelected
        };
    }

    private static WorkspaceTabPanelState CapturePanelState(
        IWorkspaceTabHost host,
        WorkspaceLayoutViewModel layout,
        PreviewSessionViewModel previewSession,
        MeshPreviewViewModel meshPreview)
    {
        var dockedEditor = host.CaptureDockedEditorMetadata();
        return new WorkspaceTabPanelState
        {
            ShowLeftPane = layout.ShowLeftPane,
            LeftPaneWidthRatio = layout.LeftPaneWidthRatio,
            IsPreviewInfoExpanded = previewSession.IsInfoExpanded,
            IsMeshControlsExpanded = meshPreview.IsControlsExpanded,
            IsBlendShapesExpanded = meshPreview.IsBlendShapesExpanded,
            IsVisualReferencesExpanded = previewSession.IsVisualReferencesExpanded,
            IsAssemblyExplorerVisible = previewSession.IsAssemblyExplorerVisible,
            ActiveDockedEditorKind = dockedEditor.Kind,
            ActiveDockedEditorTargetId = dockedEditor.TargetId,
            HasUnsavedDockedEditorChanges = dockedEditor.HasUnsavedChanges
        };
    }

    private static WorkspaceTabPreviewSpecificState CapturePreviewSpecificState(
        PreviewSessionViewModel previewSession,
        UiCanvasPreviewViewModel uiCanvas,
        Live2DPreviewViewModel live2D,
        ParticleSystemPreviewViewModel particles)
    {
        var computeVm = previewSession.ComputeShaderPreview;
        var selectedUiId = uiCanvas.SelectedPathId != 0
            ? uiCanvas.SelectedPathId.ToString(CultureInfo.InvariantCulture)
            : uiCanvas.SelectedNodeRow?.HierarchyPath;

        return new WorkspaceTabPreviewSpecificState
        {
            ComputeShaderSelectedKernel = computeVm.SelectedKernelParent?.Name,
            ComputeShaderActiveViewTab = (int)computeVm.ActiveViewTab,
            UiCanvasShowBounds = uiCanvas.ShowBounds,
            UiCanvasShowGrid = particles.ShowGrid,
            UiCanvasShowAnchors = uiCanvas.ShowAnchors,
            UiCanvasShowInactive = uiCanvas.ShowInactive,
            UiCanvasSelectedElementId = selectedUiId,
            Live2DSelectedModelId = live2D.SelectedModelOption?.DisplayName,
            Live2DSelectedMotion = live2D.SelectedMotionOption?.DisplayName,
            Live2DSelectedExpression = live2D.SelectedExpressionOption?.DisplayName
        };
    }

    private static AssetClassItem? ResolveAssetClassItem(IReadOnlyList<AssetClassItem> classes, string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || classes == null || classes.Count == 0)
        {
            return null;
        }

        for (var i = 0; i < classes.Count; i++)
        {
            if (string.Equals(BuildAssetClassKey(classes[i]), key, StringComparison.Ordinal))
            {
                return classes[i];
            }
        }

        return null;
    }

    private static AssemblyTypeEntry? FindAssemblyTypeByName(PreviewSessionViewModel previewSession, string fullName)
    {
        for (var i = 0; i < previewSession.FilteredAssemblyTypes.Count; i++)
        {
            if (string.Equals(previewSession.FilteredAssemblyTypes[i].FullName, fullName, StringComparison.Ordinal))
            {
                return previewSession.FilteredAssemblyTypes[i];
            }
        }

        return null;
    }

    private static ContainerTreeNode? FindContainerNodeByPath(IReadOnlyList<ContainerTreeNode> roots, string path)
    {
        if (roots == null || roots.Count == 0 || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var stack = new Stack<ContainerTreeNode>(roots.Count);
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            stack.Push(roots[i]);
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (string.Equals(current.FullPath, path, StringComparison.OrdinalIgnoreCase))
            {
                return current;
            }

            for (var i = current.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(current.Children[i]);
            }
        }

        return null;
    }

    private static PreviewCandidateItem? FindCandidateByKey(IReadOnlyList<PreviewCandidateItem> candidates, string key)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            var item = candidates[i];
            if (string.Equals(BuildPreviewCandidateKey(item), key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Label, key, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    private static PreviewCandidateItem? FindAnimationCandidate(IReadOnlyList<PreviewCandidateItem> animations, string clipIdentifier)
    {
        for (var i = 0; i < animations.Count; i++)
        {
            var candidate = animations[i];
            var clip = candidate.AnimationClip;
            if (clip != null && clip.assetsFile != null)
            {
                var uid = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
                if (string.Equals(uid, clipIdentifier, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            if (clip != null && string.Equals(clip.m_Name, clipIdentifier, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }

            if (string.Equals(candidate.Label, clipIdentifier, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private static UiHierarchyTreeRow? FindUiCanvasRow(IReadOnlyList<UiHierarchyTreeRow> rows, string elementId)
    {
        var hasPathId = long.TryParse(elementId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPathId);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (hasPathId && parsedPathId != 0 && row.PathId == parsedPathId)
            {
                return row;
            }

            if (string.Equals(row.HierarchyPath, elementId, StringComparison.OrdinalIgnoreCase))
            {
                return row;
            }
        }

        return null;
    }

    private static Live2DChoiceOption? FindLive2DOption(IReadOnlyList<Live2DChoiceOption> options, string displayName)
    {
        for (var i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i].DisplayName, displayName, StringComparison.OrdinalIgnoreCase))
            {
                return options[i];
            }
        }

        return null;
    }

    private static float[]? CloneFloatArray(float[]? source)
    {
        if (source == null)
        {
            return null;
        }

        var copy = new float[source.Length];
        Array.Copy(source, copy, source.Length);
        return copy;
    }
}
