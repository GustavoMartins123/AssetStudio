#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal readonly record struct MeshBatchSlice(
    int SlotIndex,
    int MeshIndex,
    Scene3DUniqueMesh Unique,
    Scene3DMeshGeometryPayload? FallbackPayload);

internal static class Scene3DSharedMeshPacker
{
    private readonly record struct TangentSynthesisProfile(
        float DetEpsilon,
        float TangentLenSqEpsilon,
        bool RenormalizeNormal,
        bool UseYFallbackAxis);

    private static readonly TangentSynthesisProfile SharedSplitTangentProfile = new(
        DetEpsilon: 1e-12f,
        TangentLenSqEpsilon: 1e-10f,
        RenormalizeNormal: true,
        UseYFallbackAxis: true);

    private static readonly TangentSynthesisProfile InterleavedFallbackTangentProfile = new(
        DetEpsilon: 1e-8f,
        TangentLenSqEpsilon: 1e-8f,
        RenormalizeNormal: false,
        UseYFallbackAxis: false);

    public static List<PreparedSharedScene3DShaderMeshGroup>? TryBuildSharedSplitGroupsFromMesh(
        Mesh mesh,
        List<MeshBatchSlice> slices,
        bool[] handledSlices,
        CancellationToken cancellationToken)
    {
        if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Indices == null || mesh.m_Indices.Count < 3)
        {
            return null;
        }

        var sourceVertices = mesh.m_Vertices;
        int posStride = sourceVertices.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        int vCount = Math.Min(mesh.m_VertexCount, sourceVertices.Length / posStride);
        if (vCount <= 0)
        {
            return null;
        }

        var sourceNormals = mesh.m_Normals;
        int normStride = sourceNormals != null && sourceNormals.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        bool hasNormals = sourceNormals != null && sourceNormals.Length >= vCount * normStride;

        int meshVertexCount = mesh.m_VertexCount;
        var tangents = mesh.m_Tangents;
        bool hasTangents = tangents != null && meshVertexCount > 0 && tangents.Length >= meshVertexCount * 4;
        var colors = mesh.m_Colors;
        bool hasColors = colors != null && meshVertexCount > 0 && colors.Length >= meshVertexCount * 4;
        var skin = mesh.m_Skin;
        bool hasSkin = skin is { Length: > 0 };

        var channels = new (float[]? Values, int Stride)[8];
        if (meshVertexCount > 0)
        {
            for (int ch = 0; ch < channels.Length; ch++)
            {
                var values = mesh.GetUV(ch);
                if (values == null || values.Length == 0 || values.Length % meshVertexCount != 0)
                {
                    continue;
                }
                int stride = values.Length / meshVertexCount;
                if (stride is < 1 or > 4)
                {
                    continue;
                }
                channels[ch] = (values, stride);
            }
        }

        bool anyExtendedCandidate = hasColors || hasSkin
            || (channels[0].Values != null && channels[0].Stride > 2)
            || (channels[1].Values != null && channels[1].Stride > 2);
        if (!anyExtendedCandidate)
        {
            for (int ch = 2; ch < 8; ch++)
            {
                if (channels[ch].Values != null)
                {
                    anyExtendedCandidate = true;
                    break;
                }
            }
        }

