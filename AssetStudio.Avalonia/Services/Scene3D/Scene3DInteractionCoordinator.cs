#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal interface IScene3DInteractionHost
{
    bool IsClosingOrClosed { get; }
    AssetsManager AssetsManager { get; }
    Scene3DPreviewViewModel Scene3DPreview { get; }
    SceneHierarchyViewModel SceneHierarchy { get; }
    ExportViewModel ExportState { get; }
    ExportOptionsState ExportOptions { get; }
    IDialogService DialogService { get; }
    string? LoadFolderPath { get; }
    IReadOnlyList<AssetItem> EagerExportableAssets { get; }
    IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes { get; }
    AssetItem? SelectedAssetListItem { get; }
    Scene3DShaderAssetSession? ActiveShaderAssetSession { get; }
    int IncrementMaterialEditRequestVersion();
    int CurrentMaterialEditRequestVersion { get; }

    void StatusStripUpdate(string text);
    void LogWarning(string message);
    string? ResolveDiskPath(string serializedFileName);
    void RemovePendingFileFromProgressiveQueue(string diskPath);
    AssetStudio.Object? ResolveAssetForPreview(AssetItem item);
    IReadOnlyList<SerializedFile> GetLoadedFilesSnapshot();
    AssetStudio.Object[] GetSerializedFileObjectsSnapshot(SerializedFile sf);
    AssetHandle? FindMaterialHandleForPPtr(AssetStudio.Object owner, PPtr<Material> pptr);
    List<ResolvedMeshSubMeshMaterial> TryLoadResolvedMeshMaterialsForPreview(Mesh mesh, string? rendererObjectKey);

    void ReleaseWalkMouseLookLock(bool pauseHover);
    bool TeleportWalkAvatarToItem(Scene3DRenderItem item);
    void SelectSingleAssetMaterialSlot(int slotIndex);
    void SetViewportSelectedItemIndex(int itemIndex);
    void FocusCameraOnScene3DItem(Scene3DRenderItem item);
    void SelectSceneTreeNodeInView(GameObjectNode node);
    void ActivateScenesLeftTab();
    Task ExpandLazySceneNodeAsync(GameObjectNode lazyRoot);
    void RetargetOpenTransformEditor(Scene3DRenderItem item);
    void RetargetOpenMaterialEditor(Scene3DRenderItem item);
    Task NavigateToReferencedAssetAsync(AssetReferenceItem reference);
    Task EditMaterialAssetItemAsync(AssetItem materialItem);
    Task ActivateRightInspectionTabAsync(int targetTabIndex);

    Task<string?> PickSaveModelDialogAsync(string title, string defaultFileName);
    void SaveExportFolder(string folder);
    void OpenFolder(string folder);
    (bool Success, string ActualExportFile, string? ErrorMessage) ExportSelectedObjectOnBackgroundThread(
        Scene3DRenderItem item,
        GameObject? resolvedGo,
        Mesh? fallbackMesh,
        string exportFile);
}

internal sealed class Scene3DInteractionCoordinator
{
    private readonly Scene3DSessionState _state;
    private readonly IScene3DInteractionHost _host;

