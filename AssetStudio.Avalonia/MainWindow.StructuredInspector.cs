#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private CancellationTokenSource? _structuredInspectorLoadCts;

    internal async Task OpenStructuredInspectorCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        GameObjectNode? selectedSceneNode = null;
        AssetReferenceItem? selectedReferenceItem = null;
        AssetItem? selectedAssetItem = null;

        if (RightTabControl?.SelectedIndex == 2)
        {
            selectedReferenceItem = (ReferencesListBox?.SelectedItem as AssetReferenceItem)
                ?? (ReferencedByListBox?.SelectedItem as AssetReferenceItem);
            if (selectedReferenceItem != null && !selectedReferenceItem.IsNavigable)
            {
                selectedReferenceItem = null;
            }
        }

        if (selectedReferenceItem == null && LeftTabControl?.SelectedIndex == 0)
        {
            selectedSceneNode = SceneTreeView?.SelectedItem as GameObjectNode ?? SceneHierarchy.SelectedNode;
        }

        if (selectedReferenceItem == null && selectedSceneNode == null)
        {
            selectedAssetItem = AssetListDataGrid?.SelectedItem as AssetItem;
        }

        if (selectedReferenceItem == null && selectedSceneNode == null && selectedAssetItem == null)
        {
            StatusStripUpdate("Select an asset, Reference Graph target, or GameObject to open the Structured Inspector.");
            return;
        }

        var previousCts = Interlocked.Exchange(ref _structuredInspectorLoadCts, new CancellationTokenSource());
        if (previousCts != null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch
            {
            }
            finally
            {
                previousCts.Dispose();
            }
        }

        var currentCts = _structuredInspectorLoadCts!;
        var token = currentCts.Token;

        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        var scanResultSnapshot = currentScanResult;
        var folderPath = GetCurrentCacheFolderPath();
        var loadedFilesSnapshot = GetLoadedFilesSnapshot();

        var loadingLabel = selectedReferenceItem != null
            ? (!string.IsNullOrWhiteSpace(selectedReferenceItem.Name) ? selectedReferenceItem.Name : "Referenced Asset")
            : (selectedSceneNode != null
                ? (!string.IsNullOrWhiteSpace(selectedSceneNode.Name) ? selectedSceneNode.Name : "GameObject")
                : (selectedAssetItem?.Name ?? "Asset"));
        StatusStripUpdate($"Building structured inspector for {loadingLabel}...");

        try
        {
            AssetStudio.Object? targetObject = null;
            string? container = null;
            string? displayNameOverride = null;
            string? hierarchyPathOverride = null;
            var sourceOrigin = StructuredInspectorSourceOrigin.DirectObject;

            if (selectedReferenceItem != null)
            {
                sourceOrigin = StructuredInspectorSourceOrigin.ReferenceGraph;
                displayNameOverride = selectedReferenceItem.Name;
                targetObject = await ResolveReferenceItemForInspectorAsync(selectedReferenceItem, token);
                if (targetObject == null)
                {
                    if (!IsWindowClosingOrClosed && !token.IsCancellationRequested)
                    {
                        StatusStripUpdate($"Could not materialize reference '{loadingLabel}' for Structured Inspector.");
                    }

                    return;
                }
            }
            else if (selectedSceneNode != null)
            {
                sourceOrigin = StructuredInspectorSourceOrigin.SceneHierarchy;
                displayNameOverride = selectedSceneNode.Name;
                hierarchyPathOverride = GameObjectInspectorService.BuildHierarchyPath(selectedSceneNode);
                targetObject = await ResolveSceneNodeGameObjectForInspectorAsync(selectedSceneNode, token);
                if (targetObject == null)
                {
                    if (!IsWindowClosingOrClosed && !token.IsCancellationRequested)
                    {
                        StatusStripUpdate($"Selected scene node '{loadingLabel}' has no materialized GameObject to inspect.");
                    }

                    return;
                }
            }
            else if (selectedAssetItem != null)
            {
                sourceOrigin = StructuredInspectorSourceOrigin.AssetList;
                container = selectedAssetItem.Container;
                displayNameOverride = selectedAssetItem.Name;
                targetObject = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    return ResolveAssetForPreview(selectedAssetItem);
                }, token);

                if (targetObject == null)
                {
                    if (!IsWindowClosingOrClosed && !token.IsCancellationRequested)
                    {
                        StatusStripUpdate($"Could not materialize '{loadingLabel}' for Structured Inspector.");
                    }

                    return;
                }
            }

            if (targetObject == null || token.IsCancellationRequested || IsWindowClosingOrClosed)
            {
                return;
            }

            var document = await BuildUnifiedInspectorDocumentAsync(
                targetObject,
                sourceOrigin,
                container,
                displayNameOverride,
                hierarchyPathOverride,
                loadedFilesSnapshot,
                scanResultSnapshot,
                folderPath,
                token);

            if (token.IsCancellationRequested || IsWindowClosingOrClosed)
            {
                return;
            }

            StructuredInspectorViewModel? viewModel = null;
            viewModel = new StructuredInspectorViewModel(
                document: document,
                navigateToPPtrAsync: NavigateFromStructuredInspectorPPtrAsync,
                openWorkbenchAsync: () => OpenStructuredEditWorkbenchForInspectorAsync(viewModel?.Document ?? document),
                inspectReferenceAsync: refItem => BuildInspectorDocumentForReferenceAsync(refItem),
                revealReferenceInMainWindowAsync: RevealFromStructuredInspectorReferenceAsync,
                livePreviewChangedAsync: commands => ApplyStructuredEditsLivePreviewAsync(commands));
            var window = new StructuredInspectorWindow(viewModel);

            if (IsVisible)
            {
                window.Show(this);
            }
            else
            {
                window.Show();
            }

            StatusStripUpdate($"Opened Structured Inspector: {document.ObjectName} ({document.TotalFieldCount} fields, {document.TotalPPtrCount} PPtrs)");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"Structured Inspector failed for {loadingLabel}: {ex}");
            if (!IsWindowClosingOrClosed)
            {
                StatusStripUpdate($"Structured Inspector error: {ex.Message}");
            }
        }
    }

    private async Task<GameObject?> ResolveSceneNodeGameObjectForInspectorAsync(GameObjectNode node, CancellationToken token)
    {
        if (node.GameObject != null)
        {
            return node.GameObject;
        }

        if (node.CachedGameObjectPathId == 0)
        {
            return null;
        }

        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var hydratedGo = SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                assetsManager,
                node,
                resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                beforeLoadFile: RemovePendingFileFromProgressiveQueue,
                cancellationToken: token);

            if (hydratedGo?.assetsFile != null)
            {
                var hydratedSceneRoot = SceneGlbExportService.FindSceneRootNode(node);
                if (hydratedSceneRoot.IsLazySceneRoot && hydratedSceneRoot.IsSceneLoaded)
                {
                    _hydratedLazySceneLru.AttachFiles(hydratedSceneRoot, new[] { hydratedGo.assetsFile });
                }
            }

            return hydratedGo ?? node.GameObject;
        }, token);
    }

    private async Task<Dictionary<long, TypeTree>> ResolveMonoBehaviourTypeTreesForInspectorAsync(
        AssetStudio.Object targetObject,
        CancellationToken token)
    {
        var trees = new Dictionary<long, TypeTree>();

        if (targetObject is MonoBehaviour singleMb && singleMb.serializedType?.m_Type == null)
        {
            var tree = await TryResolveMonoBehaviourTypeTreeSafeAsync(singleMb, token);
            if (tree != null)
            {
                trees[singleMb.m_PathID] = tree;
            }

            return trees;
        }

        if (targetObject is GameObject gameObject && gameObject.m_Components != null)
        {
            var sourceFile = gameObject.assetsFile;
            for (var i = 0; i < gameObject.m_Components.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var compPtr = gameObject.m_Components[i];
                if (compPtr == null || compPtr.IsNull)
                {
                    continue;
                }

                var compObj = ResolveAttachedComponentForInspector(sourceFile, compPtr.m_FileID, compPtr.m_PathID);
                if (compObj is MonoBehaviour mb && mb.serializedType?.m_Type == null && !trees.ContainsKey(mb.m_PathID))
                {
                    var tree = await TryResolveMonoBehaviourTypeTreeSafeAsync(mb, token);
                    if (tree != null)
                    {
                        trees[mb.m_PathID] = tree;
                    }
                }
            }
        }

        return trees;
    }

    private async Task<TypeTree?> TryResolveMonoBehaviourTypeTreeSafeAsync(MonoBehaviour mb, CancellationToken token)
    {
        try
        {
            return await MonoBehaviourToTypeTree(mb, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Warning, $"MonoBehaviour TypeTree fallback unavailable for PathID {mb.m_PathID}: {ex.Message}");
            return null;
        }
    }

    private AssetStudio.Object? ResolveAttachedComponentForInspector(SerializedFile? sourceFile, int fileId, long pathId)
    {
        if (sourceFile == null || pathId == 0)
        {
            return null;
        }

        SerializedFile? targetFile = null;
        if (fileId == 0)
        {
            targetFile = sourceFile;
        }
        else if (fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[fileId - 1];
            assetsManager.TryFindSerializedFile(ext?.fileName, ext?.pathName, out targetFile);
        }

        if (targetFile == null)
        {
            return null;
        }

        if (targetFile.TryGetObject(pathId, out var loadedObj) && loadedObj != null)
        {
            return loadedObj;
        }

        if (assetsManager.LazyLoading)
        {
            var uniqueId = AssetHandle.BuildUniqueID(targetFile, pathId);
            var handle = assetsManager.ProjectIndex.GetHandle(uniqueId);
            if (handle != null && handle.SourceFile != null)
            {
                return assetsManager.ResolveHandle(handle);
            }
        }

        return null;
    }

    private Task NavigateFromStructuredInspectorPPtrAsync(StructuredInspectorNode node)
    {
        if (node == null || !node.IsPPtrNavigable || IsWindowClosingOrClosed)
        {
            return Task.CompletedTask;
        }

        var referenceItem = node.ToReferenceItem();
        if (referenceItem == null)
        {
            return Task.CompletedTask;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            return NavigateToReferencedAssetCoreAsync(referenceItem, recordHistory: true);
        }

        return Dispatcher.UIThread.InvokeAsync(() => NavigateToReferencedAssetCoreAsync(referenceItem, recordHistory: true));
    }

    private async Task OpenStructuredEditWorkbenchForInspectorAsync(StructuredInspectorDocument document)
    {
        if (document == null || !document.HasSourceFilePath)
        {
            StatusStripUpdate("The selected inspector document has no source file path for editing.");
            return;
        }

        var viewModel = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: document.SourceFilePath,
            initialTargetPathId: document.PathId,
            initialSerializedFileName: document.SerializedFileName);

        StatusStripUpdate($"Probing '{document.ObjectName}' in Structured Edit Workbench...");
        if (!await viewModel.ProbeContainerAsync())
        {
            StatusStripUpdate("Structured edit workbench could not probe the inspector source file.");
            return;
        }

        void OnLivePreviewCommandsChanged(IReadOnlyList<AssetEditCommand> commands)
        {
            _ = ApplyStructuredEditsLivePreviewAsync(commands);
        }

        viewModel.LivePreviewCommandsChanged += OnLivePreviewCommandsChanged;
        var window = new StructuredEditWorkbenchWindow(viewModel);
        try
        {
            if (IsVisible)
            {
                await window.ShowDialog(this);
            }
            else
            {
                window.Show();
            }
        }
        finally
        {
            viewModel.LivePreviewCommandsChanged -= OnLivePreviewCommandsChanged;
            await ApplyStructuredEditsLivePreviewAsync(Array.Empty<AssetEditCommand>());
        }
    }

    private async Task<StructuredInspectorDocument> BuildUnifiedInspectorDocumentAsync(
        AssetStudio.Object targetObject,
        StructuredInspectorSourceOrigin sourceOrigin,
        string? container,
        string? displayNameOverride,
        string? hierarchyPathOverride,
        IReadOnlyList<SerializedFile> loadedFilesSnapshot,
        ProjectScanResult? scanResultSnapshot,
        string? folderPath,
        CancellationToken token)
    {
        var preResolvedMonoBehaviourTrees = await ResolveMonoBehaviourTypeTreesForInspectorAsync(targetObject, token);
        token.ThrowIfCancellationRequested();

        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var semanticLookup = BuildSemanticOutgoingLookupBackground(
                targetObject.assetsFile,
                targetObject.m_PathID,
                scanResultSnapshot,
                folderPath);

            return StructuredInspectorService.Build(
                target: targetObject,
                container: container,
                displayNameOverride: displayNameOverride,
                pptrResolver: (srcFile, fileId, pathId, fallbackType, relation) =>
                    ResolvePPtrMetadataForInspector(srcFile, fileId, pathId, fallbackType, relation, semanticLookup),
                monoBehaviourTypeTreeResolver: mb =>
                    preResolvedMonoBehaviourTrees.TryGetValue(mb.m_PathID, out var tt) ? tt : null,
                componentObjectResolver: ResolveAttachedComponentForInspector,
                projectIndex: assetsManager.ProjectIndex,
                options: StructuredInspectorBuildOptions.Default,
                cancellationToken: token,
                sourceOrigin: sourceOrigin,
                hierarchyPathOverride: hierarchyPathOverride,
                loadedFiles: loadedFilesSnapshot);
        }, token);
    }

    private async Task<StructuredInspectorDocument?> BuildInspectorDocumentForReferenceAsync(AssetReferenceItem referenceItem)
    {
        if (referenceItem == null || !referenceItem.IsNavigable || IsWindowClosingOrClosed)
        {
            return null;
        }

        var token = _structuredInspectorLoadCts?.Token ?? CancellationToken.None;
        var targetObj = await ResolveReferenceItemForInspectorAsync(referenceItem, token);
        if (targetObj == null || token.IsCancellationRequested || IsWindowClosingOrClosed)
        {
            return null;
        }

        return await BuildUnifiedInspectorDocumentAsync(
            targetObj,
            StructuredInspectorSourceOrigin.ReferenceGraph,
            container: null,
            displayNameOverride: referenceItem.Name,
            hierarchyPathOverride: null,
            loadedFilesSnapshot: GetLoadedFilesSnapshot(),
            scanResultSnapshot: currentScanResult,
            folderPath: GetCurrentCacheFolderPath(),
            token: token);
    }

    private async Task<AssetStudio.Object?> ResolveReferenceItemForInspectorAsync(
        AssetReferenceItem referenceItem,
        CancellationToken token)
    {
        var loadedFiles = GetLoadedFilesSnapshot();
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (referenceItem.PathId != 0)
            {
                for (int i = 0; i < loadedFiles.Count; i++)
                {
                    var sf = loadedFiles[i];
                    if (!string.IsNullOrWhiteSpace(referenceItem.SerializedFileName)
                        && !string.Equals(sf.fileName, referenceItem.SerializedFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (sf.TryGetObject(referenceItem.PathId, out var obj) && obj != null)
                    {
                        return obj;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(referenceItem.AssetUniqueId))
            {
                var handle = assetsManager.ProjectIndex.GetHandle(referenceItem.AssetUniqueId);
                if (handle?.SourceFile != null)
                {
                    return assetsManager.ResolveHandle(handle);
                }
            }

            return null;
        }, token);
    }

    private Task RevealFromStructuredInspectorReferenceAsync(AssetReferenceItem referenceItem)
    {
        if (referenceItem == null || !referenceItem.IsNavigable || IsWindowClosingOrClosed)
        {
            return Task.CompletedTask;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            return NavigateToReferencedAssetCoreAsync(referenceItem, recordHistory: true);
        }

        return Dispatcher.UIThread.InvokeAsync(() => NavigateToReferencedAssetCoreAsync(referenceItem, recordHistory: true));
    }

    private async Task ApplyStructuredEditsLivePreviewAsync(IReadOnlyList<AssetEditCommand> stagedCommands)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (stagedCommands == null || stagedCommands.Count == 0)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                PreviewSession.ShaderPreview.ClearLiveMaterialOverride();
                GLPreviewControl?.ClearScene3DLiveMaterialOverrides();
                GLPreviewControl?.ClearScene3DLiveTransformOverrides();
            });
            return;
        }

        var loadedFiles = GetLoadedFilesSnapshot();
        var (materialOverrides, transformOverrides) = await Task.Run(() =>
        {
            var matList = new List<MaterialLivePreviewOverride>();
            var trList = new List<Scene3DLiveTransformOverride>();
            var seenTargets = new HashSet<(string File, long PathId)>();

            foreach (var cmd in stagedCommands)
            {
                var key = (cmd.Target.SerializedFileName ?? string.Empty, cmd.Target.PathId);
                if (!seenTargets.Add(key))
                {
                    continue;
                }

                var sf = loadedFiles.FirstOrDefault(f =>
                    string.Equals(f.fileName, key.Item1, StringComparison.OrdinalIgnoreCase))
                    ?? loadedFiles.FirstOrDefault(f => f.ObjectInfoDic.ContainsKey(key.PathId));
                if (sf == null || !sf.TryGetObject(key.PathId, out var obj) || obj == null)
                {
                    continue;
                }

                if (obj is Material mat)
                {
                    var liveMat = StructuredLivePreviewBridge.TryBuildMaterialLiveOverride(mat, stagedCommands, sf);
                    if (liveMat != null)
                    {
                        matList.Add(liveMat);
                    }
                }
                else if (obj is Transform tr)
                {
                    var liveTr = StructuredLivePreviewBridge.TryBuildTransformLiveOverride(tr, stagedCommands);
                    if (liveTr != null)
                    {
                        trList.Add(liveTr);
                    }
                }
            }

            return (matList, trList);
        });

        if (IsWindowClosingOrClosed)
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (materialOverrides.Count == 0)
            {
                PreviewSession.ShaderPreview.ClearLiveMaterialOverride();
                GLPreviewControl?.ClearScene3DLiveMaterialOverrides();
            }
            else
            {
                foreach (var liveMat in materialOverrides)
                {
                    if (PreviewSession.ShaderPreview.IsActive)
                    {
                        PreviewSession.ShaderPreview.ApplyLiveMaterialOverride(liveMat);
                    }
                    GLPreviewControl?.ApplyScene3DLiveMaterialOverride(liveMat);
                }
            }

            if (transformOverrides.Count == 0)
            {
                GLPreviewControl?.ClearScene3DLiveTransformOverrides();
            }
            else
            {
                foreach (var liveTr in transformOverrides)
                {
                    GLPreviewControl?.ApplyScene3DLiveTransformOverride(liveTr);
                }
            }
        });
    }
}