        int uvStride = mesh.Uv0Stride;
        bool[]? finiteUv0 = null;
        int[]? subMeshOffsets = null;
        try
        {
            bool hasAnyInvalidUv0 = false;
            if (uvStride != 0)
            {
                finiteUv0 = ArrayPool<bool>.Shared.Rent(vCount);
                for (int v = 0; v < vCount; v++)
                {
                    bool isFinite = mesh.HasFiniteUv0(v, uvStride);
                    finiteUv0[v] = isFinite;
                    if (!isFinite)
                    {
                        hasAnyInvalidUv0 = true;
                    }
                }
            }

            if (mesh.m_SubMeshes is { Length: > 0 } subMeshes)
            {
                subMeshOffsets = ArrayPool<int>.Shared.Rent(subMeshes.Length);
                int srcCount = mesh.m_Indices.Count;
                long offsetCursor = 0;
                for (int s = 0; s < subMeshes.Length; s++)
                {
                    subMeshOffsets[s] = (int)Math.Min(offsetCursor, srcCount);
                    offsetCursor += subMeshes[s].indexCount;
                }
            }

            var compactIndices = new List<(int SliceOrdinal, uint[] RawIndices)>(slices.Count);
            var extendedIndices = new List<(int SliceOrdinal, uint[] RawIndices)>();

            for (int i = 0; i < slices.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var slice = slices[i];
                int firstSub = slice.Unique.FirstSubMesh;
                int subCount = slice.Unique.SubMeshCount;
                bool filterUv = hasAnyInvalidUv0;

                var rawIndices = ExtractMeshSubMeshIndicesForSharedGroup(mesh, firstSub, subCount, vCount, filterUv, finiteUv0, subMeshOffsets);
                if (rawIndices.Length < 3)
                {
                    continue;
                }

                bool sliceExtended = anyExtendedCandidate && CheckSliceRequiresExtendedStream(
                    rawIndices,
                    meshVertexCount,
                    channels,
                    colors,
                    hasColors,
                    skin,
                    hasSkin);
                if (sliceExtended)
                {
                    extendedIndices.Add((i, rawIndices));
                }
                else
                {
                    compactIndices.Add((i, rawIndices));
                }
            }

            List<PreparedSharedScene3DShaderMeshGroup>? results = null;

            void TryPackPartition(List<(int SliceOrdinal, uint[] RawIndices)> partition, bool isExtended)
            {
                if (partition.Count < 2)
                {
                    return;
                }

                var built = BuildSharedPartitionFromMesh(
                    mesh,
                    slices,
                    partition,
                    isExtended,
                    sourceVertices,
                    posStride,
                    sourceNormals,
                    normStride,
                    hasNormals,
                    meshVertexCount,
                    vCount,
                    tangents,
                    hasTangents,
                    colors,
                    hasColors,
                    skin,
                    hasSkin,
                    channels,
                    uvStride,
                    finiteUv0,
                    cancellationToken);
                if (built == null)
                {
                    return;
                }

                results ??= new List<PreparedSharedScene3DShaderMeshGroup>(2);
                results.Add(built);
                for (int p = 0; p < partition.Count; p++)
                {
                    handledSlices[partition[p].SliceOrdinal] = true;
                }
            }

            TryPackPartition(compactIndices, isExtended: false);
            TryPackPartition(extendedIndices, isExtended: true);
            return results;
        }
        finally
        {
            if (finiteUv0 != null) ArrayPool<bool>.Shared.Return(finiteUv0);
            if (subMeshOffsets != null) ArrayPool<int>.Shared.Return(subMeshOffsets);
        }
    }

    public static PreparedScene3DShaderMesh ConvertInterleavedToVertices(
        float[] interleavedRightHanded,
        int[] indicesRightHanded,
        float[]? uv1 = null)
    {
        ArgumentNullException.ThrowIfNull(interleavedRightHanded);
        ArgumentNullException.ThrowIfNull(indicesRightHanded);

        int vertexCount = interleavedRightHanded.Length / Scene3DMeshGeometryPayload.VertexFloatStride;
        var indices = D3D11ShaderPreviewRenderer.ConvertSceneIndices(indicesRightHanded);
        if (vertexCount == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        bool hasUv1 = uv1 != null && uv1.Length >= vertexCount * 2;

        var positions = ArrayPool<NumericsVector3>.Shared.Rent(vertexCount);
        var normals = ArrayPool<NumericsVector3>.Shared.Rent(vertexCount);
        var uvs = ArrayPool<NumericsVector2>.Shared.Rent(vertexCount);
        var tan1 = ArrayPool<NumericsVector3>.Shared.Rent(vertexCount);
        var tan2 = ArrayPool<NumericsVector3>.Shared.Rent(vertexCount);
        try
        {
            for (int v = 0; v < vertexCount; v++)
            {
                int o = v * Scene3DMeshGeometryPayload.VertexFloatStride;
                positions[v] = new NumericsVector3(
                    -interleavedRightHanded[o],
                    interleavedRightHanded[o + 1],
                    interleavedRightHanded[o + 2]);
                var n = new NumericsVector3(
                    -interleavedRightHanded[o + 3],
                    interleavedRightHanded[o + 4],
                    interleavedRightHanded[o + 5]);
                float nLenSq = n.LengthSquared();
                normals[v] = float.IsFinite(nLenSq) && nLenSq > 1e-8f ? n / MathF.Sqrt(nLenSq) : NumericsVector3.UnitY;
                uvs[v] = new NumericsVector2(
                    interleavedRightHanded[o + 6],
                    interleavedRightHanded[o + 7]);
            }

            // Synthesize orthogonal UV-space tangents so normal-mapped fallback meshes never collapse to
            // a degenerate tangent frame parallel to (+/-1, 0, 0) normals.
            Array.Clear(tan1, 0, vertexCount);
            Array.Clear(tan2, 0, vertexCount);
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                uint i0 = indices[i];
                uint i1 = indices[i + 1];
                uint i2 = indices[i + 2];
                if (i0 >= (uint)vertexCount || i1 >= (uint)vertexCount || i2 >= (uint)vertexCount)
                {
                    continue;
                }

                if (TryComputeTriangleTangentBasis(
                    positions[i0], positions[i1], positions[i2],
                    uvs[i0], uvs[i1], uvs[i2],
                    InterleavedFallbackTangentProfile.DetEpsilon,
                    out var sDir,
                    out var tDir))
                {
                    tan1[i0] += sDir;
                    tan1[i1] += sDir;
                    tan1[i2] += sDir;
                    tan2[i0] += tDir;
                    tan2[i1] += tDir;
                    tan2[i2] += tDir;
                }
            }

            var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];
            for (int v = 0; v < vertexCount; v++)
            {
                var n = normals[v];
                var tangent = OrthonormalizeUvSpaceTangent(n, tan1[v], tan2[v], InterleavedFallbackTangentProfile);
                var uv1Vec = hasUv1
                    ? new NumericsVector4(uv1![v * 2], uv1[v * 2 + 1], 0f, 0f)
                    : default;

                vertices[v] = new ShaderPreviewRenderer.Vertex(
                    new NumericsVector4(positions[v].X, positions[v].Y, positions[v].Z, 1f),
                    new NumericsVector4(n.X, n.Y, n.Z, 0f),
                    tangent,
                    NumericsVector4.One,
                    new NumericsVector4(uvs[v].X, uvs[v].Y, 0f, 0f),
                    Uv1: uv1Vec,
                    BlendWeights: NumericsVector4.UnitX);
            }

            return new PreparedScene3DShaderMesh(vertices, indices) { HasFullVertexData = false };
        }
        finally
        {
            ArrayPool<NumericsVector3>.Shared.Return(positions);
            ArrayPool<NumericsVector3>.Shared.Return(normals);
            ArrayPool<NumericsVector2>.Shared.Return(uvs);
            ArrayPool<NumericsVector3>.Shared.Return(tan1);
            ArrayPool<NumericsVector3>.Shared.Return(tan2);
        }
    }

    private static PreparedSharedScene3DShaderMeshGroup? BuildSharedPartitionFromMesh(
        Mesh mesh,
        List<MeshBatchSlice> allSlices,
        List<(int SliceOrdinal, uint[] RawIndices)> partition,
        bool isExtended,
        float[] sourceVertices,
        int posStride,
        float[]? sourceNormals,
        int normStride,
        bool hasNormals,
        int meshVertexCount,
        int vCount,
        float[]? tangents,
        bool hasTangents,
        float[]? colors,
        bool hasColors,
        BoneWeights4[]? skin,
        bool hasSkin,
        (float[]? Values, int Stride)[] channels,
        int uvStride,
        bool[]? finiteUv0,
        CancellationToken cancellationToken)
    {
        int minSrc = int.MaxValue;
        int maxSrc = int.MinValue;
        int totalIndices = 0;
        for (int p = 0; p < partition.Count; p++)
        {
            var raw = partition[p].RawIndices;
            totalIndices += raw.Length;
            for (int k = 0; k < raw.Length; k++)
            {
                int v = (int)raw[k];
                if (v < minSrc) minSrc = v;
                if (v > maxSrc) maxSrc = v;
            }
        }
        if (totalIndices < 3 || minSrc > maxSrc)
        {
            return null;
        }

        int rangeLen = maxSrc - minSrc + 1;
        int[]? remap = ArrayPool<int>.Shared.Rent(rangeLen);
        int[]? ownerSlicePlusOne = ArrayPool<int>.Shared.Rent(rangeLen);
        int[]? sourceVertexIndices = null;
        bool[]? validAuthoredTangents = null;
        int[]? visitedMark = null;
        try
        {
            Array.Clear(remap, 0, rangeLen);
            int packedVertexCount = 0;
            bool hasSharedVertices = false;

            for (int p = 0; p < partition.Count; p++)
            {
                int sliceTag = p + 1;
                var raw = partition[p].RawIndices;
                for (int k = 0; k < raw.Length; k++)
                {
                    int slot = (int)raw[k] - minSrc;
                    if (remap[slot] == 0)
                    {
                        remap[slot] = ++packedVertexCount;
                        ownerSlicePlusOne[slot] = sliceTag;
                    }
                    else if (ownerSlicePlusOne[slot] != sliceTag)
                    {
                        hasSharedVertices = true;
                    }
                }
            }
            if (packedVertexCount <= 0)
            {
                return null;
            }

            sourceVertexIndices = ArrayPool<int>.Shared.Rent(packedVertexCount);
            var combinedIndices = new uint[totalIndices];
            var sliceStarts = new int[partition.Count];
            var sliceCounts = new int[partition.Count];
            int cursor = 0;
            for (int p = 0; p < partition.Count; p++)
            {
                var raw = partition[p].RawIndices;
                sliceStarts[p] = cursor;
                sliceCounts[p] = raw.Length;
                for (int k = 0; k < raw.Length; k++)
                {
                    int srcV = (int)raw[k];
                    int packed = remap[srcV - minSrc] - 1;
                    sourceVertexIndices[packed] = srcV;
                    combinedIndices[cursor + k] = (uint)packed;
                }
                cursor += raw.Length;
            }

            var stream0 = new ShaderPreviewRenderer.PositionUv0Vertex[packedVertexCount];
            var stream1 = new ShaderPreviewRenderer.ShadingVertex[packedVertexCount];
            var stream2 = isExtended ? new ShaderPreviewRenderer.ExtendedVertex[packedVertexCount] : null;
            if (hasTangents)
            {
                validAuthoredTangents = ArrayPool<bool>.Shared.Rent(packedVertexCount);
                Array.Clear(validAuthoredTangents, 0, packedVertexCount);
            }
            var sliceValidNormals = new int[partition.Count];
            var sliceMissingTangent = new bool[partition.Count];
            bool anyMissingTangentGlobal = !hasTangents;

            var (uv0Values, uv0ChStride) = channels[0];
            var (uv1Values, uv1ChStride) = channels[1];

            for (int v = 0; v < packedVertexCount; v++)
            {
                if ((v & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                int srcV = sourceVertexIndices[v];
                bool validSource = (uint)srcV < (uint)meshVertexCount;
                int ownerP = ownerSlicePlusOne[srcV - minSrc] - 1;

                int po = srcV * posStride;
                float vx = sourceVertices[po + 0];
                float vy = sourceVertices[po + 1];
                float vz = sourceVertices[po + 2];
                float rhX = float.IsFinite(vx) ? -vx : 0f;
                float rhY = float.IsFinite(vy) ? vy : 0f;
                float rhZ = float.IsFinite(vz) ? vz : 0f;
                var pos = new NumericsVector3(-rhX, rhY, rhZ);

                float rhNx = 0f, rhNy = 1f, rhNz = 0f;
                if (hasNormals)
                {
                    int no = srcV * normStride;
                    float nx = sourceNormals![no + 0];
                    float ny = sourceNormals[no + 1];
                    float nz = sourceNormals[no + 2];
                    if (float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz))
                    {
                        float lenSq = nx * nx + ny * ny + nz * nz;
                        if (lenSq > 1e-8f)
                        {
                            float invLen = 1f / MathF.Sqrt(lenSq);
                            rhNx = -nx * invLen;
                            rhNy = ny * invLen;
                            rhNz = nz * invLen;
                            if ((uint)ownerP < (uint)sliceValidNormals.Length)
                            {
                                sliceValidNormals[ownerP]++;
                            }
                        }
                    }
                }
                var normal = new NumericsVector3(-rhNx, rhNy, rhNz);

                var tangent = new NumericsVector4(1f, 0f, 0f, 1f);
                if (hasTangents && validSource)
                {
                    int to = srcV * 4;
                    float tx = tangents![to], ty = tangents[to + 1], tz = tangents[to + 2], tw = tangents[to + 3];
                    if (float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz) && float.IsFinite(tw)
                        && (tx * tx + ty * ty + tz * tz) > 1e-8f)
                    {
                        tangent = new NumericsVector4(tx, ty, tz, tw == 0f ? 1f : tw);
                        validAuthoredTangents![v] = true;
                    }
                    else
                    {
                        anyMissingTangentGlobal = true;
                        if ((uint)ownerP < (uint)sliceMissingTangent.Length)
                        {
                            sliceMissingTangent[ownerP] = true;
                        }
                    }
                }
                else if ((uint)ownerP < (uint)sliceMissingTangent.Length)
                {
                    sliceMissingTangent[ownerP] = true;
                }

                var color = NumericsVector4.One;
                if (hasColors && validSource)
                {
                    int co = srcV * 4;
                    float cr = colors![co], cg = colors[co + 1], cb = colors[co + 2], ca = colors[co + 3];
                    if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                    {
                        color = new NumericsVector4(cr, cg, cb, ca);
                    }
                }

                NumericsVector4 uv0 = default;
                if (uv0Values != null && validSource)
                {
                    uv0 = ReadSharedUvChannelVector4(uv0Values, uv0ChStride, srcV);
                }
                else if (uvStride != 0 && finiteUv0 != null && (uint)srcV < (uint)vCount && finiteUv0[srcV])
                {
                    int uo = srcV * uvStride;
                    uv0 = new NumericsVector4(mesh.m_UV0![uo + 0], mesh.m_UV0[uo + 1], 0f, 0f);
                }

                NumericsVector4 uv1 = uv1Values != null && validSource
                    ? ReadSharedUvChannelVector4(uv1Values, uv1ChStride, srcV)
                    : default;

                stream0[v] = new ShaderPreviewRenderer.PositionUv0Vertex(pos, new NumericsVector2(uv0.X, uv0.Y));
                stream1[v] = new ShaderPreviewRenderer.ShadingVertex(normal, tangent, ShaderPreviewRenderer.PackColorRgba8(color), new NumericsVector2(uv1.X, uv1.Y));

                if (stream2 != null)
                {
                    NumericsVector4 uv2 = channels[2].Values != null && validSource ? ReadSharedUvChannelVector4(channels[2].Values!, channels[2].Stride, srcV) : default;
                    NumericsVector4 uv3 = channels[3].Values != null && validSource ? ReadSharedUvChannelVector4(channels[3].Values!, channels[3].Stride, srcV) : default;
                    NumericsVector4 uv4 = channels[4].Values != null && validSource ? ReadSharedUvChannelVector4(channels[4].Values!, channels[4].Stride, srcV) : default;
                    NumericsVector4 uv5 = channels[5].Values != null && validSource ? ReadSharedUvChannelVector4(channels[5].Values!, channels[5].Stride, srcV) : default;
                    NumericsVector4 uv6 = channels[6].Values != null && validSource ? ReadSharedUvChannelVector4(channels[6].Values!, channels[6].Stride, srcV) : default;
                    NumericsVector4 uv7 = channels[7].Values != null && validSource ? ReadSharedUvChannelVector4(channels[7].Values!, channels[7].Stride, srcV) : default;

                    ReadSharedSkinAttributes(skin, hasSkin, validSource, srcV, out var weights, out var indicesAsUint, out var indicesAsFloat);
                    ShaderPreviewRenderer.UInt4 boneIndices = indicesAsUint != default
                        ? new ShaderPreviewRenderer.UInt4(
                            BitConverter.SingleToUInt32Bits(indicesAsUint.X),
                            BitConverter.SingleToUInt32Bits(indicesAsUint.Y),
                            BitConverter.SingleToUInt32Bits(indicesAsUint.Z),
                            BitConverter.SingleToUInt32Bits(indicesAsUint.W))
                        : indicesAsFloat != default
                            ? new ShaderPreviewRenderer.UInt4(
                                (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.X)),
                                (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.Y)),
                                (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.Z)),
                                (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.W)))
                            : default;

                    stream2[v] = new ShaderPreviewRenderer.ExtendedVertex(
                        color, uv0, uv1, uv2, uv3, uv4, uv5, uv6, uv7, weights, boneIndices);
                }
            }

            // If vertices are shared across submeshes and normals or tangents require triangle-based synthesis,
            // fall back to per-slice packing so seam vertices remain bit-for-bit identical to standalone packing.
            if (hasSharedVertices)
            {
                bool anySliceNeedsNormalSynth = false;
                if (!hasNormals)
                {
                    anySliceNeedsNormalSynth = true;
                }
                else
                {
                    for (int p = 0; p < partition.Count; p++)
                    {
                        if (sliceValidNormals[p] == 0)
                        {
                            anySliceNeedsNormalSynth = true;
                            break;
                        }
                    }
                }
                if (anySliceNeedsNormalSynth || anyMissingTangentGlobal)
                {
                    return null;
                }
            }

            var sliceDescs = new D3D11ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc[partition.Count];
            visitedMark = ArrayPool<int>.Shared.Rent(packedVertexCount);
            Array.Clear(visitedMark, 0, packedVertexCount);
            var uniqueSliceVerts = new List<int>(256);

            for (int p = 0; p < partition.Count; p++)
            {
                int mark = p + 1;
                int start = sliceStarts[p];
                int count = sliceCounts[p];
                var sliceSpan = combinedIndices.AsSpan(start, count);

                uniqueSliceVerts.Clear();
                var localMin = new NumericsVector3(float.PositiveInfinity);
                var localMax = new NumericsVector3(float.NegativeInfinity);
                for (int k = 0; k < count; k++)
                {
                    int vi = (int)sliceSpan[k];
                    if (visitedMark[vi] != mark)
                    {
                        visitedMark[vi] = mark;
                        uniqueSliceVerts.Add(vi);
                        var pos = stream0[vi].Position;
                        localMin = NumericsVector3.Min(localMin, pos);
                        localMax = NumericsVector3.Max(localMax, pos);
                    }
                }
                if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
                {
                    localMin = new NumericsVector3(-0.5f);
                    localMax = new NumericsVector3(0.5f);
                }

                if (sliceValidNormals[p] == 0)
                {
                    ComputeSmoothNormalsForSlice(stream0, stream1, sliceSpan, uniqueSliceVerts);
                }
                else
                {
                    EnsureTriangleWindingMatchesVertexNormalsForSlice(stream0, stream1, sliceSpan, uniqueSliceVerts, packedVertexCount);
                }

                if (sliceMissingTangent[p])
                {
                    SynthesizeUvSpaceTangentsForSlice(stream0, stream1, sliceSpan, uniqueSliceVerts, validAuthoredTangents);
                }

                var batchSlice = allSlices[partition[p].SliceOrdinal];
                sliceDescs[p] = new D3D11ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc(
                    MeshKey: batchSlice.MeshIndex,
                    StartIndex: start,
                    IndexCount: count,
                    LocalMin: localMin,
                    LocalMax: localMax);
            }

            return new PreparedSharedScene3DShaderMeshGroup(
                stream0,
                stream1,
                stream2,
                combinedIndices,
                packedVertexCount,
                totalIndices,
                sliceDescs);
        }
        finally
        {
            if (remap != null) ArrayPool<int>.Shared.Return(remap);
            if (ownerSlicePlusOne != null) ArrayPool<int>.Shared.Return(ownerSlicePlusOne);
            if (sourceVertexIndices != null) ArrayPool<int>.Shared.Return(sourceVertexIndices);
            if (validAuthoredTangents != null) ArrayPool<bool>.Shared.Return(validAuthoredTangents);
            if (visitedMark != null) ArrayPool<int>.Shared.Return(visitedMark);
        }
    }

    private static uint[] ExtractMeshSubMeshIndicesForSharedGroup(
        Mesh mesh,
        int firstSubMesh,
        int subMeshCount,
        int vertexCount,
        bool filterNonFiniteUv0,
        bool[]? finiteUv0,
        int[]? subMeshOffsets)
    {
        var src = mesh.m_Indices;
        if (src == null || src.Count < 3)
        {
            return Array.Empty<uint>();
        }

        bool IsValidVertex(ulong idx) =>
            idx < (ulong)vertexCount && (!filterNonFiniteUv0 || finiteUv0![(int)idx]);

        if (mesh.m_SubMeshes is { Length: > 0 } subMeshes)
        {
            int startSub = subMeshCount > 0 ? Math.Max(0, firstSubMesh) : 0;
            if (subMeshCount > 0 && startSub >= subMeshes.Length)
            {
                return Array.Empty<uint>();
            }
            int endSub = subMeshCount > 0
                ? Math.Min(subMeshes.Length, startSub + subMeshCount)
                : subMeshes.Length;

            long estimatedCount = 0;
            for (int s = startSub; s < endSub; s++)
            {
                estimatedCount += subMeshes[s].indexCount;
            }
            int indexCursor = subMeshOffsets != null ? subMeshOffsets[startSub] : 0;
            var sliced = new List<uint>((int)Math.Min(src.Count, estimatedCount));
            for (int s = startSub; s < endSub; s++)
            {
                int count = (int)subMeshes[s].indexCount;
                uint baseV = subMeshes[s].baseVertex;
                if (count >= 3)
                {
                    int limit = Math.Min(src.Count, indexCursor + count);
                    for (int i = indexCursor; i + 2 < limit; i += 3)
                    {
                        ulong i0 = (ulong)src[i + 0] + baseV;
                        ulong i1 = (ulong)src[i + 1] + baseV;
                        ulong i2 = (ulong)src[i + 2] + baseV;
                        if (i0 != i1 && i1 != i2 && i2 != i0
                            && IsValidVertex(i0) && IsValidVertex(i1) && IsValidVertex(i2))
                        {
                            sliced.Add((uint)i0);
                            sliced.Add((uint)i2);
                            sliced.Add((uint)i1);
                        }
                    }
                }
                indexCursor += count;
            }
            if (subMeshCount > 0 || indexCursor > 0)
            {
                return sliced.ToArray();
            }
        }

        var all = new List<uint>(src.Count);
        for (int i = 0; i + 2 < src.Count; i += 3)
        {
            ulong i0 = src[i + 0];
            ulong i1 = src[i + 1];
            ulong i2 = src[i + 2];
            if (i0 != i1 && i1 != i2 && i2 != i0
                && IsValidVertex(i0) && IsValidVertex(i1) && IsValidVertex(i2))
            {
                all.Add((uint)i0);
                all.Add((uint)i2);
                all.Add((uint)i1);
            }
        }
        return all.ToArray();
    }

    private static bool CheckSliceRequiresExtendedStream(
        uint[] rawIndices,
        int meshVertexCount,
        (float[]? Values, int Stride)[] channels,
        float[]? colors,
        bool hasColors,
        BoneWeights4[]? skin,
        bool hasSkin)
    {
        bool hasUv2To7 = false;
        for (int ch = 2; ch < 8; ch++)
        {
            if (channels[ch].Values != null)
            {
                hasUv2To7 = true;
                break;
            }
        }
        bool hasUv0Ext = channels[0].Values != null && channels[0].Stride > 2;
        bool hasUv1Ext = channels[1].Values != null && channels[1].Stride > 2;
        if (!hasUv2To7 && !hasUv0Ext && !hasUv1Ext && !hasColors && !hasSkin)
        {
            return false;
        }

        for (int i = 0; i < rawIndices.Length; i++)
        {
            int srcV = (int)rawIndices[i];
            if ((uint)srcV >= (uint)meshVertexCount)
            {
                continue;
            }

            if (hasUv2To7)
            {
                for (int ch = 2; ch < 8; ch++)
                {
                    var (values, stride) = channels[ch];
                    if (values == null) continue;
                    int baseIdx = srcV * stride;
                    for (int c = 0; c < stride; c++)
                    {
                        float val = values[baseIdx + c];
                        if (float.IsFinite(val) && val != 0f) return true;
                    }
                }
            }
            if (hasUv0Ext)
            {
                var (values, stride) = channels[0];
                int baseIdx = srcV * stride;
                for (int c = 2; c < stride; c++)
                {
                    float val = values![baseIdx + c];
                    if (float.IsFinite(val) && val != 0f) return true;
                }
            }
            if (hasUv1Ext)
            {
                var (values, stride) = channels[1];
                int baseIdx = srcV * stride;
                for (int c = 2; c < stride; c++)
                {
                    float val = values![baseIdx + c];
                    if (float.IsFinite(val) && val != 0f) return true;
                }
            }
            if (hasColors)
            {
                int co = srcV * 4;
                float cr = colors![co], cg = colors[co + 1], cb = colors[co + 2], ca = colors[co + 3];
                if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                {
                    if (!ShaderPreviewRenderer.IsExactRgba8Unorm(new NumericsVector4(cr, cg, cb, ca))) return true;
                }
            }
            if (hasSkin)
            {
                ReadSharedSkinAttributes(skin, hasSkin, validSource: true, srcV, out var weights, out var indicesAsUint, out var indicesAsFloat);
                if (indicesAsUint != default
                    || indicesAsFloat != default
                    || (weights != default && weights != NumericsVector4.UnitX))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static NumericsVector4 ReadSharedUvChannelVector4(float[] values, int stride, int vertexIndex)
    {
        NumericsVector4 coordinate = default;
        int baseIdx = vertexIndex * stride;
        for (int c = 0; c < stride; c++)
        {
            float val = values[baseIdx + c];
            coordinate[c] = float.IsFinite(val) ? val : 0f;
        }
        return coordinate;
    }

    private static void ReadSharedSkinAttributes(
        BoneWeights4[]? skin,
        bool hasSkin,
        bool validSource,
        int srcV,
        out NumericsVector4 weights,
        out NumericsVector4 indicesAsUint,
        out NumericsVector4 indicesAsFloat)
    {
        weights = NumericsVector4.UnitX;
        indicesAsUint = default;
        indicesAsFloat = default;
        if (hasSkin && validSource && srcV < skin!.Length && skin[srcV] is { } bones
            && bones.weight != null && bones.boneIndex != null)
        {
            int count = Math.Min(4, Math.Min(bones.weight.Length, bones.boneIndex.Length));
            if (count > 0)
            {
                weights = default;
                for (int c = 0; c < count; c++)
                {
                    float bw = bones.weight[c];
                    weights[c] = float.IsFinite(bw) ? bw : 0f;
                    int bi = bones.boneIndex[c];
                    indicesAsFloat[c] = bi;
                    indicesAsUint[c] = BitConverter.Int32BitsToSingle(bi);
                }
            }
        }
    }

    private static void ComputeSmoothNormalsForSlice(
        ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
        ShaderPreviewRenderer.ShadingVertex[] stream1,
        ReadOnlySpan<uint> indices,
        List<int> sliceVerts)
    {
        if (sliceVerts.Count == 0)
        {
            return;
        }

        int minV = int.MaxValue;
        int maxV = int.MinValue;
        for (int k = 0; k < sliceVerts.Count; k++)
        {
            int v = sliceVerts[k];
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        int spanLen = maxV - minV + 1;
        var normalAccum = ArrayPool<NumericsVector3>.Shared.Rent(spanLen);
        try
        {
            for (int k = 0; k < sliceVerts.Count; k++)
            {
                normalAccum[sliceVerts[k] - minV] = default;
            }

            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int ia = (int)indices[i];
                int ib = (int)indices[i + 1];
                int ic = (int)indices[i + 2];

                var pa = stream0[ia].Position;
                var pb = stream0[ib].Position;
                var pc = stream0[ic].Position;

                float ax = -pa.X, ay = pa.Y, az = pa.Z;
                float bx = -pb.X, by = pb.Y, bz = pb.Z;
                float cx = -pc.X, cy = pc.Y, cz = pc.Z;

                float e1x = bx - ax, e1y = by - ay, e1z = bz - az;
                float e2x = cx - ax, e2y = cy - ay, e2z = cz - az;

                var faceNormal = new NumericsVector3(
                    e1y * e2z - e1z * e2y,
                    e1z * e2x - e1x * e2z,
                    e1x * e2y - e1y * e2x);

                normalAccum[ia - minV] += faceNormal;
                normalAccum[ib - minV] += faceNormal;
                normalAccum[ic - minV] += faceNormal;
            }

            for (int k = 0; k < sliceVerts.Count; k++)
            {
                int v = sliceVerts[k];
                var n = normalAccum[v - minV];
                float len = MathF.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
                var unityNormal = len > 1e-6f
                    ? new NumericsVector3(-(n.X / len), n.Y / len, n.Z / len)
                    : new NumericsVector3(-0f, 1f, 0f);
                ref var sv = ref stream1[v];
                sv = new ShaderPreviewRenderer.ShadingVertex(unityNormal, sv.Tangent, sv.ColorRgba8, sv.Uv1, sv.Padding);
            }
        }
        finally
        {
            ArrayPool<NumericsVector3>.Shared.Return(normalAccum);
        }
    }

    private static void EnsureTriangleWindingMatchesVertexNormalsForSlice(
        ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
        ShaderPreviewRenderer.ShadingVertex[] stream1,
        Span<uint> indices,
        List<int> sliceVerts,
        int vertCount)
    {
        float cxSum = 0f, cySum = 0f, czSum = 0f;
        int sampledPos = 0;
        for (int k = 0; k < sliceVerts.Count; k++)
        {
            var p = stream0[sliceVerts[k]].Position;
            float px = -p.X, py = p.Y, pz = p.Z;
            if (float.IsFinite(px) && float.IsFinite(py) && float.IsFinite(pz))
            {
                cxSum += px;
                cySum += py;
                czSum += pz;
                sampledPos++;
            }
        }
        if (sampledPos < 4)
        {
            return;
        }

        float invSampled = 1f / sampledPos;
        float centX = cxSum * invSampled;
        float centY = cySum * invSampled;
        float centZ = czSum * invSampled;

        int validTriCount = 0;
        int posCount = 0;
        int strictAntiParallelCount = 0;
        bool hasPosX = false, hasNegX = false;
        bool hasPosY = false, hasNegY = false;
        bool hasPosZ = false, hasNegZ = false;
        double signedVolume6 = 0.0;

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint i0 = indices[i];
            uint i1 = indices[i + 1];
            uint i2 = indices[i + 2];
            if (i0 >= (uint)vertCount || i1 >= (uint)vertCount || i2 >= (uint)vertCount)
            {
                continue;
            }

            var pa = stream0[i0].Position;
            var pb = stream0[i1].Position;
            var pc = stream0[i2].Position;

            float ax = -pa.X - centX, ay = pa.Y - centY, az = pa.Z - centZ;
            float bx = -pb.X - centX, by = pb.Y - centY, bz = pb.Z - centZ;
            float cxp = -pc.X - centX, cyp = pc.Y - centY, czp = pc.Z - centZ;

            float e1x = bx - ax, e1y = by - ay, e1z = bz - az;
            float e2x = cxp - ax, e2y = cyp - ay, e2z = czp - az;

            float crx = e1y * e2z - e1z * e2y;
            float cry = e1z * e2x - e1x * e2z;
            float crz = e1x * e2y - e1y * e2x;
            float crossLenSq = crx * crx + cry * cry + crz * crz;
            if (crossLenSq <= 1e-12f)
            {
                continue;
            }

            signedVolume6 += (double)ax * ((double)by * czp - (double)bz * cyp)
                + (double)ay * ((double)bz * cxp - (double)bx * czp)
                + (double)az * ((double)bx * cyp - (double)by * cxp);

            var na = stream1[i0].Normal;
            var nb = stream1[i1].Normal;
            var nc = stream1[i2].Normal;
            float nx = (-na.X) + (-nb.X) + (-nc.X);
            float ny = na.Y + nb.Y + nc.Y;
            float nz = na.Z + nb.Z + nc.Z;
            float normLenSq = nx * nx + ny * ny + nz * nz;
            if (normLenSq <= 1e-12f)
            {
                continue;
            }

            validTriCount++;
            float invNormLen = 1f / MathF.Sqrt(normLenSq);
            float unx = nx * invNormLen, uny = ny * invNormLen, unz = nz * invNormLen;
            if (unx > 0.25f) hasPosX = true;
            if (unx < -0.25f) hasNegX = true;
            if (uny > 0.25f) hasPosY = true;
            if (uny < -0.25f) hasNegY = true;
            if (unz > 0.25f) hasPosZ = true;
            if (unz < -0.25f) hasNegZ = true;

            float dot = crx * nx + cry * ny + crz * nz;
            if (dot > 1e-9f)
            {
                posCount++;
                return;
            }

            float cosAngle = dot / MathF.Sqrt(crossLenSq * normLenSq);
            if (cosAngle < -0.95f)
            {
                strictAntiParallelCount++;
            }
        }

        if (validTriCount >= 12
            && posCount == 0
            && strictAntiParallelCount == validTriCount
            && hasPosX && hasNegX && hasPosY && hasNegY && hasPosZ && hasNegZ
            && signedVolume6 < -1e-4)
        {
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
            }
        }
    }

    private static void SynthesizeUvSpaceTangentsForSlice(
        ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
        ShaderPreviewRenderer.ShadingVertex[] stream1,
        ReadOnlySpan<uint> indices,
        List<int> sliceVerts,
        bool[]? preserveAuthored)
    {
        if (sliceVerts.Count == 0)
        {
            return;
        }

        int minV = int.MaxValue;
        int maxV = int.MinValue;
        for (int k = 0; k < sliceVerts.Count; k++)
        {
            int v = sliceVerts[k];
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        int spanLen = maxV - minV + 1;
        var tan1 = ArrayPool<NumericsVector3>.Shared.Rent(spanLen);
        var tan2 = ArrayPool<NumericsVector3>.Shared.Rent(spanLen);
        try
        {
            for (int k = 0; k < sliceVerts.Count; k++)
            {
                int slot = sliceVerts[k] - minV;
                tan1[slot] = default;
                tan2[slot] = default;
            }

            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int i0 = (int)indices[i];
                int i1 = (int)indices[i + 1];
                int i2 = (int)indices[i + 2];

                if (TryComputeTriangleTangentBasis(
                    stream0[i0].Position, stream0[i1].Position, stream0[i2].Position,
                    stream0[i0].Uv0, stream0[i1].Uv0, stream0[i2].Uv0,
                    SharedSplitTangentProfile.DetEpsilon,
                    out var sdir,
                    out var tdir))
                {
                    tan1[i0 - minV] += sdir;
                    tan1[i1 - minV] += sdir;
                    tan1[i2 - minV] += sdir;
                    tan2[i0 - minV] += tdir;
                    tan2[i1 - minV] += tdir;
                    tan2[i2 - minV] += tdir;
                }
            }

            for (int k = 0; k < sliceVerts.Count; k++)
            {
                int v = sliceVerts[k];
                if (preserveAuthored != null && preserveAuthored[v])
                {
                    continue;
                }

                ref var sv = ref stream1[v];
                var synthesized = OrthonormalizeUvSpaceTangent(
                    sv.Normal,
                    tan1[v - minV],
                    tan2[v - minV],
                    SharedSplitTangentProfile);
                sv = new ShaderPreviewRenderer.ShadingVertex(sv.Normal, synthesized, sv.ColorRgba8, sv.Uv1, sv.Padding);
            }
        }
        finally
        {
            ArrayPool<NumericsVector3>.Shared.Return(tan1);
            ArrayPool<NumericsVector3>.Shared.Return(tan2);
        }
    }

    private static bool TryComputeTriangleTangentBasis(
        NumericsVector3 p0,
        NumericsVector3 p1,
        NumericsVector3 p2,
        NumericsVector2 w0,
        NumericsVector2 w1,
        NumericsVector2 w2,
        float detEpsilon,
        out NumericsVector3 sDir,
        out NumericsVector3 tDir)
    {
        var e1 = p1 - p0;
        var e2 = p2 - p0;
        var dUv1 = w1 - w0;
        var dUv2 = w2 - w0;

        float det = dUv1.X * dUv2.Y - dUv2.X * dUv1.Y;
        if (!float.IsFinite(det) || MathF.Abs(det) <= detEpsilon)
        {
            sDir = default;
            tDir = default;
            return false;
        }

        float invDet = 1f / det;
        sDir = (e1 * dUv2.Y - e2 * dUv1.Y) * invDet;
        tDir = (e2 * dUv1.X - e1 * dUv2.X) * invDet;
        if (!float.IsFinite(sDir.X) || !float.IsFinite(sDir.Y) || !float.IsFinite(sDir.Z)
            || !float.IsFinite(tDir.X) || !float.IsFinite(tDir.Y) || !float.IsFinite(tDir.Z))
        {
            sDir = default;
            tDir = default;
            return false;
        }

        return true;
    }

    private static NumericsVector4 OrthonormalizeUvSpaceTangent(
        NumericsVector3 normal,
        NumericsVector3 tan1,
        NumericsVector3 tan2,
        TangentSynthesisProfile profile)
    {
        var n = normal;
        if (profile.RenormalizeNormal)
        {
            float nLenSq = n.LengthSquared();
            n = float.IsFinite(nLenSq) && nLenSq > 1e-12f ? n / MathF.Sqrt(nLenSq) : NumericsVector3.UnitY;
        }

        var t = tan1 - n * NumericsVector3.Dot(n, tan1);
        float tLenSq = t.LengthSquared();
        if (float.IsFinite(tLenSq) && tLenSq > profile.TangentLenSqEpsilon)
        {
            t /= MathF.Sqrt(tLenSq);
            float hDot = NumericsVector3.Dot(NumericsVector3.Cross(n, t), tan2);
            float handedness = float.IsFinite(hDot) && hDot < 0f ? -1f : 1f;
            return new NumericsVector4(t, handedness);
        }

        if (profile.UseYFallbackAxis)
        {
            var refAxis = MathF.Abs(n.Y) < 0.99f ? NumericsVector3.UnitY : NumericsVector3.UnitX;
            t = NumericsVector3.Normalize(NumericsVector3.Cross(refAxis, n));
        }
        else
        {
            var refAxis = MathF.Abs(n.X) < 0.9f ? NumericsVector3.UnitX : NumericsVector3.UnitY;
            t = NumericsVector3.Normalize(NumericsVector3.Cross(n, refAxis));
        }

        return new NumericsVector4(t, 1f);
    }
}
