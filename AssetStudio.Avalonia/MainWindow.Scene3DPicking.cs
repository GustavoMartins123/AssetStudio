#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private bool _scene3DPickingHooksWired;
    private AssetItem? _scene3DInspectOverrideTarget;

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
            GLPreviewControl.Scene3DResolveTerrainData = ResolveScene3DTerrainDataLazy;
            GLPreviewControl.Scene3DResolveMeshForDebug = ResolveScene3DMeshLazy;
            GLPreviewControl.Scene3DBeginLazyResolveScope = BeginScene3DLazyResolveScope;
        }

        ViewModel.Scene3DPreview.FocusInHierarchyRequested += OnScene3DFocusInHierarchyRequested;
        ViewModel.Scene3DPreview.InspectMeshRequested += OnScene3DInspectMeshRequested;
        ViewModel.Scene3DPreview.InspectMaterialRequested += OnScene3DInspectMaterialRequested;
        ViewModel.Scene3DPreview.EditMaterialRequested += OnScene3DEditMaterialRequested;
        ViewModel.Scene3DPreview.EditTransformRequested += OnScene3DEditTransformRequested;
        ViewModel.Scene3DPreview.GizmoSpaceChangedRequested += OnScene3DGizmoSpaceChangedRequested;
        ViewModel.Scene3DPreview.ExportSelectedItemRequested += OnScene3DExportSelectedItemRequested;
        ViewModel.Scene3DPreview.InspectDumpRequested += OnScene3DInspectDumpRequested;
        ViewModel.Scene3DPreview.InspectReferencesRequested += OnScene3DInspectReferencesRequested;
        ViewModel.Scene3DPreview.SelectionCleared += OnScene3DSelectionCleared;
        ViewModel.Scene3DPreview.BrowseCustomWalkAvatarRequested += OnScene3DBrowseCustomWalkAvatarRequested;
        ViewModel.Scene3DPreview.TeleportWalkToSelectedRequested += OnScene3DTeleportWalkToSelectedRequested;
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
            GLPreviewControl.Scene3DBeginLazyResolveScope = null;
        }

        ViewModel.Scene3DPreview.FocusInHierarchyRequested -= OnScene3DFocusInHierarchyRequested;
        ViewModel.Scene3DPreview.InspectMeshRequested -= OnScene3DInspectMeshRequested;
        ViewModel.Scene3DPreview.InspectMaterialRequested -= OnScene3DInspectMaterialRequested;
        ViewModel.Scene3DPreview.EditMaterialRequested -= OnScene3DEditMaterialRequested;
        ViewModel.Scene3DPreview.EditTransformRequested -= OnScene3DEditTransformRequested;
        ViewModel.Scene3DPreview.GizmoSpaceChangedRequested -= OnScene3DGizmoSpaceChangedRequested;
        ViewModel.Scene3DPreview.ExportSelectedItemRequested -= OnScene3DExportSelectedItemRequested;
        ViewModel.Scene3DPreview.InspectDumpRequested -= OnScene3DInspectDumpRequested;
        ViewModel.Scene3DPreview.InspectReferencesRequested -= OnScene3DInspectReferencesRequested;
        ViewModel.Scene3DPreview.SelectionCleared -= OnScene3DSelectionCleared;
        ViewModel.Scene3DPreview.BrowseCustomWalkAvatarRequested -= OnScene3DBrowseCustomWalkAvatarRequested;
        ViewModel.Scene3DPreview.TeleportWalkToSelectedRequested -= OnScene3DTeleportWalkToSelectedRequested;
    }

    private sealed class Scene3DScopedLazyResolveSession : IDisposable
    {
        private readonly MainWindow _owner;
        private readonly CancellationToken _cancellationToken;
        private readonly object _sessionLock = new();
        private Scene3DShaderAssetSession? _ephemeralSession;
        private IDisposable? _terrainCacheScope;
        private int _disposed;

        public Scene3DScopedLazyResolveSession(MainWindow owner, CancellationToken cancellationToken)
        {
            _owner = owner;
            _cancellationToken = cancellationToken;
        }

        public Mesh? ResolveMesh(Scene3DUniqueMesh unique)
        {
            if (unique == null || Volatile.Read(ref _disposed) != 0 || _cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            if (unique.SourceMesh != null)
            {
                return unique.SourceMesh;
            }

            if (unique.TerrainPatch != null || string.IsNullOrWhiteSpace(unique.MeshSourceFileName) || unique.MeshPathId == 0)
            {
                return null;
            }

            var activeSession = _owner._scene3DShaderAssetSession;
            if (activeSession != null && !activeSession.IsDisposed)
            {
                var resolved = activeSession.TryReadMeshEphemeral(unique, _cancellationToken);
                if (resolved != null)
                {
                    return resolved;
                }
            }

            var inMemory = _owner.ResolveScene3DMeshFromLoadedFilesThreadSafe(unique);
            if (inMemory != null)
            {
                return inMemory;
            }

            if (_cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            if ((activeSession == null || activeSession.IsDisposed) && _owner.assetsManager.LazyLoading)
            {
                var scoped = GetOrCreateEphemeralSession(withTerrainCache: false);
                if (scoped != null)
                {
                    return scoped.TryReadMeshEphemeral(unique, _cancellationToken);
                }
            }

            return null;
        }

        public TerrainData? ResolveTerrainData(string sourceFileName, long pathId)
        {
            if (string.IsNullOrWhiteSpace(sourceFileName)
                || pathId == 0
                || Volatile.Read(ref _disposed) != 0
                || _cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            var activeSession = _owner._scene3DShaderAssetSession;
            if (activeSession != null && !activeSession.IsDisposed)
            {
                var resolved = activeSession.TryReadTerrainDataEphemeral(sourceFileName, originalPath: null, pathId, _cancellationToken);
                if (resolved != null)
                {
                    return resolved;
                }
            }

            var inMemory = _owner.ResolveScene3DTerrainDataFromLoadedFilesThreadSafe(sourceFileName, pathId);
            if (inMemory != null)
            {
                return inMemory;
            }

            if (_cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            if ((activeSession == null || activeSession.IsDisposed) && _owner.assetsManager.LazyLoading)
            {
                var scoped = GetOrCreateEphemeralSession(withTerrainCache: true);
                if (scoped != null)
                {
                    return scoped.TryReadTerrainDataEphemeral(sourceFileName, originalPath: null, pathId, _cancellationToken);
                }
            }

            return null;
        }

        private Scene3DShaderAssetSession? GetOrCreateEphemeralSession(bool withTerrainCache)
        {
            lock (_sessionLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                _ephemeralSession ??= new Scene3DShaderAssetSession(
                    _owner.assetsManager,
                    _owner.ResolveSceneDependencyDiskPath,
                    maxOpenBundles: 4,
                    maxOpenBundleBytes: 64L * 1024 * 1024);

                if (withTerrainCache && _terrainCacheScope == null)
                {
                    _terrainCacheScope = _ephemeralSession.BeginTerrainDataCacheScope();
                }

                return _ephemeralSession;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            IDisposable? terrainScope;
            Scene3DShaderAssetSession? session;
            lock (_sessionLock)
            {
                terrainScope = _terrainCacheScope;
                _terrainCacheScope = null;
                session = _ephemeralSession;
                _ephemeralSession = null;
            }

            terrainScope?.Dispose();
            session?.Dispose();
        }
    }

    private MeshPreviewControl.Scene3DLazyResolveScope BeginScene3DLazyResolveScope(CancellationToken cancellationToken)
    {
        var scoped = new Scene3DScopedLazyResolveSession(this, cancellationToken);
        return new MeshPreviewControl.Scene3DLazyResolveScope(
            scoped.ResolveMesh,
            scoped.ResolveTerrainData,
            ownedScope: scoped);
    }

    private TerrainData? ResolveScene3DTerrainDataFromLoadedFilesThreadSafe(string sourceFileName, long pathId)
    {
        if (string.IsNullOrWhiteSpace(sourceFileName) || pathId == 0)
        {
            return null;
        }

        SerializedFile[] snapshot;
        lock (assetsManager.loadLock)
        {
            snapshot = assetsManager.assetsFileList.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            var sf = snapshot[i];
            if (sf == null || !string.Equals(sf.fileName, sourceFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(pathId, out var obj) && obj is TerrainData td)
            {
                return td;
            }
        }

        return null;
    }

    private Mesh? ResolveScene3DMeshFromLoadedFilesThreadSafe(Scene3DUniqueMesh unique)
    {
        if (unique == null || string.IsNullOrWhiteSpace(unique.MeshSourceFileName) || unique.MeshPathId == 0)
        {
            return null;
        }

        SerializedFile[] snapshot;
        lock (assetsManager.loadLock)
        {
            snapshot = assetsManager.assetsFileList.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            var sf = snapshot[i];
            if (sf == null || !string.Equals(sf.fileName, unique.MeshSourceFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(unique.MeshPathId, out var obj) && obj is Mesh mesh)
            {
                return mesh;
            }
        }

        return null;
    }

    private TerrainData? ResolveScene3DTerrainDataLazy(string sourceFileName, long pathId)
    {
        if (string.IsNullOrWhiteSpace(sourceFileName) || pathId == 0)
        {
            return null;
        }

        var session = _scene3DShaderAssetSession;
        if (session != null && !session.IsDisposed)
        {
            var resolved = session.TryReadTerrainDataEphemeral(sourceFileName, originalPath: null, pathId, CancellationToken.None);
            if (resolved != null)
            {
                return resolved;
            }
        }

        var inMemory = ResolveScene3DTerrainDataFromLoadedFilesThreadSafe(sourceFileName, pathId);
        if (inMemory != null)
        {
            return inMemory;
        }

        if ((session == null || session.IsDisposed) && assetsManager.LazyLoading)
        {
            using var ephemeralSession = new Scene3DShaderAssetSession(
                assetsManager,
                ResolveSceneDependencyDiskPath,
                maxOpenBundles: 4,
                maxOpenBundleBytes: 64L * 1024 * 1024);
            return ephemeralSession.TryReadTerrainDataEphemeral(sourceFileName, originalPath: null, pathId, CancellationToken.None);
        }

        return null;
    }

    private Mesh? ResolveScene3DMeshLazy(Scene3DUniqueMesh unique)
    {
        if (unique == null)
        {
            return null;
        }

        if (unique.SourceMesh != null)
        {
            return unique.SourceMesh;
        }

        if (unique.TerrainPatch != null || string.IsNullOrWhiteSpace(unique.MeshSourceFileName) || unique.MeshPathId == 0)
        {
            return null;
        }

        var session = _scene3DShaderAssetSession;
        if (session != null && !session.IsDisposed)
        {
            var resolved = session.TryReadMeshEphemeral(unique, CancellationToken.None);
            if (resolved != null)
            {
                return resolved;
            }
        }

        var inMemory = ResolveScene3DMeshFromLoadedFilesThreadSafe(unique);
        if (inMemory != null)
        {
            return inMemory;
        }

        if ((session == null || session.IsDisposed) && assetsManager.LazyLoading)
        {
            using var ephemeralSession = new Scene3DShaderAssetSession(
                assetsManager,
                ResolveSceneDependencyDiskPath,
                maxOpenBundles: 4,
                maxOpenBundleBytes: 64L * 1024 * 1024);
            return ephemeralSession.TryReadMeshEphemeral(unique, CancellationToken.None);
        }

        return null;
    }

    private void OnScene3DBrowseCustomWalkAvatarRequested()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        _ = BrowseCustomWalkAvatarAsync();
    }

    private void OnScene3DTeleportWalkToSelectedRequested(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        if (GLPreviewControl != null && GLPreviewControl.TeleportWalkAvatarToItem(item))
        {
            StatusStripUpdate($"Teleported Walk avatar to '{item.Name}'.");
        }
    }

    private async Task BrowseCustomWalkAvatarAsync()
    {
        GLPreviewControl?.ReleaseWalkMouseLookLock(pauseHover: false);
        try
        {
            var files = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
                title: "Select Custom Walk Avatar (.glb)",
                allowMultiple: false,
                suggestedStartDirectory: appSettings.LoadFolderPath,
                fileTypeFilters: [new FileTypeFilterSpec("glTF Binary (.glb)", "*.glb")]));

            if (IsWindowClosingOrClosed)
            {
                return;
            }

            if (files == null || files.Count == 0 || string.IsNullOrWhiteSpace(files[0]))
            {
                ViewModel.Scene3DPreview.ResetCustomWalkAvatarSelectionIfEmpty();
                return;
            }

            string pickedPath = files[0];
            ViewModel.Scene3DPreview.ApplyCustomWalkAvatarPath(pickedPath);
            StatusStripUpdate($"Walk avatar set to: {Path.GetFileName(pickedPath)}");
        }
        catch (Exception ex)
        {
            if (!IsWindowClosingOrClosed)
            {
                ViewModel.Scene3DPreview.ReportCustomWalkAvatarLoadFailed(ex.Message);
                StatusStripUpdate($"Failed to select custom walk avatar: {ex.Message}");
            }
        }
    }

    private void OnScene3DObjectPicked(Scene3DPickHit? hit)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        // Single-Asset unified PBR preview (Mesh / ModelGroup / Material): select clicked submesh Material slot
        if (!ViewModel.Scene3DPreview.IsSceneModeActive)
        {
            if (hit == null)
            {
                return;
            }

            if (MeshMaterialSelector != null && (uint)hit.Item.Index < (uint)meshMaterialPreviewSlots.Count)
            {
                var prevUpdating = updatingMeshMaterialControls;
                updatingMeshMaterialControls = true;
                try
                {
                    MeshMaterialSelector.SelectedIndex = hit.Item.Index;
                    MeshPreview.SelectedMaterialSlot = meshMaterialPreviewSlots[hit.Item.Index];
                }
                finally
                {
                    updatingMeshMaterialControls = prevUpdating;
                }
                UpdateMeshMaterialControlValues();
            }

            var singleBadge = Scene3DPreviewViewModel.FormatShadingModeBadge(hit.Item.ShadingMode);
            var singleMatPart = !string.IsNullOrWhiteSpace(hit.Item.MaterialName)
                ? $" | Material: {hit.Item.MaterialName}"
                : string.Empty;
            StatusStripUpdate($"Selected part: {hit.Item.Name} [{singleBadge}]{singleMatPart}");
            return;
        }

        _scene3DInspectOverrideTarget = null;
        ViewModel.Scene3DPreview.SelectPickedItem(hit);
        if (hit == null)
        {
            StatusStripUpdate("Cleared 3D scene selection.");
            return;
        }

        RetargetOpenTransformEditor(hit.Item);
        RetargetOpenMaterialEditor(hit.Item);

        var badge = ViewModel.Scene3DPreview.SelectedItemShadingModeBadge;
        var matPart = !string.IsNullOrWhiteSpace(hit.Item.MaterialName)
            ? $" | Material: {hit.Item.MaterialName}"
            : string.Empty;
        StatusStripUpdate(string.Create(
            CultureInfo.InvariantCulture,
            $"Selected 3D object: {hit.Item.Name} [{badge}]{matPart} ({hit.Distance:F1}m)"));

        if (!hit.Item.IsCollider
            && string.IsNullOrWhiteSpace(hit.Item.MaterialName)
            && (hit.Item.MaterialPathId != 0 || hit.Item.GameObjectPathId != 0 || hit.Item.MeshPathId != 0))
        {
            _ = HydratePickedScene3DItemMaterialSummaryAsync(hit.Item);
        }
    }

    private async Task HydratePickedScene3DItemMaterialSummaryAsync(Scene3DRenderItem item)
    {
        try
        {
            var resolved = await ResolveScene3DMaterialAssetItemAsync(item);
            if (IsWindowClosingOrClosed || resolved == null)
            {
                return;
            }

            string? shaderName = null;
            if (resolved.Asset is Material mat && mat.m_Shader != null && mat.m_Shader.TryGet(out var sh) && sh != null)
            {
                shaderName = !string.IsNullOrWhiteSpace(sh.m_ParsedForm?.m_Name)
                    ? sh.m_ParsedForm!.m_Name
                    : sh.m_Name;
            }

            ViewModel.Scene3DPreview.UpdateSelectedItemResolvedMaterial(item, resolved.Name, shaderName);
        }
        catch
        {
        }
    }

    private void OnScene3DSelectionCleared()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        _scene3DInspectOverrideTarget = null;
        GLPreviewControl?.SetSelectedScene3DItemIndex(-1);
    }

    private void OnScene3DFocusInHierarchyRequested(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        _ = FocusScene3DItemInHierarchyAsync(item);
    }

    private async Task FocusScene3DItemInHierarchyAsync(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        SceneHierarchy.SetActiveMode(SceneHierarchyViewMode.Scenes);
        if (LeftTabControl != null && LeftTabControl.SelectedIndex != 0)
        {
            LeftTabControl.SelectedIndex = 0;
        }

        var roots = SceneHierarchy.Nodes.Count > 0
            ? (IReadOnlyList<GameObjectNode>)SceneHierarchy.Nodes
            : sceneTreeNodes;

        var matched = FindMatchingSceneTreeNode(roots, item);

        // If the scene is a not-yet-expanded lazy scene root, expand it on demand and search again.
        if (matched == null && roots.Count > 0)
        {
            var candidateLazyRoot = FindMatchingLazySceneRoot(roots, item, ViewModel.Scene3DPreview.SceneTitle);
            if (candidateLazyRoot != null && candidateLazyRoot.IsLazySceneRoot && !candidateLazyRoot.IsSceneLoaded)
            {
                candidateLazyRoot.IsExpanded = true;
                await ExpandLazySceneNodeAsync(candidateLazyRoot);
                if (IsWindowClosingOrClosed)
                {
                    return;
                }

                roots = SceneHierarchy.Nodes.Count > 0
                    ? (IReadOnlyList<GameObjectNode>)SceneHierarchy.Nodes
                    : sceneTreeNodes;
                matched = FindMatchingSceneTreeNode(roots, item);
            }
        }

        if (matched == null)
        {
            StatusStripUpdate($"GameObject '{item.Name}' (PathID: {item.GameObjectPathId}) was not found in the loaded Scene Hierarchy.");
            return;
        }

        SceneHierarchy.SelectNode(matched, expandAncestors: true);
        GLPreviewControl?.FocusCameraOnScene3DItem(item);

        if (SceneTreeView != null)
        {
            var prevSuppress = _suppressSceneTreeSelectionChanged;
            _suppressSceneTreeSelectionChanged = true;
            try
            {
                SceneTreeView.SelectedItem = matched;
                SceneTreeView.ScrollIntoView(matched);
            }
            finally
            {
                _suppressSceneTreeSelectionChanged = prevSuppress;
            }
        }

        StatusStripUpdate($"Focused '{matched.Name}' in Scene Hierarchy.");
    }

    private void OnScene3DInspectMeshRequested(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        var reference = BuildAssetReferenceForScene3DTarget(
            item.MeshSourceFileName,
            item.MeshPathId,
            ClassIDType.Mesh,
            "Mesh",
            item.Name,
            "Scene3D Pick");
        if (reference == null)
        {
            StatusStripUpdate($"Mesh asset reference is unavailable for '{item.Name}'.");
            return;
        }

        _ = NavigateToReferencedAssetCommandHandlerAsync(reference);
    }

    private void OnScene3DInspectMaterialRequested(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        _ = InspectScene3DMaterialAsync(item);
    }

    private async Task InspectScene3DMaterialAsync(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        var reference = BuildAssetReferenceForScene3DTarget(
            item.MaterialSourceFileName,
            item.MaterialPathId,
            ClassIDType.Material,
            "Material",
            string.IsNullOrWhiteSpace(item.MaterialName) ? item.Name : item.MaterialName,
            "Scene3D Pick");
        if (reference == null)
        {
            var resolvedMat = await ResolveScene3DMaterialAssetItemAsync(item);
            if (IsWindowClosingOrClosed)
            {
                return;
            }

            if (resolvedMat != null)
            {
                string sfName = resolvedMat.SourceFile?.fileName ?? resolvedMat.Handle?.SerializedFileName ?? string.Empty;
                reference = BuildAssetReferenceForScene3DTarget(
                    sfName,
                    resolvedMat.PathID,
                    ClassIDType.Material,
                    "Material",
                    resolvedMat.Name,
                    "Scene3D Pick");
            }
        }

        if (reference == null)
        {
            StatusStripUpdate($"Material asset reference is unavailable for '{item.Name}'.");
            return;
        }

        await NavigateToReferencedAssetCommandHandlerAsync(reference);
    }

    private void OnScene3DEditMaterialRequested(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        _ = EditScene3DMaterialAsync(item);
    }

    private void OnScene3DExportSelectedItemRequested(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        _ = ExportScene3DSelectedItemAsync(item);
    }

    private async Task ExportScene3DSelectedItemAsync(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null || ExportState.IsExporting)
        {
            return;
        }

        string safeBaseName = AssetExportHelper.FixFileName(
            string.IsNullOrWhiteSpace(item.Name) ? $"SceneObject_{item.GameObjectPathId}" : item.Name);
        if (string.IsNullOrWhiteSpace(safeBaseName))
        {
            safeBaseName = "SceneObject";
        }

        string ext = ModelExporter.GetModelFileExtension(exportOptions.ModelFormat);

        var exportFile = await PickSaveModelDialogAsync("Export Selected 3D Object", safeBaseName + ext);
        if (string.IsNullOrWhiteSpace(exportFile))
        {
            return;
        }

        var exportFolder = Path.GetDirectoryName(exportFile);
        if (!string.IsNullOrEmpty(exportFolder))
        {
            SaveExportFolder(exportFolder);
        }

        string fileDisplayName = Path.GetFileName(exportFile);
        ExportState.BeginExport(
            ExportOperationMode.Animator,
            100,
            exportFolder,
            $"Exporting '{item.Name}' -> {fileDisplayName}...");
        StatusStripUpdate($"Resolving '{item.Name}' for export...");

        bool success = false;
        string actualExportFile = exportFile;
        string? errorMessage = null;

        try
        {
            GameObject? resolvedGo = null;
            if (item.GameObjectPathId != 0 && !string.IsNullOrWhiteSpace(item.SourceFileName))
            {
                var goItem = await ResolveScene3DAssetItemAsync(
                    item.SourceFileName,
                    item.GameObjectPathId,
                    ClassIDType.GameObject,
                    item.Name);
                if (goItem != null)
                {
                    resolvedGo = goItem.Asset as GameObject
                        ?? await Task.Run(() => ResolveAssetForPreview(goItem)) as GameObject;
                }
            }

            Mesh? fallbackMesh = null;
            if (resolvedGo == null && item.MeshPathId != 0 && !string.IsNullOrWhiteSpace(item.MeshSourceFileName))
            {
                var meshItem = await ResolveScene3DAssetItemAsync(
                    item.MeshSourceFileName,
                    item.MeshPathId,
                    ClassIDType.Mesh,
                    item.Name);
                if (meshItem != null)
                {
                    fallbackMesh = meshItem.Asset as Mesh
                        ?? await Task.Run(() => ResolveAssetForPreview(meshItem)) as Mesh;
                }
            }

            if (resolvedGo == null && fallbackMesh == null)
            {
                errorMessage = $"Could not locate GameObject or Mesh for '{item.Name}' to export.";
            }
            else
            {
                ExportState.ReportStageProgress(30, $"Converting '{item.Name}' to {Path.GetExtension(exportFile).ToUpperInvariant()}...");
                await Task.Run(() =>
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
                            success = true;
                            return;
                        }
                        resolverContext.Clear();
                        exportMemoryScope.ReleaseExportOnlyDependencyFiles(seedFiles);
                    }

                    if (fallbackMesh == null && item.MeshPathId != 0 && !string.IsNullOrWhiteSpace(item.MeshSourceFileName))
                    {
                        var meshItem = ResolveScene3DAssetItem(
                            item.MeshSourceFileName,
                            item.MeshPathId,
                            ClassIDType.Mesh,
                            item.Name);
                        if (meshItem != null)
                        {
                            fallbackMesh = meshItem.Asset as Mesh ?? ResolveAssetForPreview(meshItem) as Mesh;
                        }
                    }

                    if (fallbackMesh != null)
                    {
                        success = ExportPreviewSingleMeshCore(
                            fallbackMesh,
                            avatar: null,
                            clipArg: null,
                            exportFile: exportFile,
                            actualExportFile: out actualExportFile);
                    }
                    else
                    {
                        errorMessage = $"Selected object '{item.Name}' has no exportable mesh geometry.";
                    }
                });
            }
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            Logger.Error($"Scene 3D selected object export failed for '{item.Name}'", ex);
        }

        if (success)
        {
            string exportedName = Path.GetFileName(actualExportFile);
            string status = $"Finished exporting selected 3D object: {exportedName}";
            ExportState.ReportStageProgress(100, status);
            ExportState.Complete(1, statusText: status);
            StatusStripUpdate(status);
            if (exportOptions.OpenAfterExport && !string.IsNullOrEmpty(exportFolder))
            {
                OpenFolder(exportFolder);
            }
        }
        else
        {
            string status = errorMessage ?? $"Could not export selected 3D object '{item.Name}'.";
            ExportState.Fail(status);
            StatusStripUpdate(status);
            await ViewModel.DialogService.ShowErrorAsync("Export Selected 3D Object Failed", status);
        }
    }

    private async Task EditScene3DMaterialAsync(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        var matDisplayName = string.IsNullOrWhiteSpace(item.MaterialName) ? item.Name : item.MaterialName;
        StatusStripUpdate($"Resolving Material '{matDisplayName}'...");

        int requestVersion = ++_scene3DMaterialEditRequestVersion;
        var materialItem = await ResolveScene3DMaterialAssetItemAsync(item);
        if (IsWindowClosingOrClosed || requestVersion != _scene3DMaterialEditRequestVersion)
        {
            return;
        }

        if (materialItem == null)
        {
            var msg = $"Could not locate Material '{matDisplayName}' in the loaded files, project index, or on disk for editing.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit Material", msg);
            return;
        }

        await EditMaterialAssetItemAsync(materialItem);
    }

    private void OnScene3DInspectDumpRequested(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        _ = InspectScene3DItemInRightTabAsync(item, targetTabIndex: 1);
    }

    private void OnScene3DInspectReferencesRequested(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        _ = InspectScene3DItemInRightTabAsync(item, targetTabIndex: 2);
    }

    private async Task InspectScene3DItemInRightTabAsync(Scene3DRenderItem item, int targetTabIndex)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        string tabLabel = targetTabIndex == 1 ? "Dump" : "References";
        StatusStripUpdate($"Resolving '{item.Name}' for {tabLabel}...");

        var resolvedTarget = await ResolveScene3DPickedAssetItemForInspectionAsync(item);
        if (IsWindowClosingOrClosed || !ViewModel.Scene3DPreview.IsSceneModeActive)
        {
            return;
        }

        if (resolvedTarget == null)
        {
            StatusStripUpdate($"Could not resolve an inspectable asset for '{item.Name}'.");
            return;
        }

        _scene3DInspectOverrideTarget = resolvedTarget;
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

        StatusStripUpdate($"Inspecting {tabLabel} for {resolvedTarget.DisplayType}: {resolvedTarget.Name} (return to Preview tab to resume 3D scene).");
    }

    internal async Task<AssetItem?> ResolveScene3DMaterialAssetItemAsync(Scene3DRenderItem item)
    {
        if (item == null || item.IsCollider)
        {
            return null;
        }

        string matName = string.IsNullOrWhiteSpace(item.MaterialName) ? item.Name : item.MaterialName;

        var resolved = await ResolveScene3DAssetItemAsync(
            item.MaterialSourceFileName,
            item.MaterialPathId,
            ClassIDType.Material,
            matName);
        if (resolved != null)
        {
            return resolved;
        }

        if (item.MaterialPathId != 0
            && !string.IsNullOrWhiteSpace(item.SourceFileName)
            && !string.Equals(item.SourceFileName, item.MaterialSourceFileName, StringComparison.OrdinalIgnoreCase))
        {
            resolved = await ResolveScene3DAssetItemAsync(
                item.SourceFileName,
                item.MaterialPathId,
                ClassIDType.Material,
                matName);
            if (resolved != null)
            {
                return resolved;
            }
        }

        if (!string.IsNullOrWhiteSpace(item.MaterialName))
        {
            resolved = FindAssetItemByNameAndType(item.MaterialName, ClassIDType.Material, item.MaterialSourceFileName, item.SourceFileName);
            if (resolved != null)
            {
                return resolved;
            }
        }

        // Cross-system fallback A: reuse GameObject -> Renderer -> m_Materials resolution!
        if (item.GameObjectPathId != 0 && !string.IsNullOrWhiteSpace(item.SourceFileName))
        {
            var goItem = await ResolveScene3DAssetItemAsync(
                item.SourceFileName,
                item.GameObjectPathId,
                ClassIDType.GameObject,
                item.Name);
            if (goItem != null)
            {
                var go = goItem.Asset as GameObject
                    ?? await Task.Run(() => ResolveAssetForPreview(goItem)) as GameObject;
                if (go != null)
                {
                    SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
                    Renderer? renderer = go.m_MeshRenderer ?? (Renderer?)go.m_SkinnedMeshRenderer;
                    if (renderer == null && go.m_Components != null)
                    {
                        for (int c = 0; c < go.m_Components.Length; c++)
                        {
                            if (go.m_Components[c].TryGet(out var comp) && comp is Renderer foundRenderer)
                            {
                                renderer = foundRenderer;
                                break;
                            }
                        }
                    }

                    if (renderer?.m_Materials != null)
                    {
                        for (int m = 0; m < renderer.m_Materials.Length; m++)
                        {
                            var matPtr = renderer.m_Materials[m];
                            if (matPtr == null || matPtr.IsNull)
                            {
                                continue;
                            }

                            if (matPtr.TryGet(out var loadedMat) && loadedMat != null)
                            {
                                return CreateAssetItemFromLoadedObject(loadedMat, loadedMat.m_Name ?? matName);
                            }

                            var matHandle = FindMaterialHandleForPPtr(renderer, matPtr);
                            if (matHandle != null)
                            {
                                return WrapHandleAsAssetItem(matHandle, matHandle.Name);
                            }

                            if (matPtr.m_FileID == 0 && renderer.assetsFile != null)
                            {
                                resolved = await ResolveScene3DAssetItemAsync(
                                    renderer.assetsFile.fileName,
                                    matPtr.m_PathID,
                                    ClassIDType.Material,
                                    matName);
                                if (resolved != null)
                                {
                                    return resolved;
                                }
                            }
                            else if (matPtr.m_FileID > 0
                                && renderer.assetsFile?.m_Externals != null
                                && matPtr.m_FileID - 1 < renderer.assetsFile.m_Externals.Count)
                            {
                                var ext = renderer.assetsFile.m_Externals[matPtr.m_FileID - 1];
                                string extFileName = NormalizeScene3DExternalFileName(ext);
                                if (!string.IsNullOrWhiteSpace(extFileName))
                                {
                                    resolved = await ResolveScene3DAssetItemAsync(
                                        extFileName,
                                        matPtr.m_PathID,
                                        ClassIDType.Material,
                                        matName);
                                    if (resolved != null)
                                    {
                                        return resolved;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        // Cross-system fallback B: reuse SQLite MeshMaterialResolvedCache for this mesh!
        if (item.MeshPathId != 0 && !string.IsNullOrWhiteSpace(item.MeshSourceFileName))
        {
            var meshItem = await ResolveScene3DAssetItemAsync(
                item.MeshSourceFileName,
                item.MeshPathId,
                ClassIDType.Mesh,
                item.Name);
            if (meshItem != null)
            {
                var mesh = meshItem.Asset as Mesh
                    ?? await Task.Run(() => ResolveAssetForPreview(meshItem)) as Mesh;
                if (mesh != null)
                {
                    var resolvedSlots = TryLoadResolvedMeshMaterialsForPreview(mesh, null);
                    for (int s = 0; s < resolvedSlots.Count; s++)
                    {
                        var slot = resolvedSlots[s];
                        if (Scene3DSceneBuilder.TrySplitAssetUniqueId(slot.MaterialAssetId, out var slotMatSf, out var slotMatPid))
                        {
                            resolved = await ResolveScene3DAssetItemAsync(
                                slotMatSf,
                                slotMatPid,
                                ClassIDType.Material,
                                slot.MaterialName);
                            if (resolved != null)
                            {
                                return resolved;
                            }
                        }
                    }
                }
            }
        }

        return null;
    }

    internal AssetItem? ResolveScene3DPickedAssetItemForInspection(Scene3DRenderItem item, bool preferScriptComponent = false)
    {
        if (item == null)
        {
            return null;
        }

        var goItem = ResolveScene3DAssetItem(
            item.SourceFileName,
            item.GameObjectPathId,
            ClassIDType.GameObject,
            item.Name);
        if (goItem != null)
        {
            if (preferScriptComponent)
            {
                var attachedScript = TryResolveAttachedMonoBehaviourAssetItem(goItem);
                if (attachedScript != null)
                {
                    return attachedScript;
                }
            }
            return goItem;
        }

        if (!item.IsCollider)
        {
            var matItem = ResolveScene3DAssetItem(
                item.MaterialSourceFileName,
                item.MaterialPathId,
                ClassIDType.Material,
                string.IsNullOrWhiteSpace(item.MaterialName) ? item.Name : item.MaterialName);
            if (matItem != null)
            {
                return matItem;
            }

            var meshItem = ResolveScene3DAssetItem(
                item.MeshSourceFileName,
                item.MeshPathId,
                ClassIDType.Mesh,
                item.Name);
            if (meshItem != null)
            {
                return meshItem;
            }
        }

        return null;
    }

    internal async Task<AssetItem?> ResolveScene3DPickedAssetItemForInspectionAsync(Scene3DRenderItem item, bool preferScriptComponent = false)
    {
        if (item == null)
        {
            return null;
        }

        var goItem = await ResolveScene3DAssetItemAsync(
            item.SourceFileName,
            item.GameObjectPathId,
            ClassIDType.GameObject,
            item.Name);
        if (goItem != null)
        {
            if (preferScriptComponent)
            {
                var attachedScript = TryResolveAttachedMonoBehaviourAssetItem(goItem);
                if (attachedScript != null)
                {
                    return attachedScript;
                }
            }
            return goItem;
        }

        if (!item.IsCollider)
        {
            var matItem = await ResolveScene3DMaterialAssetItemAsync(item);
            if (matItem != null)
            {
                return matItem;
            }

            var meshItem = await ResolveScene3DAssetItemAsync(
                item.MeshSourceFileName,
                item.MeshPathId,
                ClassIDType.Mesh,
                item.Name);
            if (meshItem != null)
            {
                return meshItem;
            }
        }

        return null;
    }

    internal static string NormalizeScene3DExternalFileName(FileIdentifier? ext)
    {
        if (ext == null)
        {
            return string.Empty;
        }

        string normalized = AssetIndexArena.NormalizeSerializedFileName(ext.fileName);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            return normalized;
        }

        return AssetIndexArena.NormalizeSerializedFileName(ext.pathName);
    }

    internal AssetItem? ResolveScene3DAssetItem(
        string? sourceFileName,
        long pathId,
        ClassIDType expectedType,
        string? displayName)
    {
        string normalizedSfName = AssetIndexArena.NormalizeSerializedFileName(sourceFileName);
        string sfName = !string.IsNullOrWhiteSpace(normalizedSfName) ? normalizedSfName : (sourceFileName ?? string.Empty);
        string fallbackName = displayName ?? string.Empty;

        // 1. Already loaded in assetsManager.assetsFileList (zero I/O)
        if (!string.IsNullOrWhiteSpace(sfName) && pathId != 0
            && assetsManager.TryFindSerializedFile(sfName, null, out var loadedSf)
            && loadedSf != null)
        {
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
                                : (ResolveSceneDependencyDiskPath(loadedSf.fileName ?? sfName) ?? string.Empty)),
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
        }

        // 2. Indexed in assetsManager.ProjectIndex (works in Lazy Mode without loading files yet)
        if (!string.IsNullOrWhiteSpace(sfName) && pathId != 0)
        {
            var indexedHandle = TryFindIndexedHandle(sfName, pathId);
            if (indexedHandle != null
                && (expectedType == ClassIDType.UnknownType || indexedHandle.Type == expectedType))
            {
                return WrapHandleAsAssetItem(indexedHandle, fallbackName);
            }
        }

        // 3. Eager exportable asset list match by exact PathID (+ optional file name)
        if (pathId != 0)
        {
            var eager = _eagerExportableAssets;
            AssetItem? pathIdFallback = null;
            for (int i = 0; i < eager.Count; i++)
            {
                var candidate = eager[i];
                if (candidate.PathID != pathId)
                {
                    continue;
                }
                if (expectedType != ClassIDType.UnknownType && candidate.Type != expectedType)
                {
                    continue;
                }

                string candidateSf = candidate.SourceFile?.fileName ?? candidate.Handle?.SerializedFileName ?? string.Empty;
                if (string.IsNullOrWhiteSpace(sfName)
                    || string.Equals(candidateSf, sfName, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
                pathIdFallback ??= candidate;
            }

            if (pathIdFallback != null && string.IsNullOrWhiteSpace(sfName))
            {
                return pathIdFallback;
            }
        }

        // 4. Fallback lookup by name and type when PathID is unavailable
        if (pathId == 0 && !string.IsNullOrWhiteSpace(fallbackName) && expectedType != ClassIDType.UnknownType)
        {
            return FindAssetItemByNameAndType(fallbackName, expectedType, sfName, null);
        }

        return null;
    }

    internal async Task<AssetItem?> ResolveScene3DAssetItemAsync(
        string? sourceFileName,
        long pathId,
        ClassIDType expectedType,
        string? displayName)
    {
        string normalizedSourceFileName = AssetIndexArena.NormalizeSerializedFileName(sourceFileName);
        string effectiveSourceFileName = !string.IsNullOrWhiteSpace(normalizedSourceFileName)
            ? normalizedSourceFileName
            : (sourceFileName ?? string.Empty);

        var immediate = ResolveScene3DAssetItem(effectiveSourceFileName, pathId, expectedType, displayName);
        if (immediate != null)
        {
            return immediate;
        }

        if (string.IsNullOrWhiteSpace(effectiveSourceFileName) || pathId == 0)
        {
            return null;
        }

        string? diskPath = ResolveSceneDependencyDiskPath(effectiveSourceFileName);
        if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
        {
            return null;
        }

        try
        {
            await Task.Run(() =>
            {
                RemovePendingFileFromProgressiveQueue(diskPath);
                assetsManager.LoadFilesForPreview(diskPath);
                assetsManager.WaitForAssetsFileLoaded(effectiveSourceFileName, 5000);
            });
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Warning, $"Failed to load Scene 3D dependency '{effectiveSourceFileName}' from '{diskPath}': {ex.Message}");
            return null;
        }

        if (IsWindowClosingOrClosed)
        {
            return null;
        }

        return ResolveScene3DAssetItem(effectiveSourceFileName, pathId, expectedType, displayName);
    }

    private AssetHandle? TryFindIndexedHandle(string serializedFileName, long pathId)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName) || pathId == 0)
        {
            return null;
        }

        if (assetsManager.TryFindIndexedAssetByFileNameAndPathId(
            serializedFileName,
            pathId,
            out _,
            out _,
            out var indexedUniqueId,
            out _)
            && !string.IsNullOrWhiteSpace(indexedUniqueId))
        {
            return assetsManager.ProjectIndex.GetHandle(indexedUniqueId);
        }

        return null;
    }

    private AssetItem WrapHandleAsAssetItem(AssetHandle handle, string fallbackName)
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

    private AssetItem CreateAssetItemFromLoadedObject(AssetStudio.Object loadedObj, string fallbackName)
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

        var item = new AssetItem(loadedObj)
        {
            Name = resolvedName,
            UniqueID = !string.IsNullOrWhiteSpace(sfName)
                ? $"{sfName}#{loadedObj.m_PathID}"
                : loadedObj.m_PathID.ToString(CultureInfo.InvariantCulture)
        };
        return item;
    }

    private AssetItem? FindAssetItemByNameAndType(
        string assetName,
        ClassIDType expectedType,
        string? primaryFileName,
        string? secondaryFileName)
    {
        var eager = _eagerExportableAssets;
        for (int i = 0; i < eager.Count; i++)
        {
            var candidate = eager[i];
            if (candidate.Type == expectedType && string.Equals(candidate.Name, assetName, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        var loadedFiles = GetLoadedFilesSnapshot();
        for (int i = 0; i < loadedFiles.Count; i++)
        {
            var sf = loadedFiles[i];
            var sfObjects = sf?.SnapshotObjects();
            if (sfObjects == null || sfObjects.Length == 0)
            {
                continue;
            }
            for (int j = 0; j < sfObjects.Length; j++)
            {
                var obj = sfObjects[j];
                if (obj == null || obj.type != expectedType)
                {
                    continue;
                }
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
            if (string.IsNullOrWhiteSpace(fileCandidate))
            {
                continue;
            }

            foreach (var handle in assetsManager.ProjectIndex.GetHandlesForFile(fileCandidate))
            {
                if (handle.Type == expectedType && string.Equals(handle.Name, assetName, StringComparison.OrdinalIgnoreCase))
                {
                    return WrapHandleAsAssetItem(handle, assetName);
                }
            }
        }

        return null;
    }

    private AssetItem? TryResolveAttachedMonoBehaviourAssetItem(AssetItem gameObjectItem)
    {
        if (gameObjectItem.Asset is not GameObject go || go.m_Components == null)
        {
            return null;
        }

        for (int i = 0; i < go.m_Components.Length; i++)
        {
            if (go.m_Components[i].TryGet(out var comp) && comp is MonoBehaviour mb)
            {
                return CreateAssetItemFromLoadedObject(mb, string.IsNullOrWhiteSpace(mb.m_Name) ? go.m_Name : mb.m_Name);
            }
        }

        return null;
    }

    internal async Task<(AssetItem? AssetItem, bool IsScene3DTarget, Scene3DRenderItem? PickedItem)> ResolveInspectionTargetForRightTabAsync(bool preferScriptComponent)
    {
        if (ViewModel.Scene3DPreview.IsSceneModeActive && ViewModel.Scene3DPreview.SelectedItem != null)
        {
            var picked = ViewModel.Scene3DPreview.SelectedItem;
            if (_scene3DInspectOverrideTarget != null)
            {
                var overrideTarget = _scene3DInspectOverrideTarget;
                if (preferScriptComponent)
                {
                    var attachedScript = TryResolveAttachedMonoBehaviourAssetItem(overrideTarget);
                    if (attachedScript != null)
                    {
                        return (attachedScript, true, picked);
                    }
                }
                return (overrideTarget, true, picked);
            }

            if (AssetListDataGrid.SelectedItem is not AssetItem)
            {
                var resolved = await ResolveScene3DPickedAssetItemForInspectionAsync(picked, preferScriptComponent);
                if (resolved != null)
                {
                    return (resolved, true, picked);
                }
            }
        }

        return (AssetListDataGrid.SelectedItem as AssetItem, false, null);
    }

    private AssetReferenceItem? BuildAssetReferenceForScene3DTarget(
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
            if (assetsManager.TryFindIndexedAssetByFileNameAndPathId(
                resolvedSfName,
                resolvedPathId,
                out _,
                out _,
                out var indexedUniqueId,
                out var origin)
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
            // Fallback lookup by exact material/mesh name in eager list or project index
            if (!string.IsNullOrWhiteSpace(displayName))
            {
                var byName = FindAssetReferenceByNameAndType(displayName, assetType, typeName, relation);
                if (byName != null)
                {
                    return byName;
                }
            }

            return null;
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
        var eager = _eagerExportableAssets;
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

    private static GameObjectNode? FindMatchingLazySceneRoot(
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

    private static GameObjectNode? FindMatchingSceneTreeNode(
        IReadOnlyList<GameObjectNode> roots,
        Scene3DRenderItem item)
    {
        if (roots == null || roots.Count == 0)
        {
            return null;
        }

        GameObjectNode? pathIdOnlyFallback = null;
        GameObjectNode? hierarchyPathFallback = null;
        var stack = new Stack<GameObjectNode>(Math.Max(roots.Count, 32));
        for (int i = roots.Count - 1; i >= 0; i--)
        {
            if (roots[i] != null)
            {
                stack.Push(roots[i]);
            }
        }

        string targetPath = item.HierarchyPath ?? string.Empty;
        bool hasPathId = item.GameObjectPathId != 0;
        bool hasSfName = !string.IsNullOrWhiteSpace(item.SourceFileName);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.IsPlaceholder)
            {
                continue;
            }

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

    private static bool MatchesHierarchyPathSuffix(GameObjectNode node, string hierarchyPath)
    {
        var segments = hierarchyPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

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
