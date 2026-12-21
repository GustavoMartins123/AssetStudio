using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio
{
    public sealed partial class GltfExporter
    {
        // ------------------------------------------------------------------
        // Meshes, Skinning & Morph Targets
        // ------------------------------------------------------------------

        private (Dictionary<string, ImportedMorph> ByPath, Dictionary<int, ImportedMorph> ByNode) BuildMorphLookup(List<ImportedMorph>? morphList)
        {
            var byPath = new Dictionary<string, ImportedMorph>(StringComparer.Ordinal);
            var byNode = new Dictionary<int, ImportedMorph>();
            if (!_exportBlendShape || morphList == null)
            {
                return (byPath, byNode);
            }

            for (int i = 0; i < morphList.Count; i++)
            {
                var morph = morphList[i];
                if (morph == null || morph.Channels == null || morph.Channels.Count == 0)
                {
                    continue;
                }

                var normPath = NormalizeFramePath(morph.Path);
                if (!byPath.ContainsKey(normPath))
                {
                    byPath[normPath] = morph;
                }

                if (TryResolveNodeIndex(morph.Path, out int morphNodeIdx) && !byNode.ContainsKey(morphNodeIdx))
                {
                    byNode[morphNodeIdx] = morph;
                }
            }

            return (byPath, byNode);
        }

        private readonly HashSet<int> _staticMeshNodes = new HashSet<int>();

        private void BuildSkeletonGroups(List<ImportedMesh>? meshList)
        {
            _meshIndexToSkeletonGroup.Clear();
            _staticMeshNodes.Clear();
            if (meshList == null || meshList.Count == 0)
            {
                return;
            }

            var entries = new List<(int MeshIndex, HashSet<int> Joints, int CommonAncestor, List<int> JointRoots)>();
            var globalAllJoints = new HashSet<int>();

            for (int m = 0; m < meshList.Count; m++)
            {
                var mesh = meshList[m];
                if (mesh == null || mesh.EffectiveVertexCount == 0 || !HasAnySubmeshFaces(mesh))
                {
                    continue;
                }

                int targetNode = mesh.TargetFrame != null && _nodeByFrame.TryGetValue(mesh.TargetFrame, out int exactFrameNode)
                    ? exactFrameNode
                    : (TryResolveNodeIndex(mesh.Path, out int foundTargetNode) ? foundTargetNode : -1);

                bool isSkinnedMesh = false;
                if (_exportSkins && mesh.BoneList != null && mesh.BoneList.Count > 0)
                {
                    var joints = new HashSet<int>();
                    for (int b = 0; b < mesh.BoneList.Count; b++)
                    {
                        if (TryResolveNodeIndex(mesh.BoneList[b]?.Path, out int jointIdx))
                        {
                            joints.Add(jointIdx);
                        }
                    }

                    bool collapsedToSceneRootOnly = mesh.BoneList.Count > 1
                        && joints.Count == 1
                        && _sceneRootNodes.Count > 0
                        && joints.Contains(_sceneRootNodes[0]);

                    if (joints.Count > 0 && !collapsedToSceneRootOnly)
                    {
                        isSkinnedMesh = true;
                        int? ca = FindCommonAncestor(joints.ToList());
                        if (ca.HasValue)
                        {
                            var jointRoots = CollectJointRoots(joints);
                            entries.Add((m, joints, ca.Value, jointRoots));
                            globalAllJoints.UnionWith(joints);
                        }
                    }
                }

                if (!isSkinnedMesh && targetNode >= 0)
                {
                    _staticMeshNodes.Add(targetNode);
                }
            }

            if (!_exportSkins || entries.Count == 0)
            {
                return;
            }

            int originalNodeCount = _nodes.Count;
            var staticMeshOutsideJointsCount = new int[originalNodeCount];
            var totalJointsInSubtreeCount = new int[originalNodeCount];
            ComputeSubtreeRigMetrics(originalNodeCount, globalAllJoints, staticMeshOutsideJointsCount, totalJointsInSubtreeCount);

            bool IsDedicatedRigContainer(int candidate)
            {
                return candidate >= 0
                    && candidate < originalNodeCount
                    && !_staticMeshNodes.Contains(candidate)
                    && !_nodes[candidate].Mesh.HasValue
                    && !globalAllJoints.Contains(candidate)
                    && staticMeshOutsideJointsCount[candidate] == 0;
            }

            bool HasCleanJointAncestorLink(HashSet<int> ancestorJoints, List<int> descendantRoots)
            {
                for (int i = 0; i < descendantRoots.Count; i++)
                {
                    int cur = _nodeParentIndices[descendantRoots[i]];
                    int guard = 0;
                    while (cur >= 0 && guard++ <= _nodeParentIndices.Count)
                    {
                        if (ancestorJoints.Contains(cur))
                        {
                            return true;
                        }
                        if (cur < originalNodeCount && (_staticMeshNodes.Contains(cur) || staticMeshOutsideJointsCount[cur] > 0))
                        {
                            break;
                        }
                        cur = _nodeParentIndices[cur];
                    }
                }
                return false;
            }

            bool TryGetSharedImmediateParent(List<int> rootsA, List<int> rootsB, out int sharedParent)
            {
                sharedParent = -1;
                if (rootsA.Count == 0 || rootsB.Count == 0)
                {
                    return false;
                }

                int parentCandidate = _nodeParentIndices[rootsA[0]];
                if (parentCandidate < 0)
                {
                    return false;
                }

                for (int i = 1; i < rootsA.Count; i++)
                {
                    if (_nodeParentIndices[rootsA[i]] != parentCandidate)
                    {
                        return false;
                    }
                }

                for (int i = 0; i < rootsB.Count; i++)
                {
                    if (_nodeParentIndices[rootsB[i]] != parentCandidate)
                    {
                        return false;
                    }
                }

                sharedParent = parentCandidate;
                return true;
            }

            int count = entries.Count;
            var parent = new int[count];
            for (int i = 0; i < count; i++) parent[i] = i;

            int Find(int x)
            {
                while (parent[x] != x)
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }

            void Union(int a, int b)
            {
                int ra = Find(a);
                int rb = Find(b);
                if (ra != rb) parent[ra] = rb;
            }

            for (int a = 0; a < count; a++)
            {
                for (int b = a + 1; b < count; b++)
                {
                    if (Find(a) == Find(b))
                    {
                        continue;
                    }

                    bool merge = entries[a].Joints.Overlaps(entries[b].Joints);
                    if (!merge)
                    {
                        if (HasCleanJointAncestorLink(entries[a].Joints, entries[b].JointRoots)
                            || HasCleanJointAncestorLink(entries[b].Joints, entries[a].JointRoots))
                        {
                            // One skin's root joint hangs directly off another skin's joint hierarchy
                            // (e.g. HeadPart bones under BodyPart's Spine) with no static mesh container between them.
                            merge = true;
                        }
                        else if (TryGetSharedImmediateParent(entries[a].JointRoots, entries[b].JointRoots, out int sharedParent)
                            && IsDedicatedRigContainer(sharedParent))
                        {
                            // Sibling joint roots under the same dedicated rig/character container
                            // (no static mesh attached to it and no unrelated static room/scene subtrees).
                            merge = true;
                        }
                    }

                    if (merge)
                    {
                        Union(a, b);
                    }
                }
            }

            var grouped = new Dictionary<int, List<int>>();
            for (int i = 0; i < count; i++)
            {
                int r = Find(i);
                if (!grouped.TryGetValue(r, out var list))
                {
                    list = new List<int>();
                    grouped[r] = list;
                }
                list.Add(i);
            }

            var usedArmatureNodes = new HashSet<int>();

            foreach (var list in grouped.Values)
            {
                var allJoints = new HashSet<int>();
                for (int i = 0; i < list.Count; i++)
                {
                    allJoints.UnionWith(entries[list[i]].Joints);
                }

                int? groupCommon = FindCommonAncestor(allJoints.ToList());
                if (!groupCommon.HasValue)
                {
                    continue;
                }

                bool IsEligibleArmatureNode(int candidate)
                {
                    return IsDedicatedRigContainer(candidate)
                        && !usedArmatureNodes.Contains(candidate)
                        && totalJointsInSubtreeCount[candidate] == allJoints.Count;
                }

                // Blender (glTF-Blender-IO) creates one Armature at the deepest common ancestor of
                // (joints + skeleton), stepping up to parent if that ancestor is itself a joint.
                // Never climb onto a node that has a static mesh attached or unrelated static scene
                // subtrees; insert an identity local Armature wrapper when needed so static meshes
                // stay untouched and each rig preserves its exact local/world rest pose.
                int armatureNode;
                int skeletonNode;

                if (allJoints.Contains(groupCommon.Value))
                {
                    int rootJoint = groupCommon.Value;
                    int parentIdx = _nodeParentIndices[rootJoint];
                    if (IsEligibleArmatureNode(parentIdx))
                    {
                        armatureNode = parentIdx;
                        skeletonNode = parentIdx;
                    }
                    else
                    {
                        armatureNode = InsertIdentityArmatureWrapper($"{_nodes[rootJoint].Name}_Armature", parentIdx, new[] { rootJoint });
                        skeletonNode = armatureNode;
                    }
                }
                else if (IsEligibleArmatureNode(groupCommon.Value))
                {
                    armatureNode = groupCommon.Value;
                    skeletonNode = groupCommon.Value;
                }
                else
                {
                    var branchesUnderCommon = CollectDirectBranchesLeadingToNodes(groupCommon.Value, allJoints);
                    bool canWrapCleanBranches = branchesUnderCommon.Count > 0;
                    int branchJointSum = 0;
                    for (int i = 0; i < branchesUnderCommon.Count; i++)
                    {
                        int branch = branchesUnderCommon[i];
                        if (branch < 0 || branch >= originalNodeCount || staticMeshOutsideJointsCount[branch] > 0)
                        {
                            canWrapCleanBranches = false;
                            break;
                        }
                        branchJointSum += totalJointsInSubtreeCount[branch];
                    }

                    if (canWrapCleanBranches && branchJointSum == allJoints.Count)
                    {
                        armatureNode = InsertIdentityArmatureWrapper(
                            $"{_nodes[branchesUnderCommon[0]].Name}_Armature",
                            groupCommon.Value,
                            branchesUnderCommon);
                        skeletonNode = armatureNode;
                    }
                    else
                    {
                        armatureNode = -1;
                        skeletonNode = -1;
                    }
                }

                if (armatureNode >= 0)
                {
                    usedArmatureNodes.Add(armatureNode);
                }

                var group = new SkinSkeletonGroup(skeletonNode, armatureNode);

                for (int i = 0; i < list.Count; i++)
                {
                    _meshIndexToSkeletonGroup[entries[list[i]].MeshIndex] = group;
                }
            }
        }

        private static bool HasAnySubmeshFaces(ImportedMesh mesh) => mesh.HasAnySubmeshFaces();

        private List<int> CollectJointRoots(HashSet<int> joints)
        {
            var roots = new List<int>();
            foreach (int j in joints)
            {
                bool hasJointAncestor = false;
                int cur = _nodeParentIndices[j];
                int guard = 0;
                while (cur >= 0 && guard++ <= _nodeParentIndices.Count)
                {
                    if (joints.Contains(cur))
                    {
                        hasJointAncestor = true;
                        break;
                    }
                    cur = _nodeParentIndices[cur];
                }

                if (!hasJointAncestor)
                {
                    roots.Add(j);
                }
            }

            roots.Sort();
            return roots;
        }

        private void ComputeSubtreeRigMetrics(
            int nodeCount,
            HashSet<int> globalAllJoints,
            int[] staticMeshOutsideJointsCount,
            int[] totalJointsInSubtreeCount)
        {
            var postOrder = new List<int>(nodeCount);
            var visited = new bool[nodeCount];
            var stack = new Stack<(int Node, bool Expanded)>(nodeCount);

            for (int i = _sceneRootNodes.Count - 1; i >= 0; i--)
            {
                int root = _sceneRootNodes[i];
                if (root >= 0 && root < nodeCount && !visited[root])
                {
                    stack.Push((root, false));
                }
            }

            for (int i = 0; i < nodeCount; i++)
            {
                if (!visited[i] && _nodeParentIndices[i] < 0)
                {
                    stack.Push((i, false));
                }
            }

            while (stack.Count > 0)
            {
                var (node, expanded) = stack.Pop();
                if (expanded)
                {
                    postOrder.Add(node);
                    continue;
                }

                if (visited[node])
                {
                    continue;
                }

                visited[node] = true;
                stack.Push((node, true));
                var children = _nodes[node].Children;
                for (int c = children.Count - 1; c >= 0; c--)
                {
                    int child = children[c];
                    if (child >= 0 && child < nodeCount && !visited[child])
                    {
                        stack.Push((child, false));
                    }
                }
            }

            for (int i = 0; i < postOrder.Count; i++)
            {
                int n = postOrder[i];
                var children = _nodes[n].Children;

                int jointSum = globalAllJoints.Contains(n) ? 1 : 0;
                for (int c = 0; c < children.Count; c++)
                {
                    int child = children[c];
                    if (child >= 0 && child < nodeCount)
                    {
                        jointSum += totalJointsInSubtreeCount[child];
                    }
                }
                totalJointsInSubtreeCount[n] = jointSum;

                if (globalAllJoints.Contains(n))
                {
                    // Static props attached under a bone belong to the rig, not unrelated scene geometry.
                    staticMeshOutsideJointsCount[n] = 0;
                }
                else
                {
                    int staticSum = _staticMeshNodes.Contains(n) ? 1 : 0;
                    for (int c = 0; c < children.Count; c++)
                    {
                        int child = children[c];
                        if (child >= 0 && child < nodeCount)
                        {
                            staticSum += staticMeshOutsideJointsCount[child];
                        }
                    }
                    staticMeshOutsideJointsCount[n] = staticSum;
                }
            }
        }

        private List<int> CollectDirectBranchesLeadingToNodes(int ancestorNode, HashSet<int> targetNodes)
        {
            var branchSet = new HashSet<int>();
            foreach (int node in targetNodes)
            {
                int cur = node;
                int guard = 0;
                while (cur >= 0 && guard++ <= _nodeParentIndices.Count)
                {
                    int parentIdx = _nodeParentIndices[cur];
                    if (parentIdx == ancestorNode)
                    {
                        branchSet.Add(cur);
                        break;
                    }
                    cur = parentIdx;
                }
            }

            var branches = branchSet.ToList();
            branches.Sort();
            return branches;
        }

        private int InsertIdentityArmatureWrapper(string wrapperName, int parentIdx, IReadOnlyList<int> childNodesToWrap)
        {
            int wrapperNode = CreateExtraNode(wrapperName, parentIdx);
            var parentList = parentIdx >= 0 ? _nodes[parentIdx].Children : _sceneRootNodes;
            var wrapperChildren = _nodes[wrapperNode].Children;

            for (int i = 0; i < childNodesToWrap.Count; i++)
            {
                int childIdx = childNodesToWrap[i];
                if (childIdx < 0 || childIdx == wrapperNode || _nodeParentIndices[childIdx] != parentIdx)
                {
                    continue;
                }

                parentList.Remove(childIdx);
                wrapperChildren.Add(childIdx);
                _nodeParentIndices[childIdx] = wrapperNode;
            }

            return wrapperNode;
        }

        private void ExportMesh(
            ImportedMesh? mesh,
            int meshIndex,
            Dictionary<string, ImportedMorph> morphByPath,
            Dictionary<int, ImportedMorph> morphByNode)
        {
            if (mesh == null)
            {
                return;
            }

            int vertexCount = mesh.EffectiveVertexCount;
            if (vertexCount == 0 || !mesh.HasAnySubmeshFaces())
            {
                return;
            }

            string meshName = !string.IsNullOrWhiteSpace(mesh.SourceMeshName)
                ? mesh.SourceMeshName!
                : (string.IsNullOrWhiteSpace(mesh.Path)
                    ? $"Mesh_{_meshes.Count}"
                    : mesh.Path.Substring(mesh.Path.LastIndexOf('/') + 1));

            bool isSkinned = _exportSkins && mesh.BoneList != null && mesh.BoneList.Count > 0;
            int resolvedTargetNode = mesh.TargetFrame != null && _nodeByFrame.TryGetValue(mesh.TargetFrame, out int exactFrameNode)
                ? exactFrameNode
                : (TryResolveNodeIndex(mesh.Path, out int foundTargetNode) ? foundTargetNode : -1);

            var normMeshPath = NormalizeFramePath(mesh.Path);
            ImportedMorph? preResolvedMorph = null;
            if (_exportBlendShape)
            {
                if (!morphByPath.TryGetValue(normMeshPath, out preResolvedMorph) && resolvedTargetNode >= 0)
                {
                    morphByNode.TryGetValue(resolvedTargetNode, out preResolvedMorph);
                }
            }
            bool hasMorphChannels = preResolvedMorph != null && preResolvedMorph.Channels != null && preResolvedMorph.Channels.Count > 0;

            // A cache hit must not read a spilled mesh or materialize the legacy lists.
            if (mesh.HasFlatData && _enableInstancing && !isSkinned && !hasMorphChannels
                && !string.IsNullOrWhiteSpace(mesh.GeometryKey)
                && TryReuseFlatMesh(mesh, meshName, resolvedTargetNode, vertexCount))
                return;

            var flatData = mesh.HasFlatData ? mesh.TryReadFlatData() : null;
            vertexCount = flatData?.VertexCount ?? vertexCount;
            if (vertexCount == 0)
                return;

            var primitives = GltfMeshPrimitives.Collect(mesh, flatData, vertexCount, _materialIndexByName);
            if (primitives.Count == 0)
                return;

            var joints = isSkinned ? ResolveMeshJoints(mesh, meshIndex, resolvedTargetNode) : null;
            int node = ResolveMeshNode(meshName, resolvedTargetNode, joints);
            var skin = PrepareMeshSkin(mesh, meshIndex, node, joints);
            if (skin.FlipWinding)
            {
                for (int i = 0; i < primitives.Count; i++)
                    primitives[i] = primitives[i].ReverseWinding();
            }

            string? geometryKey = null;
            string? instanceKey = null;
            if (_enableInstancing && joints == null && !hasMorphChannels && !skin.FlipWinding)
            {
                geometryKey = ComputeGeometryCacheKey(mesh, flatData, primitives);
                instanceKey = BuildMeshInstanceCacheKey(geometryKey, primitives);
                if (TryReuseMesh(mesh, flatData, vertexCount, meshName, node, primitives, geometryKey, instanceKey))
                    return;
            }

            var attributes = WriteVertexAttributes(mesh, flatData, vertexCount, primitives, skin, out var colors);
            if (joints != null && mesh.BoneList != null)
                WriteSkinAttributes(mesh, vertexCount, attributes, mesh.BoneList.Count);

            var morph = WriteMorphTargets(mesh, preResolvedMorph, vertexCount, skin);
            WriteMeshPrimitives(meshName, node, primitives, attributes, colors, morph, geometryKey, instanceKey);
            RegisterMorphTargets(node, normMeshPath, morph);
            WriteMeshSkin(node, meshName, skin);
        }

        private bool TryReuseFlatMesh(ImportedMesh mesh, string meshName, int resolvedTargetNode, int vertexCount)
        {
            var flatSubs = mesh.GetFlatSubmeshes();
            if (flatSubs == null || flatSubs.Length == 0)
                return false;

            int validCount = 0;
            for (int s = 0; s < flatSubs.Length; s++)
            {
                if (flatSubs[s] != null && flatSubs[s].IndexCount >= 3)
                {
                    validCount++;
                }
            }
            if (validCount == 0)
                return false;

            Span<int> counts = validCount <= 32 ? stackalloc int[validCount] : new int[validCount];
            Span<int> mats = validCount <= 32 ? stackalloc int[validCount] : new int[validCount];
            int vi = 0;
            for (int s = 0; s < flatSubs.Length; s++)
            {
                var fs = flatSubs[s];
                if (fs == null || fs.IndexCount < 3) continue;
                counts[vi] = (fs.IndexCount / 3) * 3;
                mats[vi] = GltfMeshPrimitives.MaterialIndex(fs.Material, _materialIndexByName) ?? -1;
                vi++;
            }

            var fastGeomKey = ComputeAssetGeometryCacheKeyFromCounts(mesh.GeometryKey!, vertexCount, counts);
            var fastMeshKey = BuildMeshInstanceCacheKeyFromMaterials(fastGeomKey, mats);
            if (_sharedMeshIndexByInstanceKey.TryGetValue(fastMeshKey, out int meshIndex))
            {
                AttachExistingMesh(ResolveMeshNode(meshName, resolvedTargetNode, null), meshIndex);
                return true;
            }

            if (((_exportVertexColors || ExportVertexColors) && mesh.hasColor)
                || !_sharedGeometryByKey.TryGetValue(fastGeomKey, out var cached)
                || cached.PrimitiveIndicesAccessors.Count != validCount)
                return false;

            int node = ResolveMeshNode(meshName, resolvedTargetNode, null);
            var variant = new GltfMesh { Name = meshName };
            for (int p = 0; p < validCount; p++)
            {
                variant.Primitives.Add(new GltfPrimitive
                {
                    Attributes = new Dictionary<string, int>(cached.SharedAttributes, StringComparer.Ordinal),
                    Indices = cached.PrimitiveIndicesAccessors[p],
                    Material = mats[p] >= 0 ? mats[p] : null
                });
            }
            AttachMaterialVariant(node, fastMeshKey, variant);
            return true;
        }

        private int ResolveMeshNode(string meshName, int resolvedTargetNode, List<int>? skinJointNodes)
        {
            int meshNodeIdx;
            if (resolvedTargetNode >= 0)
            {
                bool targetIsAncestorOfOwnJoint = false;
                if (skinJointNodes != null)
                {
                    for (int j = 0; j < skinJointNodes.Count; j++)
                    {
                        if (IsAncestorOrSame(resolvedTargetNode, skinJointNodes[j]))
                        {
                            targetIsAncestorOfOwnJoint = true;
                            break;
                        }
                    }
                }

                if (_nodes[resolvedTargetNode].Mesh.HasValue || targetIsAncestorOfOwnJoint)
                {
                    meshNodeIdx = CreateExtraNode($"{meshName}_Mesh", resolvedTargetNode);
                }
                else
                {
                    meshNodeIdx = resolvedTargetNode;
                }
            }
            else
            {
                int parentForOrphan = _sceneRootNodes.Count > 0 ? _sceneRootNodes[0] : -1;
                meshNodeIdx = CreateExtraNode(meshName, parentForOrphan);
            }
            return meshNodeIdx;
        }

        private bool TryReuseMesh(ImportedMesh mesh, ImportedFlatMeshData? flatData, int vertexCount,
            string meshName, int node, List<GltfPrimitivePayload> primitives, string geometryKey, string instanceKey)
        {
            if (_sharedMeshIndexByInstanceKey.TryGetValue(instanceKey, out int existingMeshIdx))
            {
                AttachExistingMesh(node, existingMeshIdx);
                return true;
            }

            if (!_sharedGeometryByKey.TryGetValue(geometryKey, out var cached)
                || cached.PrimitiveIndicesAccessors.Count != primitives.Count)
                return false;

            var variant = new GltfMesh { Name = meshName };
            if ((_exportVertexColors || ExportVertexColors) && mesh.hasColor
                && (flatData == null || (flatData.Colors != null && flatData.Colors.Length >= (long)vertexCount * 4)))
                cached.Colors = WriteVertexColors(mesh, flatData, vertexCount, primitives, cached.Colors);

            for (int p = 0; p < primitives.Count; p++)
            {
                int? material = primitives[p].MaterialIndex;
                variant.Primitives.Add(new GltfPrimitive
                {
                    Attributes = PrimitiveAttributes(cached.SharedAttributes, cached.Colors, material),
                    Indices = cached.PrimitiveIndicesAccessors[p],
                    Material = material
                });
            }
            AttachMaterialVariant(node, instanceKey, variant);
            return true;
        }

        private void AttachExistingMesh(int node, int existingMeshIdx)
        {
            _nodes[node].Mesh = existingMeshIdx;
            _totalMeshInstances++;
            _reusedMeshCount++;
            _reusedGeometryCount++;
        }

        private void AttachMaterialVariant(int node, string instanceKey, GltfMesh variant)
        {
            int meshIndex = _meshes.Count;
            _meshes.Add(variant);
            _nodes[node].Mesh = meshIndex;
            _sharedMeshIndexByInstanceKey[instanceKey] = meshIndex;
            _totalMeshInstances++;
            _reusedGeometryCount++;
        }

        private void WriteMeshPrimitives(string meshName, int meshNodeIdx, List<GltfPrimitivePayload> primitivePayloads,
            Dictionary<string, int> sharedAttributes, VertexColors colors, MeshMorphAccessors morph,
            string? geometryCacheKey, string? meshInstanceCacheKey)
        {
            var (morphTargets, targetNames, _) = morph;
            var gltfMesh = new GltfMesh
            {
                Name = meshName
            };

            if (morphTargets != null && targetNames != null)
            {
                gltfMesh.Weights = new float[morphTargets.Count]; // default rest pose = 0.0
                gltfMesh.TargetNames = targetNames;
            }

            var primitiveIndicesAccessors = new List<int>(primitivePayloads.Count);
            for (int p = 0; p < primitivePayloads.Count; p++)
            {
                var (indices, flatIndices, maxIdx, matIdx) = primitivePayloads[p];
                int indicesAccessor = indices != null
                    ? _buffer.AddIndicesAccessor(indices, maxIdx)
                    : _buffer.AddIndicesAccessor(flatIndices.Span, maxIdx);
                primitiveIndicesAccessors.Add(indicesAccessor);
                var primAttributes = PrimitiveAttributes(sharedAttributes, colors, matIdx);

                gltfMesh.Primitives.Add(new GltfPrimitive
                {
                    Attributes = primAttributes,
                    Indices = indicesAccessor,
                    Material = matIdx,
                    Targets = morphTargets
                });
            }

            int meshIdx = _meshes.Count;
            _meshes.Add(gltfMesh);
            _nodes[meshNodeIdx].Mesh = meshIdx;
            _totalMeshInstances++;
            _uniqueGeometryBuffers++;

            if (geometryCacheKey != null && meshInstanceCacheKey != null)
            {
                _sharedGeometryByKey[geometryCacheKey] = new SharedGeometryEntry
                {
                    SharedAttributes = sharedAttributes,
                    Colors = colors,
                    PrimitiveIndicesAccessors = primitiveIndicesAccessors
                };
                _sharedMeshIndexByInstanceKey[meshInstanceCacheKey] = meshIdx;
            }
        }

        private void RegisterMorphTargets(int meshNodeIdx, string normMeshPath, MeshMorphAccessors morph)
        {
            var (morphTargets, targetNames, targetFullWeights) = morph;
            if (morphTargets != null && targetNames != null && targetFullWeights != null)
            {
                var info = new MorphMeshTargetInfo(meshNodeIdx, targetNames, targetFullWeights);
                _morphTargetsByNode[meshNodeIdx] = info;
                if (!string.IsNullOrEmpty(normMeshPath) && !_morphTargetsByPath.ContainsKey(normMeshPath))
                {
                    _morphTargetsByPath[normMeshPath] = info;
                }

                for (int t = 0; t < targetNames.Count; t++)
                {
                    var chanName = targetNames[t];
                    if (_uniqueMorphChannelLookup.TryGetValue(chanName, out var existing))
                    {
                        if (existing.HasValue && (existing.Value.MeshNodeIndex != meshNodeIdx || existing.Value.TargetIndex != t))
                        {
                            _uniqueMorphChannelLookup[chanName] = null;
                        }
                    }
                    else
                    {
                        _uniqueMorphChannelLookup[chanName] = (meshNodeIdx, t, targetFullWeights[t]);
                    }
                }
            }
        }
    }
}
