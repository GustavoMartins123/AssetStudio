using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace AssetStudio
{
    public sealed partial class GltfExporter
    {
        private readonly record struct MeshSkinPlan(
            List<int>? Joints, int? Skeleton, System.Numerics.Matrix4x4[]? InverseBindMatrices,
            bool ApplyMeshToArmature, System.Numerics.Matrix4x4 MeshToArmature,
            System.Numerics.Matrix4x4 NormalMatrix, bool FlipWinding);

        private List<int>? ResolveMeshJoints(ImportedMesh mesh, int meshIndex, int resolvedTargetNode)
        {
            int boneCount = mesh.BoneList!.Count;
            var distinctResolvedJoints = new HashSet<int>();
            for (int b = 0; b < boneCount; b++)
            {
                if (TryResolveNodeIndex(mesh.BoneList[b]?.Path, out int rj))
                {
                    distinctResolvedJoints.Add(rj);
                }
            }

            bool collapsedToSceneRootOnly = boneCount > 1
                && distinctResolvedJoints.Count == 1
                && _sceneRootNodes.Count > 0
                && distinctResolvedJoints.Contains(_sceneRootNodes[0]);

            if (distinctResolvedJoints.Count == 0 || collapsedToSceneRootOnly)
                return null;

            var skinJointNodes = new List<int>(boneCount);

            var meshWorldFallback = resolvedTargetNode >= 0
                ? _nodeGlobalRowMatrices[resolvedTargetNode]
                : System.Numerics.Matrix4x4.Identity;

            int fallbackParent = _meshIndexToSkeletonGroup.TryGetValue(meshIndex, out var preSkelGroup) && preSkelGroup.ArmatureNode >= 0
                ? preSkelGroup.ArmatureNode
                : (_sceneRootNodes.Count > 0 ? _sceneRootNodes[0] : -1);
            var usedJointSet = new HashSet<int>();

            for (int b = 0; b < boneCount; b++)
            {
                var bone = mesh.BoneList[b];
                if (TryResolveNodeIndex(bone.Path, out int resolvedJoint))
                {
                    if (usedJointSet.Add(resolvedJoint))
                    {
                        skinJointNodes.Add(resolvedJoint);
                    }
                    else
                    {
                        // glTF 2.0 requires unique node indices in skin.joints; create an identity child
                        // under the resolved joint so duplicate bone slots still inherit all animations.
                        int dupNode = CreateExtraNode($"{_nodes[resolvedJoint].Name}_Dup_{b}", resolvedJoint);
                        usedJointSet.Add(dupNode);
                        skinJointNodes.Add(dupNode);
                    }
                }
                else
                {
                    string boneName = string.IsNullOrWhiteSpace(bone.Path)
                        ? $"Bone_{b}"
                        : bone.Path.Substring(bone.Path.LastIndexOf('/') + 1);

                    System.Numerics.Matrix4x4? localHint = null;
                    var ibmRow = ConvertUnityBindPoseToRowMatrix(bone.Matrix);
                    if (System.Numerics.Matrix4x4.Invert(ibmRow, out var invIbm))
                    {
                        var jointGlobal = invIbm * meshWorldFallback;
                        var parentGlobal = fallbackParent >= 0 ? _nodeGlobalRowMatrices[fallbackParent] : System.Numerics.Matrix4x4.Identity;
                        if (System.Numerics.Matrix4x4.Invert(parentGlobal, out var invParent))
                        {
                            localHint = jointGlobal * invParent;
                        }
                    }

                    int placeholderNode = CreateExtraNode(boneName, fallbackParent, localHint);
                    usedJointSet.Add(placeholderNode);
                    skinJointNodes.Add(placeholderNode);
                }
            }
            return skinJointNodes;
        }

        private (int Armature, int? Skeleton) ResolveArmature(int meshIndex, List<int> skinJointNodes)
        {
            int armatureNode = -1;
            int? skinSkeletonNode = null;
            if (_meshIndexToSkeletonGroup.TryGetValue(meshIndex, out var skelGroup))
            {
                skinSkeletonNode = skelGroup.SkeletonNode >= 0 ? skelGroup.SkeletonNode : (int?)null;
                armatureNode = skelGroup.ArmatureNode;
            }
            else
            {
                int? localCommon = FindCommonAncestor(skinJointNodes);
                if (localCommon.HasValue)
                {
                    var jointSet = new HashSet<int>(skinJointNodes);
                    int candidate = jointSet.Contains(localCommon.Value)
                        ? _nodeParentIndices[localCommon.Value]
                        : localCommon.Value;
                    bool candidateHasStaticMesh = candidate >= 0
                        && (_staticMeshNodes.Contains(candidate) || _nodes[candidate].Mesh.HasValue);
                    if (candidate >= 0 && !candidateHasStaticMesh && !jointSet.Contains(candidate))
                    {
                        armatureNode = candidate;
                        skinSkeletonNode = candidate;
                    }
                    else if (jointSet.Contains(localCommon.Value))
                    {
                        armatureNode = InsertIdentityArmatureWrapper(
                            $"{_nodes[localCommon.Value].Name}_Armature",
                            _nodeParentIndices[localCommon.Value],
                            new[] { localCommon.Value });
                        skinSkeletonNode = armatureNode;
                    }
                    else
                    {
                        armatureNode = -1;
                        skinSkeletonNode = null;
                    }
                }
            }
            return (armatureNode, skinSkeletonNode);
        }

        private MeshSkinPlan PrepareMeshSkin(ImportedMesh mesh, int meshIndex, int meshNodeIdx, List<int>? skinJointNodes)
        {
            if (skinJointNodes == null || mesh.BoneList == null)
                return new(null, null, null, false, System.Numerics.Matrix4x4.Identity,
                    System.Numerics.Matrix4x4.Identity, false);

            var (armatureNode, skinSkeletonNode) = ResolveArmature(meshIndex, skinJointNodes);
            // Compute Armature-space canonicalization transform A = G_mesh * inv(G_arma) for skinned meshes.
            // Because (v * A) * (inv(A) * IBM) * G_joint(t) === v * IBM * G_joint(t), this is an exact
            // algebraic identity for runtime glTF skinning while unifying multi-part Unity characters
            // (whose SkinnedMeshRenderers carry differing local offsets/rotations/scales) into a single
            // consistent Armature rest space for Blender and other DCC tools.
            bool applyMeshToArmature = false;
            var meshToArmature = System.Numerics.Matrix4x4.Identity;
            var invMeshToArmature = System.Numerics.Matrix4x4.Identity;
            var meshNormalMatrix = System.Numerics.Matrix4x4.Identity;
            bool flipWinding = false;
            int boneCount = mesh.BoneList.Count;
            var ibmMatrices = new System.Numerics.Matrix4x4[boneCount];
            var ibmFinite = new bool[boneCount];
            var meshGlobalRow = _nodeGlobalRowMatrices[meshNodeIdx];
            var armaGlobalRow = armatureNode >= 0 ? _nodeGlobalRowMatrices[armatureNode] : System.Numerics.Matrix4x4.Identity;

            for (int b = 0; b < boneCount; b++)
            {
                var ibmRow = ConvertUnityBindPoseToRowMatrix(mesh.BoneList[b].Matrix);
                if (IsFiniteInvertibleAffineMatrix(ibmRow))
                {
                    ibmMatrices[b] = ibmRow;
                    ibmFinite[b] = true;
                }
            }

            if (armatureNode >= 0 && System.Numerics.Matrix4x4.Invert(armaGlobalRow, out var invArmaGlobal))
            {
                var candidateA = meshGlobalRow * invArmaGlobal;
                candidateA.M14 = 0f;
                candidateA.M24 = 0f;
                candidateA.M34 = 0f;
                candidateA.M44 = 1f;

                if (!IsMatrixNearlyIdentity(candidateA)
                    && IsFiniteInvertibleAffineMatrix(candidateA)
                    && System.Numerics.Matrix4x4.Invert(candidateA, out var candidateInvA))
                {
                    candidateInvA.M14 = 0f;
                    candidateInvA.M24 = 0f;
                    candidateInvA.M34 = 0f;
                    candidateInvA.M44 = 1f;

                    double errBefore = 0.0;
                    double errAfter = 0.0;
                    int validCount = 0;

                    for (int b = 0; b < boneCount; b++)
                    {
                        if (!ibmFinite[b])
                        {
                            continue;
                        }

                        var localJointInArma = _nodeGlobalRowMatrices[skinJointNodes[b]] * invArmaGlobal;
                        errBefore += MatrixDistanceFromIdentity(ibmMatrices[b] * localJointInArma);
                        errAfter += MatrixDistanceFromIdentity((candidateInvA * ibmMatrices[b]) * localJointInArma);
                        validCount++;
                    }

                    if (validCount > 0)
                    {
                        double avgBefore = errBefore / validCount;
                        double avgAfter = errAfter / validCount;
                        if (avgAfter < avgBefore * 0.5 || (avgAfter < 1e-2 && avgBefore > 1e-2))
                        {
                            applyMeshToArmature = true;
                            meshToArmature = candidateA;
                            invMeshToArmature = candidateInvA;
                            meshNormalMatrix = BuildNormalMatrix(candidateA, out flipWinding);
                        }
                    }
                }
            }

            // Finalize IBMs (apply inv(A) when canonicalized, and compute clean fallbacks for any non-finite IBM).
            var effectiveMeshRefRow = applyMeshToArmature ? armaGlobalRow : meshGlobalRow;
            for (int b = 0; b < boneCount; b++)
            {
                if (ibmFinite[b])
                {
                    if (applyMeshToArmature)
                    {
                        var adjusted = invMeshToArmature * ibmMatrices[b];
                        adjusted.M14 = 0f;
                        adjusted.M24 = 0f;
                        adjusted.M34 = 0f;
                        adjusted.M44 = 1f;
                        ibmMatrices[b] = adjusted;
                    }
                }
                else
                {
                    var jointGlobalRow = _nodeGlobalRowMatrices[skinJointNodes[b]];
                    if (System.Numerics.Matrix4x4.Invert(jointGlobalRow, out var invJoint))
                    {
                        var fallbackIbm = effectiveMeshRefRow * invJoint;
                        fallbackIbm.M14 = 0f;
                        fallbackIbm.M24 = 0f;
                        fallbackIbm.M34 = 0f;
                        fallbackIbm.M44 = 1f;
                        ibmMatrices[b] = fallbackIbm;
                    }
                    else
                    {
                        ibmMatrices[b] = System.Numerics.Matrix4x4.Identity;
                    }
                }
            }
            return new(skinJointNodes, skinSkeletonNode, ibmMatrices, applyMeshToArmature,
                meshToArmature, meshNormalMatrix, flipWinding);
        }

        private void WriteMeshSkin(int meshNodeIdx, string meshName, in MeshSkinPlan skin)
        {
            if (skin.Joints == null || skin.InverseBindMatrices == null)
                return;

            int ibmAccessor = _buffer.AddMat4Accessor(skin.InverseBindMatrices);
            int skinIdx = _skins.Count;
            _skins.Add(new GltfSkin
            {
                Name = $"{meshName}_Skin",
                InverseBindMatrices = ibmAccessor,
                Skeleton = skin.Skeleton,
                Joints = skin.Joints
            });
            _nodes[meshNodeIdx].Skin = skinIdx;
        }

        private void WriteSkinAttributes(ImportedMesh mesh, int vertexCount, Dictionary<string, int> sharedAttributes, int boneCount)
        {
            if (boneCount > ushort.MaxValue + 1)
            {
                throw new InvalidDataException($"GLB JOINTS_# uses UNSIGNED_SHORT and cannot represent {boneCount} bones.");
            }

            const int StackInfluenceCapacity = 32;
            Span<ushort> stackJoints = stackalloc ushort[StackInfluenceCapacity];
            Span<float> stackWeights = stackalloc float[StackInfluenceCapacity];
            ushort[]? rentedScratchJoints = null;
            float[]? rentedScratchWeights = null;

            var jointsSets = new List<ushort[]>(1);
            var weightsSets = new List<System.Numerics.Vector4[]>(1);
            int jointArrayLen = checked(vertexCount * 4);

            try
            {
                EnsureInfluenceSetCapacity(1, jointArrayLen, vertexCount, jointsSets, weightsSets);

                for (int i = 0; i < vertexCount; i++)
                {
                    var vert = mesh.VertexList[i];
                    int requiredScratch = Math.Max(1, Math.Min(boneCount, vert.BoneIndices?.Length ?? 0));
                    scoped Span<ushort> activeJoints = stackJoints;
                    scoped Span<float> activeWeights = stackWeights;
                    if (requiredScratch > StackInfluenceCapacity)
                    {
                        if (rentedScratchJoints == null || rentedScratchJoints.Length < requiredScratch)
                        {
                            if (rentedScratchJoints != null) ArrayPool<ushort>.Shared.Return(rentedScratchJoints);
                            if (rentedScratchWeights != null) ArrayPool<float>.Shared.Return(rentedScratchWeights);
                            rentedScratchJoints = ArrayPool<ushort>.Shared.Rent(requiredScratch);
                            rentedScratchWeights = ArrayPool<float>.Shared.Rent(requiredScratch);
                        }
                        activeJoints = rentedScratchJoints;
                        activeWeights = rentedScratchWeights;
                    }

                    int influenceCount = ExtractNormalizedInfluences(
                        vert.BoneIndices,
                        vert.Weights,
                        boneCount,
                        activeJoints,
                        activeWeights);

                    int neededSets = Math.Max(1, checked((influenceCount + 3) / 4));
                    if (neededSets > jointsSets.Count)
                    {
                        EnsureInfluenceSetCapacity(neededSets, jointArrayLen, vertexCount, jointsSets, weightsSets);
                    }

                    int jOff = i * 4;
                    for (int set = 0; set < neededSets; set++)
                    {
                        int first = set * 4;
                        ushort[] jointsData = jointsSets[set];
                        System.Numerics.Vector4[] weightsData = weightsSets[set];

                        jointsData[jOff] = activeJoints[first];
                        float w0 = activeWeights[first];
                        float w1 = 0f;
                        float w2 = 0f;
                        float w3 = 0f;
                        if (first + 1 < influenceCount)
                        {
                            jointsData[jOff + 1] = activeJoints[first + 1];
                            w1 = activeWeights[first + 1];
                        }
                        if (first + 2 < influenceCount)
                        {
                            jointsData[jOff + 2] = activeJoints[first + 2];
                            w2 = activeWeights[first + 2];
                        }
                        if (first + 3 < influenceCount)
                        {
                            jointsData[jOff + 3] = activeJoints[first + 3];
                            w3 = activeWeights[first + 3];
                        }
                        weightsData[i] = new System.Numerics.Vector4(w0, w1, w2, w3);
                    }
                }

                // glTF permits more than one JOINTS_n/WEIGHTS_n set. Preserve
                // every normalized influence and pad only the final set.
                for (int set = 0; set < jointsSets.Count; set++)
                {
                    sharedAttributes[$"JOINTS_{set}"] = _buffer.AddUShort4Accessor(
                        jointsSets[set].AsSpan(0, jointArrayLen),
                        target: TargetArrayBuffer);
                    sharedAttributes[$"WEIGHTS_{set}"] = _buffer.AddVec4Accessor(
                        weightsSets[set].AsSpan(0, vertexCount),
                        target: TargetArrayBuffer);
                }
            }
            finally
            {
                if (rentedScratchJoints != null) ArrayPool<ushort>.Shared.Return(rentedScratchJoints);
                if (rentedScratchWeights != null) ArrayPool<float>.Shared.Return(rentedScratchWeights);
                for (int set = 0; set < jointsSets.Count; set++)
                {
                    ArrayPool<ushort>.Shared.Return(jointsSets[set]);
                }
                for (int set = 0; set < weightsSets.Count; set++)
                {
                    ArrayPool<System.Numerics.Vector4>.Shared.Return(weightsSets[set]);
                }
            }
        }

        private System.Numerics.Matrix4x4 ConvertUnityBindPoseToRowMatrix(Matrix4x4 matrix)
        {
            // AssetStudio.Matrix4x4 stores Unity's translation in row 3 (M30, M31, M32),
            // which maps directly to System.Numerics row-vector M41, M42, M43.
            // Because glTF MAT4 is column-major and P_row = GlobalMesh_row * inv(GlobalJoint_row),
            // (P_row)^T = inv(GlobalJoint_col) * GlobalMesh_col, whose column-major floats are
            // identically [M11,M12,M13,M14, M21,M22,M23,M24, M31,M32,M33,M34, M41,M42,M43,M44]!
            // Under uniform scaleFactor s, IBM' = S * IBM * S^-1 scales only M41, M42, M43 by s.
            return new System.Numerics.Matrix4x4(
                SanitizeFloat(matrix[0, 0]), SanitizeFloat(matrix[0, 1]), SanitizeFloat(matrix[0, 2]), 0f,
                SanitizeFloat(matrix[1, 0]), SanitizeFloat(matrix[1, 1]), SanitizeFloat(matrix[1, 2]), 0f,
                SanitizeFloat(matrix[2, 0]), SanitizeFloat(matrix[2, 1]), SanitizeFloat(matrix[2, 2]), 0f,
                SanitizeFloat(matrix[3, 0] * _scaleFactor), SanitizeFloat(matrix[3, 1] * _scaleFactor), SanitizeFloat(matrix[3, 2] * _scaleFactor), 1f);
        }

        private static bool IsFiniteInvertibleAffineMatrix(System.Numerics.Matrix4x4 m)
        {
            float det = m.GetDeterminant();
            return float.IsFinite(det) && MathF.Abs(det) > 1e-12f;
        }

        private static bool IsMatrixNearlyIdentity(System.Numerics.Matrix4x4 m, float eps = 1e-5f)
        {
            return MathF.Abs(m.M11 - 1f) < eps && MathF.Abs(m.M12) < eps && MathF.Abs(m.M13) < eps && MathF.Abs(m.M14) < eps
                && MathF.Abs(m.M21) < eps && MathF.Abs(m.M22 - 1f) < eps && MathF.Abs(m.M23) < eps && MathF.Abs(m.M24) < eps
                && MathF.Abs(m.M31) < eps && MathF.Abs(m.M32) < eps && MathF.Abs(m.M33 - 1f) < eps && MathF.Abs(m.M34) < eps
                && MathF.Abs(m.M41) < eps && MathF.Abs(m.M42) < eps && MathF.Abs(m.M43) < eps && MathF.Abs(m.M44 - 1f) < eps;
        }

        private static double MatrixDistanceFromIdentity(System.Numerics.Matrix4x4 m)
        {
            double d = 0.0;
            d += Math.Abs(m.M11 - 1.0) + Math.Abs(m.M12) + Math.Abs(m.M13) + Math.Abs(m.M14);
            d += Math.Abs(m.M21) + Math.Abs(m.M22 - 1.0) + Math.Abs(m.M23) + Math.Abs(m.M24);
            d += Math.Abs(m.M31) + Math.Abs(m.M32) + Math.Abs(m.M33 - 1.0) + Math.Abs(m.M34);
            d += Math.Abs(m.M41) + Math.Abs(m.M42) + Math.Abs(m.M43) + Math.Abs(m.M44 - 1.0);
            return double.IsFinite(d) ? d : double.PositiveInfinity;
        }

        private static System.Numerics.Matrix4x4 BuildNormalMatrix(System.Numerics.Matrix4x4 affineMatrix, out bool flipWinding)
        {
            var upper = new System.Numerics.Matrix4x4(
                affineMatrix.M11, affineMatrix.M12, affineMatrix.M13, 0f,
                affineMatrix.M21, affineMatrix.M22, affineMatrix.M23, 0f,
                affineMatrix.M31, affineMatrix.M32, affineMatrix.M33, 0f,
                0f, 0f, 0f, 1f);

            float det = upper.GetDeterminant();
            flipWinding = det < -1e-9f;
            if (MathF.Abs(det) > 1e-12f && System.Numerics.Matrix4x4.Invert(upper, out var invUpper))
            {
                return System.Numerics.Matrix4x4.Transpose(invUpper);
            }

            return upper;
        }

        private static void EnsureInfluenceSetCapacity(
            int requiredSets,
            int jointArrayLen,
            int vertexCount,
            List<ushort[]> jointsSets,
            List<System.Numerics.Vector4[]> weightsSets)
        {
            while (jointsSets.Count < requiredSets)
            {
                var joints = ArrayPool<ushort>.Shared.Rent(jointArrayLen);
                Array.Clear(joints, 0, jointArrayLen);
                jointsSets.Add(joints);

                var weights = ArrayPool<System.Numerics.Vector4>.Shared.Rent(vertexCount);
                Array.Clear(weights, 0, vertexCount);
                weightsSets.Add(weights);
            }
        }

        private static int ExtractNormalizedInfluences(
            int[]? boneIndices,
            float[]? weights,
            int boneCount,
            scoped Span<ushort> outJoints,
            scoped Span<float> outWeights)
        {
            if (boneIndices == null && weights == null)
            {
                outJoints[0] = 0;
                outWeights[0] = 1f;
                return 1;
            }

            if (boneIndices == null || weights == null || boneIndices.Length != weights.Length)
            {
                throw new InvalidDataException("Skinned vertex bone indices and weights must be present with matching lengths.");
            }

            int count = 0;
            for (int k = 0; k < boneIndices.Length; k++)
            {
                float w = weights[k];
                if (!float.IsFinite(w) || w < 0f)
                {
                    throw new InvalidDataException($"Skinned vertex has invalid bone weight {w.ToString(CultureInfo.InvariantCulture)}.");
                }
                if (w == 0f)
                {
                    continue;
                }

                int bi = boneIndices[k];
                if (bi < 0 || bi >= boneCount || bi > ushort.MaxValue)
                {
                    throw new InvalidDataException($"Skinned vertex references bone {bi}, outside the GLB joint range.");
                }

                ushort joint = (ushort)bi;
                int existingSlot = -1;
                for (int s = 0; s < count; s++)
                {
                    if (outJoints[s] == joint)
                    {
                        existingSlot = s;
                        break;
                    }
                }

                if (existingSlot >= 0)
                {
                    float mergedWeight = outWeights[existingSlot] + w;
                    if (!float.IsFinite(mergedWeight))
                    {
                        throw new InvalidDataException($"Skinned vertex has non-finite merged bone weight for bone {bi}.");
                    }
                    outWeights[existingSlot] = mergedWeight;
                }
                else
                {
                    outJoints[count] = joint;
                    outWeights[count] = w;
                    count++;
                }
            }

            if (count == 0)
            {
                outJoints[0] = 0;
                outWeights[0] = 1f;
                return 1;
            }

            // Sort descending by weight, breaking ties by ascending bone index.
            for (int i = 1; i < count; i++)
            {
                ushort keyJoint = outJoints[i];
                float keyWeight = outWeights[i];
                int j = i - 1;
                while (j >= 0 && (outWeights[j] < keyWeight || (outWeights[j] == keyWeight && outJoints[j] > keyJoint)))
                {
                    outJoints[j + 1] = outJoints[j];
                    outWeights[j + 1] = outWeights[j];
                    j--;
                }
                outJoints[j + 1] = keyJoint;
                outWeights[j + 1] = keyWeight;
            }

            double sum = 0.0;
            for (int i = 0; i < count; i++)
            {
                sum += outWeights[i];
            }

            if (!double.IsFinite(sum) || sum <= 1e-8)
            {
                outJoints[0] = 0;
                outWeights[0] = 1f;
                return 1;
            }

            int normalizedCount = 0;
            float total = 0f;
            for (int i = 0; i < count; i++)
            {
                float normalized = (float)(outWeights[i] / sum);
                if (normalized > 0f && float.IsFinite(normalized))
                {
                    outJoints[normalizedCount] = outJoints[i];
                    outWeights[normalizedCount] = normalized;
                    total += normalized;
                    normalizedCount++;
                }
            }

            if (normalizedCount == 0 || !float.IsFinite(total) || total <= 0f)
            {
                outJoints[0] = 0;
                outWeights[0] = 1f;
                return 1;
            }

            float correction = 1f - total;
            if (correction != 0f)
            {
                float adjusted = outWeights[0] + correction;
                if (adjusted > 0f && float.IsFinite(adjusted))
                {
                    outWeights[0] = adjusted;
                }
                else
                {
                    outJoints[0] = 0;
                    outWeights[0] = 1f;
                    return 1;
                }
            }

            return normalizedCount;
        }
    }
}
