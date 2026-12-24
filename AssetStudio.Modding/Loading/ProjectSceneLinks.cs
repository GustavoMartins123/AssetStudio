using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using static AssetStudio.Modding.ProjectAssetItems;

namespace AssetStudio.Modding
{
    internal static class ProjectSceneLinks
    {
        internal static void LinkAssetItemsToSceneNodesBackground(
            IReadOnlyList<SerializedFile> assetsFileList,
            Dictionary<GameObject, GameObjectNode> treeNodeDictionary,
            Dictionary<AssetStudio.Object, AssetItem> objectAssetItemDic)
        {
            foreach (var assetsFile in assetsFileList)
            {
                foreach (var asset in assetsFile.SnapshotObjects())
                {
                    if (asset is not GameObject gameObject || !treeNodeDictionary.TryGetValue(gameObject, out var node))
                    {
                        continue;
                    }

                    if (objectAssetItemDic.TryGetValue(gameObject, out var gameObjectItem))
                    {
                        gameObjectItem.TreeNode = node;
                    }

                    foreach (var pptr in gameObject.m_Components)
                    {
                        if (!pptr.TryGet(out var component))
                        {
                            continue;
                        }

                        if (objectAssetItemDic.TryGetValue(component, out var componentItem))
                        {
                            componentItem.TreeNode = node;
                        }

                        if (component is MeshFilter meshFilter
                            && meshFilter.m_Mesh.TryGet(out var mesh)
                            && objectAssetItemDic.TryGetValue(mesh, out var meshItem))
                        {
                            meshItem.TreeNode = node;
                        }
                        else if (component is SkinnedMeshRenderer skinnedMeshRenderer
                            && skinnedMeshRenderer.m_Mesh.TryGet(out var skinnedMesh)
                            && objectAssetItemDic.TryGetValue(skinnedMesh, out var skinnedMeshItem))
                        {
                            skinnedMeshItem.TreeNode = node;
                        }
                    }
                }
            }
        }

        internal static void LinkFbxSubAssetsToSceneNodesBackground(
            IReadOnlyList<AssetItem> localExportableAssets,
            IReadOnlyList<GameObjectNode> localSceneTreeNodes,
            CancellationToken cancellationToken = default)
        {
            var count = localExportableAssets.Count;
            if (count == 0)
            {
                return;
            }

            var fbxContainers = new string?[count];
            var treeNodes = new GameObjectNode?[count];
            var anyFbx = 0;
            if (count >= ProjectLoadingService.ParallelFbxContainerThreshold)
            {
                Parallel.For(0, count, CreateStructureBuildParallelOptions(cancellationToken), index =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = localExportableAssets[index];
                    treeNodes[index] = item.TreeNode;
                    var container = ResolveFbxContainerFast(item.Container);
                    fbxContainers[index] = container;
                    if (container != null)
                    {
                        Volatile.Write(ref anyFbx, 1);
                    }
                });
            }
            else
            {
                for (int index = 0; index < count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = localExportableAssets[index];
                    treeNodes[index] = item.TreeNode;
                    var container = ResolveFbxContainerFast(item.Container);
                    fbxContainers[index] = container;
                    if (container != null)
                    {
                        anyFbx = 1;
                    }
                }
            }

            if (anyFbx == 0)
            {
                return;
            }

            var fbxNodes = ResolveFbxNodes(treeNodes, fbxContainers, localSceneTreeNodes);
            if (fbxNodes.Count == 0)
            {
                return;
            }

            for (int index = 0; index < count; index++)
            {
                var fbxContainer = fbxContainers[index];
                if (fbxContainer == null || !fbxNodes.TryGetValue(fbxContainer, out var node))
                {
                    continue;
                }

                var item = localExportableAssets[index];
                item.TreeNode = node;
                if (item.Asset is Mesh or Animator)
                {
                    var fbxName = Path.GetFileNameWithoutExtension(fbxContainer);
                    if (!string.IsNullOrEmpty(fbxName))
                    {
                        item.Name = fbxName;
                    }
                }
            }
        }

