#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow : IScene3DInteractionHost
{
    private Scene3DInteractionCoordinator? _scene3DInteractionCoordinator;
    private bool _scene3DPickingHooksWired;

    private Scene3DInteractionCoordinator Scene3DInteraction =>
        _scene3DInteractionCoordinator ??= new Scene3DInteractionCoordinator(Scene3D.State, this);

    private AssetItem? _scene3DInspectOverrideTarget
    {
        get => Scene3D.State.InspectOverrideTarget;
        set => Scene3D.State.InspectOverrideTarget = value;
    }

    private void InitializeScene3DPickingHooks()
    {
        if (_scene3DPickingHooksWired)
        {
            return;
        }

        _scene3DPickingHooksWired = true;
        if (GLPreviewControl != null)
        {
            GLPreviewControl.Scene3DObjectPicked += OnScene3DObjectPicked;
            GLPreviewControl.Scene3DResolveTerrainData = (sf, pid) => Scene3DInteraction.ResolveTerrainDataLazy(sf, pid);
            GLPreviewControl.Scene3DResolveMeshForDebug = unique => Scene3DInteraction.ResolveMeshLazy(unique);
            GLPreviewControl.Scene3DBeginLazyResolveScope = BeginScene3DLazyResolveScope;
        }

        var scene = ViewModel.Scene3DPreview;
        scene.FocusInHierarchyRequested += OnScene3DFocusInHierarchyRequested;
        scene.InspectMeshRequested += OnScene3DInspectMeshRequested;
        scene.InspectMaterialRequested += OnScene3DInspectMaterialRequested;
        scene.EditMaterialRequested += OnScene3DEditMaterialRequested;
        scene.EditTransformRequested += OnScene3DEditTransformRequested;
        scene.GizmoSpaceChangedRequested += OnScene3DGizmoSpaceChangedRequested;
        scene.ExportSelectedItemRequested += OnScene3DExportSelectedItemRequested;
        scene.InspectDumpRequested += OnScene3DInspectDumpRequested;
        scene.InspectReferencesRequested += OnScene3DInspectReferencesRequested;
        scene.SelectionCleared += OnScene3DSelectionCleared;
        scene.BrowseCustomWalkAvatarRequested += OnScene3DBrowseCustomWalkAvatarRequested;
        scene.TeleportWalkToSelectedRequested += OnScene3DTeleportWalkToSelectedRequested;
    }

    private void UnwireScene3DPickingHooks()
    {
        if (!_scene3DPickingHooksWired)
        {
            return;
        }

        _scene3DPickingHooksWired = false;
        if (GLPreviewControl != null)
        {
            GLPreviewControl.Scene3DObjectPicked -= OnScene3DObjectPicked;
            GLPreviewControl.Scene3DResolveTerrainData = null;
            GLPreviewControl.Scene3DResolveMeshForDebug = null;
            GLPreviewControl.Scene3DGpuPickAsync = null;
            GLPreviewControl.Scene3DBeginLazyResolveScope = null;
        }

        var scene = ViewModel.Scene3DPreview;
        scene.FocusInHierarchyRequested -= OnScene3DFocusInHierarchyRequested;
        scene.InspectMeshRequested -= OnScene3DInspectMeshRequested;
        scene.InspectMaterialRequested -= OnScene3DInspectMaterialRequested;
        scene.EditMaterialRequested -= OnScene3DEditMaterialRequested;
        scene.EditTransformRequested -= OnScene3DEditTransformRequested;
        scene.GizmoSpaceChangedRequested -= OnScene3DGizmoSpaceChangedRequested;
        scene.ExportSelectedItemRequested -= OnScene3DExportSelectedItemRequested;
        scene.InspectDumpRequested -= OnScene3DInspectDumpRequested;
        scene.InspectReferencesRequested -= OnScene3DInspectReferencesRequested;
        scene.SelectionCleared -= OnScene3DSelectionCleared;
        scene.BrowseCustomWalkAvatarRequested -= OnScene3DBrowseCustomWalkAvatarRequested;
        scene.TeleportWalkToSelectedRequested -= OnScene3DTeleportWalkToSelectedRequested;

        _scene3DCoordinator?.Dispose();
        _scene3DCoordinator = null;
        _scene3DInteractionCoordinator = null;
    }

    private MeshPreviewControl.Scene3DLazyResolveScope BeginScene3DLazyResolveScope(CancellationToken cancellationToken)
    {
        var scoped = Scene3DInteraction.CreateLazyResolveSession(cancellationToken);
        return new MeshPreviewControl.Scene3DLazyResolveScope(
            scoped.ResolveMesh,
            scoped.ResolveTerrainData,
            ownedScope: scoped);
    }

    private void OnScene3DObjectPicked(Scene3DPickHit? hit) => Scene3DInteraction.HandleObjectPicked(hit);
    private void OnScene3DSelectionCleared() => Scene3DInteraction.HandleSelectionCleared();
    private void OnScene3DFocusInHierarchyRequested(Scene3DRenderItem item) => _ = Scene3DInteraction.FocusItemInHierarchyAsync(item);
    private void OnScene3DInspectMeshRequested(Scene3DRenderItem item) => Scene3DInteraction.InspectMesh(item);
    private void OnScene3DInspectMaterialRequested(Scene3DRenderItem item) => _ = Scene3DInteraction.InspectMaterialAsync(item);
    private void OnScene3DEditMaterialRequested(Scene3DRenderItem item) => _ = EditScene3DMaterialAsync(item);
    private void OnScene3DExportSelectedItemRequested(Scene3DRenderItem item) => _ = ExportScene3DSelectedItemAsync(item);
    private void OnScene3DInspectDumpRequested(Scene3DRenderItem item) => _ = Scene3DInteraction.InspectItemInRightTabAsync(item, targetTabIndex: 1);
    private void OnScene3DInspectReferencesRequested(Scene3DRenderItem item) => _ = Scene3DInteraction.InspectItemInRightTabAsync(item, targetTabIndex: 2);
    private void OnScene3DBrowseCustomWalkAvatarRequested() { if (!IsWindowClosingOrClosed) _ = Scene3DInteraction.BrowseCustomWalkAvatarAsync(); }
    private void OnScene3DTeleportWalkToSelectedRequested(Scene3DRenderItem item) => Scene3DInteraction.TeleportWalkToSelected(item);

    private Task EditScene3DMaterialAsync(Scene3DRenderItem item) => Scene3DInteraction.EditMaterialAsync(item);
    private Task ExportScene3DSelectedItemAsync(Scene3DRenderItem item) => Scene3DInteraction.ExportSelectedItemAsync(item);

    internal static string NormalizeScene3DExternalFileName(FileIdentifier? ext) =>
        Scene3DInteractionCoordinator.NormalizeExternalFileName(ext);

    internal Task<AssetItem?> ResolveScene3DMaterialAssetItemAsync(Scene3DRenderItem item) =>
        Scene3DInteraction.ResolveMaterialAssetItemAsync(item);

    internal AssetItem? ResolveScene3DPickedAssetItemForInspection(Scene3DRenderItem item, bool preferScriptComponent = false) =>
        Scene3DInteraction.ResolvePickedAssetItemForInspection(item, preferScriptComponent);

    internal Task<AssetItem?> ResolveScene3DPickedAssetItemForInspectionAsync(Scene3DRenderItem item, bool preferScriptComponent = false) =>
        Scene3DInteraction.ResolvePickedAssetItemForInspectionAsync(item, preferScriptComponent);

    internal AssetItem? ResolveScene3DAssetItem(string? sourceFileName, long pathId, ClassIDType expectedType, string? displayName) =>
        Scene3DInteraction.ResolveAssetItem(sourceFileName, pathId, expectedType, displayName);

    internal Task<AssetItem?> ResolveScene3DAssetItemAsync(string? sourceFileName, long pathId, ClassIDType expectedType, string? displayName) =>
        Scene3DInteraction.ResolveAssetItemAsync(sourceFileName, pathId, expectedType, displayName);

    private AssetHandle? TryFindIndexedHandle(string serializedFileName, long pathId) =>
        Scene3DInteraction.TryFindIndexedHandle(serializedFileName, pathId);

    private AssetItem? FindAssetItemByNameAndType(string assetName, ClassIDType expectedType, string? primaryFileName, string? secondaryFileName) =>
        Scene3DInteraction.FindAssetItemByNameAndType(assetName, expectedType, primaryFileName, secondaryFileName);

    internal Task<(AssetItem? AssetItem, bool IsScene3DTarget, Scene3DRenderItem? PickedItem)> ResolveInspectionTargetForRightTabAsync(bool preferScriptComponent) =>
        Scene3DInteraction.ResolveInspectionTargetForRightTabAsync(preferScriptComponent);

    private (bool Success, string ActualExportFile, string? ErrorMessage) ExportScene3DObjectOnBackgroundThread(
        Scene3DRenderItem item,
        GameObject? resolvedGo,
        Mesh? fallbackMesh,
        string exportFile)
    {
        using var exportMemoryScope = BeginSceneExportMemoryScope();
        using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
        using var textureResolverScope = ModelConverter.PushTextureResolver(ResolveTextureForModelConverter);
        using var compositeBakerScope = PushCompositeAlbedoBakerScope();

        if (resolvedGo != null)
        {
            var seedFiles = resolvedGo.assetsFile != null
                ? new List<SerializedFile> { resolvedGo.assetsFile }
                : new List<SerializedFile>();
            EnsureLocalHierarchyObjectsLoadedForFile(resolvedGo.assetsFile);
            SceneGlbExportService.EnsureGameObjectComponentsLinked(resolvedGo);
            var resolverContext = new SceneExportResolverContext();
            var converter = BuildSplitObjectModelConverter(resolvedGo, clips: null, resolverContext);
            if (converter.MeshList.Count > 0)
            {
                ExportFbx(converter, exportFile);
                resolverContext.Clear();
                exportMemoryScope.ReleaseExportOnlyDependencyFiles(seedFiles);
                return (true, exportFile, null);
            }
            resolverContext.Clear();
            exportMemoryScope.ReleaseExportOnlyDependencyFiles(seedFiles);
        }

        if (fallbackMesh == null && item.MeshPathId != 0 && !string.IsNullOrWhiteSpace(item.MeshSourceFileName))
        {
            var meshItem = ResolveScene3DAssetItem(item.MeshSourceFileName, item.MeshPathId, ClassIDType.Mesh, item.Name);
            if (meshItem != null)
            {
                fallbackMesh = meshItem.Asset as Mesh ?? ResolveAssetForPreview(meshItem) as Mesh;
            }
        }

        if (fallbackMesh != null)
        {
            bool ok = ExportPreviewSingleMeshCore(
                fallbackMesh,
                avatar: null,
                clipArg: null,
                exportFile: exportFile,
                actualExportFile: out string actualExportFile);
            return (ok, actualExportFile, null);
        }

        return (false, exportFile, $"Selected object '{item.Name}' has no exportable mesh geometry.");
    }

    bool IScene3DInteractionHost.IsClosingOrClosed => IsWindowClosingOrClosed;
    AssetsManager IScene3DInteractionHost.AssetsManager => assetsManager;
    Scene3DPreviewViewModel IScene3DInteractionHost.Scene3DPreview => ViewModel.Scene3DPreview;
    SceneHierarchyViewModel IScene3DInteractionHost.SceneHierarchy => SceneHierarchy;
    ExportViewModel IScene3DInteractionHost.ExportState => ExportState;
    ExportOptionsState IScene3DInteractionHost.ExportOptions => exportOptions;
    IDialogService IScene3DInteractionHost.DialogService => ViewModel.DialogService;
    string? IScene3DInteractionHost.LoadFolderPath => appSettings.LoadFolderPath;
    IReadOnlyList<AssetItem> IScene3DInteractionHost.EagerExportableAssets => _eagerExportableAssets;
    IReadOnlyList<GameObjectNode> IScene3DInteractionHost.FallbackSceneTreeNodes => sceneTreeNodes;
    AssetItem? IScene3DInteractionHost.SelectedAssetListItem => AssetListDataGrid.SelectedItem as AssetItem;
    Scene3DShaderAssetSession? IScene3DInteractionHost.ActiveShaderAssetSession => _scene3DShaderAssetSession;
    int IScene3DInteractionHost.IncrementMaterialEditRequestVersion() => ++_scene3DMaterialEditRequestVersion;
    int IScene3DInteractionHost.CurrentMaterialEditRequestVersion => _scene3DMaterialEditRequestVersion;

    void IScene3DInteractionHost.StatusStripUpdate(string text) => StatusStripUpdate(text);
    void IScene3DInteractionHost.LogWarning(string message) => logger.Log(LoggerEvent.Warning, message);
    string? IScene3DInteractionHost.ResolveDiskPath(string serializedFileName) => ResolveSceneDependencyDiskPath(serializedFileName);
    void IScene3DInteractionHost.RemovePendingFileFromProgressiveQueue(string diskPath) => RemovePendingFileFromProgressiveQueue(diskPath);
    AssetStudio.Object? IScene3DInteractionHost.ResolveAssetForPreview(AssetItem item) => ResolveAssetForPreview(item);
    IReadOnlyList<SerializedFile> IScene3DInteractionHost.GetLoadedFilesSnapshot() => GetLoadedFilesSnapshot();
    AssetStudio.Object[] IScene3DInteractionHost.GetSerializedFileObjectsSnapshot(SerializedFile sf) => sf.SnapshotObjects();
    AssetHandle? IScene3DInteractionHost.FindMaterialHandleForPPtr(AssetStudio.Object owner, PPtr<Material> pptr) => FindMaterialHandleForPPtr(owner, pptr);
    List<ResolvedMeshSubMeshMaterial> IScene3DInteractionHost.TryLoadResolvedMeshMaterialsForPreview(Mesh mesh, string? rendererObjectKey) => TryLoadResolvedMeshMaterialsForPreview(mesh, rendererObjectKey);
    void IScene3DInteractionHost.ReleaseWalkMouseLookLock(bool pauseHover) => GLPreviewControl?.ReleaseWalkMouseLookLock(pauseHover);
    bool IScene3DInteractionHost.TeleportWalkAvatarToItem(Scene3DRenderItem item) => GLPreviewControl?.TeleportWalkAvatarToItem(item) == true;
    void IScene3DInteractionHost.SelectSingleAssetMaterialSlot(int slotIndex)
    {
        if (MeshMaterialSelector != null && (uint)slotIndex < (uint)meshMaterialPreviewSlots.Count)
        {
            var prevUpdating = updatingMeshMaterialControls;
            updatingMeshMaterialControls = true;
            try
            {
                MeshMaterialSelector.SelectedIndex = slotIndex;
                MeshPreview.SelectedMaterialSlot = meshMaterialPreviewSlots[slotIndex];
            }
            finally
            {
                updatingMeshMaterialControls = prevUpdating;
            }
            UpdateMeshMaterialControlValues();
        }
    }
    void IScene3DInteractionHost.SetViewportSelectedItemIndex(int itemIndex) => GLPreviewControl?.SetSelectedScene3DItemIndex(itemIndex);
    void IScene3DInteractionHost.FocusCameraOnScene3DItem(Scene3DRenderItem item) => GLPreviewControl?.FocusCameraOnScene3DItem(item);
    void IScene3DInteractionHost.SelectSceneTreeNodeInView(GameObjectNode node)
    {
        if (SceneTreeView == null) return;
        var prevSuppress = _suppressSceneTreeSelectionChanged;
        _suppressSceneTreeSelectionChanged = true;
        try
        {
            SceneTreeView.SelectedItem = node;
            SceneTreeView.ScrollIntoView(node);
        }
        finally
        {
            _suppressSceneTreeSelectionChanged = prevSuppress;
        }
    }
    void IScene3DInteractionHost.ActivateScenesLeftTab() { if (LeftTabControl != null && LeftTabControl.SelectedIndex != 0) LeftTabControl.SelectedIndex = 0; }
    Task IScene3DInteractionHost.ExpandLazySceneNodeAsync(GameObjectNode lazyRoot) => ExpandLazySceneNodeAsync(lazyRoot);
    void IScene3DInteractionHost.RetargetOpenTransformEditor(Scene3DRenderItem item) => RetargetOpenTransformEditor(item);
    void IScene3DInteractionHost.RetargetOpenMaterialEditor(Scene3DRenderItem item) => RetargetOpenMaterialEditor(item);
    Task IScene3DInteractionHost.NavigateToReferencedAssetAsync(AssetReferenceItem reference) => NavigateToReferencedAssetCommandHandlerAsync(reference);
    Task IScene3DInteractionHost.EditMaterialAssetItemAsync(AssetItem materialItem) => EditMaterialAssetItemAsync(materialItem);
    async Task IScene3DInteractionHost.ActivateRightInspectionTabAsync(int targetTabIndex)
    {
        if (RightTabControl != null && RightTabControl.SelectedIndex != targetTabIndex)
        {
            RightTabControl.SelectedIndex = targetTabIndex;
        }
        else if (targetTabIndex == 1)
        {
            await UpdateDumpForSelectedAsset();
        }
        else if (targetTabIndex == 2)
        {
            await UpdateReferencesForActiveSelectionAsync();
        }
    }
    Task<string?> IScene3DInteractionHost.PickSaveModelDialogAsync(string title, string defaultFileName) => PickSaveModelDialogAsync(title, defaultFileName);
    void IScene3DInteractionHost.SaveExportFolder(string folder) => SaveExportFolder(folder);
    void IScene3DInteractionHost.OpenFolder(string folder) => OpenFolder(folder);
    (bool Success, string ActualExportFile, string? ErrorMessage) IScene3DInteractionHost.ExportSelectedObjectOnBackgroundThread(
        Scene3DRenderItem item, GameObject? resolvedGo, Mesh? fallbackMesh, string exportFile) =>
        ExportScene3DObjectOnBackgroundThread(item, resolvedGo, fallbackMesh, exportFile);
}
