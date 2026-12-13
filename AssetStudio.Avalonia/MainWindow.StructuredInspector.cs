#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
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
        AssetItem? selectedAssetItem = null;

        if (LeftTabControl?.SelectedIndex == 0)
        {
            selectedSceneNode = SceneTreeView?.SelectedItem as GameObjectNode ?? SceneHierarchy.SelectedNode;
        }

        if (selectedSceneNode == null)
        {
            selectedAssetItem = AssetListDataGrid?.SelectedItem as AssetItem;
        }

        if (selectedSceneNode == null && selectedAssetItem == null)
        {
            StatusStripUpdate("Select an asset or GameObject to open the Structured Inspector.");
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

        var loadingLabel = selectedSceneNode != null
            ? (!string.IsNullOrWhiteSpace(selectedSceneNode.Name) ? selectedSceneNode.Name : "GameObject")
            : (selectedAssetItem?.Name ?? "Asset");
        StatusStripUpdate($"Building structured inspector for {loadingLabel}...");

        try
        {
            AssetStudio.Object? targetObject = null;
            string? container = null;
            string? displayNameOverride = null;

            if (selectedSceneNode != null)
            {
                displayNameOverride = selectedSceneNode.Name;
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

            var preResolvedMonoBehaviourTrees = await ResolveMonoBehaviourTypeTreesForInspectorAsync(targetObject, token);
            token.ThrowIfCancellationRequested();

            var document = await Task.Run(() =>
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
                    cancellationToken: token);
            }, token);

            if (token.IsCancellationRequested || IsWindowClosingOrClosed)
            {
                return;
            }

            var viewModel = new StructuredInspectorViewModel(
                document: document,
                navigateToPPtrAsync: NavigateFromStructuredInspectorPPtrAsync,
                openWorkbenchAsync: () => OpenStructuredEditWorkbenchForInspectorAsync(document));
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

        if (!viewModel.ProbeContainer())
        {
            StatusStripUpdate("Structured edit workbench could not probe the inspector source file.");
            return;
        }

        var window = new StructuredEditWorkbenchWindow(viewModel);
        if (IsVisible)
        {
            await window.ShowDialog(this);
        }
        else
        {
            window.Show();
        }
    }
}
