#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services;

public sealed record MeshBlendShapeChannelDescriptor(
    int GlobalIndex,
    int PartIndex,
    int LocalChannelIndex,
    string MeshName,
    string ChannelName,
    float DefaultWeight,
    float MinWeight,
    float MaxWeight,
    bool PrefixMeshName);

/// <summary>
/// Interactive real-time BlendShape deformation session for single Mesh and multi-part ModelGroup previews.
/// Evaluates morph targets on demand and emits <see cref="Scene3DAnimationFrame"/> updates consumed by both
/// OpenGL PBR and D3D11 Real Shader renderers without mutating the source <see cref="Mesh"/>.
/// </summary>
internal sealed class MeshPreviewBlendShapeSession
{
    private sealed class PartTarget
    {
        public required Mesh Mesh { get; init; }
        public required string MeshName { get; init; }
        public required Scene3DBlendShapes BlendShapes { get; init; }
        public required float[] RestPositions { get; init; }
        public required float[]? RestNormals { get; init; }
        public required float[] Weights { get; init; }
        public required float[] DefaultWeights { get; init; }
        public required List<SliceTarget> Slices { get; init; }
        public bool IsDirty { get; set; } = true;
        public Dictionary<int, Scene3DAnimatedMeshFrame>? CachedFrames { get; set; }
    }

    private readonly record struct SliceTarget(int ItemIndex, int FirstSubMesh, int SubMeshCount, int[] Indices);

    private readonly List<PartTarget> _parts;
    private readonly List<MeshBlendShapeChannelDescriptor> _channels;
    private readonly (int PartIdx, int LocalIdx)[] _channelMap;

    private MeshPreviewBlendShapeSession(
        List<PartTarget> parts,
        List<MeshBlendShapeChannelDescriptor> channels,
        (int PartIdx, int LocalIdx)[] channelMap)
    {
        _parts = parts;
        _channels = channels;
        _channelMap = channelMap;
    }

    public IReadOnlyList<MeshBlendShapeChannelDescriptor> Channels => _channels;

    public bool HasBlendShapes => _channels.Count > 0;

