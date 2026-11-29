#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private bool _scene3DPickingHooksWired;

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
        }

        ViewModel.Scene3DPreview.FocusInHierarchyRequested += OnScene3DFocusInHierarchyRequested;
        ViewModel.Scene3DPreview.InspectMeshRequested += OnScene3DInspectMeshRequested;
        ViewModel.Scene3DPreview.InspectMaterialRequested += OnScene3DInspectMaterialRequested;
        ViewModel.Scene3DPreview.SelectionCleared += OnScene3DSelectionCleared;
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
        }

        ViewModel.Scene3DPreview.FocusInHierarchyRequested -= OnScene3DFocusInHierarchyRequested;
        ViewModel.Scene3DPreview.InspectMeshRequested -= OnScene3DInspectMeshRequested;
        ViewModel.Scene3DPreview.InspectMaterialRequested -= OnScene3DInspectMaterialRequested;
        ViewModel.Scene3DPreview.SelectionCleared -= OnScene3DSelectionCleared;
    }

    private void OnScene3DObjectPicked(Scene3DPickHit? hit)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        ViewModel.Scene3DPreview.SelectPickedItem(hit);
        if (hit == null)
        {
            StatusStripUpdate("Cleared 3D scene selection.");
            return;
        }

        var badge = ViewModel.Scene3DPreview.SelectedItemShadingModeBadge;
        var matPart = !string.IsNullOrWhiteSpace(hit.Item.MaterialName)
            ? $" | Material: {hit.Item.MaterialName}"
            : string.Empty;
        StatusStripUpdate(string.Create(
            CultureInfo.InvariantCulture,
            $"Selected 3D object: {hit.Item.Name} [{badge}]{matPart} ({hit.Distance:F1}m)"));
    }

    private void OnScene3DSelectionCleared()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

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

        var reference = BuildAssetReferenceForScene3DTarget(
            item.MaterialSourceFileName,
            item.MaterialPathId,
            ClassIDType.Material,
            "Material",
            string.IsNullOrWhiteSpace(item.MaterialName) ? item.Name : item.MaterialName,
            "Scene3D Pick");
        if (reference == null)
        {
            StatusStripUpdate($"Material asset reference is unavailable for '{item.Name}'.");
            return;
        }

        _ = NavigateToReferencedAssetCommandHandlerAsync(reference);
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