        internal static string? ResolveFbxContainerFast(string? container)
        {
            if (string.IsNullOrEmpty(container) || !container.Contains(".fbx", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return AssetExportService.GetFbxContainerPath(container);
        }

        internal static Dictionary<string, GameObjectNode> BuildFbxSceneNameIndex(IReadOnlyList<GameObjectNode> roots)
        {
            var index = new Dictionary<string, GameObjectNode>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<GameObjectNode>();
            for (int r = 0; r < roots.Count; r++)
            {
                IndexSubtree(roots[r], index, stack);
            }

            return index;
        }

        internal static Dictionary<string, GameObjectNode> BuildFbxSceneSubtreeIndex(GameObjectNode root)
        {
            var index = new Dictionary<string, GameObjectNode>(StringComparer.OrdinalIgnoreCase);
            IndexSubtree(root, index, new Stack<GameObjectNode>());
            return index;
        }

        private static void IndexSubtree(GameObjectNode root, Dictionary<string, GameObjectNode> index, Stack<GameObjectNode> stack)
        {
            stack.Clear();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node.GameObject != null && node.Name is { } name)
                {
                    index.TryAdd(name, node);
                }

                var children = node.Children;
                for (int i = children.Count - 1; i >= 0; i--)
                {
                    stack.Push(children[i]);
                }
            }
        }

        internal static Dictionary<string, GameObjectNode> ResolveFbxNodes(
            IReadOnlyList<GameObjectNode?> itemTreeNodes,
            IReadOnlyList<string?> fbxContainers,
            IReadOnlyList<GameObjectNode> roots)
        {
            if (itemTreeNodes.Count != fbxContainers.Count)
            {
                throw new ArgumentException("Tree node and container lists must have the same length.", nameof(fbxContainers));
            }

            var fbxNodes = new Dictionary<string, GameObjectNode>(StringComparer.OrdinalIgnoreCase);

            Dictionary<GameObjectNode, Dictionary<string, GameObjectNode>>? subtreeIndices = null;
            for (int i = 0; i < itemTreeNodes.Count; i++)
            {
                var treeNode = itemTreeNodes[i];
                if (treeNode?.GameObject == null)
                {
                    continue;
                }

                var fbxContainer = fbxContainers[i];
                if (fbxContainer == null || fbxNodes.ContainsKey(fbxContainer))
                {
                    continue;
                }

                var root = treeNode;
                while (root.Parent?.GameObject != null)
                {
                    root = root.Parent;
                }

                subtreeIndices ??= new Dictionary<GameObjectNode, Dictionary<string, GameObjectNode>>(ReferenceEqualityComparer.Instance);
                if (!subtreeIndices.TryGetValue(root, out var subtreeIndex))
                {
                    subtreeIndex = BuildFbxSceneSubtreeIndex(root);
                    subtreeIndices.Add(root, subtreeIndex);
                }

                var fbxName = Path.GetFileNameWithoutExtension(fbxContainer);
                fbxNodes.Add(fbxContainer, subtreeIndex.TryGetValue(fbxName, out var namedRoot) ? namedRoot : root);
            }

            Dictionary<string, GameObjectNode>? sceneIndex = null;
            for (int i = 0; i < fbxContainers.Count; i++)
            {
                var fbxContainer = fbxContainers[i];
                if (fbxContainer == null || fbxNodes.ContainsKey(fbxContainer))
                {
                    continue;
                }

                sceneIndex ??= BuildFbxSceneNameIndex(roots);
                var fbxName = Path.GetFileNameWithoutExtension(fbxContainer);
                if (sceneIndex.TryGetValue(fbxName, out var node))
                {
                    fbxNodes[fbxContainer] = node;
                }
            }

            return fbxNodes;
        }
    }
}