    public bool HasAnyNonZeroWeight
    {
        get
        {
            for (int p = 0; p < _parts.Count; p++)
            {
                var weights = _parts[p].Weights;
                for (int i = 0; i < weights.Length; i++)
                {
                    if (MathF.Abs(weights[i]) > 1e-4f)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    public static MeshPreviewBlendShapeSession? TryCreate(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<UnifiedMeshPartInput> parts)
    {
        if (snapshot == null || parts == null || parts.Count == 0 || snapshot.Items.Count == 0)
        {
            return null;
        }

        // Map each distinct Mesh part that actually carries BlendShapes to its render items in the snapshot.
        var partTargets = new List<PartTarget>();
        var itemsByUniqueMesh = new Dictionary<int, List<int>>();
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (item == null || item.IsCollider)
            {
                continue;
            }

            if (!itemsByUniqueMesh.TryGetValue(item.MeshIndex, out var list))
            {
                itemsByUniqueMesh[item.MeshIndex] = list = new List<int>(2);
            }

            list.Add(item.Index);
        }

        // Walk parts in the exact order BuildMeshOrGroupSnapshot emitted them, matching each unique mesh slice.
        var seenPartMeshes = new HashSet<Mesh>();
        int distinctMorphPartCount = 0;
        for (int p = 0; p < parts.Count; p++)
        {
            var part = parts[p];
            if (part?.Mesh == null)
            {
                continue;
            }

            var mesh = part.Mesh;
            mesh.EnsureProcessed();
            if (mesh.m_Shapes is not { channels.Length: > 0, vertices.Length: > 0 })
            {
                continue;
            }

            if (!seenPartMeshes.Add(mesh))
            {
                continue;
            }

            distinctMorphPartCount++;
        }

        if (distinctMorphPartCount == 0)
        {
            return null;
        }

        seenPartMeshes.Clear();
        for (int p = 0; p < parts.Count; p++)
        {
            var part = parts[p];
            if (part?.Mesh == null)
            {
                continue;
            }

            var mesh = part.Mesh;
            if (!seenPartMeshes.Add(mesh))
            {
                continue;
            }

            var blendShapes = Scene3DBlendShapes.Create(mesh, part.InitialBlendShapeWeights);
            if (blendShapes == null || blendShapes.ChannelCount == 0)
            {
                continue;
            }

            if (!TryExtractRestPositions(mesh, out var restPositions, out var restNormals))
            {
                continue;
            }

            var slices = new List<SliceTarget>();
            for (int u = 0; u < snapshot.UniqueMeshes.Count; u++)
            {
                var unique = snapshot.UniqueMeshes[u];
                if (!MatchesMesh(unique, mesh))
                {
                    continue;
                }

                if (!itemsByUniqueMesh.TryGetValue(u, out var itemIndices) || itemIndices.Count == 0)
                {
                    continue;
                }

                var restGeom = unique.PreparedGeometry is { IsValid: true } prepared
                    ? prepared
                    : Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, unique.FirstSubMesh, unique.SubMeshCount);
                if (!restGeom.IsValid)
                {
                    continue;
                }

                foreach (int itemIndex in itemIndices)
                {
                    slices.Add(new SliceTarget(itemIndex, unique.FirstSubMesh, unique.SubMeshCount, restGeom.Indices));
                }
            }

            if (slices.Count == 0)
            {
                continue;
            }

            var defaultWeights = new float[blendShapes.ChannelCount];
            var weights = new float[blendShapes.ChannelCount];
            for (int c = 0; c < blendShapes.Channels.Count; c++)
            {
                defaultWeights[c] = blendShapes.Channels[c].BaseWeight;
                weights[c] = blendShapes.Channels[c].BaseWeight;
            }

            string meshName = !string.IsNullOrWhiteSpace(part.Name)
                ? part.Name
                : (!string.IsNullOrWhiteSpace(mesh.m_Name) ? mesh.m_Name : $"Mesh_{p}");

            partTargets.Add(new PartTarget
            {
                Mesh = mesh,
                MeshName = meshName,
                BlendShapes = blendShapes,
                RestPositions = restPositions,
                RestNormals = restNormals,
                Weights = weights,
                DefaultWeights = defaultWeights,
                Slices = slices
            });
        }

        if (partTargets.Count == 0)
        {
            return null;
        }

        bool prefixMeshName = partTargets.Count > 1;
        var descriptors = new List<MeshBlendShapeChannelDescriptor>();
        var map = new List<(int PartIdx, int LocalIdx)>();
        for (int p = 0; p < partTargets.Count; p++)
        {
            var pt = partTargets[p];
            var infos = pt.BlendShapes.Channels;
            for (int c = 0; c < infos.Count; c++)
            {
                var info = infos[c];
                descriptors.Add(new MeshBlendShapeChannelDescriptor(
                    GlobalIndex: descriptors.Count,
                    PartIndex: p,
                    LocalChannelIndex: c,
                    MeshName: pt.MeshName,
                    ChannelName: info.Name,
                    DefaultWeight: info.BaseWeight,
                    MinWeight: info.MinWeight,
                    MaxWeight: info.MaxWeight,
                    PrefixMeshName: prefixMeshName));
                map.Add((p, c));
            }
        }

        return descriptors.Count > 0
            ? new MeshPreviewBlendShapeSession(partTargets, descriptors, map.ToArray())
            : null;
    }

    public bool SetWeight(int globalChannelIndex, float weight)
    {
        if ((uint)globalChannelIndex >= (uint)_channelMap.Length)
        {
            return false;
        }

        if (!float.IsFinite(weight))
        {
            weight = 0f;
        }

        var (partIdx, localIdx) = _channelMap[globalChannelIndex];
        var part = _parts[partIdx];
        if (MathF.Abs(part.Weights[localIdx] - weight) <= 1e-4f)
        {
            return false;
        }

        part.Weights[localIdx] = weight;
        part.IsDirty = true;
        return true;
    }

    public bool ResetAll(bool toDefaultWeights = false)
    {
        bool changed = false;
        for (int p = 0; p < _parts.Count; p++)
        {
            var part = _parts[p];
            for (int i = 0; i < part.Weights.Length; i++)
            {
                float target = toDefaultWeights ? part.DefaultWeights[i] : 0f;
                if (MathF.Abs(part.Weights[i] - target) > 1e-4f)
                {
                    part.Weights[i] = target;
                    part.IsDirty = true;
                    changed = true;
                }
            }
        }

        return changed;
    }

    public float GetWeight(int globalChannelIndex)
    {
        if ((uint)globalChannelIndex >= (uint)_channelMap.Length)
        {
            return 0f;
        }

        var (partIdx, localIdx) = _channelMap[globalChannelIndex];
        return _parts[partIdx].Weights[localIdx];
    }

    public Scene3DAnimationFrame EvaluateFrame()
    {
        var allMeshes = new Dictionary<int, Scene3DAnimatedMeshFrame>();

        for (int p = 0; p < _parts.Count; p++)
        {
            var part = _parts[p];
            if (part.IsDirty || part.CachedFrames == null)
            {
                var positions = (float[])part.RestPositions.Clone();
                var normals = (float[]?)part.RestNormals?.Clone();
                part.BlendShapes.ApplyWeights(part.Weights, positions, normals);
                if (normals != null)
                {
                    NormalizeNormals(normals);
                }

                var partFrames = new Dictionary<int, Scene3DAnimatedMeshFrame>(part.Slices.Count);
                for (int s = 0; s < part.Slices.Count; s++)
                {
                    var slice = part.Slices[s];
                    var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(
                        part.Mesh,
                        slice.FirstSubMesh,
                        slice.SubMeshCount,
                        positions,
                        normals,
                        deformedFrame: true);
                    if (payload.InterleavedPosNormUv.Length > 0)
                    {
                        partFrames[slice.ItemIndex] = new Scene3DAnimatedMeshFrame(
                            slice.Indices,
                            payload.InterleavedPosNormUv,
                            part.Mesh,
                            slice.FirstSubMesh,
                            slice.SubMeshCount,
                            positions,
                            normals);
                    }
                }

                part.CachedFrames = partFrames;
                part.IsDirty = false;
            }

            if (part.CachedFrames != null)
            {
                foreach (var kv in part.CachedFrames)
                {
                    allMeshes[kv.Key] = kv.Value;
                }
            }
        }

        return new Scene3DAnimationFrame(Array.Empty<Scene3DLiveTransformOverride>(), allMeshes);
    }

    private static bool MatchesMesh(Scene3DUniqueMesh unique, Mesh mesh)
    {
        if (unique.MeshPathId != 0 && mesh.m_PathID != 0)
        {
            if (unique.MeshPathId != mesh.m_PathID)
            {
                return false;
            }

            string meshFile = mesh.assetsFile?.fileName ?? string.Empty;
            if (!string.IsNullOrEmpty(unique.MeshSourceFileName) && !string.IsNullOrEmpty(meshFile))
            {
                return string.Equals(unique.MeshSourceFileName, meshFile, StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }

        // Synthetic / in-memory test meshes with PathID == 0 match by name prefix.
        string expectedName = mesh.m_Name ?? string.Empty;
        return !string.IsNullOrEmpty(expectedName)
            && (string.Equals(unique.Name, expectedName, StringComparison.Ordinal)
                || unique.Name.StartsWith(expectedName + " [SubMesh ", StringComparison.Ordinal));
    }

    private static bool TryExtractRestPositions(Mesh mesh, out float[] positions, out float[]? normals)
    {
        positions = Array.Empty<float>();
        normals = null;

        int vertexCount = mesh.m_VertexCount;
        if (vertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length < vertexCount * 3)
        {
            return false;
        }

        int posStride = mesh.m_Vertices.Length / vertexCount;
        if (posStride < 3)
        {
            return false;
        }

        positions = new float[vertexCount * 3];
        if (posStride == 3)
        {
            Array.Copy(mesh.m_Vertices, positions, positions.Length);
        }
        else
        {
            for (int v = 0; v < vertexCount; v++)
            {
                int src = v * posStride;
                int dst = v * 3;
                positions[dst] = mesh.m_Vertices[src];
                positions[dst + 1] = mesh.m_Vertices[src + 1];
                positions[dst + 2] = mesh.m_Vertices[src + 2];
            }
        }

        if (mesh.m_Normals != null && mesh.m_Normals.Length >= vertexCount * 3)
        {
            int normStride = mesh.m_Normals.Length / vertexCount;
            if (normStride >= 3)
            {
                normals = new float[vertexCount * 3];
                if (normStride == 3)
                {
                    Array.Copy(mesh.m_Normals, normals, normals.Length);
                }
                else
                {
                    for (int v = 0; v < vertexCount; v++)
                    {
                        int src = v * normStride;
                        int dst = v * 3;
                        normals[dst] = mesh.m_Normals[src];
                        normals[dst + 1] = mesh.m_Normals[src + 1];
                        normals[dst + 2] = mesh.m_Normals[src + 2];
                    }
                }
            }
        }

        return true;
    }

    private static void NormalizeNormals(float[] normals)
    {
        for (int i = 0; i + 2 < normals.Length; i += 3)
        {
            float nx = normals[i];
            float ny = normals[i + 1];
            float nz = normals[i + 2];
            float lenSq = nx * nx + ny * ny + nz * nz;
            if (lenSq > 1e-12f && float.IsFinite(lenSq))
            {
                float inv = 1f / MathF.Sqrt(lenSq);
                normals[i] = nx * inv;
                normals[i + 1] = ny * inv;
                normals[i + 2] = nz * inv;
            }
        }
    }
}