    public Scene3DInteractionCoordinator(Scene3DSessionState state, IScene3DInteractionHost host)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(host);
        _state = state;
        _host = host;
    }

    public Scene3DScopedLazyResolveSession CreateLazyResolveSession(CancellationToken cancellationToken) =>
        new(
            _host.AssetsManager,
            _host.ResolveDiskPath,
            () => _host.ActiveShaderAssetSession,
            ResolveMeshFromLoadedFilesThreadSafe,
            ResolveTerrainDataFromLoadedFilesThreadSafe,
            cancellationToken);

    public TerrainData? ResolveTerrainDataFromLoadedFilesThreadSafe(string sourceFileName, long pathId)
    {
        if (string.IsNullOrWhiteSpace(sourceFileName) || pathId == 0) return null;

        SerializedFile[] snapshot;
        lock (_host.AssetsManager.loadLock)
        {
            snapshot = _host.AssetsManager.assetsFileList.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            var sf = snapshot[i];
            if (sf == null || !string.Equals(sf.fileName, sourceFileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(pathId, out var obj) && obj is TerrainData td)
            {
                return td;
            }
        }

        return null;
    }

    public Mesh? ResolveMeshFromLoadedFilesThreadSafe(Scene3DUniqueMesh unique)
    {
        if (unique == null || string.IsNullOrWhiteSpace(unique.MeshSourceFileName) || unique.MeshPathId == 0) return null;

        SerializedFile[] snapshot;
        lock (_host.AssetsManager.loadLock)
        {
            snapshot = _host.AssetsManager.assetsFileList.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            var sf = snapshot[i];
            if (sf == null || !string.Equals(sf.fileName, unique.MeshSourceFileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(unique.MeshPathId, out var obj) && obj is Mesh mesh)
            {
                return mesh;
            }
        }

        return null;
    }

    public TerrainData? ResolveTerrainDataLazy(string sourceFileName, long pathId)
    {
        if (string.IsNullOrWhiteSpace(sourceFileName) || pathId == 0) return null;

        var session = _host.ActiveShaderAssetSession;
        if (session != null && !session.IsDisposed)
        {
            var resolved = session.TryReadTerrainDataEphemeral(sourceFileName, originalPath: null, pathId, CancellationToken.None);
            if (resolved != null) return resolved;
        }

        var inMemory = ResolveTerrainDataFromLoadedFilesThreadSafe(sourceFileName, pathId);
        if (inMemory != null) return inMemory;

        if ((session == null || session.IsDisposed) && _host.AssetsManager.LazyLoading)
        {
            using var ephemeralSession = new Scene3DShaderAssetSession(
                _host.AssetsManager, _host.ResolveDiskPath, maxOpenBundles: 4, maxOpenBundleBytes: 64L * 1024 * 1024)
            {
                ReferrerOriginalPath = _host.Scene3DPreview.ActiveSourcePath
            };
            return ephemeralSession.TryReadTerrainDataEphemeral(sourceFileName, originalPath: null, pathId, CancellationToken.None);
        }

        return null;
    }

    public Mesh? ResolveMeshLazy(Scene3DUniqueMesh unique)
    {
        if (unique == null) return null;
        if (unique.SourceMesh != null) return unique.SourceMesh;
        if (unique.TerrainPatch != null || string.IsNullOrWhiteSpace(unique.MeshSourceFileName) || unique.MeshPathId == 0) return null;

        var session = _host.ActiveShaderAssetSession;
        if (session != null && !session.IsDisposed)
        {
            var resolved = session.TryReadMeshEphemeral(unique, CancellationToken.None);
            if (resolved != null) return resolved;
        }

        var inMemory = ResolveMeshFromLoadedFilesThreadSafe(unique);
        if (inMemory != null) return inMemory;

        if ((session == null || session.IsDisposed) && _host.AssetsManager.LazyLoading)
        {
            using var ephemeralSession = new Scene3DShaderAssetSession(
                _host.AssetsManager, _host.ResolveDiskPath, maxOpenBundles: 4, maxOpenBundleBytes: 64L * 1024 * 1024)
            {
                ReferrerOriginalPath = _host.Scene3DPreview.ActiveSourcePath
            };
            return ephemeralSession.TryReadMeshEphemeral(unique, CancellationToken.None);
        }

        return null;
    }

    public void TeleportWalkToSelected(Scene3DRenderItem? item)
    {
        if (_host.IsClosingOrClosed || item == null) return;
        if (_host.TeleportWalkAvatarToItem(item))
        {
            _host.StatusStripUpdate($"Teleported Walk avatar to '{item.Name}'.");
        }
    }

    public async Task BrowseCustomWalkAvatarAsync()
    {
        _host.ReleaseWalkMouseLookLock(pauseHover: false);
        try
        {
            var files = await _host.DialogService.PickOpenFilesAsync(new FilePickerRequest(
                title: "Select Custom Walk Avatar (.glb)",
                allowMultiple: false,
                suggestedStartDirectory: _host.LoadFolderPath,
                fileTypeFilters: [new FileTypeFilterSpec("glTF Binary (.glb)", "*.glb")]));

            if (_host.IsClosingOrClosed) return;

            if (files == null || files.Count == 0 || string.IsNullOrWhiteSpace(files[0]))
            {
                _host.Scene3DPreview.ResetCustomWalkAvatarSelectionIfEmpty();
                return;
            }

            string pickedPath = files[0];
            _host.Scene3DPreview.ApplyCustomWalkAvatarPath(pickedPath);
            _host.StatusStripUpdate($"Walk avatar set to: {Path.GetFileName(pickedPath)}");
        }
        catch (Exception ex)
        {
            if (!_host.IsClosingOrClosed)
            {
                _host.Scene3DPreview.ReportCustomWalkAvatarLoadFailed(ex.Message);
                _host.StatusStripUpdate($"Failed to select custom walk avatar: {ex.Message}");
            }
        }
    }

    public void HandleObjectPicked(Scene3DPickHit? hit)
    {
        if (_host.IsClosingOrClosed) return;

        if (!_host.Scene3DPreview.IsSceneModeActive)
        {
            if (hit == null) return;
            _host.SelectSingleAssetMaterialSlot(hit.Item.Index);
            var singleBadge = Scene3DPreviewViewModel.FormatShadingModeBadge(hit.Item.ShadingMode);
            var singleMatPart = !string.IsNullOrWhiteSpace(hit.Item.MaterialName)
                ? $" | Material: {hit.Item.MaterialName}"
                : string.Empty;
            _host.StatusStripUpdate($"Selected part: {hit.Item.Name} [{singleBadge}]{singleMatPart}");
            return;
        }

        _state.InspectOverrideTarget = null;
        _host.Scene3DPreview.SelectPickedItem(hit);
        if (hit == null)
        {
            _host.StatusStripUpdate("Cleared 3D scene selection.");
            return;
        }

        _host.RetargetOpenTransformEditor(hit.Item);
        _host.RetargetOpenMaterialEditor(hit.Item);

        var badge = _host.Scene3DPreview.SelectedItemShadingModeBadge;
        var matPart = !string.IsNullOrWhiteSpace(hit.Item.MaterialName)
            ? $" | Material: {hit.Item.MaterialName}"
            : string.Empty;
        _host.StatusStripUpdate(string.Create(
            CultureInfo.InvariantCulture,
            $"Selected 3D object: {hit.Item.Name} [{badge}]{matPart} ({hit.Distance:F1}m)"));

        if (!hit.Item.IsCollider
            && string.IsNullOrWhiteSpace(hit.Item.MaterialName)
            && (hit.Item.MaterialPathId != 0 || hit.Item.GameObjectPathId != 0 || hit.Item.MeshPathId != 0))
        {
            _ = HydratePickedItemMaterialSummaryAsync(hit.Item);
        }
    }

    public async Task HydratePickedItemMaterialSummaryAsync(Scene3DRenderItem item)
    {
        try
        {
            var resolved = await ResolveMaterialAssetItemAsync(item);
            if (_host.IsClosingOrClosed || resolved == null) return;

            string? shaderName = null;
            if (resolved.Asset is Material mat && mat.m_Shader != null && mat.m_Shader.TryGet(out var sh) && sh != null)
            {
                shaderName = !string.IsNullOrWhiteSpace(sh.m_ParsedForm?.m_Name) ? sh.m_ParsedForm!.m_Name : sh.m_Name;
            }

            _host.Scene3DPreview.UpdateSelectedItemResolvedMaterial(item, resolved.Name, shaderName);
        }
        catch
        {
        }
    }

    public void HandleSelectionCleared()
    {
        if (_host.IsClosingOrClosed) return;
        _state.InspectOverrideTarget = null;
        _host.SetViewportSelectedItemIndex(-1);
    }

    public async Task FocusItemInHierarchyAsync(Scene3DRenderItem item)
    {
        if (_host.IsClosingOrClosed || item == null) return;

        _host.SceneHierarchy.SetActiveMode(SceneHierarchyViewMode.Scenes);
        _host.ActivateScenesLeftTab();

        var roots = _host.SceneHierarchy.Nodes.Count > 0
            ? (IReadOnlyList<GameObjectNode>)_host.SceneHierarchy.Nodes
            : _host.FallbackSceneTreeNodes;

        var matched = FindMatchingSceneTreeNode(roots, item);
        if (matched == null && roots.Count > 0)
        {
            var candidateLazyRoot = FindMatchingLazySceneRoot(roots, item, _host.Scene3DPreview.SceneTitle);
            if (candidateLazyRoot != null && candidateLazyRoot.IsLazySceneRoot && !candidateLazyRoot.IsSceneLoaded)
            {
                candidateLazyRoot.IsExpanded = true;
                await _host.ExpandLazySceneNodeAsync(candidateLazyRoot);
                if (_host.IsClosingOrClosed) return;

                roots = _host.SceneHierarchy.Nodes.Count > 0
                    ? (IReadOnlyList<GameObjectNode>)_host.SceneHierarchy.Nodes
                    : _host.FallbackSceneTreeNodes;
                matched = FindMatchingSceneTreeNode(roots, item);
            }
        }

        if (matched == null)
        {
            _host.StatusStripUpdate($"GameObject '{item.Name}' (PathID: {item.GameObjectPathId}) was not found in the loaded Scene Hierarchy.");
            return;
        }

        _host.SceneHierarchy.SelectNode(matched, expandAncestors: true);
        _host.FocusCameraOnScene3DItem(item);
        _host.SelectSceneTreeNodeInView(matched);
        _host.StatusStripUpdate($"Focused '{matched.Name}' in Scene Hierarchy.");
    }

    public void InspectMesh(Scene3DRenderItem? item)
    {
        if (_host.IsClosingOrClosed || item == null) return;
        var reference = BuildAssetReferenceForTarget(
            item.MeshSourceFileName, item.MeshPathId, ClassIDType.Mesh, "Mesh", item.Name, "Scene3D Pick");
        if (reference == null)
        {
            _host.StatusStripUpdate($"Mesh asset reference is unavailable for '{item.Name}'.");
            return;
        }

        _ = _host.NavigateToReferencedAssetAsync(reference);
    }

    public async Task InspectMaterialAsync(Scene3DRenderItem? item)
    {
        if (_host.IsClosingOrClosed || item == null) return;

        var reference = BuildAssetReferenceForTarget(
            item.MaterialSourceFileName, item.MaterialPathId, ClassIDType.Material, "Material",
            string.IsNullOrWhiteSpace(item.MaterialName) ? item.Name : item.MaterialName, "Scene3D Pick");
        if (reference == null)
        {
            var resolvedMat = await ResolveMaterialAssetItemAsync(item);
            if (_host.IsClosingOrClosed) return;
            if (resolvedMat != null)
            {
                string sfName = resolvedMat.SourceFile?.fileName ?? resolvedMat.Handle?.SerializedFileName ?? string.Empty;
                reference = BuildAssetReferenceForTarget(
                    sfName, resolvedMat.PathID, ClassIDType.Material, "Material", resolvedMat.Name, "Scene3D Pick");
            }
        }

        if (reference == null)
        {
            _host.StatusStripUpdate($"Material asset reference is unavailable for '{item.Name}'.");
            return;
        }

        await _host.NavigateToReferencedAssetAsync(reference);
    }

    public async Task EditMaterialAsync(Scene3DRenderItem? item)
    {
        if (_host.IsClosingOrClosed || item == null) return;

        var matDisplayName = string.IsNullOrWhiteSpace(item.MaterialName) ? item.Name : item.MaterialName;
        _host.StatusStripUpdate($"Resolving Material '{matDisplayName}'...");

        int requestVersion = _host.IncrementMaterialEditRequestVersion();
        var materialItem = await ResolveMaterialAssetItemAsync(item);
        if (_host.IsClosingOrClosed || requestVersion != _host.CurrentMaterialEditRequestVersion)
        {
            return;
        }

        if (materialItem == null)
        {
            var msg = $"Could not locate Material '{matDisplayName}' in the loaded files, project index, or on disk for editing.";
            _host.StatusStripUpdate(msg);
            await _host.DialogService.ShowMessageAsync("Edit Material", msg);
            return;
        }

        await _host.EditMaterialAssetItemAsync(materialItem);
    }

    public async Task InspectItemInRightTabAsync(Scene3DRenderItem? item, int targetTabIndex)
    {
        if (_host.IsClosingOrClosed || item == null) return;

        string tabLabel = targetTabIndex == 1 ? "Dump" : "References";
        _host.StatusStripUpdate($"Resolving '{item.Name}' for {tabLabel}...");

        var resolvedTarget = await ResolvePickedAssetItemForInspectionAsync(item);
        if (_host.IsClosingOrClosed || !_host.Scene3DPreview.IsSceneModeActive) return;

        if (resolvedTarget == null)
        {
            _host.StatusStripUpdate($"Could not resolve an inspectable asset for '{item.Name}'.");
            return;
        }

        _state.InspectOverrideTarget = resolvedTarget;
        await _host.ActivateRightInspectionTabAsync(targetTabIndex);
        _host.StatusStripUpdate($"Inspecting {tabLabel} for {resolvedTarget.DisplayType}: {resolvedTarget.Name} (return to Preview tab to resume 3D scene).");
    }

    public async Task ExportSelectedItemAsync(Scene3DRenderItem? item)
    {
        if (_host.IsClosingOrClosed || item == null || _host.ExportState.IsExporting) return;

        string safeBaseName = AssetExportHelper.FixFileName(
            string.IsNullOrWhiteSpace(item.Name) ? $"SceneObject_{item.GameObjectPathId}" : item.Name);
        if (string.IsNullOrWhiteSpace(safeBaseName)) safeBaseName = "SceneObject";

        string ext = ModelExporter.GetModelFileExtension(_host.ExportOptions.ModelFormat);
        var exportFile = await _host.PickSaveModelDialogAsync("Export Selected 3D Object", safeBaseName + ext);
        if (string.IsNullOrWhiteSpace(exportFile)) return;

        var exportFolder = Path.GetDirectoryName(exportFile);
        if (!string.IsNullOrEmpty(exportFolder)) _host.SaveExportFolder(exportFolder);

        _host.ExportState.BeginExport(ExportOperationMode.Animator, 100, exportFolder, $"Exporting '{item.Name}' -> {Path.GetFileName(exportFile)}...");
        _host.StatusStripUpdate($"Resolving '{item.Name}' for export...");

        bool success = false;
        string actualExportFile = exportFile;
        string? errorMessage = null;

        try
        {
            var (resolvedGo, fallbackMesh) = await ResolveExportTargetsAsync(item);
            if (resolvedGo == null && fallbackMesh == null)
            {
                errorMessage = $"Could not locate GameObject or Mesh for '{item.Name}' to export.";
            }
            else
            {
                _host.ExportState.ReportStageProgress(30, $"Converting '{item.Name}' to {Path.GetExtension(exportFile).ToUpperInvariant()}...");
                (success, actualExportFile, errorMessage) = await Task.Run(() =>
                    _host.ExportSelectedObjectOnBackgroundThread(item, resolvedGo, fallbackMesh, exportFile));
            }
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            Logger.Error($"Scene 3D selected object export failed for '{item.Name}'", ex);
        }

        await FinalizeSelectedItemExportAsync(item, exportFolder, actualExportFile, success, errorMessage);
    }

    private async Task<(GameObject? Go, Mesh? Mesh)> ResolveExportTargetsAsync(Scene3DRenderItem item)
    {
        GameObject? resolvedGo = null;
        if (item.GameObjectPathId != 0 && !string.IsNullOrWhiteSpace(item.SourceFileName))
        {
            var goItem = await ResolveAssetItemAsync(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
            if (goItem != null)
            {
                resolvedGo = goItem.Asset as GameObject ?? await Task.Run(() => _host.ResolveAssetForPreview(goItem)) as GameObject;
            }
        }

        Mesh? fallbackMesh = null;
        if (resolvedGo == null && item.MeshPathId != 0 && !string.IsNullOrWhiteSpace(item.MeshSourceFileName))
        {
            var meshItem = await ResolveAssetItemAsync(item.MeshSourceFileName, item.MeshPathId, ClassIDType.Mesh, item.Name);
            if (meshItem != null)
            {
                fallbackMesh = meshItem.Asset as Mesh ?? await Task.Run(() => _host.ResolveAssetForPreview(meshItem)) as Mesh;
            }
        }

        return (resolvedGo, fallbackMesh);
    }

    private async Task FinalizeSelectedItemExportAsync(
        Scene3DRenderItem item,
        string? exportFolder,
        string actualExportFile,
        bool success,
        string? errorMessage)
    {
        if (success)
        {
            string status = $"Finished exporting selected 3D object: {Path.GetFileName(actualExportFile)}";
            _host.ExportState.ReportStageProgress(100, status);
            _host.ExportState.Complete(1, statusText: status);
            _host.StatusStripUpdate(status);
            if (_host.ExportOptions.OpenAfterExport && !string.IsNullOrEmpty(exportFolder))
            {
                _host.OpenFolder(exportFolder);
            }
        }
        else
        {
            string status = errorMessage ?? $"Could not export selected 3D object '{item.Name}'.";
            _host.ExportState.Fail(status);
            _host.StatusStripUpdate(status);
            await _host.DialogService.ShowErrorAsync("Export Selected 3D Object Failed", status);
        }
    }

    public async Task<AssetItem?> ResolveMaterialAssetItemAsync(Scene3DRenderItem item)
    {
        if (item == null || item.IsCollider) return null;

        string matName = string.IsNullOrWhiteSpace(item.MaterialName) ? item.Name : item.MaterialName;
        var direct = await ResolveMaterialDirectOrByNameAsync(item, matName);
        if (direct != null) return direct;

        var fromGo = await ResolveMaterialViaGameObjectRendererAsync(item, matName);
        if (fromGo != null) return fromGo;

        return await ResolveMaterialViaMeshCacheAsync(item);
    }

    private async Task<AssetItem?> ResolveMaterialDirectOrByNameAsync(Scene3DRenderItem item, string matName)
    {
        var resolved = await ResolveAssetItemAsync(item.MaterialSourceFileName, item.MaterialPathId, ClassIDType.Material, matName);
        if (resolved != null) return resolved;

        if (item.MaterialPathId != 0
            && !string.IsNullOrWhiteSpace(item.SourceFileName)
            && !string.Equals(item.SourceFileName, item.MaterialSourceFileName, StringComparison.OrdinalIgnoreCase))
        {
            resolved = await ResolveAssetItemAsync(item.SourceFileName, item.MaterialPathId, ClassIDType.Material, matName);
            if (resolved != null) return resolved;
        }

        if (!string.IsNullOrWhiteSpace(item.MaterialName))
        {
            return FindAssetItemByNameAndType(item.MaterialName, ClassIDType.Material, item.MaterialSourceFileName, item.SourceFileName);
        }

        return null;
    }

    private async Task<AssetItem?> ResolveMaterialViaGameObjectRendererAsync(Scene3DRenderItem item, string matName)
    {
        if (item.GameObjectPathId == 0 || string.IsNullOrWhiteSpace(item.SourceFileName)) return null;

        var goItem = await ResolveAssetItemAsync(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        if (goItem == null) return null;

        var go = goItem.Asset as GameObject ?? await Task.Run(() => _host.ResolveAssetForPreview(goItem)) as GameObject;
        if (go == null) return null;

        SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
        Renderer? renderer = FindPrimaryRenderer(go);
        if (renderer?.m_Materials == null) return null;

        for (int m = 0; m < renderer.m_Materials.Length; m++)
        {
            var matPtr = renderer.m_Materials[m];
            if (matPtr == null || matPtr.IsNull) continue;
            if (matPtr.TryGet(out var loadedMat) && loadedMat != null)
            {
                return CreateAssetItemFromLoadedObject(loadedMat, loadedMat.m_Name ?? matName);
            }

            var matHandle = _host.FindMaterialHandleForPPtr(renderer, matPtr);
            if (matHandle != null) return WrapHandleAsAssetItem(matHandle, matHandle.Name);

            string? targetFile = ResolveMaterialPPtrFileName(renderer, matPtr);
            if (!string.IsNullOrWhiteSpace(targetFile))
            {
                var resolved = await ResolveAssetItemAsync(targetFile, matPtr.m_PathID, ClassIDType.Material, matName);
                if (resolved != null) return resolved;
            }
        }

        return null;
    }

    private static Renderer? FindPrimaryRenderer(GameObject go)
    {
        Renderer? renderer = go.m_MeshRenderer ?? (Renderer?)go.m_SkinnedMeshRenderer;
        if (renderer == null && go.m_Components != null)
        {
            for (int c = 0; c < go.m_Components.Length; c++)
            {
                if (go.m_Components[c].TryGet(out var comp) && comp is Renderer foundRenderer)
                {
                    return foundRenderer;
                }
            }
        }
        return renderer;
    }

    private static string? ResolveMaterialPPtrFileName(Renderer renderer, PPtr<Material> matPtr)
    {
        if (matPtr.m_FileID == 0)
        {
            return renderer.assetsFile?.fileName;
        }
        if (matPtr.m_FileID > 0
            && renderer.assetsFile?.m_Externals != null
            && matPtr.m_FileID - 1 < renderer.assetsFile.m_Externals.Count)
        {
            return NormalizeExternalFileName(renderer.assetsFile.m_Externals[matPtr.m_FileID - 1]);
        }
        return null;
    }

    private async Task<AssetItem?> ResolveMaterialViaMeshCacheAsync(Scene3DRenderItem item)
    {
        if (item.MeshPathId == 0 || string.IsNullOrWhiteSpace(item.MeshSourceFileName)) return null;

        var meshItem = await ResolveAssetItemAsync(item.MeshSourceFileName, item.MeshPathId, ClassIDType.Mesh, item.Name);
        if (meshItem == null) return null;

        var mesh = meshItem.Asset as Mesh ?? await Task.Run(() => _host.ResolveAssetForPreview(meshItem)) as Mesh;
        if (mesh == null) return null;

        var resolvedSlots = _host.TryLoadResolvedMeshMaterialsForPreview(mesh, null);
        for (int s = 0; s < resolvedSlots.Count; s++)
        {
            var slot = resolvedSlots[s];
            if (Scene3DSceneBuilder.TrySplitAssetUniqueId(slot.MaterialAssetId, out var slotMatSf, out var slotMatPid))
            {
                var resolved = await ResolveAssetItemAsync(slotMatSf, slotMatPid, ClassIDType.Material, slot.MaterialName);
                if (resolved != null) return resolved;
            }
        }
        return null;
    }

    public AssetItem? ResolvePickedAssetItemForInspection(Scene3DRenderItem item, bool preferScriptComponent = false)
    {
        if (item == null) return null;

        var goItem = ResolveAssetItem(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        if (goItem != null)
        {
            return preferScriptComponent ? (TryResolveAttachedMonoBehaviourAssetItem(goItem) ?? goItem) : goItem;
        }

        if (!item.IsCollider)
        {
            var matItem = ResolveAssetItem(
                item.MaterialSourceFileName, item.MaterialPathId, ClassIDType.Material,
                string.IsNullOrWhiteSpace(item.MaterialName) ? item.Name : item.MaterialName);
            if (matItem != null) return matItem;

            return ResolveAssetItem(item.MeshSourceFileName, item.MeshPathId, ClassIDType.Mesh, item.Name);
        }

        return null;
    }

    public async Task<AssetItem?> ResolvePickedAssetItemForInspectionAsync(Scene3DRenderItem item, bool preferScriptComponent = false)
    {
        if (item == null) return null;

        var goItem = await ResolveAssetItemAsync(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        if (goItem != null)
        {
            return preferScriptComponent ? (TryResolveAttachedMonoBehaviourAssetItem(goItem) ?? goItem) : goItem;
        }

        if (!item.IsCollider)
        {
            var matItem = await ResolveMaterialAssetItemAsync(item);
            if (matItem != null) return matItem;

            return await ResolveAssetItemAsync(item.MeshSourceFileName, item.MeshPathId, ClassIDType.Mesh, item.Name);
        }

        return null;
    }

    public static string NormalizeExternalFileName(FileIdentifier? ext)
    {
        if (ext == null) return string.Empty;

        string normalized = AssetIndexArena.NormalizeSerializedFileName(ext.fileName);
        return !string.IsNullOrWhiteSpace(normalized)
            ? normalized
            : AssetIndexArena.NormalizeSerializedFileName(ext.pathName);
    }

    public AssetItem? ResolveAssetItem(
        string? sourceFileName,
        long pathId,
        ClassIDType expectedType,
        string? displayName)
    {
        string normalizedSfName = AssetIndexArena.NormalizeSerializedFileName(sourceFileName);
        string sfName = !string.IsNullOrWhiteSpace(normalizedSfName) ? normalizedSfName : (sourceFileName ?? string.Empty);
        string fallbackName = displayName ?? string.Empty;

        var fromLoaded = TryResolveFromLoadedSerializedFile(sfName, pathId, expectedType, fallbackName);
        if (fromLoaded != null) return fromLoaded;

        if (!string.IsNullOrWhiteSpace(sfName) && pathId != 0)
        {
            var indexedHandle = TryFindIndexedHandle(sfName, pathId);
            if (indexedHandle != null && (expectedType == ClassIDType.UnknownType || indexedHandle.Type == expectedType))
            {
                return WrapHandleAsAssetItem(indexedHandle, fallbackName);
            }
        }

        var fromEager = TryResolveFromEagerAssets(sfName, pathId, expectedType);
        if (fromEager != null) return fromEager;

        if (pathId == 0 && !string.IsNullOrWhiteSpace(fallbackName) && expectedType != ClassIDType.UnknownType)
        {
            return FindAssetItemByNameAndType(fallbackName, expectedType, sfName, null);
        }

        return null;
    }

    private AssetItem? TryResolveFromLoadedSerializedFile(
        string sfName,
        long pathId,
        ClassIDType expectedType,
        string fallbackName)
    {
        if (string.IsNullOrWhiteSpace(sfName) || pathId == 0)
        {
            return null;
        }

        SerializedFile? loadedSf = null;
        string? activePath = _host.Scene3DPreview.ActiveSourcePath;
        if (!string.IsNullOrEmpty(activePath))
        {
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            lock (_host.AssetsManager.loadLock)
            {
                var files = _host.AssetsManager.assetsFileList;
                for (int i = 0; i < files.Count; i++)
                {
                    var file = files[i];
                    if (file == null
                        || !string.Equals(file.fileName, sfName, StringComparison.OrdinalIgnoreCase)
                        || !UnityPlayerScope.IsSamePlayer(activePath, file.originalPath))
                    {
                        continue;
                    }

                    if (loadedSf != null && !string.Equals(loadedSf.originalPath, file.originalPath, pathComparison))
                    {
                        loadedSf = null;
                        break;
                    }
                    loadedSf = file;
                }
            }
        }
        else if (!_host.AssetsManager.TryFindSerializedFile(sfName, null, out loadedSf))
        {
            return null;
        }

        if (loadedSf == null)
        {
            return null;
        }

        if (loadedSf.TryGetObject(pathId, out var loadedObj)
            && loadedObj != null
            && (expectedType == ClassIDType.UnknownType || loadedObj.type == expectedType))
        {
            return CreateAssetItemFromLoadedObject(loadedObj, fallbackName);
        }

        if (loadedSf.ObjectInfoDic != null
            && loadedSf.ObjectInfoDic.TryGetValue(pathId, out var objInfo)
            && objInfo != null
            && (expectedType == ClassIDType.UnknownType || (ClassIDType)objInfo.classID == expectedType))
        {
            var handleFromLoaded = TryFindIndexedHandle(loadedSf.fileName, pathId)
                ?? new AssetHandle
                {
                    SourceFile = loadedSf,
                    SerializedFileName = loadedSf.fileName ?? sfName,
                    OriginalPath = !string.IsNullOrWhiteSpace(loadedSf.originalPath)
                        ? loadedSf.originalPath
                        : (!string.IsNullOrWhiteSpace(loadedSf.fullName)
                            ? loadedSf.fullName
                            : (_host.ResolveDiskPath(loadedSf.fileName ?? sfName) ?? string.Empty)),
                    PathID = pathId,
                    ByteStart = objInfo.byteStart,
                    ByteSize = objInfo.byteSize,
                    Type = (ClassIDType)objInfo.classID,
                    Name = fallbackName,
                    UniqueID = $"{loadedSf.fileName ?? sfName}#{pathId}"
                };
            handleFromLoaded.SourceFile ??= loadedSf;
            return WrapHandleAsAssetItem(handleFromLoaded, fallbackName);
        }

        return null;
    }

    private AssetItem? TryResolveFromEagerAssets(string sfName, long pathId, ClassIDType expectedType)
    {
        if (pathId == 0) return null;
        var eager = _host.EagerExportableAssets;
        AssetItem? pathIdFallback = null;
        for (int i = 0; i < eager.Count; i++)
        {
            var candidate = eager[i];
            if (candidate.PathID != pathId) continue;
            if (_host.Scene3DPreview.ActiveSourcePath is { } source
                && !UnityPlayerScope.IsSamePlayer(source, candidate.SourceFile?.originalPath ?? candidate.Handle?.OriginalPath)) continue;
            if (expectedType != ClassIDType.UnknownType && candidate.Type != expectedType) continue;

            string candidateSf = candidate.SourceFile?.fileName ?? candidate.Handle?.SerializedFileName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(sfName) || string.Equals(candidateSf, sfName, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
            pathIdFallback ??= candidate;
        }

        return string.IsNullOrWhiteSpace(sfName) ? pathIdFallback : null;
    }

    public async Task<AssetItem?> ResolveAssetItemAsync(
        string? sourceFileName,
        long pathId,
        ClassIDType expectedType,
        string? displayName)
    {
        string normalizedSourceFileName = AssetIndexArena.NormalizeSerializedFileName(sourceFileName);
        string effectiveSourceFileName = !string.IsNullOrWhiteSpace(normalizedSourceFileName)
            ? normalizedSourceFileName
            : (sourceFileName ?? string.Empty);

        var immediate = ResolveAssetItem(effectiveSourceFileName, pathId, expectedType, displayName);
        if (immediate != null) return immediate;
        if (string.IsNullOrWhiteSpace(effectiveSourceFileName) || pathId == 0) return null;

        string? diskPath = _host.ResolveDiskPath(effectiveSourceFileName);
        if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath)) return null;

        try
        {
            await Task.Run(() =>
            {
                _host.RemovePendingFileFromProgressiveQueue(diskPath);
                _host.AssetsManager.LoadFilesForPreview(diskPath);
                _host.AssetsManager.WaitForAssetsFileLoaded(effectiveSourceFileName, 5000);
            });
        }
        catch (Exception ex)
        {
            _host.LogWarning($"Failed to load Scene 3D dependency '{effectiveSourceFileName}' from '{diskPath}': {ex.Message}");
            return null;
        }

        if (_host.IsClosingOrClosed) return null;
        return ResolveAssetItem(effectiveSourceFileName, pathId, expectedType, displayName);
    }

    public AssetHandle? TryFindIndexedHandle(string serializedFileName, long pathId)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName) || pathId == 0) return null;

        if (_host.AssetsManager.TryFindIndexedAssetForReference(_host.Scene3DPreview.ActiveSourcePath, null,
            serializedFileName, pathId, out _, out _, out var indexedUniqueId, out _)
            && !string.IsNullOrWhiteSpace(indexedUniqueId))
        {
            return _host.AssetsManager.ProjectIndex.GetHandle(indexedUniqueId);
        }

        return null;
    }

    public AssetItem WrapHandleAsAssetItem(AssetHandle handle, string fallbackName)
    {
        if (handle.Tag is AssetItem existingItem)
        {
            if (string.IsNullOrWhiteSpace(existingItem.Name) && !string.IsNullOrWhiteSpace(fallbackName))
            {
                existingItem.Name = fallbackName;
            }
            return existingItem;
        }

        var item = new AssetItem(handle);
        if (string.IsNullOrWhiteSpace(item.Name) && !string.IsNullOrWhiteSpace(fallbackName))
        {
            item.Name = fallbackName;
        }
        return item;
    }

    public AssetItem CreateAssetItemFromLoadedObject(AssetStudio.Object loadedObj, string fallbackName)
    {
        var sfName = loadedObj.assetsFile?.fileName ?? string.Empty;
        var indexedHandle = TryFindIndexedHandle(sfName, loadedObj.m_PathID);
        if (indexedHandle != null)
        {
            indexedHandle.SourceFile ??= loadedObj.assetsFile;
            indexedHandle.RealObject ??= loadedObj;
            var wrapped = WrapHandleAsAssetItem(indexedHandle, fallbackName);
            wrapped.Asset = loadedObj;
            wrapped.SourceFile ??= loadedObj.assetsFile;
            return wrapped;
        }

        string resolvedName = loadedObj switch
        {
            GameObject go when !string.IsNullOrWhiteSpace(go.m_Name) => go.m_Name,
            NamedObject named when !string.IsNullOrWhiteSpace(named.m_Name) => named.m_Name,
            _ when !string.IsNullOrWhiteSpace(fallbackName) => fallbackName,
            _ => loadedObj.type.ToString()
        };

        return new AssetItem(loadedObj)
        {
            Name = resolvedName,
            UniqueID = !string.IsNullOrWhiteSpace(sfName)
                ? $"{sfName}#{loadedObj.m_PathID}"
                : loadedObj.m_PathID.ToString(CultureInfo.InvariantCulture)
        };
    }

    public AssetItem? FindAssetItemByNameAndType(
        string assetName,
        ClassIDType expectedType,
        string? primaryFileName,
        string? secondaryFileName)
    {
        string? activeSourcePath = _host.Scene3DPreview.ActiveSourcePath;
        var eager = _host.EagerExportableAssets;
        for (int i = 0; i < eager.Count; i++)
        {
            var candidate = eager[i];
            if (candidate.Type == expectedType
                && string.Equals(candidate.Name, assetName, StringComparison.OrdinalIgnoreCase)
                && (activeSourcePath == null
                    || UnityPlayerScope.IsSamePlayer(activeSourcePath, candidate.SourceFile?.originalPath ?? candidate.Handle?.OriginalPath)))
            {
                return candidate;
            }
        }

        var loadedFiles = _host.GetLoadedFilesSnapshot();
        for (int i = 0; i < loadedFiles.Count; i++)
        {
            var sf = loadedFiles[i];
            if (sf == null || (activeSourcePath != null && !UnityPlayerScope.IsSamePlayer(activeSourcePath, sf.originalPath)))
            {
                continue;
            }
            var sfObjects = _host.GetSerializedFileObjectsSnapshot(sf);
            if (sfObjects == null || sfObjects.Length == 0) continue;

            for (int j = 0; j < sfObjects.Length; j++)
            {
                var obj = sfObjects[j];
                if (obj == null || obj.type != expectedType) continue;
                string? objName = obj switch
                {
                    GameObject go => go.m_Name,
                    NamedObject named => named.m_Name,
                    _ => null
                };
                if (!string.IsNullOrWhiteSpace(objName) && string.Equals(objName, assetName, StringComparison.OrdinalIgnoreCase))
                {
                    return CreateAssetItemFromLoadedObject(obj, assetName);
                }
            }
        }

        foreach (var fileCandidate in new[] { primaryFileName, secondaryFileName })
        {
            if (string.IsNullOrWhiteSpace(fileCandidate)) continue;
            foreach (var handle in _host.AssetsManager.ProjectIndex.GetHandlesForFile(fileCandidate))
            {
                if (handle.Type == expectedType
                    && string.Equals(handle.Name, assetName, StringComparison.OrdinalIgnoreCase)
                    && (activeSourcePath == null || UnityPlayerScope.IsSamePlayer(activeSourcePath, handle.OriginalPath)))
                {
                    return WrapHandleAsAssetItem(handle, assetName);
                }
            }
        }

        return null;
    }

    private AssetItem? TryResolveAttachedMonoBehaviourAssetItem(AssetItem gameObjectItem)
    {
        if (gameObjectItem.Asset is not GameObject go || go.m_Components == null) return null;

        for (int i = 0; i < go.m_Components.Length; i++)
        {
            if (go.m_Components[i].TryGet(out var comp) && comp is MonoBehaviour mb)
            {
                return CreateAssetItemFromLoadedObject(mb, string.IsNullOrWhiteSpace(mb.m_Name) ? go.m_Name : mb.m_Name);
            }
        }

        return null;
    }

    public async Task<(AssetItem? AssetItem, bool IsScene3DTarget, Scene3DRenderItem? PickedItem)>
        ResolveInspectionTargetForRightTabAsync(bool preferScriptComponent)
    {
        if (_host.Scene3DPreview.IsSceneModeActive && _host.Scene3DPreview.SelectedItem != null)
        {
            var picked = _host.Scene3DPreview.SelectedItem;
            if (_state.InspectOverrideTarget != null)
            {
                var overrideTarget = _state.InspectOverrideTarget;
                if (preferScriptComponent)
                {
                    var attachedScript = TryResolveAttachedMonoBehaviourAssetItem(overrideTarget);
                    if (attachedScript != null) return (attachedScript, true, picked);
                }
                return (overrideTarget, true, picked);
            }

            if (_host.SelectedAssetListItem == null)
            {
                var resolved = await ResolvePickedAssetItemForInspectionAsync(picked, preferScriptComponent);
                if (resolved != null) return (resolved, true, picked);
            }
        }

        return (_host.SelectedAssetListItem, false, null);
    }

    private AssetReferenceItem? BuildAssetReferenceForTarget(
        string serializedFileName,
        long pathId,
        ClassIDType assetType,
        string typeName,
        string displayName,
        string relation)
    {
        string uniqueId = string.Empty;
        string resolvedSfName = serializedFileName ?? string.Empty;
        long resolvedPathId = pathId;

        if (!string.IsNullOrWhiteSpace(resolvedSfName) && resolvedPathId != 0)
        {
            if (_host.AssetsManager.TryFindIndexedAssetForReference(_host.Scene3DPreview.ActiveSourcePath, null,
                resolvedSfName, resolvedPathId, out _, out _, out var indexedUniqueId, out var origin)
                && !string.IsNullOrWhiteSpace(indexedUniqueId))
            {
                uniqueId = indexedUniqueId;
                if (!string.IsNullOrWhiteSpace(origin.SerializedFileName))
                {
                    resolvedSfName = origin.SerializedFileName;
                }
            }
            else
            {
                uniqueId = $"{resolvedSfName}#{resolvedPathId}";
            }
        }

        if (string.IsNullOrWhiteSpace(uniqueId) && resolvedPathId == 0)
        {
            return !string.IsNullOrWhiteSpace(displayName)
                ? FindAssetReferenceByNameAndType(displayName, assetType, typeName, relation)
                : null;
        }

        return new AssetReferenceItem
        {
            AssetUniqueId = uniqueId,
            Name = string.IsNullOrWhiteSpace(displayName) ? typeName : displayName,
            AssetType = assetType,
            TypeName = typeName,
            Relation = relation,
            PathId = resolvedPathId,
            SerializedFileName = resolvedSfName,
            Direction = AssetReferenceDirection.References
        };
    }

    private AssetReferenceItem? FindAssetReferenceByNameAndType(
        string assetName,
        ClassIDType assetType,
        string typeName,
        string relation)
    {
        var eager = _host.EagerExportableAssets;
        for (int i = 0; i < eager.Count; i++)
        {
            var candidate = eager[i];
            if (candidate.Type == assetType && string.Equals(candidate.Name, assetName, StringComparison.OrdinalIgnoreCase))
            {
                return new AssetReferenceItem
                {
                    AssetUniqueId = candidate.Handle?.UniqueID ?? candidate.UniqueID ?? string.Empty,
                    Name = candidate.Name,
                    AssetType = assetType,
                    TypeName = typeName,
                    Relation = relation,
                    PathId = candidate.PathID,
                    SerializedFileName = candidate.SourceFile?.fileName ?? candidate.Handle?.SerializedFileName ?? string.Empty,
                    Direction = AssetReferenceDirection.References
                };
            }
        }

        return null;
    }

    public static GameObjectNode? FindMatchingLazySceneRoot(
        IReadOnlyList<GameObjectNode> roots,
        Scene3DRenderItem item,
        string? activeSceneTitle)
    {
        for (int i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            if (!root.IsLazySceneRoot || root.LazyScene == null) continue;
            if (!string.IsNullOrWhiteSpace(item.SourceFileName)
                && string.Equals(root.LazyScene.SerializedFileName, item.SourceFileName, StringComparison.OrdinalIgnoreCase))
            {
                return root;
            }
        }

        if (!string.IsNullOrWhiteSpace(activeSceneTitle))
        {
            for (int i = 0; i < roots.Count; i++)
            {
                var root = roots[i];
                if (root.IsLazySceneRoot && string.Equals(root.Name, activeSceneTitle, StringComparison.OrdinalIgnoreCase))
                {
                    return root;
                }
            }
        }

        return null;
    }

    public static GameObjectNode? FindMatchingSceneTreeNode(
        IReadOnlyList<GameObjectNode> roots,
        Scene3DRenderItem item)
    {
        if (roots == null || roots.Count == 0) return null;

        GameObjectNode? pathIdOnlyFallback = null;
        GameObjectNode? hierarchyPathFallback = null;
        var stack = new Stack<GameObjectNode>(Math.Max(roots.Count, 32));
        for (int i = roots.Count - 1; i >= 0; i--)
        {
            if (roots[i] != null) stack.Push(roots[i]);
        }

        string targetPath = item.HierarchyPath ?? string.Empty;
        bool hasPathId = item.GameObjectPathId != 0;
        bool hasSfName = !string.IsNullOrWhiteSpace(item.SourceFileName);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.IsPlaceholder) continue;

            long nodePathId = node.GameObject != null ? node.GameObject.m_PathID : node.CachedGameObjectPathId;
            string? nodeSfName = node.GameObject?.assetsFile?.fileName ?? node.CachedSerializedFileName;

            if (hasPathId && nodePathId == item.GameObjectPathId)
            {
                if (!hasSfName || string.Equals(nodeSfName, item.SourceFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
                pathIdOnlyFallback ??= node;
            }

            if (hierarchyPathFallback == null
                && !string.IsNullOrWhiteSpace(targetPath)
                && string.Equals(node.Name, item.Name, StringComparison.OrdinalIgnoreCase)
                && MatchesHierarchyPathSuffix(node, targetPath))
            {
                hierarchyPathFallback = node;
            }

            var children = node.Children;
            for (int c = children.Count - 1; c >= 0; c--)
            {
                if (children[c] != null && !children[c].IsPlaceholder)
                {
                    stack.Push(children[c]);
                }
            }
        }

        return pathIdOnlyFallback ?? hierarchyPathFallback;
    }

    public static bool MatchesHierarchyPathSuffix(GameObjectNode node, string hierarchyPath)
    {
        var segments = hierarchyPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;

        var cursor = node;
        for (int s = segments.Length - 1; s >= 0; s--)
        {
            if (cursor == null || cursor.IsLazySceneRoot)
            {
                return s == 0 && cursor != null && string.Equals(cursor.Name, segments[s], StringComparison.OrdinalIgnoreCase);
            }
            if (!string.Equals(cursor.Name, segments[s], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            cursor = cursor.Parent;
        }

        return true;
    }
}
