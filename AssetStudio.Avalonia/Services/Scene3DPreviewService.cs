#nullable enable
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;

/// <summary>
/// Pure CPU geometry packer converting Unity <see cref="Mesh"/> or <see cref="ColliderMeshGeometry"/>
/// into compact right-handed GPU-ready vertex/index buffers plus position-only occluder geometry.
/// </summary>
public static class Scene3DMeshGeometryBuilder
{
    public const int VertexFloatStride = Scene3DMeshGeometryPayload.VertexFloatStride;

    public static Scene3DMeshGeometryPayload BuildFromSprite(Sprite sprite, Texture2D? texture, bool flipX, bool flipY)
    {
        if (sprite?.m_Rect == null)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        float pixelsPerUnit = float.IsFinite(sprite.m_PixelsToUnits) && sprite.m_PixelsToUnits > 1e-5f
            ? sprite.m_PixelsToUnits
            : 100f;
        float width = float.IsFinite(sprite.m_Rect.width) && sprite.m_Rect.width > 0f
            ? sprite.m_Rect.width / pixelsPerUnit
            : 1f / pixelsPerUnit;
        float height = float.IsFinite(sprite.m_Rect.height) && sprite.m_Rect.height > 0f
            ? sprite.m_Rect.height / pixelsPerUnit
            : 1f / pixelsPerUnit;
        float pivotX = float.IsFinite(sprite.m_Pivot.X) ? Math.Clamp(sprite.m_Pivot.X, 0f, 1f) : 0.5f;
        float pivotY = float.IsFinite(sprite.m_Pivot.Y) ? Math.Clamp(sprite.m_Pivot.Y, 0f, 1f) : 0.5f;
        float left = -pivotX * width;
        float right = (1f - pivotX) * width;
        float bottom = -pivotY * height;
        float top = (1f - pivotY) * height;

        float uMin;
        float vMin;
        float uMax;
        float vMax;
        if (texture is { m_Width: > 0, m_Height: > 0 })
        {
            float texWidth = texture.m_Width;
            float texHeight = texture.m_Height;
            uMin = float.IsFinite(sprite.m_RD.textureRect.x) ? Math.Clamp(sprite.m_RD.textureRect.x / texWidth, 0f, 1f) : 0f;
            vMin = float.IsFinite(sprite.m_RD.textureRect.y) ? Math.Clamp(sprite.m_RD.textureRect.y / texHeight, 0f, 1f) : 0f;
            uMax = float.IsFinite(sprite.m_RD.textureRect.width)
                ? Math.Clamp(uMin + MathF.Max(0f, sprite.m_RD.textureRect.width) / texWidth, 0f, 1f)
                : 1f;
            vMax = float.IsFinite(sprite.m_RD.textureRect.height)
                ? Math.Clamp(vMin + MathF.Max(0f, sprite.m_RD.textureRect.height) / texHeight, 0f, 1f)
                : 1f;
        }
        else
        {
            uMin = 0f;
            vMin = 0f;
            uMax = 1f;
            vMax = 1f;
        }

        float[] vertices =
        {
            -left, bottom, 0f, 0f, 0f, -1f, uMin, vMin,
            -right, bottom, 0f, 0f, 0f, -1f, uMax, vMin,
            -right, top, 0f, 0f, 0f, -1f, uMax, vMax,
            -left, top, 0f, 0f, 0f, -1f, uMin, vMax
        };

        if (flipX)
        {
            for (int i = 0; i < 4; i++)
            {
                int offset = i * VertexFloatStride + 6;
                vertices[offset] = uMin + uMax - vertices[offset];
            }
        }
        if (flipY)
        {
            for (int i = 0; i < 4; i++)
            {
                int offset = i * VertexFloatStride + 7;
                vertices[offset] = vMin + vMax - vertices[offset];
            }
        }

        return new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = vertices,
            Indices = new[] { 0, 1, 2, 0, 2, 3 },
            OccluderMesh = null
        };
    }

    public static Scene3DMeshGeometryPayload BuildFromUniqueMesh(Scene3DUniqueMesh unique)
    {
        if (unique == null)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        if (unique.PreparedGeometry != null)
        {
            return unique.PreparedGeometry;
        }

        if (unique.SourceMesh != null)
        {
            return BuildFromMesh(unique.SourceMesh, unique.FirstSubMesh, unique.SubMeshCount);
        }
        if (unique.SourceTerrain is { } terrain && unique.TerrainPatch is { } patch)
            return Scene3DTerrainGeometry.Build(terrain, patch);

        if (unique.ColliderGeometry != null)
        {
            return BuildFromCollider(unique.ColliderGeometry);
        }

        return Scene3DMeshGeometryPayload.Empty;
    }

    public static Scene3DMeshGeometryPayload BuildFromMesh(Mesh? mesh, int firstSubMesh = 0, int subMeshCount = 0)
        => BuildFromMesh(mesh, firstSubMesh, subMeshCount, null, null, deformedFrame: false, out _, directReadContext: null);

    public static Scene3DMeshGeometryPayload BuildFromMesh(
        Mesh? mesh,
        int firstSubMesh,
        int subMeshCount,
        MeshDirectSceneReadContext? directReadContext,
        bool cacheBuffersForMultiSlice = true)
        => BuildFromMesh(mesh, firstSubMesh, subMeshCount, null, null, deformedFrame: false, out _, directReadContext, cacheBuffersForMultiSlice);

    public static Scene3DMeshGeometryPayload BuildFromMesh(
        Mesh? mesh,
        int firstSubMesh,
        int subMeshCount,
        float[]? positionOverride,
        float[]? normalOverride,
        bool deformedFrame)
        => BuildFromMesh(mesh, firstSubMesh, subMeshCount, positionOverride, normalOverride, deformedFrame, out _, directReadContext: null);

    internal static Scene3DMeshGeometryPayload BuildFromMesh(
        Mesh? mesh,
        int firstSubMesh,
        int subMeshCount,
        float[]? positionOverride,
        float[]? normalOverride,
        bool deformedFrame,
        out int[]? sourceVertexIndices,
        MeshDirectSceneReadContext? directReadContext = null,
        bool cacheBuffersForMultiSlice = true)
    {
        sourceVertexIndices = null;
        if (mesh == null)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        // Direct memory-less fast path: decode ONLY Position, Normal, UV0 (+ optional UV1) and target
        // submesh indices directly from raw vertex/index buffers without calling mesh.EnsureProcessed()
        // (avoids allocating unused m_Tangents, m_Colors, m_UV2..7, m_Skin/BoneWeights4[], and List<uint> m_Indices).
        if (positionOverride == null && normalOverride == null && !deformedFrame
            && mesh.TryExtractDirectSceneGeometry(
                firstSubMesh,
                subMeshCount,
                directReadContext,
                out var directVerts,
                out var directUv1,
                out var directIndices,
                out int directValidNormalCount,
                out sourceVertexIndices,
                cacheBuffersForMultiSlice))
        {
            if (directIndices.Length < 3 || directVerts.Length < VertexFloatStride)
            {
                return Scene3DMeshGeometryPayload.Empty;
            }

            if (directValidNormalCount == 0)
            {
                ComputeSmoothNormalsInPlace(directVerts, directIndices);
            }
            else
            {
                EnsureTriangleWindingMatchesVertexNormals(directVerts, directIndices);
            }

            var directOccluder = Scene3DOccluderMesh.FromInterleavedPosNormUv(directVerts, directIndices, VertexFloatStride);
            return new Scene3DMeshGeometryPayload
            {
                InterleavedPosNormUv = directVerts,
                Uv1 = directUv1,
                Indices = directIndices,
                OccluderMesh = directOccluder.IsValid ? directOccluder : null,
                FirstSubMesh = firstSubMesh,
                SubMeshCount = subMeshCount
            };
        }

        mesh.EnsureProcessed();
        if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Indices == null || mesh.m_Indices.Count < 3)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        // Reuse the exact 3/4-component vertex and normal stride rules from MeshPreviewControl.MeshProcessing
        // and ModelConverter (Unity 6 SNorm16x4 / Float16x4 streams decode as 4-float elements!).
        var sourceVertices = positionOverride ?? mesh.m_Vertices;
        int posStride = positionOverride != null ? 3 : mesh.m_Vertices.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        int vCount = Math.Min(mesh.m_VertexCount, sourceVertices.Length / posStride);
        if (vCount <= 0)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        var sourceNormals = normalOverride ?? mesh.m_Normals;
        int normStride = normalOverride != null ? 3 : mesh.m_Normals != null && mesh.m_Normals.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        bool hasNormals = sourceNormals != null && sourceNormals.Length >= vCount * normStride;

        int uvStride = mesh.Uv0Stride;
        bool hasInvalidUv0 = false;
        int[]? indices = null;
        if (subMeshCount > 0 && mesh.m_SubMeshes is { Length: > 1 })
        {
            // Static batches share a vertex buffer. Resolve the slice before packing its attributes.
            indices = ExtractMeshSubMeshIndices(mesh, firstSubMesh, subMeshCount, vCount, uvStride != 0, uvStride);
            if (indices.Length < 3)
            {
                return Scene3DMeshGeometryPayload.Empty;
            }
            if (indices.Length < (long)vCount * 3)
            {
                sourceVertexIndices = CompactSubMeshIndices(indices, vCount);
            }
        }

        int packedVertexCount = sourceVertexIndices?.Length ?? vCount;
        float[]? uv1 = null;
        int uv1Stride = 0;
        if (mesh.m_UV1 != null && mesh.m_VertexCount > 0 && mesh.m_UV1.Length % mesh.m_VertexCount == 0)
        {
            uv1Stride = mesh.m_UV1.Length / mesh.m_VertexCount;
            if (uv1Stride is >= 2 and <= 4 && mesh.m_UV1.Length >= vCount * uv1Stride)
            {
                uv1 = new float[packedVertexCount * 2];
            }
        }

        int validNormalCount = 0;
        var verts = new float[packedVertexCount * VertexFloatStride];
        for (int v = 0; v < packedVertexCount; v++)
        {
            int sourceIndex = sourceVertexIndices == null ? v : sourceVertexIndices[v];
            int o = v * VertexFloatStride;
            int po = sourceIndex * posStride;
            float vx = sourceVertices[po + 0];
            float vy = sourceVertices[po + 1];
            float vz = sourceVertices[po + 2];
            // Convert Unity left-handed (+X right, +Y up, +Z forward) to right-handed OpenGL
            // matching ModelConverter.cs (-X, Y, Z) so signs, buildings, and text are never mirrored.
            verts[o + 0] = float.IsFinite(vx) ? -vx : 0f;
            verts[o + 1] = float.IsFinite(vy) ? vy : 0f;
            verts[o + 2] = float.IsFinite(vz) ? vz : 0f;
            if (hasNormals)
            {
                int no = sourceIndex * normStride;
                float nx = sourceNormals![no + 0];
                float ny = sourceNormals[no + 1];
                float nz = sourceNormals[no + 2];
                if (float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz))
                {
                    float lenSq = nx * nx + ny * ny + nz * nz;
                    if (lenSq > 1e-8f)
                    {
                        float invLen = 1f / MathF.Sqrt(lenSq);
                        verts[o + 3] = -nx * invLen;
                        verts[o + 4] = ny * invLen;
                        verts[o + 5] = nz * invLen;
                        validNormalCount++;
                    }
                    else
                    {
                        verts[o + 3] = 0f;
                        verts[o + 4] = 1f;
                        verts[o + 5] = 0f;
                    }
                }
                else
                {
                    verts[o + 3] = 0f;
                    verts[o + 4] = 1f;
                    verts[o + 5] = 0f;
                }
            }
            else
            {
                verts[o + 3] = 0f;
                verts[o + 4] = 1f;
                verts[o + 5] = 0f;
            }

            if (uvStride != 0)
            {
                if (mesh.HasFiniteUv0(sourceIndex, uvStride))
                {
                    int uo = sourceIndex * uvStride;
                    verts[o + 6] = mesh.m_UV0![uo + 0];
                    verts[o + 7] = mesh.m_UV0[uo + 1];
                }
                else
                {
                    hasInvalidUv0 = true;
                }
            }
            if (uv1 != null)
            {
                int u1o = sourceIndex * uv1Stride;
                float u = mesh.m_UV1![u1o];
                float vv = mesh.m_UV1[u1o + 1];
                uv1[v * 2] = float.IsFinite(u) ? u : 0f;
                uv1[v * 2 + 1] = float.IsFinite(vv) ? vv : 0f;
            }
        }

        indices ??= ExtractMeshSubMeshIndices(mesh, firstSubMesh, subMeshCount, vCount, hasInvalidUv0, uvStride);
        if (indices.Length < 3)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        // Only normals copied into this submesh slice can be used for its winding and lighting.
        if (validNormalCount == 0)
        {
            ComputeSmoothNormalsInPlace(verts, indices);
        }
        else if (!deformedFrame)
        {
            EnsureTriangleWindingMatchesVertexNormals(verts, indices);
        }

        if (deformedFrame)
        {
            return new Scene3DMeshGeometryPayload
            {
                InterleavedPosNormUv = verts,
                Uv1 = uv1,
                Indices = indices,
                FirstSubMesh = firstSubMesh,
                SubMeshCount = subMeshCount
            };
        }

        var occluderMesh = Scene3DOccluderMesh.FromInterleavedPosNormUv(verts, indices, VertexFloatStride);
        return new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = verts,
            Uv1 = uv1,
            Indices = indices,
            OccluderMesh = occluderMesh.IsValid ? occluderMesh : null,
            FirstSubMesh = firstSubMesh,
            SubMeshCount = subMeshCount
        };
    }

    public static Scene3DMeshGeometryPayload BuildFromCollider(ColliderMeshGeometry? geom)
    {
        if (geom == null || geom.Positions.Length == 0 || geom.TriangleIndices.Length < 3)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        int vCount = geom.Positions.Length;
        var verts = new float[vCount * VertexFloatStride];
        for (int v = 0; v < vCount; v++)
        {
            int o = v * VertexFloatStride;
            verts[o + 0] = -geom.Positions[v].X;
            verts[o + 1] = geom.Positions[v].Y;
            verts[o + 2] = geom.Positions[v].Z;
            if (v < geom.Normals.Length)
            {
                verts[o + 3] = -geom.Normals[v].X;
                verts[o + 4] = geom.Normals[v].Y;
                verts[o + 5] = geom.Normals[v].Z;
            }
            else
            {
                verts[o + 3] = 0f;
                verts[o + 4] = 1f;
                verts[o + 5] = 0f;
            }
        }

        var validIndices = new List<int>(geom.TriangleIndices.Length);
        for (int i = 0; i + 2 < geom.TriangleIndices.Length; i += 3)
        {
            int i0 = geom.TriangleIndices[i + 0];
            int i1 = geom.TriangleIndices[i + 1];
            int i2 = geom.TriangleIndices[i + 2];
            if ((uint)i0 < (uint)vCount && (uint)i1 < (uint)vCount && (uint)i2 < (uint)vCount)
            {
                // Reverse winding to match X-reflection into right-handed OpenGL space
                validIndices.Add(i0);
                validIndices.Add(i2);
                validIndices.Add(i1);
            }
        }

        if (validIndices.Count < 3)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        return new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = verts,
            Indices = validIndices.ToArray()
        };
    }

    private static int[]? CompactSubMeshIndices(int[] indices, int sourceVertexCount)
    {
        int min = indices[0], max = indices[0];
        foreach (int index in indices)
        {
            min = Math.Min(min, index);
            max = Math.Max(max, index);
        }

        // Indices have already been validated. A static slice usually occupies a small contiguous range.
        var remap = new int[max - min + 1];
        int usedCount = 0;
        foreach (int index in indices)
        {
            ref int slot = ref remap[index - min];
            if (slot == 0)
            {
                slot = ++usedCount;
            }
        }

        if ((long)usedCount * 4 >= (long)sourceVertexCount * 3)
        {
            return null;
        }

        var sourceVertices = new int[usedCount];
        for (int i = 0; i < indices.Length; i++)
        {
            int source = indices[i];
            int packed = remap[source - min] - 1;
            indices[i] = packed;
            sourceVertices[packed] = source;
        }

        return sourceVertices;
    }

    private static int[] ExtractMeshSubMeshIndices(
        Mesh mesh,
        int firstSubMesh,
        int subMeshCount,
        int vertexCount,
        bool filterNonFiniteUv0,
        int uvStride)
    {
        var src = mesh.m_Indices;
        if (src == null || src.Count < 3) return Array.Empty<int>();

        bool IsValidVertex(ulong idx) =>
            idx < (ulong)vertexCount && (!filterNonFiniteUv0 || mesh.HasFiniteUv0((int)idx, uvStride));

        if (mesh.m_SubMeshes is { Length: > 0 })
        {
            int startSub = subMeshCount > 0 ? Math.Max(0, firstSubMesh) : 0;
            if (subMeshCount > 0 && startSub >= mesh.m_SubMeshes.Length)
            {
                return Array.Empty<int>();
            }

            int endSub = subMeshCount > 0
                ? Math.Min(mesh.m_SubMeshes.Length, startSub + subMeshCount)
                : mesh.m_SubMeshes.Length;

            int indexCursor = 0;
            var sliced = new List<int>(subMeshCount > 0 ? Math.Min(src.Count, 1024) : src.Count);
            for (int s = 0; s < endSub; s++)
            {
                int count = (int)mesh.m_SubMeshes[s].indexCount;
                uint baseV = mesh.m_SubMeshes[s].baseVertex;
                if (s >= startSub && count >= 3)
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
                            // Reverse triangle winding (i0, i2, i1) to match X-reflection into right-handed space
                            sliced.Add((int)i0);
                            sliced.Add((int)i2);
                            sliced.Add((int)i1);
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

        var all = new List<int>(src.Count);
        for (int i = 0; i + 2 < src.Count; i += 3)
        {
            ulong i0 = src[i + 0];
            ulong i1 = src[i + 1];
            ulong i2 = src[i + 2];
            if (i0 != i1 && i1 != i2 && i2 != i0
                && IsValidVertex(i0) && IsValidVertex(i1) && IsValidVertex(i2))
            {
                all.Add((int)i0);
                all.Add((int)i2);
                all.Add((int)i1);
            }
        }
        return all.ToArray();
    }

    private static void EnsureTriangleWindingMatchesVertexNormals(float[] interleaved, int[] indices)
    {
        // Trust Unity's serialized triangle index winding for foliage/SpeedTree cards and any mesh
        // with custom outward canopy normals (which intentionally diverge from geometric face normals).
        // Only repair strictly parity-inverted closed solid volumes where 100% of non-degenerate faces
        // are strictly anti-parallel (cos < -0.95) to their vertex normals across all 3 axes with negative
        // enclosed signed volume (e.g. a baked negative-scale solid mesh whose indices were not flipped).
        int vertCount = interleaved.Length / VertexFloatStride;
        int validTriCount = 0;
        int posCount = 0;
        int strictAntiParallelCount = 0;

        float cxSum = 0f, cySum = 0f, czSum = 0f;
        int sampledPos = 0;
        for (int v = 0; v < vertCount; v++)
        {
            int o = v * VertexFloatStride;
            float px = interleaved[o];
            float py = interleaved[o + 1];
            float pz = interleaved[o + 2];
            if (float.IsFinite(px) && float.IsFinite(py) && float.IsFinite(pz))
            {
                cxSum += px;
                cySum += py;
                czSum += pz;
                sampledPos++;
            }
        }
        if (sampledPos < 4) return;
        float invSampled = 1f / sampledPos;
        float centX = cxSum * invSampled;
        float centY = cySum * invSampled;
        float centZ = czSum * invSampled;

        bool hasPosX = false, hasNegX = false;
        bool hasPosY = false, hasNegY = false;
        bool hasPosZ = false, hasNegZ = false;
        double signedVolume6 = 0.0;

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int i0 = indices[i];
            int i1 = indices[i + 1];
            int i2 = indices[i + 2];
            if ((uint)i0 >= (uint)vertCount || (uint)i1 >= (uint)vertCount || (uint)i2 >= (uint)vertCount)
            {
                continue;
            }

            int a = i0 * VertexFloatStride;
            int b = i1 * VertexFloatStride;
            int c = i2 * VertexFloatStride;

            float ax = interleaved[a] - centX;
            float ay = interleaved[a + 1] - centY;
            float az = interleaved[a + 2] - centZ;
            float bx = interleaved[b] - centX;
            float by = interleaved[b + 1] - centY;
            float bz = interleaved[b + 2] - centZ;
            float cxp = interleaved[c] - centX;
            float cyp = interleaved[c + 1] - centY;
            float czp = interleaved[c + 2] - centZ;

            float e1x = bx - ax;
            float e1y = by - ay;
            float e1z = bz - az;

            float e2x = cxp - ax;
            float e2y = cyp - ay;
            float e2z = czp - az;

            float crx = e1y * e2z - e1z * e2y;
            float cry = e1z * e2x - e1x * e2z;
            float crz = e1x * e2y - e1y * e2x;
            float crossLenSq = crx * crx + cry * cry + crz * crz;
            if (crossLenSq <= 1e-12f)
            {
                continue;
            }

            // 6 * signed tetrahedron volume relative to centroid: dot(a, cross(b, c))
            signedVolume6 += (double)ax * ((double)by * czp - (double)bz * cyp)
                + (double)ay * ((double)bz * cxp - (double)bx * czp)
                + (double)az * ((double)bx * cyp - (double)by * cxp);

            float nx = interleaved[a + 3] + interleaved[b + 3] + interleaved[c + 3];
            float ny = interleaved[a + 4] + interleaved[b + 4] + interleaved[c + 4];
            float nz = interleaved[a + 5] + interleaved[b + 5] + interleaved[c + 5];
            float normLenSq = nx * nx + ny * ny + nz * nz;
            if (normLenSq <= 1e-12f)
            {
                continue;
            }

            validTriCount++;
            float invNormLen = 1f / MathF.Sqrt(normLenSq);
            float unx = nx * invNormLen;
            float uny = ny * invNormLen;
            float unz = nz * invNormLen;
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

    private static void ComputeSmoothNormalsInPlace(float[] interleaved, int[] indices)
    {
        int vCount = interleaved.Length / VertexFloatStride;
        for (int v = 0; v < vCount; v++)
        {
            int o = v * VertexFloatStride;
            interleaved[o + 3] = 0f;
            interleaved[o + 4] = 0f;
            interleaved[o + 5] = 0f;
        }

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int a = indices[i] * VertexFloatStride;
            int b = indices[i + 1] * VertexFloatStride;
            int c = indices[i + 2] * VertexFloatStride;

            float e1x = interleaved[b] - interleaved[a];
            float e1y = interleaved[b + 1] - interleaved[a + 1];
            float e1z = interleaved[b + 2] - interleaved[a + 2];
            float e2x = interleaved[c] - interleaved[a];
            float e2y = interleaved[c + 1] - interleaved[a + 1];
            float e2z = interleaved[c + 2] - interleaved[a + 2];

            float nx = e1y * e2z - e1z * e2y;
            float ny = e1z * e2x - e1x * e2z;
            float nz = e1x * e2y - e1y * e2x;

            interleaved[a + 3] += nx; interleaved[a + 4] += ny; interleaved[a + 5] += nz;
            interleaved[b + 3] += nx; interleaved[b + 4] += ny; interleaved[b + 5] += nz;
            interleaved[c + 3] += nx; interleaved[c + 4] += ny; interleaved[c + 5] += nz;
        }

        for (int v = 0; v < vCount; v++)
        {
            int o = v * VertexFloatStride + 3;
            float x = interleaved[o], y = interleaved[o + 1], z = interleaved[o + 2];
            float len = MathF.Sqrt(x * x + y * y + z * z);
            if (len > 1e-6f)
            {
                interleaved[o] = x / len;
                interleaved[o + 1] = y / len;
                interleaved[o + 2] = z / len;
            }
            else
            {
                interleaved[o] = 0f;
                interleaved[o + 1] = 1f;
                interleaved[o + 2] = 0f;
            }
        }
    }
}

/// <summary>
/// 6-plane view frustum extracted from a row-vector OpenGL ViewProjection matrix (Gribb-Hartmann method),
/// supporting exact AABB intersection testing for whole-scene 3D preview culling.
/// </summary>
public readonly struct ViewFrustum
{
    private readonly System.Numerics.Vector4 _left;
    private readonly System.Numerics.Vector4 _right;
    private readonly System.Numerics.Vector4 _bottom;
    private readonly System.Numerics.Vector4 _top;
    private readonly System.Numerics.Vector4 _near;
    private readonly System.Numerics.Vector4 _far;

    internal System.Numerics.Vector4 Left => _left;
    internal System.Numerics.Vector4 Right => _right;
    internal System.Numerics.Vector4 Bottom => _bottom;
    internal System.Numerics.Vector4 Top => _top;
    internal System.Numerics.Vector4 Near => _near;
    internal System.Numerics.Vector4 Far => _far;

    private ViewFrustum(
        System.Numerics.Vector4 left,
        System.Numerics.Vector4 right,
        System.Numerics.Vector4 bottom,
        System.Numerics.Vector4 top,
        System.Numerics.Vector4 near,
        System.Numerics.Vector4 far)
    {
        _left = left;
        _right = right;
        _bottom = bottom;
        _top = top;
        _near = near;
        _far = far;
    }

    public static ViewFrustum FromViewProjection(Matrix4x4 vp)
    {
        // Row-vector convention: clip = v * VP, so clip.x = dot(v, col0), clip.w = dot(v, col3).
        var col0 = new System.Numerics.Vector4(vp.M11, vp.M21, vp.M31, vp.M41);
        var col1 = new System.Numerics.Vector4(vp.M12, vp.M22, vp.M32, vp.M42);
        var col2 = new System.Numerics.Vector4(vp.M13, vp.M23, vp.M33, vp.M43);
        var col3 = new System.Numerics.Vector4(vp.M14, vp.M24, vp.M34, vp.M44);

        return new ViewFrustum(
            left: NormalizePlane(col3 + col0),
            right: NormalizePlane(col3 - col0),
            bottom: NormalizePlane(col3 + col1),
            top: NormalizePlane(col3 - col1),
            near: NormalizePlane(col3 + col2),
            far: NormalizePlane(col3 - col2));
    }

    public bool IntersectsAabb(System.Numerics.Vector3 min, System.Numerics.Vector3 max)
    {
        return PlaneAcceptsAabb(_left, min, max)
            && PlaneAcceptsAabb(_right, min, max)
            && PlaneAcceptsAabb(_bottom, min, max)
            && PlaneAcceptsAabb(_top, min, max)
            && PlaneAcceptsAabb(_near, min, max)
            && PlaneAcceptsAabb(_far, min, max);
    }

    private static System.Numerics.Vector4 NormalizePlane(System.Numerics.Vector4 plane)
    {
        float len = MathF.Sqrt(plane.X * plane.X + plane.Y * plane.Y + plane.Z * plane.Z);
        return len > 1e-6f ? plane / len : plane;
    }

    private static bool PlaneAcceptsAabb(System.Numerics.Vector4 plane, System.Numerics.Vector3 min, System.Numerics.Vector3 max)
    {
        float px = plane.X >= 0f ? max.X : min.X;
        float py = plane.Y >= 0f ? max.Y : min.Y;
        float pz = plane.Z >= 0f ? max.Z : min.Z;
        return plane.X * px + plane.Y * py + plane.Z * pz + plane.W >= 0f;
    }
}

/// <summary>
/// 6-DoF first-person free-fly camera state (WASD/QE movement + mouse-look yaw/pitch)
/// using native OpenGL [-1, +1] clip depth projection for accurate rendering and frustum culling.
/// </summary>
public sealed class FreeFlyCameraState
{
    public const float MaxPitchRadians = 1.553343f; // ~89 degrees

    public System.Numerics.Vector3 Position { get; set; } = new(0f, 3f, 8f);
    public float YawRadians { get; set; } = MathF.PI; // looking towards -Z
    public float PitchRadians { get; set; } = -0.25f;
    public float FovDegrees { get; set; } = 60f;
    public float NearPlane { get; set; } = 0.1f;
    public float FarPlane { get; set; } = 5000f;
    public Scene3DPhysicalLens? PhysicalLens { get; set; }
    public System.Numerics.Vector4 ViewportRect { get; set; } = new(0f, 0f, 1f, 1f);
    public float MoveSpeed { get; set; } = 10f;
    public float LookSensitivity { get; set; } = 0.005f;

    public System.Numerics.Vector3 Forward
    {
        get
        {
            float cosPitch = MathF.Cos(PitchRadians);
            return System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(
                MathF.Sin(YawRadians) * cosPitch,
                MathF.Sin(PitchRadians),
                MathF.Cos(YawRadians) * cosPitch));
        }
    }

    public System.Numerics.Vector3 Right
    {
        get
        {
            var r = System.Numerics.Vector3.Cross(Forward, System.Numerics.Vector3.UnitY);
            return r.LengthSquared() > 1e-6f ? System.Numerics.Vector3.Normalize(r) : System.Numerics.Vector3.UnitX;
        }
    }

    public System.Numerics.Vector3 Up => System.Numerics.Vector3.Normalize(System.Numerics.Vector3.Cross(Right, Forward));

    public void Move(float forwardInput, float rightInput, float upInput, float deltaSeconds, float speedMultiplier = 1f)
    {
        if (deltaSeconds <= 0f) return;
        float step = MoveSpeed * Math.Max(0.1f, speedMultiplier) * deltaSeconds;
        var delta = Forward * forwardInput + Right * rightInput + System.Numerics.Vector3.UnitY * upInput;
        if (delta.LengthSquared() > 1e-6f)
        {
            Position += System.Numerics.Vector3.Normalize(delta) * step;
        }
    }

    public void RotateLook(float deltaYawRadians, float deltaPitchRadians)
    {
        YawRadians += deltaYawRadians;
        PitchRadians = Math.Clamp(PitchRadians + deltaPitchRadians, -MaxPitchRadians, MaxPitchRadians);
    }

    public void FocusBounds(System.Numerics.Vector3 min, System.Numerics.Vector3 max)
        => FocusBounds(min, max, min, max);

    public void FocusBounds(
        System.Numerics.Vector3 focusMin,
        System.Numerics.Vector3 focusMax,
        System.Numerics.Vector3 fullSceneMin,
        System.Numerics.Vector3 fullSceneMax)
    {
        var center = (focusMin + focusMax) * 0.5f;
        var size = focusMax - focusMin;
        float focusRadius = MathF.Max(1f, size.Length() * 0.5f);
        float fullRadius = MathF.Max(focusRadius, (fullSceneMax - fullSceneMin).Length() * 0.5f);

        // Place camera at a comfortable 3/4 elevated angle framing the dense scene core
        float dist = Math.Clamp(focusRadius * 1.35f, 2.5f, 350f);
        var offset = new System.Numerics.Vector3(dist * 0.55f, Math.Clamp(focusRadius * 0.45f, 1.5f, 120f), dist * 0.85f);
        Position = center + offset;

        var dir = System.Numerics.Vector3.Normalize(center - Position);
        YawRadians = MathF.Atan2(dir.X, dir.Z);
        PitchRadians = Math.Clamp(MathF.Asin(Math.Clamp(dir.Y, -0.99f, 0.99f)), -MaxPitchRadians, MaxPitchRadians);

        NearPlane = Math.Clamp(focusRadius * 0.002f, 0.05f, 1.0f);
        FarPlane = Math.Max(2000f, Math.Max(focusRadius * 30f, fullRadius * 4f));
        MoveSpeed = Math.Clamp(focusRadius * 0.35f, 2f, 80f);
    }

    public Matrix4x4 ComputeViewMatrix()
        => Matrix4x4.CreateLookAt(Position, Position + Forward, System.Numerics.Vector3.UnitY);

    /// <summary>
    /// Computes an OpenGL-compatible perspective projection matrix (NDC z in [-1, +1]) in row-vector convention
    /// so uploading directly to OpenGL (<c>transpose = false</c>) and <see cref="ViewFrustum"/> match 100%.
    /// </summary>
    public Matrix4x4 ComputeProjectionMatrix(float aspectRatio)
    {
        float safeAspect = float.IsFinite(aspectRatio) && aspectRatio > 0.01f ? aspectRatio : 16f / 9f;
        float rx = float.IsFinite(ViewportRect.X) ? ViewportRect.X : 0f;
        float ry = float.IsFinite(ViewportRect.Y) ? ViewportRect.Y : 0f;
        float rw = float.IsFinite(ViewportRect.Z) ? ViewportRect.Z : 1f;
        float rh = float.IsFinite(ViewportRect.W) ? ViewportRect.W : 1f;
        if (rw > 0f && rh > 0f)
        {
            float x0 = Math.Clamp(rx, 0f, 1f);
            float y0 = Math.Clamp(ry, 0f, 1f);
            float x1 = Math.Clamp(rx + rw, 0f, 1f);
            float y1 = Math.Clamp(ry + rh, 0f, 1f);
            float cw = x1 - x0;
            float ch = y1 - y0;
            if (cw > 1e-6f && ch > 1e-6f)
            {
                safeAspect *= cw / ch;
            }
        }

        if (PhysicalLens is { } lens
            && float.IsFinite(lens.FocalLength) && lens.FocalLength > 1e-6f
            && float.IsFinite(lens.SensorSize.X) && lens.SensorSize.X > 1e-6f
            && float.IsFinite(lens.SensorSize.Y) && lens.SensorSize.Y > 1e-6f)
        {
            float lensNear = float.IsFinite(NearPlane) && NearPlane > 1e-6f ? NearPlane : 0.01f;
            float lensFar = float.IsFinite(FarPlane) && FarPlane > lensNear + 1e-5f ? FarPlane : MathF.Max(lensNear + 1f, lensNear * 1000f);
            var film = lens.SensorSize / (2f * lens.FocalLength);
            bool fitWidth = lens.GateFit switch
            {
                2 => true,
                3 => safeAspect >= film.X / film.Y,
                4 => safeAspect < film.X / film.Y,
                _ => false
            };
            float halfHeight = fitWidth ? film.X / safeAspect : film.Y;
            float halfWidth = lens.GateFit == 0 ? film.X : halfHeight * safeAspect;
            var shift = System.Numerics.Vector2.Zero;
            if (float.IsFinite(lens.Shift.X) && float.IsFinite(lens.Shift.Y) && halfWidth > 1e-6f && halfHeight > 1e-6f)
            {
                shift = 2f * lens.Shift * film / new System.Numerics.Vector2(halfWidth, halfHeight);
            }

            float invRangeLens = 1.0f / (lensNear - lensFar);
            return new Matrix4x4(
                1f / halfWidth, 0f, 0f, 0f,
                0f, 1f / halfHeight, 0f, 0f,
                shift.X, shift.Y, (lensFar + lensNear) * invRangeLens, -1f,
                0f, 0f, (2f * lensFar * lensNear) * invRangeLens, 0f);
        }

        float fovRad = Math.Clamp(FovDegrees, 20f, 120f) * (MathF.PI / 180f);
        float near = Math.Max(0.02f, NearPlane);
        float far = Math.Max(near + 10f, FarPlane);

        float yScale = 1.0f / MathF.Tan(fovRad * 0.5f);
        float xScale = yScale / safeAspect;
        float invRange = 1.0f / (near - far);

        return new Matrix4x4(
            xScale, 0f, 0f, 0f,
            0f, yScale, 0f, 0f,
            0f, 0f, (far + near) * invRange, -1f,
            0f, 0f, (2f * far * near) * invRange, 0f);
    }

    public Matrix4x4 ComputeViewProjectionMatrix(float aspectRatio)
        => ComputeViewMatrix() * ComputeProjectionMatrix(aspectRatio);
}

public sealed record Scene3DFilterOptions(
    bool ShowRenderers,
    bool ShowColliders,
    bool ShowTriggers,
    bool ShowInactiveObjects,
    bool EnableFrustumCulling,
    IReadOnlySet<int>? VisibleLayers,
    bool EnableOcclusionCulling = true,
    bool EnableLodGroups = true);

internal sealed class Scene3DLodGroupExtractionResult
{
    public static readonly Scene3DLodGroupExtractionResult Empty = new(
        Array.Empty<Scene3DLodGroupInfo>(),
        new Dictionary<Renderer, (int LodGroupIndex, uint LodMask)>(ReferenceEqualityComparer.Instance),
        new Dictionary<(string FileName, long PathId), (int LodGroupIndex, uint LodMask)>());

    private readonly Dictionary<Renderer, (int LodGroupIndex, uint LodMask)> _byRenderer;
    private readonly Dictionary<(string FileName, long PathId), (int LodGroupIndex, uint LodMask)> _byRendererKey;

    public Scene3DLodGroupExtractionResult(
        IReadOnlyList<Scene3DLodGroupInfo> lodGroups,
        Dictionary<Renderer, (int LodGroupIndex, uint LodMask)> byRenderer,
        Dictionary<(string FileName, long PathId), (int LodGroupIndex, uint LodMask)> byRendererKey)
    {
        LodGroups = lodGroups;
        _byRenderer = byRenderer;
        _byRendererKey = byRendererKey;
    }

    public IReadOnlyList<Scene3DLodGroupInfo> LodGroups { get; }
    public bool HasLodGroups => LodGroups.Count > 0;

    public bool TryGetRendererLod(Renderer? renderer, out int lodGroupIndex, out uint lodMask)
    {
        if (renderer != null)
        {
            if (_byRenderer.TryGetValue(renderer, out var byRef))
            {
                lodGroupIndex = byRef.LodGroupIndex;
                lodMask = byRef.LodMask;
                return true;
            }

            if (renderer.m_PathID != 0
                && TryGetRendererLod(renderer.assetsFile?.fileName, renderer.m_PathID, out lodGroupIndex, out lodMask))
            {
                return true;
            }
        }

        lodGroupIndex = -1;
        lodMask = 0u;
        return false;
    }

    public bool TryGetRendererLod(string? sourceFileName, long rendererPathId, out int lodGroupIndex, out uint lodMask)
    {
        if (rendererPathId != 0 && _byRendererKey.Count > 0)
        {
            var fileKey = NormalizeFileKey(sourceFileName);
            if (_byRendererKey.TryGetValue((fileKey, rendererPathId), out var entry))
            {
                lodGroupIndex = entry.LodGroupIndex;
                lodMask = entry.LodMask;
                return true;
            }
        }

        lodGroupIndex = -1;
        lodMask = 0u;
        return false;
    }

    internal static string NormalizeFileKey(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        string trimmed = fileName.Trim();
        int slash = trimmed.LastIndexOfAny(new[] { '/', '\\' });
        string leaf = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        return leaf.ToLowerInvariant();
    }
}

public sealed record Scene3DVisibilityResult(
    IReadOnlyList<Scene3DRenderItem> VisibleItems,
    int CulledByFrustumCount,
    int CulledByFilterCount,
    int CulledByOcclusionCount = 0);

/// <summary>
/// Builds a GPU-instanced full-scene 3D preview graph reusing SceneGlbExporter/ModelConverter's exact
/// component linking, LOD0 filtering, auxiliary/shadow-only filtering, static-batch submesh slicing,
/// material albedo color extraction, and unique-mesh deduplication.
/// </summary>
public static class Scene3DSceneBuilder
{
    // Public index range. Scene maps are interned independently of per-draw texture units.
    public const int MaxSecondarySceneTextures = int.MaxValue;

    private static readonly System.Numerics.Vector3 StudioKeyLightDirection =
        System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(0.50f, 0.78f, 0.38f));
    private static readonly System.Numerics.Vector3 StudioKeyLightColor = new(2.25f, 2.18f, 2.05f);
    private static readonly System.Numerics.Vector3 StudioFillLightDirection =
        System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(-0.62f, 0.45f, -0.58f));
    private static readonly System.Numerics.Vector3 StudioFillLightColor = new(0.62f, 0.72f, 0.88f);
    private static readonly System.Numerics.Vector3 StudioAmbientColor = new(0.34f, 0.38f, 0.44f);

    private sealed class EffectiveLightingCacheEntry
    {
        public readonly IReadOnlyList<Scene3DLightInfo>? SceneLightsRef;
        public readonly Scene3DLightInfo?[]? SnapshotLightRefs;
        public readonly Scene3DEnvironmentInfo? EnvironmentRef;
        public readonly int[]? GroupSelections;
        public readonly bool HasCameraPosition;
        public readonly System.Numerics.Vector3 CameraPositionRH;
        public readonly Scene3DEffectiveLighting Result;

        public EffectiveLightingCacheEntry(
            IReadOnlyList<Scene3DLightInfo>? sceneLightsRef,
            Scene3DLightInfo?[]? snapshotLightRefs,
            Scene3DEnvironmentInfo? environmentRef,
            int[]? groupSelections,
            bool hasCameraPosition,
            System.Numerics.Vector3 cameraPositionRH,
            Scene3DEffectiveLighting result)
        {
            SceneLightsRef = sceneLightsRef;
            SnapshotLightRefs = snapshotLightRefs;
            EnvironmentRef = environmentRef;
            GroupSelections = groupSelections;
            HasCameraPosition = hasCameraPosition;
            CameraPositionRH = cameraPositionRH;
            Result = result;
        }

        public bool MatchesLights(IReadOnlyList<Scene3DLightInfo>? sceneLights)
        {
            if (!ReferenceEquals(SceneLightsRef, sceneLights))
            {
                return false;
            }

            if (sceneLights == null)
            {
                return SnapshotLightRefs == null;
            }

            var snapshot = SnapshotLightRefs;
            if (snapshot == null || snapshot.Length != sceneLights.Count)
            {
                return false;
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                if (!ReferenceEquals(snapshot[i], sceneLights[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static EffectiveLightingCacheEntry? _cachedSceneEffectiveLighting;
    private static EffectiveLightingCacheEntry? _cachedStudioEffectiveLighting;

    public static void ClearStaticLightingCache()
    {
        Volatile.Write(ref _cachedSceneEffectiveLighting, null);
        Volatile.Write(ref _cachedStudioEffectiveLighting, null);
    }

    public static Scene3DEffectiveLighting ComputeEffectiveLighting(
        IReadOnlyList<Scene3DLightInfo>? sceneLights,
        bool useSceneLights,
        Scene3DEnvironmentInfo? environment = null,
        System.Numerics.Vector3? cameraPositionRH = null)
    {
        if (!useSceneLights)
        {
            var studioCached = Volatile.Read(ref _cachedStudioEffectiveLighting);
            if (studioCached != null && ReferenceEquals(studioCached.EnvironmentRef, environment))
            {
                return studioCached.Result;
            }

            var studioProvenance = BuildLightingProvenance(
                environment,
                sceneLights: null,
                lightmaps: null,
                useSceneLights: false,
                usingSceneLights: false,
                studioSunSubstituted: true);
            var studioResult = new Scene3DEffectiveLighting(
                StudioKeyLightDirection,
                StudioKeyLightColor,
                StudioFillLightDirection,
                StudioFillLightColor,
                StudioAmbientColor,
                UsingSceneLights: false,
                SummaryText: "Studio Lighting")
            {
                AdditionalLights = Array.Empty<Scene3DLightInfo>(),
                MainLightInfo = null,
                Environment = environment,
                UseSceneLights = false,
                Provenance = studioProvenance
            };

            Volatile.Write(
                ref _cachedStudioEffectiveLighting,
                new EffectiveLightingCacheEntry(null, null, environment, null, false, default, studioResult));
            return studioResult;
        }

        int groupCount = environment?.GroupSelectors.Length ?? 0;
        var cached = Volatile.Read(ref _cachedSceneEffectiveLighting);
        if (cached != null
            && ReferenceEquals(cached.EnvironmentRef, environment)
            && cached.MatchesLights(sceneLights))
        {
            if (groupCount == 0)
            {
                return cached.Result;
            }

            if (cached.HasCameraPosition == cameraPositionRH.HasValue
                && (!cached.HasCameraPosition || cached.CameraPositionRH == cameraPositionRH!.Value))
            {
                return cached.Result;
            }
        }

        Span<int> groupSelectionsSpan = groupCount == 0
            ? Span<int>.Empty
            : (groupCount <= 32 ? stackalloc int[groupCount] : new int[groupCount]);
        if (groupCount > 0)
        {
            System.Numerics.Vector3? eyeUnity = cameraPositionRH is { } eye ? new(-eye.X, eye.Y, eye.Z) : null;
            environment!.SelectGroups(eyeUnity, groupSelectionsSpan);
            if (cached != null
                && ReferenceEquals(cached.EnvironmentRef, environment)
                && cached.MatchesLights(sceneLights)
                && cached.GroupSelections != null
                && groupSelectionsSpan.SequenceEqual(cached.GroupSelections))
            {
                return cached.Result;
            }
        }

        var computed = ComputeEffectiveLightingCore(sceneLights, environment, groupSelectionsSpan);
        Scene3DLightInfo?[]? lightRefSnapshot = null;
        if (sceneLights != null)
        {
            int count = sceneLights.Count;
            lightRefSnapshot = count == 0 ? Array.Empty<Scene3DLightInfo?>() : new Scene3DLightInfo?[count];
            for (int i = 0; i < count; i++)
            {
                lightRefSnapshot[i] = sceneLights[i];
            }
        }

        int[]? storedSelections = groupCount > 0 ? groupSelectionsSpan.ToArray() : null;
        Volatile.Write(
            ref _cachedSceneEffectiveLighting,
            new EffectiveLightingCacheEntry(
                sceneLights,
                lightRefSnapshot,
                environment,
                storedSelections,
                cameraPositionRH.HasValue,
                cameraPositionRH.GetValueOrDefault(),
                computed));
        return computed;
    }

    private static Scene3DEffectiveLighting ComputeEffectiveLightingCore(
        IReadOnlyList<Scene3DLightInfo>? sceneLights,
        Scene3DEnvironmentInfo? environment,
        ReadOnlySpan<int> selections)
    {
        List<Scene3DLightInfo>? activeDirectionals = null;
        List<Scene3DLightInfo>? activeOthers = null;
        bool hdrp = environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;

        if (sceneLights != null)
        {
            for (int i = 0; i < sceneLights.Count; i++)
            {
                var light = sceneLights[i];
                if (light?.IsRealtimeContributor != true ||
                    !Scene3DGroupMembership.IsActive(light.Groups, selections))
                {
                    continue;
                }

                if (light.Kind == LightType.Directional)
                {
                    activeDirectionals ??= new List<Scene3DLightInfo>(4);
                    activeDirectionals.Add(light);
                }
                else
                {
                    activeOthers ??= new List<Scene3DLightInfo>(8);
                    activeOthers.Add(light);
                }
            }
        }

        if (activeOthers is { Count: > 1 })
        {
            activeOthers.Sort(static (a, b) =>
            {
                float scoreA = a.Intensity * MathF.Max(1f, a.Range);
                float scoreB = b.Intensity * MathF.Max(1f, b.Range);
                int cmp = scoreB.CompareTo(scoreA);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Name, b.Name);
            });
        }

        if (activeDirectionals == null || activeDirectionals.Count == 0)
        {
            IReadOnlyList<Scene3DLightInfo> additional = activeOthers is { Count: > 0 }
                ? activeOthers.ToArray()
                : Array.Empty<Scene3DLightInfo>();

            if (environment != null && (environment.UsesUniversalPipeline || hdrp || environment.HasRenderSettings
                || environment.LightProbesAsset.IsValid || environment.LightingProvenance?.Lightmaps == Scene3DLightingDataSource.Original))
            {
                return new Scene3DEffectiveLighting(System.Numerics.Vector3.UnitY, default,
                    System.Numerics.Vector3.UnitY, default, ComputeEnvironmentAmbientColor(environment),
                    UsingSceneLights: true, SummaryText: $"Scene lighting ({additional.Count} punctual lights)")
                {
                    AdditionalLights = additional,
                    Environment = environment,
                    UseSceneLights = true,
                    Provenance = BuildLightingProvenance(environment, sceneLights, lightmaps: null, useSceneLights: true, usingSceneLights: true, studioSunSubstituted: false)
                };
            }
            return new Scene3DEffectiveLighting(
                StudioKeyLightDirection,
                StudioKeyLightColor,
                StudioFillLightDirection,
                StudioFillLightColor,
                StudioAmbientColor,
                UsingSceneLights: false,
                SummaryText: "Studio Lighting (no active directional light)")
            {
                AdditionalLights = additional,
                MainLightInfo = null,
                Environment = environment,
                UseSceneLights = true,
                Provenance = BuildLightingProvenance(environment, sceneLights, lightmaps: null, useSceneLights: true, usingSceneLights: false, studioSunSubstituted: true)
            };
        }

        activeDirectionals.Sort(static (a, b) =>
        {
            if (a.IsSun != b.IsSun)
            {
                return a.IsSun ? -1 : 1;
            }
            float scoreA = ComputeDirectionalLightScore(a);
            float scoreB = ComputeDirectionalLightScore(b);
            int cmp = scoreB.CompareTo(scoreA);
            return cmp != 0 ? cmp : b.Intensity.CompareTo(a.Intensity);
        });

        var primary = activeDirectionals[0];
        var keyDir = ResolveSurfaceToLightDirection(primary.EffectiveDirectionRH, StudioKeyLightDirection);
        var primaryColor = primary.EffectiveColorRgb;
        float keyIntensity = primary.Intensity;
        var keyColor = primaryColor * keyIntensity;

        System.Numerics.Vector3 fillDir;
        System.Numerics.Vector3 fillColor;
        if (activeDirectionals.Count >= 2)
        {
            var secondary = activeDirectionals[1];
            fillDir = ResolveSurfaceToLightDirection(secondary.EffectiveDirectionRH, ComputeOppositeFillDirection(keyDir));
            fillColor = secondary.EffectiveColorRgb * (secondary.Intensity * 0.5f);
        }
        else
        {
            fillDir = ComputeOppositeFillDirection(keyDir);
            float fillScale = Math.Clamp(0.55f + keyIntensity * 0.20f, 0.45f, 1.0f);
            fillColor = new System.Numerics.Vector3(0.42f, 0.50f, 0.62f) * fillScale;
        }

        System.Numerics.Vector3 ambientColor;
        if (environment is { HasRenderSettings: true })
        {
            ambientColor = ComputeEnvironmentAmbientColor(environment);
        }
        else
        {
            var ambientBase = new System.Numerics.Vector3(0.28f, 0.32f, 0.38f);
            var ambientKeyInfluence = primaryColor * 0.36f + new System.Numerics.Vector3(0.12f, 0.14f, 0.18f);
            ambientColor = System.Numerics.Vector3.Lerp(ambientBase, ambientKeyInfluence, 0.35f);
        }

        int extraDirCount = activeDirectionals.Count - 1;
        int otherCount = activeOthers?.Count ?? 0;
        int totalAdditional = extraDirCount + otherCount;
        IReadOnlyList<Scene3DLightInfo> additionalLights;
        if (totalAdditional > 0)
        {
            var list = new List<Scene3DLightInfo>(totalAdditional);
            for (int i = 1; i < activeDirectionals.Count; i++)
            {
                list.Add(activeDirectionals[i]);
            }
            if (activeOthers != null)
            {
                for (int i = 0; i < activeOthers.Count; i++)
                {
                    list.Add(activeOthers[i]);
                }
            }
            additionalLights = list;
        }
        else
        {
            additionalLights = Array.Empty<Scene3DLightInfo>();
        }

        string primaryName = string.IsNullOrWhiteSpace(primary.Name) ? "Directional Light" : primary.Name;
        int extraActiveLights = extraDirCount + otherCount;
        string summary = extraActiveLights > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Scene Light: {primaryName} ({primary.Intensity:0.##}x, +{extraActiveLights} more)")
            : string.Create(CultureInfo.InvariantCulture, $"Scene Light: {primaryName} ({primary.Intensity:0.##}x)");

        return new Scene3DEffectiveLighting(
            keyDir,
            keyColor,
            fillDir,
            fillColor,
            ambientColor,
            UsingSceneLights: true,
            SummaryText: summary)
        {
            AdditionalLights = additionalLights,
            MainLightInfo = primary,
            Environment = environment,
            UseSceneLights = true,
            Provenance = BuildLightingProvenance(environment, sceneLights, lightmaps: null, useSceneLights: true, usingSceneLights: true, studioSunSubstituted: false)
        };
    }

    private static System.Numerics.Vector3 ComputeEnvironmentAmbientColor(Scene3DEnvironmentInfo env)
    {
        float intensity = float.IsFinite(env.AmbientIntensity) ? MathF.Max(env.AmbientIntensity, 0f) : 1f;
        System.Numerics.Vector3 raw;
        if (env.AmbientMode == 0 && env.AmbientProbeSh is { Length: >= SphericalHarmonicsL2.CoefficientCount } sh)
        {
            var shVecs = SphericalHarmonicsL2.ToUnityShaderVectors(sh);
            raw = new System.Numerics.Vector3(
                MathF.Max(0f, shVecs.ShAr.W),
                MathF.Max(0f, shVecs.ShAg.W),
                MathF.Max(0f, shVecs.ShAb.W));
        }
        else if (env.AmbientMode == 1)
        {
            raw = (env.AmbientSkyColor + env.AmbientEquatorColor + env.AmbientGroundColor) * (intensity / 3f);
        }
        else
        {
            raw = env.AmbientSkyColor * intensity;
        }

        return new System.Numerics.Vector3(
            float.IsFinite(raw.X) ? MathF.Max(raw.X, 0f) : 0.25f,
            float.IsFinite(raw.Y) ? MathF.Max(raw.Y, 0f) : 0.25f,
            float.IsFinite(raw.Z) ? MathF.Max(raw.Z, 0f) : 0.25f);
    }

    internal static Scene3DLightInfo ExtractLightInfo(
        Light light,
        string? gameObjectName,
        in Matrix4x4 rhWorld,
        bool effectiveGameObjectActive,
        Func<SerializedFile?, int, long, Scene3DAssetRef>? resolveRef = null)
    {
        var forward = System.Numerics.Vector3.TransformNormal(System.Numerics.Vector3.UnitZ, rhWorld);
        float fwdLenSq = forward.LengthSquared();
        var directionRH = float.IsFinite(fwdLenSq) && fwdLenSq > 1e-8f
            ? forward / MathF.Sqrt(fwdLenSq)
            : System.Numerics.Vector3.UnitZ;

        System.Numerics.Vector3 dirOrPos;
        if (light.m_Type == LightType.Directional)
        {
            dirOrPos = directionRH;
        }
        else
        {
            var pos = rhWorld.Translation;
            dirOrPos = float.IsFinite(pos.X) && float.IsFinite(pos.Y) && float.IsFinite(pos.Z)
                ? pos
                : System.Numerics.Vector3.Zero;
        }

        float r = float.IsFinite(light.m_Color.R) ? MathF.Max(0f, light.m_Color.R) : 1f;
        float g = float.IsFinite(light.m_Color.G) ? MathF.Max(0f, light.m_Color.G) : 1f;
        float b = float.IsFinite(light.m_Color.B) ? MathF.Max(0f, light.m_Color.B) : 1f;
        bool hasEv100 = light.HasSerializedLightUnit && light.m_LightUnit == 4;
        float intensity = float.IsFinite(light.m_Intensity)
            ? (hasEv100 ? light.m_Intensity : MathF.Max(0f, light.m_Intensity))
            : 0f;
        float range = float.IsFinite(light.m_Range) ? MathF.Max(0f, light.m_Range) : 0f;
        float spotAngle = float.IsFinite(light.m_SpotAngle) && light.m_SpotAngle > 0f
            ? Math.Clamp(light.m_SpotAngle, 1f, 179f)
            : 30f;
        float innerSpotAngle = float.IsFinite(light.m_InnerSpotAngle) && light.m_InnerSpotAngle > 0f
            ? Math.Clamp(light.m_InnerSpotAngle, 0f, spotAngle)
            : 0f;

        var shadows = light.m_Shadows;
        int shadowType = shadows?.m_Type ?? 0;
        float shadowStrength = shadows != null && float.IsFinite(shadows.m_Strength) ? Math.Clamp(shadows.m_Strength, 0f, 1f) : 1f;
        float shadowBias = shadows != null && float.IsFinite(shadows.m_Bias) ? Math.Clamp(shadows.m_Bias, 0f, 2f) : 0.05f;
        float shadowNormalBias = shadows != null && float.IsFinite(shadows.m_NormalBias) ? Math.Clamp(shadows.m_NormalBias, 0f, 3f) : 0.4f;
        float shadowNearPlane = shadows != null && float.IsFinite(shadows.m_NearPlane) ? Math.Clamp(shadows.m_NearPlane, 0.01f, 10f) : 0.2f;
        int shadowResolution = shadows?.m_Resolution ?? -1;
        int shadowCustomResolution = shadows?.m_CustomResolution ?? -1;

        var cookieRef = Scene3DAssetRef.Empty;
        if (light.m_Cookie is { IsNull: false } cookiePtr)
        {
            cookieRef = (resolveRef ?? ResolveDirectPPtrAssetRef)(light.assetsFile, cookiePtr.m_FileID, cookiePtr.m_PathID);
        }

        System.Numerics.Vector2 cookieSize2D = default;
        if (float.IsFinite(light.m_CookieSize2D.X) && light.m_CookieSize2D.X > 0f
            && float.IsFinite(light.m_CookieSize2D.Y) && light.m_CookieSize2D.Y > 0f)
        {
            cookieSize2D = new System.Numerics.Vector2(light.m_CookieSize2D.X, light.m_CookieSize2D.Y);
        }
        else if (float.IsFinite(light.m_CookieSize) && light.m_CookieSize > 0f)
        {
            cookieSize2D = new System.Numerics.Vector2(light.m_CookieSize, light.m_CookieSize);
        }

        var areaSize = new System.Numerics.Vector2(
            float.IsFinite(light.m_AreaSize.X) && light.m_AreaSize.X >= 0f ? light.m_AreaSize.X : 0f,
            float.IsFinite(light.m_AreaSize.Y) && light.m_AreaSize.Y >= 0f ? light.m_AreaSize.Y : 0f);
        float shapeRadius = float.IsFinite(light.m_ShapeRadius) && light.m_ShapeRadius >= 0f
            ? light.m_ShapeRadius
            : 0f;

        float colorTemp = float.IsFinite(light.m_ColorTemperature) && light.m_ColorTemperature > 0f
            ? Math.Clamp(light.m_ColorTemperature, 1000f, 40000f)
            : 6570f;
        float bounceIntensity = float.IsFinite(light.m_BounceIntensity) ? MathF.Max(0f, light.m_BounceIntensity) : 1f;

        string sourceFileName = NormalizeSceneFileName(light.assetsFile?.fileName);
        string name = !string.IsNullOrWhiteSpace(gameObjectName)
            ? gameObjectName!
            : $"{light.m_Type} Light";

        return new Scene3DLightInfo(
            Name: name,
            Kind: light.m_Type,
            DirectionOrPositionRH: dirOrPos,
            ColorRgb: new System.Numerics.Vector3(r, g, b),
            Intensity: intensity,
            Range: range,
            IsEnabled: light.Enabled && effectiveGameObjectActive,
            DirectionRH: directionRH,
            SpotAngle: spotAngle,
            InnerSpotAngle: innerSpotAngle,
            ShadowType: shadowType,
            ShadowStrength: shadowStrength,
            ShadowBias: shadowBias,
            ShadowNormalBias: shadowNormalBias,
            ShadowNearPlane: shadowNearPlane,
            ShadowResolution: shadowResolution,
            UseColorTemperature: light.m_UseColorTemperature,
            ColorTemperature: colorTemp,
            Lightmapping: light.m_Lightmapping,
            BounceIntensity: bounceIntensity,
            RenderingLayerMask: light.m_RenderingLayerMask,
            SourceFileName: sourceFileName,
            LightPathId: light.m_PathID,
            IsSun: false,
            BakingOutputLightmapType: light.m_BakingOutput?.m_LightmapBakeType ?? LightBakingOutput.Realtime,
            MixedLightingMode: light.m_BakingOutput?.m_MixedLightingMode ?? 2,
            OcclusionMaskChannel: light.m_BakingOutput?.m_OcclusionMaskChannel ?? -1,
            IsBaked: light.m_BakingOutput?.m_IsBaked == true)
        {
            LightUnit = light.HasSerializedLightUnit && light.m_LightUnit >= 0
                ? light.m_LightUnit
                : -1,
            LuxAtDistance = float.IsFinite(light.m_LuxAtDistance) && light.m_LuxAtDistance > 0f ? light.m_LuxAtDistance : 1f,
            EnableSpotReflector = light.m_EnableSpotReflector,
            CullingMask = light.m_CullingMask,
            ProbeOcclusionLightIndex = light.m_BakingOutput?.m_ProbeOcclusionLightIndex ?? -1,
            CookieRef = cookieRef,
            CookieSize2D = cookieSize2D,
            AreaSize = areaSize,
            Shape = light.m_Shape,
            ShapeRadius = shapeRadius,
            ShadowCustomResolution = shadowCustomResolution
        };
    }

    internal static IReadOnlyList<Scene3DLightInfo> FinalizeSceneLights(
        List<Scene3DLightInfo>? collectedLights,
        Scene3DEnvironmentInfo? environment)
    {
        if (collectedLights == null || collectedLights.Count == 0)
        {
            return Array.Empty<Scene3DLightInfo>();
        }

        bool isHdrp = environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
        if (isHdrp)
        {
            for (int i = 0; i < collectedLights.Count; i++)
            {
                var l = collectedLights[i];
                if (!l.Hdrp.HasValue && l.LightUnit >= 0)
                {
                    float converted = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
                        l.Kind,
                        l.Intensity,
                        l.LightUnit,
                        l.LuxAtDistance,
                        l.SpotAngle,
                        l.EnableSpotReflector,
                        l.AreaSize.X > 0f ? l.AreaSize.X : 1f,
                        l.AreaSize.Y > 0f ? l.AreaSize.Y : 1f,
                        l.ShapeRadius > 0f ? l.ShapeRadius : 0.5f,
                        l.Shape);
                    if (converted != l.Intensity)
                    {
                        collectedLights[i] = l with { Intensity = converted };
                    }
                }
            }
        }

        if (environment?.SunLight is { IsValid: true } sun)
        {
            string normalizedSunFile = NormalizeSceneFileName(sun.SourceFileName);
            for (int i = 0; i < collectedLights.Count; i++)
            {
                var l = collectedLights[i];
                if (l.LightPathId == sun.PathId && LightSourceFileMatches(l.SourceFileName, normalizedSunFile))
                {
                    collectedLights[i] = l with { IsSun = true };
                }
            }
        }

        collectedLights.Sort(static (a, b) =>
        {
            int rankA = GetLightPriorityRank(a);
            int rankB = GetLightPriorityRank(b);
            int cmp = rankA.CompareTo(rankB);
            if (cmp != 0)
            {
                return cmp;
            }

            float scoreA = a.Kind == LightType.Directional
                ? ComputeDirectionalLightScore(a)
                : a.Intensity * MathF.Max(1f, a.Range);
            float scoreB = b.Kind == LightType.Directional
                ? ComputeDirectionalLightScore(b)
                : b.Intensity * MathF.Max(1f, b.Range);
            cmp = scoreB.CompareTo(scoreA);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Name, b.Name);
        });

        var result = new Scene3DLightInfo[collectedLights.Count];
        for (int i = 0; i < collectedLights.Count; i++)
        {
            result[i] = collectedLights[i];
        }
        return result;
    }

    internal static void ExtractRendererProbeAndShadowMetadata(
        Renderer renderer,
        Func<SerializedFile?, int, long, Scene3DAssetRef> resolveRef,
        Scene3DFlatTransformSolver? transformSolver,
        out bool staticShadowCaster,
        out bool hasProbeAnchor,
        out System.Numerics.Vector3 probeAnchorWorldPos,
        out Scene3DAssetRef lightProbeVolumeOverride)
    {
        staticShadowCaster = renderer.m_StaticShadowCaster != 0;
        hasProbeAnchor = false;
        probeAnchorWorldPos = default;
        lightProbeVolumeOverride = Scene3DAssetRef.Empty;

        if (renderer.m_ProbeAnchor is { IsNull: false } anchorPtr
            && anchorPtr.TryGet(out var anchorTransform)
            && anchorTransform != null)
        {
            Matrix4x4 anchorWorld = transformSolver != null
                ? transformSolver.ResolveWorldMatrixRH(anchorTransform)
                : Matrix4x4.Identity;
            var pos = anchorWorld.Translation;
            if (float.IsFinite(pos.X) && float.IsFinite(pos.Y) && float.IsFinite(pos.Z))
            {
                hasProbeAnchor = true;
                probeAnchorWorldPos = pos;
            }
        }

        if (renderer.m_LightProbeVolumeOverride is { IsNull: false } lppvOverridePtr)
        {
            lightProbeVolumeOverride = resolveRef(renderer.assetsFile, lppvOverridePtr.m_FileID, lppvOverridePtr.m_PathID);
        }
    }

    private static bool TryExtractPPtrFromDict(System.Collections.IDictionary dict, string key, out int fileId, out long pathId)
    {
        fileId = 0;
        pathId = 0;
        if (!dict.Contains(key) || dict[key] is not System.Collections.IDictionary ptrDict)
        {
            return false;
        }
        return TryExtractInt32FromDict(ptrDict, "m_FileID", out fileId)
            && TryExtractInt64FromDict(ptrDict, "m_PathID", out pathId);
    }

    private static bool TryExtractInt32FromDict(System.Collections.IDictionary dict, string key, out int value)
    {
        value = 0;
        if (!dict.Contains(key) || dict[key] is not { } raw)
        {
            return false;
        }
        switch (raw)
        {
            case int i:
                value = i;
                return true;
            case uint u when u <= int.MaxValue:
                value = (int)u;
                return true;
            case long l when l is >= int.MinValue and <= int.MaxValue:
                value = (int)l;
                return true;
            case byte b:
                value = b;
                return true;
            case sbyte sb:
                value = sb;
                return true;
            case short s:
                value = s;
                return true;
            case ushort us:
                value = us;
                return true;
            case bool bo:
                value = bo ? 1 : 0;
                return true;
            case IConvertible conv:
                try
                {
                    value = conv.ToInt32(System.Globalization.CultureInfo.InvariantCulture);
                    return true;
                }
                catch
                {
                    return false;
                }
            default:
                return false;
        }
    }

    private static bool TryExtractInt64FromDict(System.Collections.IDictionary dict, string key, out long value)
    {
        value = 0;
        if (!dict.Contains(key) || dict[key] is not { } raw)
        {
            return false;
        }
        switch (raw)
        {
            case long l:
                value = l;
                return true;
            case int i:
                value = i;
                return true;
            case uint u:
                value = u;
                return true;
            case ulong ul when ul <= long.MaxValue:
                value = (long)ul;
                return true;
            case IConvertible conv:
                try
                {
                    value = conv.ToInt64(System.Globalization.CultureInfo.InvariantCulture);
                    return true;
                }
                catch
                {
                    return false;
                }
            default:
                return false;
        }
    }

    private static bool TryExtractFloatFromDict(System.Collections.IDictionary dict, string key, out float value)
    {
        value = 0f;
        if (!dict.Contains(key) || dict[key] is not { } raw)
        {
            return false;
        }
        switch (raw)
        {
            case float f:
                value = f;
                return true;
            case double d:
                value = (float)d;
                return true;
            case int i:
                value = i;
                return true;
            case IConvertible conv:
                try
                {
                    value = conv.ToSingle(System.Globalization.CultureInfo.InvariantCulture);
                    return true;
                }
                catch
                {
                    return false;
                }
            default:
                return false;
        }
    }

    private static bool TryExtractVector3FromDict(System.Collections.IDictionary dict, string key, out System.Numerics.Vector3 value)
    {
        value = System.Numerics.Vector3.Zero;
        if (!dict.Contains(key) || dict[key] is not System.Collections.IDictionary vecDict)
        {
            return false;
        }
        if (TryExtractFloatFromDict(vecDict, "x", out float x)
            && TryExtractFloatFromDict(vecDict, "y", out float y)
            && TryExtractFloatFromDict(vecDict, "z", out float z))
        {
            value = new System.Numerics.Vector3(x, y, z);
            return true;
        }
        return false;
    }

    internal static Scene3DLightProbeProxyVolumeInfo? ExtractLightProbeProxyVolumeInfo(
        AssetStudio.Object lppvObj,
        in Matrix4x4 rhWorld)
    {
        if (lppvObj is not LightProbeProxyVolume volume || volume.m_Enabled == 0 || volume.assetsFile == null)
        {
            return null;
        }

        int goFileId = volume.m_GameObject.m_FileID;
        long goPathId = volume.m_GameObject.m_PathID;
        int boundingBoxMode = 0;
        int probePositionMode = 0;
        int resolutionX = 1;
        int resolutionY = 1;
        int resolutionZ = 1;
        int refreshMode = 0;
        int dataFormat = 0;
        var origin = System.Numerics.Vector3.Zero;
        var size = System.Numerics.Vector3.One;
        bool parsed = false;

        if (lppvObj.assetsFile.reader != null
            && lppvObj.serializedType?.m_Type?.m_Nodes is { Count: > 0 }
            && lppvObj.assetsFile.ObjectInfoDic.TryGetValue(lppvObj.m_PathID, out var ttInfo))
        {
            using var readerCopy = lppvObj.assetsFile.reader.Clone();
            var objReader = new ObjectReader(readerCopy, lppvObj.assetsFile, ttInfo);
            objReader.Reset();
            if (TypeTreeHelper.TryReadType(lppvObj.serializedType.m_Type, objReader, out var dict, out var error) && dict != null)
            {
                if (TryExtractPPtrFromDict(dict, "m_GameObject", out int goPtrFileId, out long goPtrPathId)
                    && goPtrPathId != 0)
                {
                    goFileId = goPtrFileId;
                    goPathId = goPtrPathId;
                }
                if (TryExtractInt32FromDict(dict, "m_BoundingBoxMode", out int bbm)) boundingBoxMode = bbm;
                if (TryExtractInt32FromDict(dict, "m_ProbePositionMode", out int ppm)) probePositionMode = ppm;
                if (TryExtractInt32FromDict(dict, "m_ResolutionX", out int rx) && rx > 0) resolutionX = rx;
                if (TryExtractInt32FromDict(dict, "m_ResolutionY", out int ry) && ry > 0) resolutionY = ry;
                if (TryExtractInt32FromDict(dict, "m_ResolutionZ", out int rz) && rz > 0) resolutionZ = rz;
                if (TryExtractInt32FromDict(dict, "m_RefreshMode", out int rm)) refreshMode = rm;
                if (TryExtractInt32FromDict(dict, "m_DataFormat", out int df)) dataFormat = df;
                if (TryExtractVector3FromDict(dict, "m_BoundingBoxOrigin", out var origVec)
                    && float.IsFinite(origVec.X) && float.IsFinite(origVec.Y) && float.IsFinite(origVec.Z))
                {
                    origin = origVec;
                }
                if (TryExtractVector3FromDict(dict, "m_BoundingBoxSize", out var sizeVec)
                    && float.IsFinite(sizeVec.X) && float.IsFinite(sizeVec.Y) && float.IsFinite(sizeVec.Z))
                {
                    size = new System.Numerics.Vector3(MathF.Max(0f, sizeVec.X), MathF.Max(0f, sizeVec.Y), MathF.Max(0f, sizeVec.Z));
                }
                parsed = true;
            }
            else
            {
                Logger.Warning($"Light probe proxy volume {lppvObj.m_PathID} has an unreadable type tree: {error}");
                return null;
            }
        }

        if (!parsed
            && lppvObj.assetsFile.reader != null
            && lppvObj.assetsFile.ObjectInfoDic.TryGetValue(lppvObj.m_PathID, out var info))
        {
            using var readerCopy = lppvObj.assetsFile.reader.Clone();
            var r = new ObjectReader(readerCopy, lppvObj.assetsFile, info);
            r.Reset();
            long objEnd = r.byteStart + r.byteSize;
            if (volume.PayloadOffset <= r.byteSize)
            {
                long bodyStart = r.byteStart + volume.PayloadOffset;
                long bodyRem = objEnd - bodyStart;

                if (TryReadStrippedLppvRefreshFirst(
                        r, bodyStart, objEnd, skipGridResolution: false,
                        out int candRefresh, out var candSize, out var candOrigin,
                        out int candBbMode, out int candRx, out int candRy, out int candRz,
                        out int candPosMode, out int candFormat)
                    || TryReadStrippedLppvBboxFirst(
                        r, bodyStart, objEnd,
                        out candRefresh, out candSize, out candOrigin,
                        out candBbMode, out candRx, out candRy, out candRz,
                        out candPosMode, out candFormat)
                    || (bodyRem >= 68 && TryReadStrippedLppvRefreshFirst(
                        r, bodyStart, objEnd, skipGridResolution: true,
                        out candRefresh, out candSize, out candOrigin,
                        out candBbMode, out candRx, out candRy, out candRz,
                        out candPosMode, out candFormat)))
                {
                    refreshMode = candRefresh;
                    size = candSize;
                    origin = candOrigin;
                    boundingBoxMode = candBbMode;
                    resolutionX = candRx;
                    resolutionY = candRy;
                    resolutionZ = candRz;
                    probePositionMode = candPosMode;
                    dataFormat = candFormat;
                    parsed = true;
                }
            }
        }

        static bool TryReadStrippedLppvRefreshFirst(
            ObjectReader r,
            long bodyStart,
            long objEnd,
            bool skipGridResolution,
            out int refreshMode,
            out System.Numerics.Vector3 size,
            out System.Numerics.Vector3 origin,
            out int boundingBoxMode,
            out int resolutionX,
            out int resolutionY,
            out int resolutionZ,
            out int probePositionMode,
            out int dataFormat)
        {
            refreshMode = 0;
            size = System.Numerics.Vector3.One;
            origin = System.Numerics.Vector3.Zero;
            boundingBoxMode = 0;
            resolutionX = 1;
            resolutionY = 1;
            resolutionZ = 1;
            probePositionMode = 0;
            dataFormat = 0;

            int minBytes = skipGridResolution ? 52 : 40;
            long rem = objEnd - bodyStart;
            if (rem < minBytes) return false;

            r.Position = bodyStart;
            int candRefresh = r.ReadInt32();
            float probeDensity = r.ReadSingle();
            if (candRefresh is < 0 or > 2 || !float.IsFinite(probeDensity) || probeDensity < 0f)
                return false;

            if (skipGridResolution)
            {
                var gridRes = r.ReadVector3();
                if (!float.IsFinite(gridRes.X) || !float.IsFinite(gridRes.Y) || !float.IsFinite(gridRes.Z)
                    || gridRes.X < 0f || gridRes.Y < 0f || gridRes.Z < 0f)
                {
                    return false;
                }
            }

            var bSize = r.ReadVector3();
            var bOrigin = r.ReadVector3();
            if (!float.IsFinite(bSize.X) || !float.IsFinite(bSize.Y) || !float.IsFinite(bSize.Z)
                || bSize.X < 0f || bSize.Y < 0f || bSize.Z < 0f
                || !float.IsFinite(bOrigin.X) || !float.IsFinite(bOrigin.Y) || !float.IsFinite(bOrigin.Z))
            {
                return false;
            }

            int candBbMode = 0;
            int rx = 1, ry = 1, rz = 1;
            int candPosMode = 0;
            int candFormat = 0;

            if (objEnd - r.Position >= 4)
            {
                candBbMode = r.ReadInt32();
                if (candBbMode is < 0 or > 2) return false;
            }
            if (objEnd - r.Position >= 12)
            {
                rx = r.ReadInt32();
                ry = r.ReadInt32();
                rz = r.ReadInt32();
                if (rx <= 0 || ry <= 0 || rz <= 0) return false;
            }
            if (objEnd - r.Position >= 4)
            {
                float probesPerUnit = r.ReadSingle();
                if (!float.IsFinite(probesPerUnit) || probesPerUnit < 0f) return false;
            }
            if (objEnd - r.Position >= 4)
            {
                candPosMode = r.ReadInt32();
                if (candPosMode is < 0 or > 1) return false;
            }
            if (objEnd - r.Position >= 4)
            {
                candFormat = r.ReadInt32();
                if (candFormat is < 0 or > 1) return false;
            }
            if (objEnd - r.Position != 0)
            {
                return false;
            }

            refreshMode = candRefresh;
            size = new System.Numerics.Vector3(bSize.X, bSize.Y, bSize.Z);
            origin = new System.Numerics.Vector3(bOrigin.X, bOrigin.Y, bOrigin.Z);
            boundingBoxMode = candBbMode;
            resolutionX = rx;
            resolutionY = ry;
            resolutionZ = rz;
            probePositionMode = candPosMode;
            dataFormat = candFormat;
            return true;
        }

        static bool TryReadStrippedLppvBboxFirst(
            ObjectReader r,
            long bodyStart,
            long objEnd,
            out int refreshMode,
            out System.Numerics.Vector3 size,
            out System.Numerics.Vector3 origin,
            out int boundingBoxMode,
            out int resolutionX,
            out int resolutionY,
            out int resolutionZ,
            out int probePositionMode,
            out int dataFormat)
        {
            refreshMode = 0;
            size = System.Numerics.Vector3.One;
            origin = System.Numerics.Vector3.Zero;
            boundingBoxMode = 0;
            resolutionX = 1;
            resolutionY = 1;
            resolutionZ = 1;
            probePositionMode = 0;
            dataFormat = 0;

            long rem = objEnd - bodyStart;
            if (rem != 56 && rem != 60) return false;

            r.Position = bodyStart;
            int candBbMode = r.ReadInt32();
            int rx = r.ReadInt32();
            int ry = r.ReadInt32();
            int rz = r.ReadInt32();
            float probesPerUnit = r.ReadSingle();
            var bSize = r.ReadVector3();
            var bOrigin = r.ReadVector3();
            int candPosMode = r.ReadInt32();
            int candRefresh = r.ReadInt32();
            float probeDensity = r.ReadSingle();
            int candFormat = rem == 60 ? r.ReadInt32() : 0;

            if (candBbMode is < 0 or > 2
                || rx <= 0 || ry <= 0 || rz <= 0
                || !float.IsFinite(probesPerUnit) || probesPerUnit < 0f
                || !float.IsFinite(bSize.X) || !float.IsFinite(bSize.Y) || !float.IsFinite(bSize.Z)
                || bSize.X < 0f || bSize.Y < 0f || bSize.Z < 0f
                || !float.IsFinite(bOrigin.X) || !float.IsFinite(bOrigin.Y) || !float.IsFinite(bOrigin.Z)
                || candPosMode is < 0 or > 1
                || candRefresh is < 0 or > 2
                || !float.IsFinite(probeDensity) || probeDensity < 0f
                || candFormat is < 0 or > 1)
            {
                return false;
            }

            refreshMode = candRefresh;
            size = new System.Numerics.Vector3(bSize.X, bSize.Y, bSize.Z);
            origin = new System.Numerics.Vector3(bOrigin.X, bOrigin.Y, bOrigin.Z);
            boundingBoxMode = candBbMode;
            resolutionX = rx;
            resolutionY = ry;
            resolutionZ = rz;
            probePositionMode = candPosMode;
            dataFormat = candFormat;
            return true;
        }

        if (!parsed)
        {
            return null;
        }

        var worldUnity = ConvertLeftHandedMatrixToRightHanded(rhWorld);
        if (!Matrix4x4.Invert(worldUnity, out var worldToLocal))
        {
            Logger.Warning($"Light probe proxy volume {lppvObj.m_PathID} has a singular transform.");
            return null;
        }
        return new Scene3DLightProbeProxyVolumeInfo(
            GameObjectPathId: goPathId,
            SourceFileName: goFileId == 0
                ? NormalizeSceneFileName(volume.assetsFile.fileName)
                : ResolveDirectPPtrAssetRef(volume.assetsFile, goFileId, goPathId).SourceFileName,
            BoundingBoxMode: boundingBoxMode,
            Origin: origin,
            Size: size,
            WorldToLocal: worldToLocal,
            ProbePositionMode: probePositionMode,
            ResolutionX: Math.Max(1, resolutionX),
            ResolutionY: Math.Max(1, resolutionY),
            ResolutionZ: Math.Max(1, resolutionZ),
            RefreshMode: refreshMode,
            DataFormat: dataFormat);
    }

    internal static Scene3DLightingProvenance BuildLightingProvenance(
        Scene3DEnvironmentInfo? environment,
        IReadOnlyList<Scene3DLightInfo>? sceneLights,
        IReadOnlyList<Scene3DLightmapEntry>? lightmaps,
        bool useSceneLights,
        bool usingSceneLights,
        bool studioSunSubstituted)
    {
        bool hasActiveRealtimeLight = false;
        bool hasNonPunctual = false;
        bool hasCookies = false;
        bool hasBakedOrMixed = false;

        if (sceneLights != null)
        {
            for (int i = 0; i < sceneLights.Count; i++)
            {
                var l = sceneLights[i];
                if (l == null) continue;
                if (l.IsBaked || l.Lightmapping != LightBakingOutput.Realtime)
                {
                    hasBakedOrMixed = true;
                }
                if (l.IsRealtimeContributor)
                {
                    hasActiveRealtimeLight = true;
                    if (l.Kind is LightType.Area or LightType.Disc || (int)l.Kind is 5 or 6 or 7)
                    {
                        hasNonPunctual = true;
                    }
                    if (l.CookieRef.IsValid || l.Hdrp?.CookieTextureRef is { IsValid: true })
                    {
                        hasCookies = true;
                    }
                }
            }
        }

        var directLights = (!useSceneLights || studioSunSubstituted)
            ? Scene3DLightingDataSource.SynthesizedFallback
            : (hasActiveRealtimeLight ? Scene3DLightingDataSource.Original : Scene3DLightingDataSource.Absent);

        var ambientSh = !useSceneLights || environment == null || !environment.HasRenderSettings
            ? Scene3DLightingDataSource.SynthesizedFallback
            : (environment.AmbientProbeSh is { Length: >= SphericalHarmonicsL2.CoefficientCount }
                ? Scene3DLightingDataSource.Original
                : Scene3DLightingDataSource.Approximated);

        var lightProbes = environment?.LightProbesAsset.IsValid == true
            ? Scene3DLightingDataSource.Original
            : Scene3DLightingDataSource.Absent;

        var lppv = environment?.LightProbeProxyVolumes is { Count: > 0 }
            ? Scene3DLightingDataSource.Original
            : Scene3DLightingDataSource.Absent;

        var apv = environment?.AdaptiveProbeVolumeAsset.IsValid == true
            ? Scene3DLightingDataSource.Original
            : Scene3DLightingDataSource.Absent;

        bool hasColorLm = false;
        bool hasDirLm = false;
        bool hasShadowmaskLm = false;
        if (lightmaps == null && useSceneLights && environment?.LightingProvenance is { } original)
        {
            hasColorLm = original.Lightmaps == Scene3DLightingDataSource.Original;
            hasDirLm = original.LightmapsDirectional;
            hasShadowmaskLm = original.Shadowmask == Scene3DLightingDataSource.Original;
        }
        if (lightmaps != null)
        {
            for (int i = 0; i < lightmaps.Count; i++)
            {
                var lm = lightmaps[i];
                if (lm == null) continue;
                if (lm.ColorLightmap.IsValid) hasColorLm = true;
                if (lm.DirLightmap.IsValid) hasDirLm = true;
                if (lm.ShadowMask.IsValid) hasShadowmaskLm = true;
            }
        }

        var lmSource = hasColorLm ? Scene3DLightingDataSource.Original : Scene3DLightingDataSource.Absent;
        bool lmDir = hasDirLm && (environment?.LightmapsMode ?? 0) != 0;
        var shadowmaskSource = (environment?.UseShadowmask == true || hasShadowmaskLm)
            ? Scene3DLightingDataSource.Original
            : Scene3DLightingDataSource.Absent;

        var shadowSettingsSource = environment?.ShadowSettings is { IsOriginalData: true }
            ? Scene3DLightingDataSource.Original
            : (environment?.ShadowSettings != null || environment?.UrpSettings != null || environment?.HdrpSettings != null
                ? Scene3DLightingDataSource.Approximated
                : Scene3DLightingDataSource.SynthesizedFallback);

        var parts = new List<string>(6);
        if (studioSunSubstituted || !useSceneLights)
        {
            parts.Add("studio fallback sun");
        }
        else if (hasActiveRealtimeLight)
        {
            parts.Add("original direct lights");
        }
        if (hasNonPunctual) parts.Add("non-punctual lights");
        if (hasCookies) parts.Add("cookies");
        if (hasColorLm) parts.Add(lmDir ? "directional lightmaps" : "lightmaps");
        if (shadowmaskSource == Scene3DLightingDataSource.Original) parts.Add("shadowmask");
        if (lightProbes == Scene3DLightingDataSource.Original) parts.Add("light probes");
        if (lppv == Scene3DLightingDataSource.Original) parts.Add("LPPV");
        if (apv == Scene3DLightingDataSource.Original) parts.Add("APV");
        if (shadowSettingsSource == Scene3DLightingDataSource.Original) parts.Add("original shadow settings");

        return new Scene3DLightingProvenance(
            DirectLights: directLights,
            StudioSunSubstituted: studioSunSubstituted,
            HasApproximatedNonPunctualLights: hasNonPunctual,
            Cookies: hasCookies ? Scene3DLightingDataSource.Original : Scene3DLightingDataSource.Absent,
            BakedMixedDedup: hasBakedOrMixed ? Scene3DLightingDataSource.Original : Scene3DLightingDataSource.Absent,
            AmbientSh: ambientSh,
            LightProbes: lightProbes,
            LightProbeProxyVolumes: lppv,
            AdaptiveProbeVolumes: apv,
            Lightmaps: lmSource,
            LightmapsDirectional: lmDir,
            Shadowmask: shadowmaskSource,
            ShadowSettings: shadowSettingsSource,
            CutoutShadowMaps: Scene3DLightingDataSource.Absent,
            Summary: parts.Count > 0 ? string.Join(", ", parts) : "no lighting data");
    }

    internal static Scene3DReflectionProbeInfo ExtractReflectionProbeInfo(
        ReflectionProbe probe,
        string? gameObjectName,
        in Matrix4x4 rhWorld,
        bool effectiveGameObjectActive,
        Func<SerializedFile?, int, long, Scene3DAssetRef> resolveRef,
        Transform? transform = null)
    {
        var pos = rhWorld.Translation;
        var worldPosRH = float.IsFinite(pos.X) && float.IsFinite(pos.Y) && float.IsFinite(pos.Z)
            ? pos
            : System.Numerics.Vector3.Zero;

        float sx = new System.Numerics.Vector3(rhWorld.M11, rhWorld.M12, rhWorld.M13).Length();
        float sy = new System.Numerics.Vector3(rhWorld.M21, rhWorld.M22, rhWorld.M23).Length();
        float sz = new System.Numerics.Vector3(rhWorld.M31, rhWorld.M32, rhWorld.M33).Length();
        if (!float.IsFinite(sx) || sx <= 1e-6f) sx = 1f;
        if (!float.IsFinite(sy) || sy <= 1e-6f) sy = 1f;
        if (!float.IsFinite(sz) || sz <= 1e-6f) sz = 1f;

        var boxSize = new System.Numerics.Vector3(
            float.IsFinite(probe.m_BoxSize.X) ? MathF.Abs(probe.m_BoxSize.X) * sx : 10f,
            float.IsFinite(probe.m_BoxSize.Y) ? MathF.Abs(probe.m_BoxSize.Y) * sy : 10f,
            float.IsFinite(probe.m_BoxSize.Z) ? MathF.Abs(probe.m_BoxSize.Z) * sz : 10f);

        var localOffsetRH = new System.Numerics.Vector3(
            float.IsFinite(probe.m_BoxOffset.X) ? -probe.m_BoxOffset.X : 0f,
            float.IsFinite(probe.m_BoxOffset.Y) ? probe.m_BoxOffset.Y : 0f,
            float.IsFinite(probe.m_BoxOffset.Z) ? probe.m_BoxOffset.Z : 0f);
        var boxOffsetRH = System.Numerics.Vector3.TransformNormal(localOffsetRH, rhWorld);
        if (!float.IsFinite(boxOffsetRH.X) || !float.IsFinite(boxOffsetRH.Y) || !float.IsFinite(boxOffsetRH.Z))
        {
            boxOffsetRH = System.Numerics.Vector3.Zero;
        }

        float intensity = float.IsFinite(probe.m_IntensityMultiplier) ? MathF.Max(0f, probe.m_IntensityMultiplier) : 1f;
        float blendDistance = float.IsFinite(probe.m_BlendDistance) ? MathF.Max(0f, probe.m_BlendDistance) : 1f;

        var bakedTex = probe.m_BakedTexture != null && !probe.m_BakedTexture.IsNull
            ? resolveRef(probe.assetsFile, probe.m_BakedTexture.m_FileID, probe.m_BakedTexture.m_PathID)
            : Scene3DAssetRef.Empty;
        var customBakedTex = probe.m_CustomBakedTexture != null && !probe.m_CustomBakedTexture.IsNull
            ? resolveRef(probe.assetsFile, probe.m_CustomBakedTexture.m_FileID, probe.m_CustomBakedTexture.m_PathID)
            : Scene3DAssetRef.Empty;

        string name = !string.IsNullOrWhiteSpace(gameObjectName) ? gameObjectName! : "Reflection Probe";

        // For orthogonal world matrices (including pure negative/axis-reflected scales), compose Unity's parent-independent
        // local rotation chain directly so odd negative scales never inject a bogus 180-degree flip that swaps asymmetric blend axes.
        // Only orthonormalize the matrix basis when non-uniform scale under rotation introduces shear.
        var worldToProbeRotationUnity = System.Numerics.Quaternion.Identity;
        var axisX = new System.Numerics.Vector3(rhWorld.M11, -rhWorld.M12, -rhWorld.M13);
        var axisY = new System.Numerics.Vector3(-rhWorld.M21, rhWorld.M22, rhWorld.M23);
        var axisZ = new System.Numerics.Vector3(-rhWorld.M31, rhWorld.M32, rhWorld.M33);
        float lenX = axisX.Length();
        float lenY = axisY.Length();
        float lenZ = axisZ.Length();
        bool validMatrixBasis = float.IsFinite(lenX) && lenX > 1e-6f
            && float.IsFinite(lenY) && lenY > 1e-6f
            && float.IsFinite(lenZ) && lenZ > 1e-6f;
        bool hasShear = false;
        if (validMatrixBasis)
        {
            var nx = axisX / lenX;
            var ny = axisY / lenY;
            var nz = axisZ / lenZ;
            hasShear = MathF.Abs(System.Numerics.Vector3.Dot(nx, ny)) > 1e-4f
                || MathF.Abs(System.Numerics.Vector3.Dot(nx, nz)) > 1e-4f
                || MathF.Abs(System.Numerics.Vector3.Dot(ny, nz)) > 1e-4f;
        }

        bool usedTransformRotation = false;
        var chainRotationUnity = System.Numerics.Quaternion.Identity;
        var chainScaleSign = System.Numerics.Vector3.One;
        if (transform != null)
        {
            var worldRotation = System.Numerics.Quaternion.Identity;
            var visited = new HashSet<Transform>(ReferenceEqualityComparer.Instance);
            bool validRotation = true;
            var cur = transform;
            while (cur != null)
            {
                var q = cur.m_LocalRotation;
                worldRotation = new System.Numerics.Quaternion(q.X, q.Y, q.Z, q.W) * worldRotation;
                var ls = cur.m_LocalScale;
                if (ls.X < 0f) chainScaleSign.X = -chainScaleSign.X;
                if (ls.Y < 0f) chainScaleSign.Y = -chainScaleSign.Y;
                if (ls.Z < 0f) chainScaleSign.Z = -chainScaleSign.Z;
                if (!visited.Add(cur) || !float.IsFinite(worldRotation.LengthSquared()) || worldRotation.LengthSquared() < 1e-8f)
                {
                    validRotation = false;
                    break;
                }
                if (cur.m_Father is not { IsNull: false } parent) break;
                if (!parent.TryGet(out cur))
                {
                    validRotation = false;
                    break;
                }
            }

            if (validRotation)
            {
                chainRotationUnity = System.Numerics.Quaternion.Normalize(worldRotation);
                if (!hasShear || !validMatrixBasis)
                {
                    worldToProbeRotationUnity = System.Numerics.Quaternion.Conjugate(chainRotationUnity);
                    usedTransformRotation = true;
                }
            }
            else if (!validMatrixBasis)
            {
                Logger.Warning($"Reflection probe '{name}' has an unresolved or invalid transform rotation; using identity rotation.");
            }
        }

        if (!usedTransformRotation && validMatrixBasis)
        {
            var signedX = axisX * (chainScaleSign.X < 0f ? -1f : 1f);
            var signedY = axisY * (chainScaleSign.Y < 0f ? -1f : 1f);
            var signedZ = axisZ * (chainScaleSign.Z < 0f ? -1f : 1f);
            var ux = signedX / lenX;
            var uy = signedY - ux * System.Numerics.Vector3.Dot(signedY, ux);
            float uyLen = uy.Length();
            if (uyLen > 1e-6f)
            {
                uy /= uyLen;
                var uz = System.Numerics.Vector3.Cross(ux, uy);
                if (System.Numerics.Vector3.Dot(uz, signedZ) < 0f)
                {
                    uz = -uz;
                    if (chainScaleSign.Z >= 0f && chainScaleSign.Y < 0f)
                        uy = -uy;
                    else
                        ux = -ux;
                }
                var rotMat = new Matrix4x4(
                    ux.X, ux.Y, ux.Z, 0f,
                    uy.X, uy.Y, uy.Z, 0f,
                    uz.X, uz.Y, uz.Z, 0f,
                    0f, 0f, 0f, 1f);
                var qUnity = System.Numerics.Quaternion.CreateFromRotationMatrix(rotMat);
                if (float.IsFinite(qUnity.LengthSquared()) && qUnity.LengthSquared() > 1e-8f)
                {
                    worldToProbeRotationUnity = System.Numerics.Quaternion.Conjugate(System.Numerics.Quaternion.Normalize(qUnity));
                }
            }
        }

        return new Scene3DReflectionProbeInfo(
            Name: name,
            WorldPositionRH: worldPosRH,
            BoxSize: boxSize,
            BoxOffsetRH: boxOffsetRH,
            Intensity: intensity,
            BlendDistance: blendDistance,
            BoxProjection: probe.m_BoxProjection,
            Importance: probe.m_Importance,
            IsHdr: probe.m_HDR,
            Mode: probe.m_Mode,
            IsEnabled: probe.Enabled && effectiveGameObjectActive,
            BakedTexture: bakedTex,
            CustomBakedTexture: customBakedTex)
        {
            WorldToProbeRotationUnity = worldToProbeRotationUnity,
            SourceFileName = NormalizeSceneFileName(probe.assetsFile?.fileName),
            GameObjectPathId = probe.m_GameObject is { IsNull: false, m_FileID: 0 } ? probe.m_GameObject.m_PathID : 0L,
            ProxyShape = probe.m_BoxProjection ? 0 : 2,
            ProxyBoxSize = boxSize,
            MinProjectionDistance = probe.m_BoxProjection ? 0f : 1e5f
        };
    }

    internal static void ExtractSceneEnvironmentAndLightmaps(
        IEnumerable<SerializedFile?> sceneFiles,
        Func<SerializedFile?, int, long, Scene3DAssetRef> resolveRef,
        List<Scene3DLightInfo> sceneLights,
        out Scene3DEnvironmentInfo? environment,
        out List<Scene3DLightmapEntry> lightmaps,
        Func<string, string?>? resolveDiskPath = null,
        TypeTreeStore? projectTypeTrees = null,
        CancellationToken cancellationToken = default,
        List<Scene3DReflectionProbeInfo>? reflectionProbes = null,
        Func<SerializedFile?, int, long, ResolvedHdrpMaterialMetadata>? resolveMaterialMeta = null,
        Scene3DEphemeralBundleScope? alreadyOpenScope = null,
        List<Scene3DLightProbeProxyVolumeInfo>? lightProbeProxyVolumes = null,
        UrpVolumeContext? urpVolumeContext = null)
    {
        environment = null;
        lightmaps = new List<Scene3DLightmapEntry>();
        if (sceneFiles == null)
        {
            return;
        }

        RenderSettings? rs = null;
        LightmapSettings? lms = null;
        QualitySettings? qs = null;
        AssetsManager? discoveredManager = null;
        var visited = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        var visitedList = new List<SerializedFile>();

        foreach (var sf in sceneFiles)
        {
            if (sf == null || !visited.Add(sf))
            {
                continue;
            }
            visitedList.Add(sf);
            discoveredManager ??= sf.assetsManager;

            var objs = sf.SnapshotObjects();
            for (int i = 0; i < objs.Length; i++)
            {
                var obj = objs[i];
                if (rs == null && obj is RenderSettings foundRs)
                {
                    rs = foundRs;
                }
                else if (lms == null && obj is LightmapSettings foundLms)
                {
                    lms = foundLms;
                }
                else if (qs == null && obj is QualitySettings foundQs)
                {
                    qs = foundQs;
                }
            }
        }

        var cameraData = SceneCameraReader.Read(sceneFiles, resolveDiskPath, projectTypeTrees, sceneLights, cancellationToken,
            reflectionProbes, resolveRef, resolveMaterialMeta, alreadyOpenScope: alreadyOpenScope,
            urpVolumeContext: urpVolumeContext);
        IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? hdrpCustomPasses =
            cameraData.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition
                ? SceneCameraReader.ReadHdrpCustomPasses(visitedList.ToArray(), resolveDiskPath, projectTypeTrees, cancellationToken, resolveRef, alreadyOpenScope)
                : null;

        IReadOnlyList<Scene3DLightProbeProxyVolumeInfo> resolvedLppvs = lightProbeProxyVolumes != null
            ? lightProbeProxyVolumes
            : ExtractLightProbeProxyVolumesFromFiles(visitedList);

        var adaptiveProbeVolumeAsset = ExtractAdaptiveProbeVolumeAssetRef(visitedList, resolveRef);
        var shadowSettings = ExtractShadowSettings(
            visitedList,
            discoveredManager,
            qs,
            cameraData,
            resolveDiskPath,
            projectTypeTrees);

        if (rs == null && lms == null && qs == null && shadowSettings == null
            && resolvedLppvs.Count == 0
            && !adaptiveProbeVolumeAsset.IsValid
            && cameraData.Cameras.Length == 0 && cameraData.Volumes == null && cameraData.HdrpVolumes == null
            && cameraData.HdrpDecalProjectors is not { Length: > 0 }
            && hdrpCustomPasses is not { Count: > 0 }
            && cameraData.UrpSettings == null
            && cameraData.UrpRenderersByIndex is not { Count: > 0 }
            && cameraData.UrpDecalProjectors is not { Length: > 0 }
            && cameraData.RendererFeatures is not { Count: > 0 }
            && cameraData.PlanarReflectionProbes is not { Count: > 0 }
            && cameraData.LocalVolumetricFogs is not { Count: > 0 }
            && cameraData.ShaderError == null
            && cameraData.PipelineDescriptor is not { Conflicts.Count: > 0 }
            && cameraData.ActiveRenderPipeline != PlayerRenderPipelineSettings.HighDefinition
            && cameraData.ActiveRenderPipeline != PlayerRenderPipelineSettings.Universal
            && cameraData.ActiveRenderPipeline != PlayerRenderPipelineSettings.Lightweight)
        {
            return;
        }

        Scene3DAssetRef ResolveOptional<T>(SerializedFile? ownerSf, PPtr<T>? pptr) where T : AssetStudio.Object
            => pptr != null && !pptr.IsNull
                ? resolveRef(ownerSf, pptr.m_FileID, pptr.m_PathID)
                : Scene3DAssetRef.Empty;

        static System.Numerics.Vector3 SanitizeColorRgb(Color c, float fallback = 0f) => new(
            float.IsFinite(c.R) ? MathF.Max(c.R, 0f) : fallback,
            float.IsFinite(c.G) ? MathF.Max(c.G, 0f) : fallback,
            float.IsFinite(c.B) ? MathF.Max(c.B, 0f) : fallback);

        if (lms?.m_Lightmaps is { Length: > 0 } lmArray)
        {
            lightmaps.Capacity = Math.Max(lightmaps.Capacity, lmArray.Length);
            for (int i = 0; i < lmArray.Length; i++)
            {
                var entry = lmArray[i];
                if (entry == null)
                {
                    lightmaps.Add(new Scene3DLightmapEntry(i, Scene3DAssetRef.Empty, Scene3DAssetRef.Empty, Scene3DAssetRef.Empty));
                    continue;
                }

                lightmaps.Add(new Scene3DLightmapEntry(
                    Index: i,
                    ColorLightmap: ResolveOptional(lms.assetsFile, entry.m_Lightmap),
                    DirLightmap: ResolveOptional(lms.assetsFile, entry.m_DirLightmap),
                    ShadowMask: ResolveOptional(lms.assetsFile, entry.m_ShadowMask)));
            }
        }

        environment = new Scene3DEnvironmentInfo
        {
            Cameras = cameraData.Cameras,
            ActiveRenderPipeline = cameraData.ActiveRenderPipeline,
            DefaultRenderer = cameraData.DefaultRenderer,
            CameraVolumes = cameraData.Volumes,
            UrpSettings = cameraData.UrpSettings,
            UrpDecalProjectors = cameraData.UrpDecalProjectors ?? Array.Empty<Scene3DHdrpDecalProjectorInfo>(),
            OriginalShaderError = cameraData.ShaderError,
            GroupSelectors = cameraData.Selectors,
            ShaderVectors = cameraData.ShaderVectors,
            HdrpSettings = cameraData.HdrpSettings,
            HdrpVolumes = cameraData.HdrpVolumes,
            HdrpDecalProjectors = cameraData.HdrpDecalProjectors ?? Array.Empty<Scene3DHdrpDecalProjectorInfo>(),
            HdrpCustomPasses = hdrpCustomPasses,
            HeightFog = cameraData.HeightFog,
            PipelineDescriptor = cameraData.PipelineDescriptor,
            UrpRenderersByIndex = cameraData.UrpRenderersByIndex,
            RendererNamesByIndex = cameraData.RendererNamesByIndex,
            RendererFeatures = cameraData.RendererFeatures ?? Array.Empty<Scene3DRendererFeatureDescriptor>(),
            HighlightEffects = cameraData.HighlightEffects,
            PlanarReflectionProbes = cameraData.PlanarReflectionProbes ?? Array.Empty<Scene3DPlanarProbeInfo>(),
            LocalVolumetricFogs = cameraData.LocalVolumetricFogs ?? Array.Empty<Scene3DLocalVolumetricFogInfo>(),
            EnvironmentProvenance = cameraData.EnvironmentProvenance,
            HasRenderSettings = rs != null,
            SkyboxMaterial = rs != null ? ResolveOptional(rs.assetsFile, rs.m_SkyboxMaterial) : Scene3DAssetRef.Empty,
            SunLight = rs != null ? ResolveOptional(rs.assetsFile, rs.m_Sun) : Scene3DAssetRef.Empty,
            AmbientMode = rs?.m_AmbientMode ?? 0,
            AmbientSkyColor = rs != null ? SanitizeColorRgb(rs.m_AmbientSkyColor, 0.212f) : new System.Numerics.Vector3(0.212f, 0.227f, 0.259f),
            AmbientEquatorColor = rs != null ? SanitizeColorRgb(rs.m_AmbientEquatorColor, 0.114f) : new System.Numerics.Vector3(0.114f, 0.125f, 0.133f),
            AmbientGroundColor = rs != null ? SanitizeColorRgb(rs.m_AmbientGroundColor, 0.047f) : new System.Numerics.Vector3(0.047f, 0.043f, 0.035f),
            AmbientIntensity = rs != null && float.IsFinite(rs.m_AmbientIntensity) ? MathF.Max(0f, rs.m_AmbientIntensity) : 1f,
            SubtractiveShadowColor = rs != null ? SanitizeColorRgb(rs.m_SubtractiveShadowColor, 0.42f) : new System.Numerics.Vector3(0.42f, 0.478f, 0.627f),
            AmbientProbeSh = rs?.m_AmbientProbe is { IsValid: true } probe ? probe.ToArray() : null,
            DefaultReflectionMode = rs?.m_DefaultReflectionMode ?? 0,
            DefaultReflectionResolution = rs is { m_DefaultReflectionResolution: > 0 } ? rs.m_DefaultReflectionResolution : 128,
            ReflectionIntensity = rs != null && float.IsFinite(rs.m_ReflectionIntensity) ? MathF.Max(0f, rs.m_ReflectionIntensity) : 1f,
            ReflectionBounces = rs != null ? Math.Clamp(rs.m_ReflectionBounces, 1, 5) : 1,
            CustomReflectionTexture = rs != null ? ResolveOptional(rs.assetsFile, rs.m_CustomReflection) : Scene3DAssetRef.Empty,
            GeneratedSkyboxReflectionTexture = rs != null ? ResolveOptional(rs.assetsFile, rs.m_GeneratedSkyboxReflection) : Scene3DAssetRef.Empty,
            FogEnabled = rs?.m_Fog ?? false,
            FogMode = rs != null && rs.m_FogMode is >= 1 and <= 3 ? rs.m_FogMode : 3,
            FogColor = rs != null ? SanitizeColorRgb(rs.m_FogColor, 0.5f) : new System.Numerics.Vector3(0.5f, 0.5f, 0.5f),
            FogDensity = rs != null && float.IsFinite(rs.m_FogDensity) ? MathF.Max(0f, rs.m_FogDensity) : 0.01f,
            LinearFogStart = rs != null && float.IsFinite(rs.m_LinearFogStart) ? rs.m_LinearFogStart : 0f,
            LinearFogEnd = rs != null && float.IsFinite(rs.m_LinearFogEnd) ? rs.m_LinearFogEnd : 300f,
            LightmapsMode = lms?.m_LightmapsMode ?? 0,
            UseShadowmask = lms?.m_UseShadowmask ?? false,
            LightProbesAsset = lms != null ? ResolveOptional(lms.assetsFile, lms.m_LightProbes) : Scene3DAssetRef.Empty,
            LightProbeProxyVolumes = resolvedLppvs,
            ShadowSettings = shadowSettings,
            AdaptiveProbeVolumeAsset = adaptiveProbeVolumeAsset
        };
        environment = new Scene3DEnvironmentInfo
        {
            Cameras = environment.Cameras,
            ActiveRenderPipeline = environment.ActiveRenderPipeline,
            DefaultRenderer = environment.DefaultRenderer,
            CameraVolumes = environment.CameraVolumes,
            UrpSettings = environment.UrpSettings,
            UrpDecalProjectors = environment.UrpDecalProjectors,
            OriginalShaderError = environment.OriginalShaderError,
            GroupSelectors = environment.GroupSelectors,
            ShaderVectors = environment.ShaderVectors,
            HdrpSettings = environment.HdrpSettings,
            HdrpVolumes = environment.HdrpVolumes,
            HdrpDecalProjectors = environment.HdrpDecalProjectors,
            HdrpCustomPasses = environment.HdrpCustomPasses,
            HeightFog = environment.HeightFog,
            PipelineDescriptor = environment.PipelineDescriptor,
            UrpRenderersByIndex = environment.UrpRenderersByIndex,
            RendererNamesByIndex = environment.RendererNamesByIndex,
            RendererFeatures = environment.RendererFeatures,
            HighlightEffects = environment.HighlightEffects,
            PlanarReflectionProbes = environment.PlanarReflectionProbes,
            LocalVolumetricFogs = environment.LocalVolumetricFogs,
            EnvironmentProvenance = environment.EnvironmentProvenance,
            HasRenderSettings = environment.HasRenderSettings,
            SkyboxMaterial = environment.SkyboxMaterial,
            SunLight = environment.SunLight,
            AmbientMode = environment.AmbientMode,
            AmbientSkyColor = environment.AmbientSkyColor,
            AmbientEquatorColor = environment.AmbientEquatorColor,
            AmbientGroundColor = environment.AmbientGroundColor,
            AmbientIntensity = environment.AmbientIntensity,
            SubtractiveShadowColor = environment.SubtractiveShadowColor,
            AmbientProbeSh = environment.AmbientProbeSh,
            DefaultReflectionMode = environment.DefaultReflectionMode,
            DefaultReflectionResolution = environment.DefaultReflectionResolution,
            ReflectionIntensity = environment.ReflectionIntensity,
            ReflectionBounces = environment.ReflectionBounces,
            CustomReflectionTexture = environment.CustomReflectionTexture,
            GeneratedSkyboxReflectionTexture = environment.GeneratedSkyboxReflectionTexture,
            FogEnabled = environment.FogEnabled,
            FogMode = environment.FogMode,
            FogColor = environment.FogColor,
            FogDensity = environment.FogDensity,
            LinearFogStart = environment.LinearFogStart,
            LinearFogEnd = environment.LinearFogEnd,
            LightmapsMode = environment.LightmapsMode,
            UseShadowmask = environment.UseShadowmask,
            LightProbesAsset = environment.LightProbesAsset,
            LightProbeProxyVolumes = environment.LightProbeProxyVolumes,
            ShadowSettings = environment.ShadowSettings,
            AdaptiveProbeVolumeAsset = environment.AdaptiveProbeVolumeAsset,
            LightingProvenance = BuildLightingProvenance(
                environment,
                sceneLights,
                lightmaps,
                useSceneLights: true,
                usingSceneLights: sceneLights.Any(static l => l.IsRealtimeContributor),
                studioSunSubstituted: false)
        };
    }

    private static IReadOnlyList<Scene3DLightProbeProxyVolumeInfo> ExtractLightProbeProxyVolumesFromFiles(
        IReadOnlyList<SerializedFile> sceneFiles)
    {
        List<Scene3DLightProbeProxyVolumeInfo>? result = null;
        var transformSolver = new Scene3DFlatTransformSolver(64);
        for (int f = 0; f < sceneFiles.Count; f++)
        {
            var sf = sceneFiles[f];
            if (sf?.m_Objects == null) continue;
            for (int i = 0; i < sf.m_Objects.Count; i++)
            {
                var info = sf.m_Objects[i];
                if (info == null || info.classID != (int)ClassIDType.LightProbeProxyVolume)
                {
                    continue;
                }
                if (!sf.TryGetObject(info.m_PathID, out var obj) || obj == null)
                {
                    continue;
                }
                var world = Matrix4x4.Identity;
                if (obj is Component comp && comp.m_GameObject is { IsNull: false } goPtr
                    && goPtr.TryGet(out var go) && go != null)
                {
                    var tr = ResolveTransform(go);
                    if (tr != null)
                    {
                        world = transformSolver.ResolveWorldMatrixRH(tr);
                    }
                }
                var extracted = ExtractLightProbeProxyVolumeInfo(obj, world);
                if (extracted != null)
                {
                    result ??= new List<Scene3DLightProbeProxyVolumeInfo>(4);
                    result.Add(extracted);
                }
            }
        }
        return result ?? (IReadOnlyList<Scene3DLightProbeProxyVolumeInfo>)Array.Empty<Scene3DLightProbeProxyVolumeInfo>();
    }

    private static MonoScript? TryResolveMonoBehaviourScriptCached(
        SerializedFile sf,
        ObjectInfo info,
        Dictionary<SerializedType, MonoScript?> scriptCache,
        ref FileReader? clonedReader)
    {
        var type = info.serializedType;
        if (type is { m_ScriptTypeIndex: >= 0 } && scriptCache.TryGetValue(type, out var cached))
        {
            return cached;
        }

        MonoScript? script = null;
        if (sf.TryGetObject(info.m_PathID, out var existing))
        {
            if (existing is MonoBehaviour mb && mb.m_Script is { IsNull: false })
            {
                mb.m_Script.TryGet(out script);
            }
        }
        else if (sf.reader != null)
        {
            clonedReader ??= sf.reader.Clone();
            var reader = new ObjectReader(clonedReader, sf, info);
            reader.Reset();
            int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
            long headerEnd = reader.byteStart + reader.byteSize;
            // Read only m_Script without instantiating MonoBehaviour or allocating m_Name.
            if (headerEnd - reader.Position >= pptrSize * 2 + 4)
            {
                reader.Position += pptrSize + 4;
                var scriptPtr = new PPtr<MonoScript>(reader);
                if (!scriptPtr.IsNull)
                {
                    scriptPtr.TryGet(out script);
                }
            }
        }

        if (type is { m_ScriptTypeIndex: >= 0 })
        {
            scriptCache[type] = script;
        }
        return script;
    }

    private static Scene3DAssetRef ExtractAdaptiveProbeVolumeAssetRef(
        IReadOnlyList<SerializedFile> sceneFiles,
        Func<SerializedFile?, int, long, Scene3DAssetRef> resolveRef)
    {
        int bestPriority = int.MaxValue;
        var bestRef = Scene3DAssetRef.Empty;

        static int GetApvPriority(string className) => className switch
        {
            "ProbeVolumeBakingSet" => 0,
            "ProbeVolumeAsset" => 1,
            "ProbeReferenceVolume" => 2,
            "ProbeVolumePerSceneData" => 3,
            _ => int.MaxValue
        };

        for (int f = 0; f < sceneFiles.Count; f++)
        {
            var sf = sceneFiles[f];
            if (sf?.m_Objects == null || sf.reader == null) continue;

            var scriptCache = new Dictionary<SerializedType, MonoScript?>();
            FileReader? clonedReader = null;
            try
            {
                for (int i = 0; i < sf.m_Objects.Count; i++)
                {
                    var info = sf.m_Objects[i];
                    if (info == null || info.classID != (int)ClassIDType.MonoBehaviour)
                    {
                        continue;
                    }

                    var script = TryResolveMonoBehaviourScriptCached(sf, info, scriptCache, ref clonedReader);
                    if (script == null
                        || !string.Equals(script.m_Namespace, "UnityEngine.Rendering", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    int priority = GetApvPriority(script.m_ClassName);
                    if (priority >= bestPriority)
                    {
                        continue;
                    }

                    var candidate = resolveRef(sf, 0, info.m_PathID);
                    if (string.Equals(script.m_ClassName, "ProbeVolumePerSceneData", StringComparison.Ordinal)
                        && info.serializedType?.m_Type is { m_Nodes.Count: > 0 } perSceneTree)
                    {
                        clonedReader ??= sf.reader.Clone();
                        var reader = new ObjectReader(clonedReader, sf, info);
                        reader.Reset();
                        if (TypeTreeHelper.TryReadType(perSceneTree, reader, out var dict, out _) && dict != null)
                        {
                            if (TryExtractPPtrFromDict(dict, "m_BakingSet", out int bakingSetFileId, out long bakingSetPathId)
                                && bakingSetPathId != 0)
                            {
                                var setRef = resolveRef(sf, bakingSetFileId, bakingSetPathId);
                                if (setRef.IsValid)
                                {
                                    candidate = setRef;
                                    priority = 0;
                                }
                            }
                            else if (TryExtractPPtrFromDict(dict, "bakingSet", out int altSetFileId, out long altSetPathId)
                                && altSetPathId != 0)
                            {
                                var setRef = resolveRef(sf, altSetFileId, altSetPathId);
                                if (setRef.IsValid)
                                {
                                    candidate = setRef;
                                    priority = 0;
                                }
                            }
                        }
                    }

                    if (candidate.IsValid)
                    {
                        bestPriority = priority;
                        bestRef = candidate;
                        if (bestPriority == 0)
                        {
                            return bestRef;
                        }
                    }
                }
            }
            finally
            {
                clonedReader?.Dispose();
            }
        }

        return bestRef;
    }

    private static int MapQualityShadowResolution(int qualityRes) => qualityRes switch
    {
        0 => 512,
        1 => 1024,
        2 => 2048,
        3 => 4096,
        _ => 2048
    };

    private static Scene3DShadowSettingsInfo? ExtractShadowSettings(
        IReadOnlyList<SerializedFile> sceneFiles,
        AssetsManager? manager,
        QualitySettings? sceneQualitySettings,
        SceneCameraData cameraData,
        Func<string, string?>? resolveDiskPath,
        TypeTreeStore? projectTypeTrees)
    {
        QualitySettings? qs = sceneQualitySettings;
        BuildTarget target = sceneFiles.Count > 0 ? sceneFiles[0].m_TargetPlatform : BuildTarget.NoTarget;

        SerializedFile[] loadedFiles = Array.Empty<SerializedFile>();
        if (manager != null)
        {
            lock (manager.loadLock)
            {
                string? source = sceneFiles.Count > 0 ? sceneFiles[0].originalPath : null;
                loadedFiles = manager.assetsFileList.Where(file => UnityPlayerScope.IsSamePlayer(source, file.originalPath)).ToArray();
            }
        }

        if (qs == null && loadedFiles.Length > 0)
        {
            for (int i = 0; i < loadedFiles.Length; i++)
            {
                var lf = loadedFiles[i];
                if (lf == null) continue;
                string name = lf.fileName ?? string.Empty;
                if (!name.Contains("globalgamemanagers", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("mainData", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var objs = lf.SnapshotObjects();
                for (int j = 0; j < objs.Length; j++)
                {
                    if (objs[j] is QualitySettings foundQs)
                    {
                        qs = foundQs;
                        if (target == BuildTarget.NoTarget) target = lf.m_TargetPlatform;
                        break;
                    }
                }
                if (qs != null) break;
            }
        }

        List<Scene3DEphemeralBundleScope>? openedScopes = null;
        HashSet<string>? openedDiskPaths = null;
        Scene3DEphemeralBundleScope? TryOpenEphemeral(string? logicalName)
        {
            if (resolveDiskPath == null || string.IsNullOrWhiteSpace(logicalName)) return null;
            string? diskPath = resolveDiskPath(logicalName);
            if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath)) return null;
            openedDiskPaths ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!openedDiskPaths.Add(diskPath)) return null;
            var scope = Scene3DEphemeralBundleReader.Open(
                diskPath,
                projectRoot: manager?.ProjectRoot,
                specifyUnityVersion: manager?.SpecifyUnityVersion,
                externalTypeTreeStore: projectTypeTrees ?? manager?.TypeTreeStore,
                serializedFilesOnly: true,
                lazyBlockDecompression: true,
                lazyFallbackWhenPartialSkipped: true);
            if (scope != null)
            {
                openedScopes ??= new List<Scene3DEphemeralBundleScope>();
                openedScopes.Add(scope);
            }
            return scope;
        }

        Scene3DEphemeralBundleScope? openedGgmScope = null;
        try
        {
            if (qs == null && resolveDiskPath != null)
            {
                openedGgmScope = TryOpenEphemeral("globalgamemanagers") ?? TryOpenEphemeral("mainData");
                if (openedGgmScope != null)
                {
                    for (int f = 0; f < openedGgmScope.SerializedFiles.Count; f++)
                    {
                        var sf = openedGgmScope.SerializedFiles[f];
                        if (sf?.m_Objects == null || sf.reader == null) continue;
                        for (int i = 0; i < sf.m_Objects.Count; i++)
                        {
                            var info = sf.m_Objects[i];
                            if (info != null && info.classID == (int)ClassIDType.QualitySettings)
                            {
                                using var clone = sf.reader.Clone();
                                var reader = new ObjectReader(clone, sf, info);
                                qs = new QualitySettings(reader);
                                if (target == BuildTarget.NoTarget) target = sf.m_TargetPlatform;
                                break;
                            }
                        }
                        if (qs != null) break;
                    }
                }
            }

            var activeQuality = qs?.GetQualitySetting(target);
            int shadowmaskMode = activeQuality?.shadowmaskMode ?? 0;

            bool isUrpOrLwrp = cameraData.ActiveRenderPipeline is PlayerRenderPipelineSettings.Universal or PlayerRenderPipelineSettings.Lightweight
                || cameraData.UrpSettings != null;
            if (isUrpOrLwrp && TryDecodeActiveSrpShadowSettings(
                sceneFiles,
                loadedFiles,
                qs?.assetsFile,
                openedGgmScope,
                TryOpenEphemeral,
                activeQuality,
                out float urpDist,
                out int urpCascades,
                out float urpSplit2,
                out System.Numerics.Vector3 urpSplit4,
                out float urpBorder,
                out int urpMainRes,
                out int urpAddRes,
                out bool urpSoft,
                out int urpSoftQuality))
            {
                return new Scene3DShadowSettingsInfo(
                    ShadowDistance: urpDist,
                    CascadeCount: urpCascades,
                    Cascade2Split: urpSplit2,
                    Cascade4Split: urpSplit4,
                    CascadeBorder: urpBorder,
                    MainLightShadowResolution: urpMainRes,
                    AdditionalLightShadowResolution: urpAddRes,
                    SoftShadows: urpSoft,
                    SoftShadowQuality: urpSoftQuality,
                    ShadowmaskMode: shadowmaskMode,
                    IsOriginalData: true)
                {
                    ShadowsEnabled = activeQuality == null || activeQuality.shadows != 0
                };
            }

            if (cameraData.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition && cameraData.HdrpSettings is { } hdrpFrame)
            {
                var volShadow = cameraData.HdrpVolumes?.DefaultProfile?.ShadowSettings;
                bool hasOriginalHdrp = activeQuality != null
                    || volShadow is { HasAnyOverride: true };
                int cascades = volShadow?.CascadeShadowSplitCount ?? 4;
                if (cascades < 1) cascades = 1;
                if (cascades > 4) cascades = 4;
                float s0 = volShadow?.CascadeShadowSplit0 ?? (cascades == 2 ? 0.25f : 0.067f);
                float s1 = volShadow?.CascadeShadowSplit1 ?? 0.2f;
                float s2 = volShadow?.CascadeShadowSplit2 ?? 0.467f;
                int softQ = 1;
                if (cameraData.ShaderVectors != null
                    && cameraData.ShaderVectors.TryGetValue("_HdrpShadowFilterParams", out var fp)
                    && fp.W > 0.5f)
                {
                    softQ = (int)MathF.Round(fp.X);
                }
                return new Scene3DShadowSettingsInfo(
                    ShadowDistance: volShadow?.MaxShadowDistance ?? activeQuality?.shadowDistance ?? 150f,
                    CascadeCount: cascades,
                    Cascade2Split: s0,
                    Cascade4Split: new System.Numerics.Vector3(s0, s1, s2),
                    CascadeBorder: volShadow?.CascadeShadowBorder0 ?? 0.1f,
                    MainLightShadowResolution: hdrpFrame.ResolveDirectionalShadowResolution(2),
                    AdditionalLightShadowResolution: hdrpFrame.ResolvePunctualShadowResolution(1),
                    SoftShadows: activeQuality == null || activeQuality.shadows >= 2,
                    SoftShadowQuality: softQ,
                    ShadowmaskMode: shadowmaskMode,
                    IsOriginalData: hasOriginalHdrp)
                {
                    ShadowsEnabled = activeQuality == null || activeQuality.shadows != 0
                };
            }

            if (activeQuality != null)
            {
                int res = MapQualityShadowResolution(activeQuality.shadowResolution);
                int cascades = activeQuality.shadowCascades <= 0 ? 1 : activeQuality.shadowCascades;
                return new Scene3DShadowSettingsInfo(
                    ShadowDistance: activeQuality.shadowDistance > 0f && float.IsFinite(activeQuality.shadowDistance) ? activeQuality.shadowDistance : 150f,
                    CascadeCount: cascades,
                    Cascade2Split: float.IsFinite(activeQuality.shadowCascade2Split) ? activeQuality.shadowCascade2Split : 0.33333334f,
                    Cascade4Split: new System.Numerics.Vector3(activeQuality.shadowCascade4Split.X, activeQuality.shadowCascade4Split.Y, activeQuality.shadowCascade4Split.Z),
                    CascadeBorder: 0.1f,
                    MainLightShadowResolution: res,
                    AdditionalLightShadowResolution: res,
                    SoftShadows: activeQuality.shadows >= 2,
                    SoftShadowQuality: activeQuality.shadows,
                    ShadowmaskMode: shadowmaskMode,
                    IsOriginalData: true)
                {
                    ShadowsEnabled = activeQuality.shadows != 0
                };
            }

            return null;
        }
        finally
        {
            if (openedScopes != null)
            {
                for (int i = 0; i < openedScopes.Count; i++)
                {
                    openedScopes[i].Dispose();
                }
            }
        }
    }

    private static bool TryDecodeActiveSrpShadowSettings(
        IReadOnlyList<SerializedFile> sceneFiles,
        SerializedFile[] loadedFiles,
        SerializedFile? qualityOwnerFile,
        Scene3DEphemeralBundleScope? ggmScope,
        Func<string?, Scene3DEphemeralBundleScope?> tryOpenEphemeral,
        QualitySettingEntry? activeQuality,
        out float shadowDistance,
        out int cascadeCount,
        out float cascade2Split,
        out System.Numerics.Vector3 cascade4Split,
        out float cascadeBorder,
        out int mainRes,
        out int additionalRes,
        out bool softShadows,
        out int softShadowQuality)
    {
        shadowDistance = 50f;
        cascadeCount = 1;
        cascade2Split = 0.25f;
        cascade4Split = new System.Numerics.Vector3(0.067f, 0.2f, 0.467f);
        cascadeBorder = 0.1f;
        mainRes = 2048;
        additionalRes = 2048;
        softShadows = true;
        softShadowQuality = 0;

        static bool TryDecodePipelineObject(
            MonoBehaviour mb,
            MonoScript script,
            ref float dist,
            ref int cascades,
            ref float split2,
            ref System.Numerics.Vector3 split4,
            ref float border,
            ref int mRes,
            ref int aRes,
            ref bool soft,
            ref int softQ)
        {
            bool isUrp = string.Equals(script.m_ClassName, "UniversalRenderPipelineAsset", StringComparison.Ordinal);
            bool isLwrp = string.Equals(script.m_ClassName, "LightweightRenderPipelineAsset", StringComparison.Ordinal);
            if (!isUrp && !isLwrp) return false;
            if (mb.assetsFile?.reader == null || !mb.assetsFile.ObjectInfoDic.TryGetValue(mb.m_PathID, out var info))
            {
                return false;
            }

            using var clone = mb.assetsFile.reader.Clone();
            var reader = new ObjectReader(clone, mb.assetsFile, info);
            reader.Reset();

            if (mb.serializedType?.m_Type?.m_Nodes is { Count: > 0 }
                && TypeTreeHelper.TryReadType(mb.serializedType.m_Type, reader, out var fields, out _)
                && fields != null)
            {
                if (isUrp && LegacySrpStrippedDecoders.TryDecodeLegacyUrpPipelineAsset(fields, out var urpDict))
                {
                    dist = urpDict.ShadowDistance;
                    cascades = Math.Max(1, urpDict.CascadeCount);
                    split2 = urpDict.Cascade2Split;
                    split4 = urpDict.Cascade4Split;
                    border = urpDict.CascadeBorder;
                    mRes = urpDict.MainLightShadowmapResolution;
                    aRes = urpDict.AdditionalLightsShadowmapResolution;
                    soft = urpDict.SoftShadowsSupported;
                    softQ = urpDict.SoftShadowQuality;
                    return true;
                }
                if (isLwrp && LegacySrpStrippedDecoders.TryDecodeLwrpPipelineAsset(fields, out var lwrpDict))
                {
                    dist = lwrpDict.ShadowDistance;
                    cascades = Math.Max(1, lwrpDict.CascadeCount);
                    split2 = lwrpDict.Cascade2Split;
                    split4 = lwrpDict.Cascade4Split;
                    border = lwrpDict.CascadeBorder;
                    mRes = lwrpDict.MainLightShadowmapResolution;
                    aRes = lwrpDict.AdditionalLightsShadowmapResolution;
                    soft = lwrpDict.SoftShadowsSupported;
                    softQ = lwrpDict.SoftShadowQuality;
                    return true;
                }
            }

            reader.Reset();
            int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
            long headerEnd = reader.byteStart + reader.byteSize;
            // Skip MonoBehaviour header: m_GameObject + m_Enabled(aligned) + m_Script + m_Name(aligned).
            if (headerEnd - reader.Position < pptrSize * 2 + 8) return false;
            reader.Position += pptrSize;
            reader.Position += 4;
            reader.Position += pptrSize;
            int nameLen = reader.ReadInt32();
            if (nameLen < 0 || nameLen > headerEnd - reader.Position) return false;
            reader.Position += nameLen;
            reader.AlignStream();
            long remaining = headerEnd - reader.Position;
            if (remaining <= 0) return false;
            byte[] body = reader.ReadBytes(checked((int)remaining));

            if (isUrp && LegacySrpStrippedDecoders.TryDecodeLegacyUrpPipelineAsset(body, out var urpBin))
            {
                dist = urpBin.ShadowDistance;
                cascades = Math.Max(1, urpBin.CascadeCount);
                split2 = urpBin.Cascade2Split;
                split4 = urpBin.Cascade4Split;
                border = urpBin.CascadeBorder;
                mRes = urpBin.MainLightShadowmapResolution;
                aRes = urpBin.AdditionalLightsShadowmapResolution;
                soft = urpBin.SoftShadowsSupported;
                softQ = urpBin.SoftShadowQuality;
                return true;
            }
            string? typeHashHex = mb.serializedType?.m_OldTypeHash is { Length: > 0 } oldHash
                ? Convert.ToHexString(oldHash)
                : null;
            if (isLwrp && LegacySrpStrippedDecoders.TryDecodeLwrpPipelineAsset(body, typeHashHex, out var lwrpBin))
            {
                dist = lwrpBin.ShadowDistance;
                cascades = Math.Max(1, lwrpBin.CascadeCount);
                split2 = lwrpBin.Cascade2Split;
                split4 = lwrpBin.Cascade4Split;
                border = lwrpBin.CascadeBorder;
                mRes = lwrpBin.MainLightShadowmapResolution;
                aRes = lwrpBin.AdditionalLightsShadowmapResolution;
                soft = lwrpBin.SoftShadowsSupported;
                softQ = lwrpBin.SoftShadowQuality;
                return true;
            }
            return false;
        }

        if (activeQuality?.customRenderPipeline is { IsNull: false } crpPtr)
        {
            if (crpPtr.TryGet(out var crpObj)
                && crpObj is MonoBehaviour crpMb
                && crpMb.m_Script is { IsNull: false } crpScriptPtr
                && crpScriptPtr.TryGet(out var crpScript)
                && crpScript != null)
            {
                if (TryDecodePipelineObject(
                    crpMb, crpScript,
                    ref shadowDistance, ref cascadeCount, ref cascade2Split, ref cascade4Split,
                    ref cascadeBorder, ref mainRes, ref additionalRes, ref softShadows, ref softShadowQuality))
                {
                    return true;
                }
            }
            else if (qualityOwnerFile != null)
            {
                string? targetFileName = crpPtr.m_FileID == 0
                    ? qualityOwnerFile.fileName
                    : (crpPtr.m_FileID > 0 && qualityOwnerFile.m_Externals != null && crpPtr.m_FileID - 1 < qualityOwnerFile.m_Externals.Count
                        ? qualityOwnerFile.m_Externals[crpPtr.m_FileID - 1]?.fileName
                        : null);
                if (!string.IsNullOrWhiteSpace(targetFileName))
                {
                    static bool TryDecodeByPathId(
                        SerializedFile sf,
                        long pathId,
                        ref float dist,
                        ref int cascades,
                        ref float split2,
                        ref System.Numerics.Vector3 split4,
                        ref float border,
                        ref int mRes,
                        ref int aRes,
                        ref bool soft,
                        ref int softQ)
                    {
                        if (sf.reader == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info.classID != (int)ClassIDType.MonoBehaviour)
                        {
                            return false;
                        }
                        var scriptCache = new Dictionary<SerializedType, MonoScript?>();
                        FileReader? clonedReader = null;
                        try
                        {
                            var script = TryResolveMonoBehaviourScriptCached(sf, info, scriptCache, ref clonedReader);
                            if (script == null) return false;
                            MonoBehaviour? mb;
                            if (sf.TryGetObject(info.m_PathID, out var existing))
                            {
                                mb = existing as MonoBehaviour;
                            }
                            else
                            {
                                clonedReader ??= sf.reader.Clone();
                                mb = new MonoBehaviour(new ObjectReader(clonedReader, sf, info));
                            }
                            return mb != null && TryDecodePipelineObject(
                                mb, script,
                                ref dist, ref cascades, ref split2, ref split4,
                                ref border, ref mRes, ref aRes, ref soft, ref softQ);
                        }
                        finally
                        {
                            clonedReader?.Dispose();
                        }
                    }

                    string normalizedTarget = AssetIndexArena.NormalizeSerializedFileName(targetFileName);
                    for (int i = 0; i < loadedFiles.Length; i++)
                    {
                        var lf = loadedFiles[i];
                        if (lf == null) continue;
                        if (string.Equals(AssetIndexArena.NormalizeSerializedFileName(lf.fileName), normalizedTarget, StringComparison.OrdinalIgnoreCase)
                            && TryDecodeByPathId(lf, crpPtr.m_PathID,
                                ref shadowDistance, ref cascadeCount, ref cascade2Split, ref cascade4Split,
                                ref cascadeBorder, ref mainRes, ref additionalRes, ref softShadows, ref softShadowQuality))
                        {
                            return true;
                        }
                    }

                    var targetScope = tryOpenEphemeral(targetFileName);
                    if (targetScope != null)
                    {
                        for (int f = 0; f < targetScope.SerializedFiles.Count; f++)
                        {
                            if (TryDecodeByPathId(targetScope.SerializedFiles[f], crpPtr.m_PathID,
                                ref shadowDistance, ref cascadeCount, ref cascade2Split, ref cascade4Split,
                                ref cascadeBorder, ref mainRes, ref additionalRes, ref softShadows, ref softShadowQuality))
                            {
                                return true;
                            }
                        }
                    }
                }
            }
        }

        static bool IsPrioritySettingsFile(SerializedFile sf)
        {
            string name = sf.fileName ?? string.Empty;
            return name.Contains("globalgamemanagers", StringComparison.OrdinalIgnoreCase)
                || name.Equals("mainData", StringComparison.OrdinalIgnoreCase)
                || name.Equals("resources.assets", StringComparison.OrdinalIgnoreCase);
        }

        IEnumerable<SerializedFile> CandidateFiles()
        {
            var visited = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < sceneFiles.Count; i++)
            {
                if (sceneFiles[i] != null && visited.Add(sceneFiles[i])) yield return sceneFiles[i];
            }
            if (ggmScope != null)
            {
                for (int i = 0; i < ggmScope.SerializedFiles.Count; i++)
                {
                    if (ggmScope.SerializedFiles[i] != null && visited.Add(ggmScope.SerializedFiles[i])) yield return ggmScope.SerializedFiles[i];
                }
            }
            for (int i = 0; i < loadedFiles.Length; i++)
            {
                var lf = loadedFiles[i];
                if (lf != null && IsPrioritySettingsFile(lf) && visited.Add(lf)) yield return lf;
            }
            var ggmAssetsScope = tryOpenEphemeral("globalgamemanagers.assets");
            if (ggmAssetsScope != null)
            {
                for (int f = 0; f < ggmAssetsScope.SerializedFiles.Count; f++)
                {
                    var sf = ggmAssetsScope.SerializedFiles[f];
                    if (sf != null && visited.Add(sf)) yield return sf;
                }
            }
            if (ggmScope == null)
            {
                var fallbackGgm = tryOpenEphemeral("globalgamemanagers") ?? tryOpenEphemeral("mainData");
                if (fallbackGgm != null)
                {
                    for (int f = 0; f < fallbackGgm.SerializedFiles.Count; f++)
                    {
                        var sf = fallbackGgm.SerializedFiles[f];
                        if (sf != null && visited.Add(sf)) yield return sf;
                    }
                }
            }
            for (int i = 0; i < loadedFiles.Length; i++)
            {
                var lf = loadedFiles[i];
                if (lf != null && visited.Add(lf)) yield return lf;
            }
            var resourcesScope = tryOpenEphemeral("resources.assets");
            if (resourcesScope != null)
            {
                for (int f = 0; f < resourcesScope.SerializedFiles.Count; f++)
                {
                    var sf = resourcesScope.SerializedFiles[f];
                    if (sf != null && visited.Add(sf)) yield return sf;
                }
            }
        }

        foreach (var sf in CandidateFiles())
        {
            if (sf?.m_Objects == null || sf.reader == null) continue;
            var scriptCache = new Dictionary<SerializedType, MonoScript?>();
            FileReader? clonedReader = null;
            try
            {
                for (int i = 0; i < sf.m_Objects.Count; i++)
                {
                    var info = sf.m_Objects[i];
                    if (info == null || info.classID != (int)ClassIDType.MonoBehaviour) continue;
                    var script = TryResolveMonoBehaviourScriptCached(sf, info, scriptCache, ref clonedReader);
                    if (script == null
                        || (!string.Equals(script.m_ClassName, "UniversalRenderPipelineAsset", StringComparison.Ordinal)
                            && !string.Equals(script.m_ClassName, "LightweightRenderPipelineAsset", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    MonoBehaviour? mb;
                    if (sf.TryGetObject(info.m_PathID, out var existing))
                    {
                        mb = existing as MonoBehaviour;
                    }
                    else
                    {
                        clonedReader ??= sf.reader.Clone();
                        mb = new MonoBehaviour(new ObjectReader(clonedReader, sf, info));
                    }
                    if (mb == null) continue;

                    if (TryDecodePipelineObject(
                        mb, script,
                        ref shadowDistance, ref cascadeCount, ref cascade2Split, ref cascade4Split,
                        ref cascadeBorder, ref mainRes, ref additionalRes, ref softShadows, ref softShadowQuality))
                    {
                        return true;
                    }
                }
            }
            finally
            {
                clonedReader?.Dispose();
            }
        }

        return false;
    }

    internal static Scene3DAssetRef ResolveDirectPPtrAssetRef(
        SerializedFile? ownerSf,
        int fileId,
        long pathId)
    {
        if (ownerSf == null || pathId == 0)
        {
            return Scene3DAssetRef.Empty;
        }

        if (fileId == 0)
        {
            string normalizedOwner = NormalizeSceneFileName(ownerSf.fileName);
            string uid = AssetHandle.BuildUniqueID(ownerSf, pathId);
            return new Scene3DAssetRef(normalizedOwner, pathId, uid);
        }

        if (fileId > 0 && ownerSf.m_Externals != null && fileId - 1 < ownerSf.m_Externals.Count)
        {
            var ext = ownerSf.m_Externals[fileId - 1];
            if (ext == null)
            {
                return Scene3DAssetRef.Empty;
            }

            var assetsManager = ownerSf.assetsManager;
            if (ownerSf.GetStandaloneExternalPath(ext) is { } sibling)
            {
                string name = Path.GetFileName(sibling);
                return new Scene3DAssetRef(name, pathId, AssetHandle.BuildUniqueID(name, sibling, pathId));
            }
            var normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(ext.fileName);
            if (assetsManager != null
                && !string.IsNullOrWhiteSpace(normalizedFileName)
                && assetsManager.TryFindIndexedAssetForReference(ownerSf.originalPath, ext.pathName, normalizedFileName, pathId, out _, out _, out var uid1, out var origin1))
            {
                string sf1 = !string.IsNullOrWhiteSpace(origin1.SerializedFileName) ? origin1.SerializedFileName : normalizedFileName;
                return new Scene3DAssetRef(sf1, pathId, !string.IsNullOrWhiteSpace(uid1) ? uid1 : $"{sf1}#{pathId}");
            }

            var normalizedPathFileName = AssetIndexArena.NormalizeSerializedFileName(ext.pathName);
            if (assetsManager != null
                && !string.IsNullOrWhiteSpace(normalizedPathFileName)
                && !string.Equals(normalizedPathFileName, normalizedFileName, StringComparison.OrdinalIgnoreCase)
                && assetsManager.TryFindIndexedAssetForReference(ownerSf.originalPath, ext.pathName, normalizedPathFileName, pathId, out _, out _, out var uid2, out var origin2))
            {
                string sf2 = !string.IsNullOrWhiteSpace(origin2.SerializedFileName) ? origin2.SerializedFileName : normalizedPathFileName;
                return new Scene3DAssetRef(sf2, pathId, !string.IsNullOrWhiteSpace(uid2) ? uid2 : $"{sf2}#{pathId}");
            }

            // Also resolve against already-loaded SerializedFiles in memory (e.g., unit tests / eager loads)
            var probePtr = new PPtr<AssetStudio.Object>(fileId, pathId, ownerSf);
            if (probePtr.TryGetAssetsFile(out var resolvedSf) && resolvedSf != null)
            {
                string resolvedName = NormalizeSceneFileName(resolvedSf.fileName);
                string uid = AssetHandle.BuildUniqueID(resolvedSf, pathId);
                return new Scene3DAssetRef(resolvedName, pathId, uid);
            }

            if (UnityPlayerScope.HasPlayer(ownerSf.originalPath)) return Scene3DAssetRef.Empty;
            string fallbackName = !string.IsNullOrWhiteSpace(normalizedFileName)
                ? normalizedFileName
                : normalizedPathFileName;
            if (!string.IsNullOrWhiteSpace(fallbackName))
            {
                return new Scene3DAssetRef(fallbackName, pathId, $"{fallbackName}#{pathId}");
            }
        }

        return Scene3DAssetRef.Empty;
    }

    internal static System.Numerics.Vector4 SanitizeLightmapScaleOffset(AssetStudio.Vector4 v)
    {
        float x = float.IsFinite(v.X) ? v.X : 1f;
        float y = float.IsFinite(v.Y) ? v.Y : 1f;
        float z = float.IsFinite(v.Z) ? v.Z : 0f;
        float w = float.IsFinite(v.W) ? v.W : 0f;
        return new System.Numerics.Vector4(x, y, z, w);
    }

    internal static string NormalizeSceneFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }
        var normalized = AssetIndexArena.NormalizeSerializedFileName(fileName);
        return !string.IsNullOrWhiteSpace(normalized) ? normalized : fileName.Trim();
    }

    private static bool LightSourceFileMatches(string? lightFileName, string normalizedTargetFileName)
    {
        if (string.IsNullOrWhiteSpace(normalizedTargetFileName))
        {
            return true;
        }
        string normalizedLightFile = NormalizeSceneFileName(lightFileName);
        return string.Equals(normalizedLightFile, normalizedTargetFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static int GetLightPriorityRank(Scene3DLightInfo light)
    {
        if (light.IsEnabled && light.IsSun) return -1;
        if (light.IsEnabled && light.Kind == LightType.Directional) return 0;
        if (light.IsEnabled) return 1;
        if (light.Kind == LightType.Directional) return 2;
        return 3;
    }

    private static float ComputeDirectionalLightScore(Scene3DLightInfo light)
    {
        var c = light.EffectiveColorRgb;
        float luminance = 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;
        return MathF.Max(0f, light.Intensity) * luminance;
    }

    private static System.Numerics.Vector3 ResolveSurfaceToLightDirection(
        System.Numerics.Vector3 lightForwardDirRH,
        System.Numerics.Vector3 fallback)
    {
        var toLight = -lightForwardDirRH;
        float lenSq = toLight.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq <= 1e-8f)
        {
            return fallback;
        }
        return toLight / MathF.Sqrt(lenSq);
    }

    private static System.Numerics.Vector3 ComputeOppositeFillDirection(System.Numerics.Vector3 keyDir)
    {
        var opp = new System.Numerics.Vector3(
            -keyDir.X,
            Math.Clamp(-keyDir.Y * 0.25f + 0.45f, 0.2f, 0.85f),
            -keyDir.Z);
        float lenSq = opp.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq <= 1e-6f)
        {
            return StudioFillLightDirection;
        }
        return opp / MathF.Sqrt(lenSq);
    }

    private static readonly string[] AuxiliaryNameMarkers =
    [
        "occlude", "ocllude", "occlusion", "navmesh", "minimap", "shadowonly", "shadow_proxy",
        "shadowproxy", "trigger", "volume", "collision", "collider", "hit_", "_hit", "blockout",
        "portal", "invisiblewall", "inviswall", "lightprobe", "reflectionprobe"
    ];

    internal static readonly string[] MaterialColorPropertyNames =
    [
        "_BaseColor", "_Color", "_MainColor", "_AlbedoColor", "_DiffuseColor", "_Diffuse_Color",
        "_MainDiffuse", "_MainCol", "_UnlitColor", "_Base_Custom_Color", "_MainTextureColor",
        "_ColorMainTexture", "_AlbedoTint", "_TintColor", "_Tint"
    ];

    internal static readonly string[] CustomDiffuseTextureSlotOrder =
    [
        "_Tex_Color", "_Base_MainTex", "_MainTexture", "_BaseTexture", "_Base_Texture",
        "_UnlitColorMap", "_ColorTex", "_ColorMap", "_BaseColorMap0", "_Layer0Albedo",
        "_Splat0", "_Splat1Albedo", "_LeafTex", "_LeavesMap", "_LeavesTex",
        "_FoliageMap", "_FoliageTex", "_BarkTex"
    ];

    internal static readonly string[] NormalTextureSlotOrder =
    [
        "_BumpMap", "_NormalMap", "_NormalMap0", "_DetailNormalMap", "_RockDetailNormal",
        "_Tex_NormalMap", "_Base_Normal", "_Normal0", "_WaterNormalMap", "_WaveNormalMap",
        "_Normal", "_NormalTex", "_normalTexture", "_NORMAL_TEX", "_Bump", "_BumpTex",
        "_NrmMap", "_NrmTex", "_Nrm", "Normal", "normal"
    ];

    internal static readonly string[] HdrpMaskTextureSlotOrder =
    [
        "_MaskMap", "_MaskMap0", "_Mask0"
    ];

    internal static readonly string[] GltfMetallicRoughnessSlotOrder =
    [
        "_MetallicRoughnessMap", "_ORMMap", "_ARMMap", "_RMAOMap"
    ];

    internal static readonly string[] UnityMetallicGlossSlotOrder =
    [
        "_MetallicGlossMap", "_MetallicMap", "_MetalnessMap", "_SpecGlossMap", "_SpecularColorMap", "_SpecularMap"
    ];

    internal static readonly string[] OcclusionTextureSlotOrder =
    [
        "_OcclusionMap", "_AOMap", "_AmbientOcclusionMap", "_Occlusion", "_AO"
    ];

    internal static readonly string[] EmissionTextureSlotOrder =
    [
        "_EmissionMap", "_EmissiveColorMap", "_EmissiveMap", "_Emissive_Tex", "_EmissiveTex",
        "_EmissionTex", "_Emission2ndMap", "_GlowMap", "_GlowTex"
    ];

    private sealed record UniqueMeshKey(Mesh Mesh, int FirstSubMesh, int SubMeshCount);
    private sealed record SpriteMeshKey(Sprite Sprite, bool FlipX, bool FlipY);

    private static readonly SearchValues<string> AuxiliaryNameSearchValues =
        SearchValues.Create(AuxiliaryNameMarkers, StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<string> AuxiliaryMaterialSearchValues =
        SearchValues.Create(["occlude", "collider", "invisible"], StringComparison.OrdinalIgnoreCase);

    private static readonly string[] UnityLayerNames = CreateUnityLayerNames();

    private static string[] CreateUnityLayerNames()
    {
        var names = new string[32];
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = i switch
            {
                0 => "Default",
                1 => "TransparentFX",
                2 => "Ignore Raycast",
                4 => "Water",
                5 => "UI",
                _ => $"Layer {i}"
            };
        }
        return names;
    }

    public static string GetUnityLayerName(int layer) =>
        (uint)layer < (uint)UnityLayerNames.Length
            ? UnityLayerNames[layer]
            : $"Layer {layer}";

    public static Scene3DPreviewSnapshot BuildFromSerializedFiles(
        IReadOnlyList<SerializedFile> files,
        string? sceneTitle = null)
        => BuildFromSerializedFiles(files, sceneTitle, null);

    internal static Scene3DPreviewSnapshot BuildFromSerializedFiles(
        IReadOnlyList<SerializedFile> files,
        string? sceneTitle,
        UrpVolumeContext? urpVolumeContext)
    {
        ArgumentNullException.ThrowIfNull(files);
        var gameObjects = files
            .SelectMany(static f => f.SnapshotObjects().OfType<GameObject>())
            .ToList();
        string title = !string.IsNullOrWhiteSpace(sceneTitle)
            ? sceneTitle!
            : (files.Count == 1 ? files[0].fileName : $"Scene ({files.Count} files)");
        return BuildFromGameObjectsCore(
            gameObjects,
            title,
            meshResolver: null,
            materialResolver: null,
            colliderMeshResolver: null,
            lodExtraction: null,
            alreadyLinked: false,
            cancellationToken: default,
            progressCallback: null,
            surfaceResolver: null,
            explicitSceneFiles: files,
            urpVolumeContext: urpVolumeContext);
    }

    public static Scene3DPreviewSnapshot BuildFromRootGameObjects(
        IReadOnlyList<GameObject> roots,
        string? sceneTitle = null,
        Func<Renderer, Mesh?>? meshResolver = null,
        Func<Renderer, Mesh, int, Material?>? materialResolver = null,
        Func<PPtr<Mesh>, Mesh?>? colliderMeshResolver = null,
        CancellationToken cancellationToken = default,
        Action<int, int, string>? progressCallback = null,
        Func<Renderer, Mesh, int, Scene3DResolvedSurface?>? surfaceResolver = null)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var collected = new List<GameObject>(Math.Max(roots.Count * 8, 64));
        var visited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<GameObject>(Math.Max(roots.Count, 64));

        for (int i = roots.Count - 1; i >= 0; i--)
        {
            var r = roots[i];
            if (r != null && visited.Add(r))
            {
                stack.Push(r);
            }
        }

        while (stack.Count > 0)
        {
            if ((collected.Count & 511) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var go = stack.Pop();
            SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
            collected.Add(go);

            var transform = ResolveTransform(go);
            if (transform?.m_Children == null) continue;
            for (int c = transform.m_Children.Length - 1; c >= 0; c--)
            {
                if (transform.m_Children[c].TryGet(out var childTr)
                    && childTr?.m_GameObject != null
                    && childTr.m_GameObject.TryGet(out var childGo)
                    && childGo != null
                    && visited.Add(childGo))
                {
                    stack.Push(childGo);
                }
            }
        }

        progressCallback?.Invoke(15, 100, $"Traversing {collected.Count:N0} objects...");
        return BuildFromGameObjectsCore(
            collected,
            sceneTitle,
            meshResolver,
            materialResolver,
            colliderMeshResolver,
            lodExtraction: null,
            alreadyLinked: true,
            cancellationToken,
            progressCallback,
            surfaceResolver);
    }

    public static Scene3DPreviewSnapshot BuildFromGameObjects(
        IReadOnlyList<GameObject> gameObjects,
        string? sceneTitle = null,
        Func<Renderer, Mesh?>? meshResolver = null,
        Func<PPtr<Mesh>, Mesh?>? colliderMeshResolver = null,
        CancellationToken cancellationToken = default)
        => BuildFromGameObjectsCore(
            gameObjects,
            sceneTitle,
            meshResolver,
            materialResolver: null,
            colliderMeshResolver,
            lodExtraction: null,
            alreadyLinked: false,
            cancellationToken,
            progressCallback: null,
            surfaceResolver: null);

    /// <summary>
    /// Extracts Unity <see cref="LODGroup"/> definitions (both enabled and disabled) and builds
    /// per-renderer <c>(LodGroupIndex, LodMask)</c> memberships for preview-only runtime LOD switching
    /// without discarding any LOD tier at load time.
    /// </summary>
    internal static Scene3DLodGroupExtractionResult ExtractSceneLodGroups(
        IReadOnlyList<GameObject> gameObjects,
        Dictionary<Transform, Matrix4x4>? worldMatrixCache = null,
        HashSet<Transform>? visitingScratch = null,
        bool traverseChildren = true,
        CancellationToken cancellationToken = default,
        Scene3DFlatTransformSolver? transformSolver = null)
    {
        if (gameObjects == null || gameObjects.Count == 0)
        {
            return Scene3DLodGroupExtractionResult.Empty;
        }

        List<Scene3DLodGroupInfo>? lodGroups = null;
        Dictionary<Renderer, (int LodGroupIndex, uint LodMask)>? byRenderer = null;
        Dictionary<(string FileName, long PathId), (int LodGroupIndex, uint LodMask)>? byRendererKey = null;
        HashSet<LODGroup>? seenLodGroups = null;
        Dictionary<Transform, Matrix4x4>? matrixCache = worldMatrixCache;
        HashSet<Transform>? visitSet = visitingScratch;

        void RegisterRenderer(
            Renderer? rend,
            (string FileName, long PathId) key,
            int groupIndex,
            uint tierBit,
            bool currentGroupEnabled)
        {
            if (rend != null)
            {
                byRenderer ??= new Dictionary<Renderer, (int, uint)>(ReferenceEqualityComparer.Instance);
                if (byRenderer.TryGetValue(rend, out var existing))
                {
                    if (existing.LodGroupIndex == groupIndex)
                    {
                        byRenderer[rend] = (groupIndex, existing.LodMask | tierBit);
                    }
                    else if (!lodGroups![existing.LodGroupIndex].Enabled && currentGroupEnabled)
                    {
                        byRenderer[rend] = (groupIndex, tierBit);
                    }
                }
                else
                {
                    byRenderer[rend] = (groupIndex, tierBit);
                }
            }

            if (key.PathId != 0)
            {
                byRendererKey ??= new Dictionary<(string, long), (int, uint)>();
                if (byRendererKey.TryGetValue(key, out var existingKey))
                {
                    if (existingKey.LodGroupIndex == groupIndex)
                    {
                        byRendererKey[key] = (groupIndex, existingKey.LodMask | tierBit);
                    }
                    else if (!lodGroups![existingKey.LodGroupIndex].Enabled && currentGroupEnabled)
                    {
                        byRendererKey[key] = (groupIndex, tierBit);
                    }
                }
                else
                {
                    byRendererKey[key] = (groupIndex, tierBit);
                }
            }
        }

        void ProcessGameObject(GameObject go)
        {
            var components = go.m_Components;
            if (components == null || components.Length == 0)
            {
                return;
            }

            if (components.Length == 1 && go.m_Transform != null && components[0].m_PathID == go.m_Transform.m_PathID)
            {
                return;
            }

            for (int c = 0; c < components.Length; c++)
            {
                var compPtr = components[c];
                if (compPtr == null || compPtr.IsNull)
                {
                    continue;
                }

                LODGroup? lodGroup = null;
                if (compPtr.TryGet(out var comp))
                {
                    lodGroup = comp as LODGroup;
                }
                else if (compPtr.m_FileID == 0 && go.assetsFile != null
                    && go.assetsFile.TryGetObject(compPtr.m_PathID, out var fallbackObj))
                {
                    lodGroup = fallbackObj as LODGroup;
                }

                if (lodGroup == null || lodGroup.m_LODs == null || lodGroup.m_LODs.Length == 0)
                {
                    continue;
                }

                seenLodGroups ??= new HashSet<LODGroup>(ReferenceEqualityComparer.Instance);
                if (!seenLodGroups.Add(lodGroup))
                {
                    continue;
                }

                int tierCount = Math.Min(lodGroup.m_LODs.Length, 32);
                var thresholds = new float[tierCount];
                bool anyRendererReferenced = false;
                for (int k = 0; k < tierCount; k++)
                {
                    var lod = lodGroup.m_LODs[k];
                    thresholds[k] = lod != null && float.IsFinite(lod.screenRelativeHeight)
                        ? MathF.Max(0f, lod.screenRelativeHeight)
                        : 0f;
                    if (!anyRendererReferenced && lod?.renderers != null)
                    {
                        for (int r = 0; r < lod.renderers.Length; r++)
                        {
                            var ptr = lod.renderers[r];
                            if (ptr != null && !ptr.IsNull)
                            {
                                anyRendererReferenced = true;
                                break;
                            }
                        }
                    }
                }

                if (!anyRendererReferenced)
                {
                    continue;
                }

                Transform? tr = ResolveTransform(go);
                Matrix4x4 worldLH;
                if (tr == null)
                {
                    worldLH = Matrix4x4.Identity;
                }
                else if (transformSolver != null)
                {
                    worldLH = transformSolver.ResolveWorldMatrixLH(tr);
                }
                else
                {
                    matrixCache ??= new Dictionary<Transform, Matrix4x4>(64, ReferenceEqualityComparer.Instance);
                    visitSet ??= new HashSet<Transform>(ReferenceEqualityComparer.Instance);
                    worldLH = ResolveWorldMatrix(tr, matrixCache, visitSet);
                }

                var localRefLH = new System.Numerics.Vector3(
                    float.IsFinite(lodGroup.m_LocalReferencePoint.X) ? lodGroup.m_LocalReferencePoint.X : 0f,
                    float.IsFinite(lodGroup.m_LocalReferencePoint.Y) ? lodGroup.m_LocalReferencePoint.Y : 0f,
                    float.IsFinite(lodGroup.m_LocalReferencePoint.Z) ? lodGroup.m_LocalReferencePoint.Z : 0f);
                var worldRefLH = System.Numerics.Vector3.Transform(localRefLH, worldLH);
                var worldRefRH = new System.Numerics.Vector3(-worldRefLH.X, worldRefLH.Y, worldRefLH.Z);

                float sx = MathF.Sqrt(worldLH.M11 * worldLH.M11 + worldLH.M12 * worldLH.M12 + worldLH.M13 * worldLH.M13);
                float sy = MathF.Sqrt(worldLH.M21 * worldLH.M21 + worldLH.M22 * worldLH.M22 + worldLH.M23 * worldLH.M23);
                float sz = MathF.Sqrt(worldLH.M31 * worldLH.M31 + worldLH.M32 * worldLH.M32 + worldLH.M33 * worldLH.M33);
                float maxScale = MathF.Max(sx, MathF.Max(sy, sz));
                if (!float.IsFinite(maxScale) || maxScale < 0f)
                {
                    maxScale = 1f;
                }

                float localSize = float.IsFinite(lodGroup.m_Size) && lodGroup.m_Size > 0f ? lodGroup.m_Size : 0f;
                float worldSize = localSize * maxScale;

                lodGroups ??= new List<Scene3DLodGroupInfo>(16);
                int groupIndex = lodGroups.Count;
                lodGroups.Add(new Scene3DLodGroupInfo(
                    WorldReferencePoint: worldRefRH,
                    WorldSize: worldSize,
                    ScreenRelativeTransitionHeights: thresholds,
                    Enabled: lodGroup.m_Enabled,
                    FadeMode: lodGroup.m_FadeMode));

                for (int k = 0; k < tierCount; k++)
                {
                    var lod = lodGroup.m_LODs[k];
                    if (lod?.renderers == null || lod.renderers.Length == 0)
                    {
                        continue;
                    }

                    uint tierBit = 1u << k;
                    for (int r = 0; r < lod.renderers.Length; r++)
                    {
                        var rendPtr = lod.renderers[r];
                        if (rendPtr == null || rendPtr.IsNull)
                        {
                            continue;
                        }

                        var rend = TryResolveLodRenderer(lodGroup, rendPtr);
                        (string FileName, long PathId) key;
                        if (rend != null && rend.m_PathID != 0)
                        {
                            key = (Scene3DLodGroupExtractionResult.NormalizeFileKey(rend.assetsFile?.fileName), rend.m_PathID);
                        }
                        else if (rendPtr.m_PathID != 0)
                        {
                            key = (ResolveLodPPtrFileKey(lodGroup.assetsFile, rendPtr.m_FileID), rendPtr.m_PathID);
                        }
                        else
                        {
                            key = default;
                        }

                        RegisterRenderer(rend, key, groupIndex, tierBit, lodGroup.m_Enabled);
                    }
                }
            }
        }

        if (!traverseChildren)
        {
            for (int i = 0; i < gameObjects.Count; i++)
            {
                if ((i & 511) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var go = gameObjects[i];
                if (go != null)
                {
                    ProcessGameObject(go);
                }
            }
        }
        else
        {
            var visited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<GameObject>(Math.Max(gameObjects.Count, 32));
            for (int i = gameObjects.Count - 1; i >= 0; i--)
            {
                var go = gameObjects[i];
                if (go != null && visited.Add(go))
                {
                    stack.Push(go);
                }
            }

            int processed = 0;
            while (stack.Count > 0)
            {
                if ((processed++ & 511) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var go = stack.Pop();
                ProcessGameObject(go);

                var tr = ResolveTransform(go);
                if (tr?.m_Children == null)
                {
                    continue;
                }

                for (int c = tr.m_Children.Length - 1; c >= 0; c--)
                {
                    var childPtr = tr.m_Children[c];
                    if (childPtr != null && !childPtr.IsNull
                        && childPtr.TryGet(out var childTr)
                        && childTr?.m_GameObject != null
                        && childTr.m_GameObject.TryGet(out var childGo)
                        && childGo != null
                        && visited.Add(childGo))
                    {
                        stack.Push(childGo);
                    }
                }
            }
        }

        if (lodGroups == null || lodGroups.Count == 0)
        {
            return Scene3DLodGroupExtractionResult.Empty;
        }

        return new Scene3DLodGroupExtractionResult(
            lodGroups,
            byRenderer ?? new Dictionary<Renderer, (int, uint)>(ReferenceEqualityComparer.Instance),
            byRendererKey ?? new Dictionary<(string, long), (int, uint)>());
    }

    private static Renderer? TryResolveLodRenderer(LODGroup lodGroup, PPtr<Renderer> rendPtr)
    {
        if (rendPtr.TryGet(out var resolved) && resolved != null)
        {
            return resolved;
        }

        if (rendPtr.m_PathID == 0)
        {
            return null;
        }

        if (rendPtr.m_FileID == 0 && lodGroup.assetsFile != null
            && lodGroup.assetsFile.TryGetObject(rendPtr.m_PathID, out var localObj)
            && localObj is Renderer localRend)
        {
            return localRend;
        }

        var manager = lodGroup.assetsFile?.assetsManager;
        if (manager != null)
        {
            var files = manager.assetsFileList;
            for (int i = 0; i < files.Count; i++)
            {
                if (files[i].TryGetObject(rendPtr.m_PathID, out var obj) && obj is Renderer found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static string ResolveLodPPtrFileKey(SerializedFile? ownerFile, int fileId)
    {
        if (ownerFile == null)
        {
            return string.Empty;
        }

        if (fileId == 0)
        {
            return Scene3DLodGroupExtractionResult.NormalizeFileKey(ownerFile.fileName);
        }

        int extIndex = fileId - 1;
        if (ownerFile.m_Externals != null && (uint)extIndex < (uint)ownerFile.m_Externals.Count)
        {
            return Scene3DLodGroupExtractionResult.NormalizeFileKey(ownerFile.m_Externals[extIndex].fileName);
        }

        return string.Empty;
    }

    /// <summary>
    /// Builds a memory-less <see cref="Scene3DPreviewSnapshot"/> directly from a persisted SQLite
    /// <see cref="CachedScene3DLayoutData"/> with ZERO bundle I/O and ZERO retained Unity
    /// <see cref="Mesh"/> or <see cref="Texture2D"/> references. Mesh geometry is subsequently streamed
    /// to OpenGL one bundle at a time via <see cref="Scene3DEphemeralBundleReader"/>.
    /// </summary>
    public static Scene3DPreviewSnapshot BuildMetadataSnapshotFromCachedLayout(
        CachedScene3DLayoutData layout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);

        var cachedMeshes = layout.UniqueMeshes;
        var uniqueMeshes = new List<Scene3DUniqueMesh>(cachedMeshes.Count);
        var meshIndexRemap = new int[cachedMeshes.Count];
        Array.Fill(meshIndexRemap, -1);

        for (int u = 0; u < cachedMeshes.Count; u++)
        {
            if ((u & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var entry = cachedMeshes[u];
            if (entry.IsColliderGeometry && entry.ColliderGeometry != null)
            {
                int newIdx = uniqueMeshes.Count;
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = newIdx,
                    Name = entry.Name,
                    ColliderGeometry = entry.ColliderGeometry,
                    LocalMin = entry.LocalMin,
                    LocalMax = entry.LocalMax
                });
                meshIndexRemap[u] = newIdx;
                continue;
            }

            if (entry.PreparedGeometry is { IsValid: true } preparedGeometry)
            {
                int newIdx = uniqueMeshes.Count;
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = newIdx,
                    Name = entry.Name,
                    PreparedGeometry = preparedGeometry,
                    LocalMin = entry.LocalMin,
                    LocalMax = entry.LocalMax
                });
                meshIndexRemap[u] = newIdx;
                continue;
            }

            if (entry.MeshPathId == 0)
            {
                continue;
            }

            int idx = uniqueMeshes.Count;
            uniqueMeshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = idx,
                Name = entry.Name,
                SourceMesh = null,
                TerrainPatch = entry.TerrainPatch,
                MeshSourceFileName = entry.MeshSourceFileName,
                MeshOriginalPath = entry.MeshOriginalPath,
                MeshPathId = entry.MeshPathId,
                FirstSubMesh = entry.FirstSubMesh,
                SubMeshCount = entry.SubMeshCount,
                LocalMin = entry.LocalMin,
                LocalMax = entry.LocalMax
            });
            meshIndexRemap[u] = idx;
        }

        var items = new List<Scene3DRenderItem>(layout.Items.Count);
        var layerCounts = new int[32];
        int rendererCount = 0;
        int colliderCount = 0;

        for (int i = 0; i < layout.Items.Count; i++)
        {
            if ((i & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var entry = layout.Items[i];
            if ((uint)entry.MeshIndex >= (uint)meshIndexRemap.Length)
            {
                continue;
            }

            int mappedIdx = meshIndexRemap[entry.MeshIndex];
            if (mappedIdx < 0)
            {
                continue;
            }

            var uMesh = uniqueMeshes[mappedIdx];
            int layer = Math.Clamp(entry.Layer, 0, 31);
            layerCounts[layer]++;

            items.Add(CreateRenderItemFromCachedEntry(items.Count, mappedIdx, layer, entry, uMesh, sourceMesh: null));

            if (entry.IsCollider) colliderCount++;
            else rendererCount++;
        }

        var uniqueTextures = new List<Scene3DTextureRef>(layout.UniqueTextures.Count);
        for (int t = 0; t < layout.UniqueTextures.Count; t++)
        {
            var ct = layout.UniqueTextures[t];
            uniqueTextures.Add(new Scene3DTextureRef(ct.TextureIndex, ct.AssetUniqueId, ct.PreserveAlpha, ct.IsNormalMap,
                ct.TerrainMeshIndex >= 0 ? meshIndexRemap[ct.TerrainMeshIndex] : -1));
        }

        var layers = new List<SceneLayerSummary>();
        for (int l = 0; l < 32; l++)
        {
            if (layerCounts[l] > 0)
            {
                layers.Add(new SceneLayerSummary(l, GetUnityLayerName(l), layerCounts[l]));
            }
        }

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = string.IsNullOrWhiteSpace(layout.SceneTitle) ? "Scene 3D Preview" : layout.SceneTitle,
            UniqueMeshes = uniqueMeshes,
            UniqueTextures = uniqueTextures,
            Items = items,
            Layers = layers,
            SceneLights = layout.SceneLights ?? Array.Empty<Scene3DLightInfo>(),
            Environment = layout.Environment,
            Lightmaps = layout.Lightmaps ?? Array.Empty<Scene3DLightmapEntry>(),
            ReflectionProbes = layout.ReflectionProbes ?? Array.Empty<Scene3DReflectionProbeInfo>(),
            LodGroups = layout.LodGroups is { Count: > 0 } ? layout.LodGroups : null,
            BoundsMin = layout.BoundsMin,
            BoundsMax = layout.BoundsMax,
            FocusBoundsMin = layout.FocusBoundsMin,
            FocusBoundsMax = layout.FocusBoundsMax,
            RendererItemCount = rendererCount,
            ColliderItemCount = colliderCount,
            SkippedLodRendererCount = layout.SkippedLodRendererCount,
            UnassignedMeshRendererCount = layout.UnassignedMeshRendererCount,
            SkippedAuxiliaryRendererCount = layout.SkippedAuxiliaryRendererCount
        };
    }

    internal static bool TrySplitAssetUniqueId(string? uniqueId, out string fileName, out long pathId)
    {
        fileName = string.Empty;
        pathId = 0;
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return false;
        }

        int hashIdx = uniqueId.LastIndexOf('#');
        if (hashIdx <= 0 || hashIdx >= uniqueId.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(uniqueId.AsSpan(hashIdx + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out pathId) || pathId == 0)
        {
            pathId = 0;
            return false;
        }

        fileName = uniqueId[..hashIdx].Trim();
        return !string.IsNullOrWhiteSpace(fileName);
    }

    private static Scene3DRenderItem CreateRenderItemFromCachedEntry(
        int index,
        int mappedMeshIndex,
        int layer,
        CachedScene3DInstanceEntry entry,
        Scene3DUniqueMesh uMesh,
        Mesh? sourceMesh)
    {
        bool hasStoredRichMaterial = entry.MaterialPathId != 0
            || !string.IsNullOrWhiteSpace(entry.MaterialName)
            || !string.IsNullOrWhiteSpace(entry.ShaderName)
            || entry.NormalTextureIndex >= 0
            || entry.MaskTextureIndex >= 0
            || entry.EmissionTextureIndex >= 0
            || entry.IsDoubleSided
            || entry.IsToon;

        bool isDoubleSided = entry.IsDoubleSided
            || (!hasStoredRichMaterial && (entry.AlphaMode == (int)MaterialPbrAlphaMode.Mask || entry.PreserveAlpha));
        var shadingMode = hasStoredRichMaterial
            ? entry.ShadingMode
            : InferCachedItemShadingMode(entry);

        return new Scene3DRenderItem
        {
            Index = index,
            MeshIndex = mappedMeshIndex,
            TerrainDataId = uMesh.TerrainDataId,
            TextureIndex = entry.TextureIndex,
            NormalTextureIndex = entry.NormalTextureIndex,
            NormalScale = float.IsFinite(entry.NormalScale) ? Math.Clamp(entry.NormalScale, 0f, 4f) : 1f,
            MaskTextureIndex = entry.MaskTextureIndex,
            MaskPackingKind = entry.MaskTextureIndex >= 0 ? entry.MaskPackingKind : 0,
            HdrpLit = entry.HdrpLit,
            EmissiveExposureWeight = float.IsFinite(entry.EmissiveExposureWeight) ? Math.Clamp(entry.EmissiveExposureWeight, 0f, 1f) : 1f,
            EmissionTextureIndex = entry.EmissionTextureIndex,
            Name = entry.Name,
            HierarchyPath = entry.HierarchyPath,
            Layer = layer,
            LayerName = GetUnityLayerName(layer),
            IsActive = entry.IsActive,
            IsCollider = entry.IsCollider,
            ColliderKind = entry.ColliderKind,
            IsTrigger = entry.IsTrigger,
            PreserveAlpha = entry.PreserveAlpha,
            Metallic = entry.Metallic,
            Roughness = entry.Roughness,
            AlphaCutoff = entry.AlphaCutoff,
            AlphaMode = entry.AlphaMode,
            IsUnlit = entry.IsUnlit,
            IsDoubleSided = isDoubleSided,
            IsToon = entry.IsToon,
            ShadingMode = shadingMode,
            EmissionColor = entry.EmissionColor,
            MaterialName = entry.MaterialName ?? string.Empty,
            ShaderName = entry.ShaderName ?? string.Empty,
            MaterialSourceFileName = entry.MaterialSourceFileName ?? string.Empty,
            MaterialAssetId = entry.MaterialAssetId,
            MaterialPathId = entry.MaterialPathId,
            MeshSourceFileName = uMesh.MeshSourceFileName,
            MeshPathId = uMesh.MeshPathId,
            SourceMesh = sourceMesh,
            ColliderGeometry = uMesh.ColliderGeometry,
            WorldMatrix = entry.WorldMatrix,
            WorldMin = entry.WorldMin,
            WorldMax = entry.WorldMax,
            Tint = entry.Tint,
            UvScaleOffset = entry.UvScaleOffset,
            CastShadows = entry.CastShadows,
            ReceiveShadows = entry.ReceiveShadows,
            LightmapIndex = entry.LightmapIndex,
            LightmapScaleOffset = entry.LightmapScaleOffset,
            DynamicLightmapIndex = entry.DynamicLightmapIndex,
            DynamicLightmapScaleOffset = entry.DynamicLightmapScaleOffset,
            ReflectionProbeUsage = entry.ReflectionProbeUsage,
            LightProbeUsage = entry.LightProbeUsage,
            StaticShadowCaster = entry.StaticShadowCaster,
            HasProbeAnchor = entry.HasProbeAnchor,
            ProbeAnchorWorldPos = entry.ProbeAnchorWorldPos,
            LightProbeVolumeOverride = entry.LightProbeVolumeOverride,
            RenderingLayerMask = entry.RenderingLayerMask,
            IsVertexColorMaterial = entry.IsVertexColorMaterial,
            LodGroupIndex = entry.LodGroupIndex,
            LodMask = entry.LodMask,
            GameObjectPathId = entry.GameObjectPathId,
            SourceFileName = entry.SourceFileName
        };
    }

    /// <summary>
    /// Rehydrates a persisted SQLite <see cref="CachedScene3DLayoutData"/> into a live GPU-ready
    /// <see cref="Scene3DPreviewSnapshot"/> by resolving ONLY the deduplicated unique meshes
    /// (skipping 50k+ GameObject/Transform/Material/LODGroup traversals).
    /// </summary>
    public static Scene3DPreviewSnapshot BuildFromCachedLayout(
        CachedScene3DLayoutData layout,
        Func<string, long, Mesh?> resolveUniqueMesh,
        CancellationToken cancellationToken = default,
        Action<int, int, string>? progressCallback = null,
        Func<string, string?, long, TerrainData?>? resolveTerrain = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(resolveUniqueMesh);

        var cachedMeshes = layout.UniqueMeshes;
        var uniqueMeshes = new List<Scene3DUniqueMesh>(cachedMeshes.Count);
        var meshIndexRemap = new int[cachedMeshes.Count];
        Array.Fill(meshIndexRemap, -1);

        int resolvedMeshCount = 0;
        var terrainData = new Dictionary<(string, string?, long), TerrainData>();
        for (int u = 0; u < cachedMeshes.Count; u++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((u & 15) == 0 && cachedMeshes.Count > 0)
            {
                progressCallback?.Invoke(
                    10 + (int)(75.0 * u / cachedMeshes.Count),
                    100,
                    $"Hydrating cached meshes ({u + 1}/{cachedMeshes.Count})...");
            }

            var entry = cachedMeshes[u];
            if (entry.IsColliderGeometry && entry.ColliderGeometry != null)
            {
                int newIdx = uniqueMeshes.Count;
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = newIdx,
                    Name = entry.Name,
                    ColliderGeometry = entry.ColliderGeometry,
                    LocalMin = entry.LocalMin,
                    LocalMax = entry.LocalMax
                });
                meshIndexRemap[u] = newIdx;
                continue;
            }

            if (entry.PreparedGeometry is { IsValid: true } preparedGeometry)
            {
                int newIdx = uniqueMeshes.Count;
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = newIdx,
                    Name = entry.Name,
                    PreparedGeometry = preparedGeometry,
                    LocalMin = entry.LocalMin,
                    LocalMax = entry.LocalMax
                });
                meshIndexRemap[u] = newIdx;
                continue;
            }

            if (entry.MeshPathId == 0)
            {
                continue;
            }

            Mesh? mesh = null;
            TerrainData? terrain = null;
            if (entry.TerrainPatch.HasValue)
            {
                var key = (entry.MeshSourceFileName, entry.MeshOriginalPath, entry.MeshPathId);
                if (!terrainData.TryGetValue(key, out terrain))
                    terrainData[key] = terrain = resolveTerrain?.Invoke(key.MeshSourceFileName, key.MeshOriginalPath, key.MeshPathId)
                        ?? throw new InvalidDataException($"Cannot hydrate TerrainData '{entry.MeshSourceFileName}#{entry.MeshPathId}'.");
            }
            else
            {
                mesh = resolveUniqueMesh(entry.MeshSourceFileName, entry.MeshPathId);
                if (mesh == null) continue;
                bool hasReadableVertexPayload = mesh.m_Vertices is { Length: > 0 }
                    || mesh.m_VertexData?.m_DataSize is { Length: > 0 }
                    || mesh.m_StreamData?.size > 0;
                bool hasRawVertexHeader = mesh.m_VertexCount > 0
                    && mesh.m_SubMeshes is { Length: > 0 }
                    && hasReadableVertexPayload;
                if (!hasRawVertexHeader)
                {
                    bool wasProcessed = mesh.IsDataProcessed;
                    mesh.EnsureProcessed();
                    bool hasVertices = mesh.m_VertexCount > 0 && mesh.m_Vertices is { Length: >= 3 };
                    if (!wasProcessed && mesh.CanReleaseProcessedData)
                    {
                        mesh.ReleaseProcessedData();
                    }

                    if (!hasVertices) continue;
                }
            }

            int idx = uniqueMeshes.Count;
            uniqueMeshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = idx,
                Name = entry.Name,
                SourceMesh = mesh,
                TerrainPatch = entry.TerrainPatch,
                SourceTerrain = terrain,
                MeshSourceFileName = entry.MeshSourceFileName,
                MeshOriginalPath = entry.MeshOriginalPath,
                MeshPathId = entry.MeshPathId,
                FirstSubMesh = entry.FirstSubMesh,
                SubMeshCount = entry.SubMeshCount,
                LocalMin = entry.LocalMin,
                LocalMax = entry.LocalMax
            });
            meshIndexRemap[u] = idx;
            resolvedMeshCount++;
        }

        progressCallback?.Invoke(90, 100, $"Assembling {layout.Items.Count:N0} cached instances...");
        var items = new List<Scene3DRenderItem>(layout.Items.Count);
        var layerCounts = new int[32];
        int rendererCount = 0;
        int colliderCount = 0;

        for (int i = 0; i < layout.Items.Count; i++)
        {
            if ((i & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var entry = layout.Items[i];
            if ((uint)entry.MeshIndex >= (uint)meshIndexRemap.Length)
            {
                continue;
            }

            int mappedIdx = meshIndexRemap[entry.MeshIndex];
            if (mappedIdx < 0)
            {
                continue;
            }

            var uMesh = uniqueMeshes[mappedIdx];
            int layer = Math.Clamp(entry.Layer, 0, 31);
            layerCounts[layer]++;

            items.Add(CreateRenderItemFromCachedEntry(items.Count, mappedIdx, layer, entry, uMesh, sourceMesh: uMesh.SourceMesh));

            if (entry.IsCollider) colliderCount++;
            else rendererCount++;
        }

        var uniqueTextures = new List<Scene3DTextureRef>(layout.UniqueTextures.Count);
        for (int t = 0; t < layout.UniqueTextures.Count; t++)
        {
            var ct = layout.UniqueTextures[t];
            uniqueTextures.Add(new Scene3DTextureRef(ct.TextureIndex, ct.AssetUniqueId, ct.PreserveAlpha, ct.IsNormalMap,
                ct.TerrainMeshIndex >= 0 ? meshIndexRemap[ct.TerrainMeshIndex] : -1));
        }

        var layers = new List<SceneLayerSummary>();
        for (int l = 0; l < 32; l++)
        {
            if (layerCounts[l] > 0)
            {
                layers.Add(new SceneLayerSummary(l, GetUnityLayerName(l), layerCounts[l]));
            }
        }

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = string.IsNullOrWhiteSpace(layout.SceneTitle) ? "Scene 3D Preview" : layout.SceneTitle,
            UniqueMeshes = uniqueMeshes,
            UniqueTextures = uniqueTextures,
            Items = items,
            Layers = layers,
            SceneLights = layout.SceneLights ?? Array.Empty<Scene3DLightInfo>(),
            Environment = layout.Environment,
            Lightmaps = layout.Lightmaps ?? Array.Empty<Scene3DLightmapEntry>(),
            ReflectionProbes = layout.ReflectionProbes ?? Array.Empty<Scene3DReflectionProbeInfo>(),
            LodGroups = layout.LodGroups is { Count: > 0 } ? layout.LodGroups : null,
            BoundsMin = layout.BoundsMin,
            BoundsMax = layout.BoundsMax,
            FocusBoundsMin = layout.FocusBoundsMin,
            FocusBoundsMax = layout.FocusBoundsMax,
            RendererItemCount = rendererCount,
            ColliderItemCount = colliderCount,
            SkippedLodRendererCount = layout.SkippedLodRendererCount,
            UnassignedMeshRendererCount = layout.UnassignedMeshRendererCount,
            SkippedAuxiliaryRendererCount = layout.SkippedAuxiliaryRendererCount
        };
    }

    internal static bool HasUnassignedMesh(GameObject go, Renderer renderer) => renderer switch
    {
        SkinnedMeshRenderer skinned => skinned.m_Mesh is { m_FileID: 0, m_PathID: 0 },
        MeshRenderer => go.m_MeshFilter?.m_Mesh is { m_FileID: 0, m_PathID: 0 },
        _ => false
    };

    private static Scene3DPreviewSnapshot BuildFromGameObjectsCore(
        IReadOnlyList<GameObject> gameObjects,
        string? sceneTitle,
        Func<Renderer, Mesh?>? meshResolver,
        Func<Renderer, Mesh, int, Material?>? materialResolver,
        Func<PPtr<Mesh>, Mesh?>? colliderMeshResolver,
        Scene3DLodGroupExtractionResult? lodExtraction,
        bool alreadyLinked,
        CancellationToken cancellationToken,
        Action<int, int, string>? progressCallback,
        Func<Renderer, Mesh, int, Scene3DResolvedSurface?>? surfaceResolver,
        IEnumerable<SerializedFile>? explicitSceneFiles = null,
        UrpVolumeContext? urpVolumeContext = null)
    {
        ArgumentNullException.ThrowIfNull(gameObjects);
        var uniqueMeshes = new List<Scene3DUniqueMesh>(256);
        var meshKeyToIndex = new Dictionary<UniqueMeshKey, int>(256);
        var spriteMeshKeyToIndex = new Dictionary<SpriteMeshKey, int>(128);
        var terrainGeometry = new Scene3DTerrainGeometry();
        var uniqueTextures = new List<Scene3DTextureRef>(128);
        var textureKeyToIndex = new Dictionary<(string AssetId, bool PreserveAlpha, bool IsNormalMap, bool IsObjectSpaceNormal), int>();
        var directTexturesByIndex = new Dictionary<int, Texture2D>();
        var items = new List<Scene3DRenderItem>(Math.Max(64, gameObjects.Count / 3));
        var transformSolver = new Scene3DFlatTransformSolver(Math.Max(64, gameObjects.Count / 2));
        var materialColorCache = new Dictionary<Material, System.Numerics.Vector4>(128, ReferenceEqualityComparer.Instance);
        var stringPool = new Scene3DStringPool(256);
        var layerCounts = new int[32];
        var collectedLights = new List<Scene3DLightInfo>(32);
        var collectedProbes = new List<Scene3DReflectionProbeInfo>(8);
        var collectedLppvs = new List<Scene3DLightProbeProxyVolumeInfo>();
        var collectedParticleSystems = new List<Scene3DAssetRef>();
        var collectedTrailAndLines = new List<Scene3DAssetRef>();
        var collectedCanvases = new List<Scene3DAssetRef>();
        var collectedUiDocuments = new List<Scene3DAssetRef>();
        var terrainColliderInfos = new List<Scene3DTerrainColliderInfo>();
        var pendingTerrains = new List<(Scene3DTerrainPlacement Placement, TerrainData Data, Scene3DResolvedSurface? Surface, Terrain Tile)>();
        var seenSceneFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        if (explicitSceneFiles != null)
        {
            foreach (var sf in explicitSceneFiles)
            {
                if (sf != null) seenSceneFiles.Add(sf);
            }
        }

        lodExtraction ??= ExtractSceneLodGroups(
            gameObjects,
            worldMatrixCache: null,
            visitingScratch: null,
            traverseChildren: false,
            cancellationToken: cancellationToken,
            transformSolver: transformSolver);


        int InternTexture(
            string? assetUniqueId,
            bool preserveAlpha,
            Texture2D? directTexture,
            bool isNormalMap = false,
            MaterialSamplerSettings? sampler = null,
            NormalMapDescriptor? normalDescriptor = null)
        {
            var effectiveId = assetUniqueId;
            if (string.IsNullOrWhiteSpace(effectiveId) && directTexture?.assetsFile != null)
            {
                effectiveId = AssetHandle.BuildUniqueID(directTexture.assetsFile, directTexture.m_PathID);
            }
            if (string.IsNullOrWhiteSpace(effectiveId))
            {
                return -1;
            }

            bool isObjectSpaceNormal = isNormalMap && normalDescriptor?.Space == NormalMapSpace.ObjectSpace;
            var key = (effectiveId!, preserveAlpha, isNormalMap, isObjectSpaceNormal);
            if (!textureKeyToIndex.TryGetValue(key, out int texIdx))
            {
                texIdx = uniqueTextures.Count;
                uniqueTextures.Add(new Scene3DTextureRef(texIdx, effectiveId!, preserveAlpha, isNormalMap)
                {
                    Sampler = sampler ?? (directTexture != null ? MaterialSamplerSettings.FromTexture(directTexture) : null),
                    NormalDescriptor = normalDescriptor
                });
                textureKeyToIndex[key] = texIdx;
            }
            if (directTexture != null && !directTexturesByIndex.ContainsKey(texIdx))
            {
                directTexturesByIndex[texIdx] = directTexture;
            }
            return texIdx;
        }

        System.Numerics.Vector3 sceneMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        System.Numerics.Vector3 sceneMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool hasBounds = false;
        int rendererCount = 0;
        int colliderCount = 0;
        int skippedLodCount = 0;
        int skippedAuxCount = 0;
        int unassignedMeshRenderers = 0;
        int totalGoCount = gameObjects.Count;

        for (int goIdx = 0; goIdx < totalGoCount; goIdx++)
        {
            if ((goIdx & 511) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (progressCallback != null && totalGoCount > 0)
                {
                    int pct = 20 + (int)(70.0 * goIdx / totalGoCount);
                    progressCallback(pct, 100, $"Assembling 3D scene ({goIdx:N0}/{totalGoCount:N0} objects, {rendererCount:N0} renderers)...");
                }
            }

            var go = gameObjects[goIdx];
            if (go == null) continue;
            if (go.assetsFile != null)
            {
                seenSceneFiles.Add(go.assetsFile);
            }
            if (!alreadyLinked)
            {
                SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
            }

            // Fast pre-check: skip empty transform-only GameObjects (often 70%+ of a 50k-object scene!)
            // WITHOUT computing WorldMatrix, HierarchyPath, or EffectiveActive!
            Renderer? renderer = go.m_MeshRenderer as Renderer
                ?? (Renderer?)go.m_SkinnedMeshRenderer
                ?? go.m_SpriteRenderer;
            var components = go.m_Components;
            bool hasMultiComponents = components is { Length: > 1 };
            bool hasNonTransformSingleComponent = components is { Length: 1 }
                && (go.m_Transform == null || components[0].m_PathID != go.m_Transform.m_PathID);
            if (renderer == null && !hasMultiComponents && !hasNonTransformSingleComponent)
            {
                continue;
            }

            if (renderer == null && components != null)
            {
                for (int c = 0; c < components.Length; c++)
                {
                    if (components[c].TryGet(out var comp) && comp is Renderer r)
                    {
                        renderer = r;
                        break;
                    }
                }
            }

            // Detect colliders, lights, and reflection probes only if needed; skip GameObjects with none of them.
            List<Component>? colliders = null;
            List<AssetStudio.Object>? terrainColliderObjects = null;
            List<Light>? lights = null;
            List<ReflectionProbe>? probes = null;
            Terrain? terrain = null;
            Terrain? terrainAnyDrawMode = null;
            if (components != null && (hasMultiComponents || hasNonTransformSingleComponent))
            {
                for (int c = 0; c < components.Length; c++)
                {
                    if (!components[c].TryGet(out var comp)) continue;
                    if (comp is Terrain { IsTruncated: false } anyTerrain)
                    {
                        terrainAnyDrawMode = anyTerrain;
                        if (anyTerrain.m_DrawHeightmap) terrain = anyTerrain;
                    }
                    if (comp.type == ClassIDType.TerrainCollider)
                    {
                        terrainColliderObjects ??= new List<AssetStudio.Object>(1);
                        terrainColliderObjects.Add(comp);
                    }
                    else if (comp.type is ClassIDType.BoxCollider or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider or ClassIDType.MeshCollider)
                    {
                        colliders ??= new List<Component>(2);
                        colliders.Add(comp);
                    }
                    else if (comp is Light lightComp)
                    {
                        lights ??= new List<Light>(1);
                        lights.Add(lightComp);
                    }
                    else if (comp is ReflectionProbe probeComp)
                    {
                        probes ??= new List<ReflectionProbe>(1);
                        probes.Add(probeComp);
                    }
                    else if (comp.type == ClassIDType.ParticleSystem && comp.assetsFile != null)
                    {
                        collectedParticleSystems.Add(new Scene3DAssetRef(comp.assetsFile.fileName ?? string.Empty, comp.m_PathID, AssetHandle.BuildUniqueID(comp.assetsFile, comp.m_PathID)));
                    }
                    else if (comp.type is ClassIDType.TrailRenderer or ClassIDType.LineRenderer && comp.assetsFile != null)
                    {
                        collectedTrailAndLines.Add(new Scene3DAssetRef(comp.assetsFile.fileName ?? string.Empty, comp.m_PathID, AssetHandle.BuildUniqueID(comp.assetsFile, comp.m_PathID)));
                    }
                    else if (comp.type == ClassIDType.Canvas && comp.assetsFile != null)
                    {
                        collectedCanvases.Add(new Scene3DAssetRef(comp.assetsFile.fileName ?? string.Empty, comp.m_PathID, AssetHandle.BuildUniqueID(comp.assetsFile, comp.m_PathID)));
                    }
                    else if (comp is MonoBehaviour mb && mb.m_Script != null && !mb.m_Script.IsNull && mb.assetsFile != null
                        && mb.m_Script.TryGet(out var ms) && ms != null
                        && string.Equals(ms.m_ClassName, "UIDocument", StringComparison.Ordinal)
                        && (string.Equals(ms.m_Namespace, "UnityEngine.UIElements", StringComparison.Ordinal)
                            || string.Equals(ms.m_Namespace, "UnityEngine.Experimental.UIElements", StringComparison.Ordinal)))
                    {
                        collectedUiDocuments.Add(new Scene3DAssetRef(mb.assetsFile.fileName ?? string.Empty, mb.m_PathID, AssetHandle.BuildUniqueID(mb.assetsFile, mb.m_PathID)));
                    }
                    else if (comp.type == ClassIDType.LightProbeProxyVolume)
                    {
                        var lppvTr = ResolveTransform(go);
                        if (lppvTr == null || !transformSolver.ResolveEffectiveActive(go, lppvTr)) continue;
                        Matrix4x4 lppvWorld = transformSolver.ResolveWorldMatrixRH(lppvTr);
                        var lppvInfo = ExtractLightProbeProxyVolumeInfo(comp, lppvWorld);
                        if (lppvInfo != null)
                        {
                            collectedLppvs.Add(lppvInfo);
                        }
                    }
                }
            }

            if (renderer == null && colliders == null && terrainColliderObjects == null && lights == null && probes == null && terrain == null)
            {
                continue;
            }

            Transform? transform = ResolveTransform(go);
            Matrix4x4 world = transform != null
                ? transformSolver.ResolveWorldMatrixRH(transform)
                : Matrix4x4.Identity;
            string path = transform != null
                ? transformSolver.ResolveHierarchyPath(transform, stringPool)
                : stringPool.Intern(go.m_Name ?? "GameObject");
            bool effectiveActive = transform != null
                ? transformSolver.ResolveEffectiveActive(go, transform)
                : go.m_IsActive;
            int layer = Math.Clamp(go.m_Layer, 0, 31);
            string layerName = GetUnityLayerName(layer);
            string sourceFile = stringPool.Intern(go.assetsFile?.fileName);
            if (terrain != null && !terrain.m_TerrainData.IsNull)
            {
                try
                {
                    if (!terrain.m_TerrainData.TryGet(out var data))
                    {
                        Logger.Warning($"Skipped terrain '{path}' (PathID {terrain.m_TerrainData.m_PathID}): could not resolve TerrainData.");
                    }
                    else
                    {
                        var placement = Scene3DTerrainPlacement.Read(terrain, go, path, effectiveActive, world, terrain.assetsFile.assetsManager);
                        var surface = terrain.m_MaterialTemplate.TryGet(out var material) ? BuildResolvedSurfaceFromMaterial(material) : null;
                        pendingTerrains.Add((placement, data, surface, terrain));
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Skipped terrain '{path}' (PathID {terrain.m_TerrainData.m_PathID}): {ex.Message}");
                }
            }

            if (terrainColliderObjects != null)
            {
                for (int tci = 0; tci < terrainColliderObjects.Count; tci++)
                {
                    var tcObj = terrainColliderObjects[tci];
                    try
                    {
                        if (!Scene3DStreamingSceneAssembler.TryExtractTerrainColliderProperties(tcObj, out var tcProps))
                        {
                            continue;
                        }

                        var ownerFile = tcObj.assetsFile;
                        int tdFileId = tcProps.TerrainDataFileId;
                        long tdPathId = tcProps.TerrainDataPathId;
                        if (tdPathId == 0 && terrainAnyDrawMode != null && !terrainAnyDrawMode.m_TerrainData.IsNull)
                        {
                            ownerFile = terrainAnyDrawMode.assetsFile;
                            tdFileId = terrainAnyDrawMode.m_TerrainData.m_FileID;
                            tdPathId = terrainAnyDrawMode.m_TerrainData.m_PathID;
                        }

                        if (ownerFile == null || tdPathId == 0)
                        {
                            continue;
                        }

                        var tdPtr = new PPtr<TerrainData>(tdFileId, tdPathId, ownerFile);
                        TerrainData? td = null;
                        if (tdPtr.TryGet(out var resolvedTd))
                        {
                            td = resolvedTd;
                        }

                        var tdRefKey = ownerFile.assetsManager != null
                            ? Scene3DStreamingSceneAssembler.ResolvePPtrRef(
                                ownerFile, tdFileId, tdPathId, ownerFile.assetsManager, ClassIDType.TerrainData)
                            : default;
                        string tdSourceFile = td?.assetsFile?.fileName
                            ?? (!string.IsNullOrWhiteSpace(tdRefKey.FileName) ? tdRefKey.FileName : ownerFile.fileName);
                        string? tdOriginalPath = td?.assetsFile?.originalPath ?? tdRefKey.OriginalPath;
                        long effectiveTdPathId = td?.m_PathID ?? (tdRefKey.PathId != 0 ? tdRefKey.PathId : tdPathId);
                        if (string.IsNullOrWhiteSpace(tdSourceFile) || effectiveTdPathId == 0)
                        {
                            continue;
                        }

                        var info = Scene3DStreamingSceneAssembler.BuildTerrainColliderInfo(
                            go.m_Name ?? string.Empty,
                            path,
                            sourceFile,
                            go.m_PathID,
                            layer,
                            effectiveActive,
                            tcProps.Enabled,
                            tcProps.IsTrigger,
                            tcProps.EnableTreeColliders,
                            world,
                            stringPool.Intern(tdSourceFile),
                            stringPool.InternNullable(tdOriginalPath),
                            effectiveTdPathId,
                            td);
                        terrainColliderInfos.Add(info);
                        if (info.IsActive && info.IsEnabled && !info.IsTrigger && info.WorldMin != info.WorldMax)
                        {
                            ExpandSceneBounds(info.WorldMin, info.WorldMax, ref sceneMin, ref sceneMax, ref hasBounds);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Skipped TerrainCollider on '{path}': {ex.Message}");
                    }
                }
            }

            if (lights != null)
            {
                for (int li = 0; li < lights.Count; li++)
                {
                    collectedLights.Add(ExtractLightInfo(lights[li], go.m_Name, world, effectiveActive, ResolveDirectPPtrAssetRef));
                }
            }

            if (probes != null)
            {
                for (int pi = 0; pi < probes.Count; pi++)
                {
                    collectedProbes.Add(ExtractReflectionProbeInfo(probes[pi], go.m_Name, world, effectiveActive, ResolveDirectPPtrAssetRef, transform));
                }
            }

            if (renderer is SpriteRenderer spriteRenderer)
            {
                if (spriteRenderer.m_Sprite.TryGet(out var sprite) && sprite != null)
                {
                    int spriteLodGroupIndex = -1;
                    uint spriteLodMask = 0u;
                    if (lodExtraction.HasLodGroups)
                    {
                        lodExtraction.TryGetRendererLod(renderer, out spriteLodGroupIndex, out spriteLodMask);
                    }
                    Texture2D? spriteTexture = null;
                    string textureId = string.Empty;
                    var spriteTexturePtr = sprite.m_RD.texture;
                    if (spriteTexturePtr != null && !spriteTexturePtr.IsNull)
                    {
                        if (spriteTexturePtr.TryGet(out var resolvedTexture) && resolvedTexture != null)
                        {
                            spriteTexture = resolvedTexture;
                            textureId = AssetHandle.BuildUniqueID(resolvedTexture.assetsFile, resolvedTexture.m_PathID);
                        }
                        else
                        {
                            textureId = ResolveDirectPPtrAssetRef(
                                sprite.assetsFile,
                                spriteTexturePtr.m_FileID,
                                spriteTexturePtr.m_PathID).AssetUniqueId;
                        }
                    }

                    var spritePayload = Scene3DMeshGeometryBuilder.BuildFromSprite(
                        sprite,
                        spriteTexture,
                        spriteRenderer.m_FlipX,
                        spriteRenderer.m_FlipY);
                    if (spritePayload.IsValid)
                    {
                        var spriteKey = new SpriteMeshKey(sprite, spriteRenderer.m_FlipX, spriteRenderer.m_FlipY);
                        if (!spriteMeshKeyToIndex.TryGetValue(spriteKey, out int uniqueIdx))
                        {
                            var vertices = spritePayload.InterleavedPosNormUv;
                            var localMin = new System.Numerics.Vector3(vertices[0], vertices[1], vertices[2]);
                            var localMax = localMin;
                            for (int v = Scene3DMeshGeometryPayload.VertexFloatStride; v < vertices.Length; v += Scene3DMeshGeometryPayload.VertexFloatStride)
                            {
                                var point = new System.Numerics.Vector3(vertices[v], vertices[v + 1], vertices[v + 2]);
                                localMin = System.Numerics.Vector3.Min(localMin, point);
                                localMax = System.Numerics.Vector3.Max(localMax, point);
                            }

                            uniqueIdx = uniqueMeshes.Count;
                            uniqueMeshes.Add(new Scene3DUniqueMesh
                            {
                                MeshIndex = uniqueIdx,
                                Name = string.IsNullOrWhiteSpace(sprite.m_Name) ? $"Sprite_{uniqueIdx}" : sprite.m_Name,
                                PreparedGeometry = spritePayload,
                                MeshSourceFileName = sprite.assetsFile?.fileName ?? string.Empty,
                                MeshOriginalPath = sprite.assetsFile?.originalPath,
                                LocalMin = localMin,
                                LocalMax = localMax
                            });
                            spriteMeshKeyToIndex[spriteKey] = uniqueIdx;
                        }

                        var uMesh = uniqueMeshes[uniqueIdx];
                        TransformAabb(uMesh.LocalMin, uMesh.LocalMax, world, out var wMin, out var wMax);
                        bool isAuxiliary = !spriteRenderer.m_Enabled;
                        if (isAuxiliary)
                        {
                            skippedAuxCount++;
                        }

                        bool itemActive = effectiveActive && !isAuxiliary;
                        var color = new System.Numerics.Vector4(
                            float.IsFinite(spriteRenderer.m_Color.R) ? Math.Clamp(spriteRenderer.m_Color.R, 0f, 1f) : 1f,
                            float.IsFinite(spriteRenderer.m_Color.G) ? Math.Clamp(spriteRenderer.m_Color.G, 0f, 1f) : 1f,
                            float.IsFinite(spriteRenderer.m_Color.B) ? Math.Clamp(spriteRenderer.m_Color.B, 0f, 1f) : 1f,
                            float.IsFinite(spriteRenderer.m_Color.A) ? Math.Clamp(spriteRenderer.m_Color.A, 0f, 1f) : 1f);
                        var spriteOverrides = SceneMaterialResolver.BuildRendererInstanceOverrides(spriteRenderer, 0);
                        ExtractRendererProbeAndShadowMetadata(
                            spriteRenderer,
                            ResolveDirectPPtrAssetRef,
                            transformSolver,
                            out bool spriteStaticShadowCaster,
                            out bool spriteHasProbeAnchor,
                            out var spriteProbeAnchorWorldPos,
                            out var spriteLppvOverride);
                        int texIdx = InternTexture(textureId, preserveAlpha: true, spriteTexture);
                        items.Add(new Scene3DRenderItem
                        {
                            Index = items.Count,
                            MeshIndex = uniqueIdx,
                            TextureIndex = texIdx,
                            BaseSampler = spriteTexture != null ? MaterialSamplerSettings.FromTexture(spriteTexture) : null,
                            InstanceOverrides = spriteOverrides,
                            Name = string.IsNullOrWhiteSpace(go.m_Name) ? sprite.m_Name ?? "Sprite" : go.m_Name,
                            HierarchyPath = path,
                            Layer = layer,
                            LayerName = layerName,
                            IsActive = itemActive,
                            IsCollider = false,
                            PreserveAlpha = true,
                            AlphaMode = 2,
                            IsUnlit = true,
                            IsDoubleSided = true,
                            ShadingMode = Scene3DShadingMode.Unlit,
                            MaterialName = "Sprite",
                            MeshSourceFileName = uMesh.MeshSourceFileName,
                            MeshPathId = 0,
                            WorldMatrix = world,
                            WorldMin = wMin,
                            WorldMax = wMax,
                            Tint = itemActive ? color : new System.Numerics.Vector4(0.55f, 0.62f, 0.78f, 0.40f),
                            UvScaleOffset = new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                            CastShadows = spriteRenderer.m_CastShadows,
                            ReceiveShadows = spriteRenderer.m_ReceiveShadows,
                            LightmapIndex = spriteRenderer.m_LightmapIndex == 0xFFFF ? -1 : spriteRenderer.m_LightmapIndex,
                            LightmapScaleOffset = SanitizeLightmapScaleOffset(spriteRenderer.m_LightmapTilingOffset),
                            DynamicLightmapIndex = spriteRenderer.m_LightmapIndexDynamic == 0xFFFF ? -1 : spriteRenderer.m_LightmapIndexDynamic,
                            DynamicLightmapScaleOffset = SanitizeLightmapScaleOffset(spriteRenderer.m_LightmapTilingOffsetDynamic),
                            ReflectionProbeUsage = spriteRenderer.m_ReflectionProbeUsage,
                            LightProbeUsage = spriteRenderer.m_LightProbeUsage,
                            StaticShadowCaster = spriteStaticShadowCaster,
                            HasProbeAnchor = spriteHasProbeAnchor,
                            ProbeAnchorWorldPos = spriteProbeAnchorWorldPos,
                            LightProbeVolumeOverride = spriteLppvOverride,
                            RenderingLayerMask = spriteRenderer.m_RenderingLayerMask,
                            SortingLayerID = spriteRenderer.m_SortingLayerID,
                            SortingLayer = spriteRenderer.m_SortingLayer,
                            SortingOrder = spriteRenderer.m_SortingOrder,
                            RendererPriority = spriteRenderer.m_RendererPriority,
                            LodGroupIndex = spriteLodGroupIndex,
                            LodMask = spriteLodMask,
                            GameObjectPathId = go.m_PathID,
                            SourceFileName = sourceFile
                        });
                        if (spriteRenderer.m_CastShadows != Renderer.ShadowCastingModeShadowsOnly)
                        {
                            ExpandSceneBounds(wMin, wMax, ref sceneMin, ref sceneMax, ref hasBounds);
                        }
                        layerCounts[layer]++;
                        rendererCount++;
                    }
                }
            }
            else if (renderer != null)
            {
                if (HasUnassignedMesh(go, renderer))
                {
                    unassignedMeshRenderers++;
                    goto CollectColliders;
                }

                int rendererLodGroupIndex = -1;
                uint rendererLodMask = 0u;
                if (lodExtraction.HasLodGroups)
                {
                    lodExtraction.TryGetRendererLod(renderer, out rendererLodGroupIndex, out rendererLodMask);
                }

                bool isShadowsOnly = renderer.m_CastShadows == Renderer.ShadowCastingModeShadowsOnly;
                int lightmapIdx = renderer.m_LightmapIndex == 0xFFFF ? -1 : renderer.m_LightmapIndex;
                int dynamicLightmapIdx = renderer.m_LightmapIndexDynamic == 0xFFFF ? -1 : renderer.m_LightmapIndexDynamic;
                var lightmapSt = SanitizeLightmapScaleOffset(renderer.m_LightmapTilingOffset);
                var dynamicLightmapSt = SanitizeLightmapScaleOffset(renderer.m_LightmapTilingOffsetDynamic);
                ExtractRendererProbeAndShadowMetadata(
                    renderer,
                    ResolveDirectPPtrAssetRef,
                    transformSolver,
                    out bool rendererStaticShadowCaster,
                    out bool rendererHasProbeAnchor,
                    out var rendererProbeAnchorWorldPos,
                    out var rendererLppvOverride);

                Mesh? resolvedMesh = meshResolver?.Invoke(renderer);
                if (resolvedMesh == null)
                {
                    if (renderer is SkinnedMeshRenderer smr && smr.m_Mesh.TryGet(out var sm))
                    {
                        resolvedMesh = sm;
                    }
                    else if (go.m_MeshFilter != null && go.m_MeshFilter.m_Mesh.TryGet(out var mfMesh))
                    {
                        resolvedMesh = mfMesh;
                    }
                    else if (go.m_Components != null)
                    {
                        foreach (var compPtr in go.m_Components)
                        {
                            if (compPtr.TryGet(out var comp) && comp is MeshFilter mf && mf.m_Mesh.TryGet(out var fm))
                            {
                                resolvedMesh = fm;
                                break;
                            }
                        }
                    }
                }

                if (resolvedMesh != null)
                {
                    bool hasReadableVertexPayload = resolvedMesh.m_Vertices is { Length: > 0 }
                        || resolvedMesh.m_VertexData?.m_DataSize is { Length: > 0 }
                        || resolvedMesh.m_StreamData?.size > 0;
                    bool hasValidHeader = resolvedMesh.m_VertexCount > 0
                        && resolvedMesh.m_SubMeshes is { Length: > 0 }
                        && hasReadableVertexPayload;
                    bool needsTemporaryProcessing = !hasValidHeader;
                    if (!needsTemporaryProcessing && !resolvedMesh.IsDataProcessed)
                    {
                        var subMeshes = resolvedMesh.m_SubMeshes!;
                        for (int s = 0; s < subMeshes.Length; s++)
                        {
                            var aabb = subMeshes[s]?.localAABB;
                            if (aabb == null)
                            {
                                needsTemporaryProcessing = true;
                                break;
                            }

                            var e = aabb.m_Extent;
                            if (!float.IsFinite(e.X)
                                || !float.IsFinite(e.Y)
                                || !float.IsFinite(e.Z)
                                || (e.X * e.X + e.Y * e.Y + e.Z * e.Z) <= 1e-8f)
                            {
                                needsTemporaryProcessing = true;
                                break;
                            }
                        }
                    }

                    bool temporarilyProcessed = false;
                    if (needsTemporaryProcessing && !resolvedMesh.IsDataProcessed)
                    {
                        resolvedMesh.EnsureProcessed();
                        temporarilyProcessed = true;
                    }

                    if (needsTemporaryProcessing
                        && (resolvedMesh.m_VertexCount <= 0 || resolvedMesh.m_Vertices is not { Length: >= 3 }))
                    {
                        if (temporarilyProcessed && resolvedMesh.CanReleaseProcessedData)
                        {
                            resolvedMesh.ReleaseProcessedData();
                        }

                        goto CollectColliders;
                    }

                    try
                    {

                    int meshSubMeshTotal = resolvedMesh.m_SubMeshes is { Length: > 0 } ? resolvedMesh.m_SubMeshes.Length : 1;
                    bool isStaticBatched = false;
                    int sliceCount;
                    int baseSubMesh = 0;
                    uint[]? subsetIndices = null;

                    if (renderer.m_StaticBatchInfo is { subMeshCount: > 0 } sbi)
                    {
                        baseSubMesh = sbi.firstSubMesh;
                        sliceCount = Math.Min(sbi.subMeshCount, Math.Max(1, meshSubMeshTotal - sbi.firstSubMesh));
                        isStaticBatched = true;
                    }
                    else if (renderer.m_SubsetIndices is { Length: > 0 } subsets)
                    {
                        subsetIndices = subsets;
                        sliceCount = subsets.Length;
                        isStaticBatched = true;
                    }
                    else
                    {
                        sliceCount = meshSubMeshTotal;
                    }

                    // Static-batched Unity meshes already store vertices in world/batch-root space!
                    Matrix4x4 effectiveWorld = isStaticBatched ? Matrix4x4.Identity : world;
                    bool rendererCounted = false;

                    for (int slice = 0; slice < sliceCount; slice++)
                    {
                        int subIdx = subsetIndices != null ? (int)subsetIndices[slice] : (baseSubMesh + slice);
                        if (subIdx < 0 || subIdx >= meshSubMeshTotal)
                        {
                            continue;
                        }

                        int uniqueFirstSub = meshSubMeshTotal > 1 ? subIdx : 0;
                        int uniqueSubCount = meshSubMeshTotal > 1 ? 1 : 0;
                        var key = new UniqueMeshKey(resolvedMesh, uniqueFirstSub, uniqueSubCount);
                        if (!meshKeyToIndex.TryGetValue(key, out int uniqueIdx))
                        {
                            ComputeLocalBoundsForSubMeshes(resolvedMesh, uniqueFirstSub, uniqueSubCount, out var localMin, out var localMax);
                            uniqueIdx = uniqueMeshes.Count;
                            uniqueMeshes.Add(new Scene3DUniqueMesh
                            {
                                MeshIndex = uniqueIdx,
                                Name = stringPool.Intern(string.IsNullOrWhiteSpace(resolvedMesh.m_Name) ? $"Mesh_{uniqueIdx}" : resolvedMesh.m_Name),
                                SourceMesh = resolvedMesh,
                                MeshSourceFileName = stringPool.Intern(resolvedMesh.assetsFile?.fileName),
                                MeshOriginalPath = stringPool.InternNullable(resolvedMesh.assetsFile?.originalPath),
                                MeshPathId = resolvedMesh.m_PathID,
                                FirstSubMesh = uniqueFirstSub,
                                SubMeshCount = uniqueSubCount,
                                LocalMin = localMin,
                                LocalMax = localMax
                            });
                            meshKeyToIndex[key] = uniqueIdx;
                        }

                        var uMesh = uniqueMeshes[uniqueIdx];
                        TransformAabb(uMesh.LocalMin, uMesh.LocalMax, effectiveWorld, out var wMin, out var wMax);

                        // Reuse the existing preview material/texture surface resolver when provided,
                        // otherwise extract color + direct main texture + UV scale/offset from Material.
                        int matSlot = renderer.GetMaterialSlotForSubMesh(subIdx);
                        if (matSlot < 0) matSlot = slice;
                        var surface = surfaceResolver?.Invoke(renderer, resolvedMesh, matSlot);
                        Material? fallbackMat = null;
                        if (surface == null)
                        {
                            fallbackMat = materialResolver?.Invoke(renderer, resolvedMesh, matSlot)
                                ?? renderer.GetMaterialAtSlot(matSlot)
                                ?? TryResolveDirectMaterial(renderer, matSlot);
                            surface = BuildDefaultSurfaceFromMaterial(fallbackMat, materialColorCache);
                        }

                        bool isAuxiliary = !renderer.m_Enabled || (!isShadowsOnly && IsLikelyAuxiliaryHelper(go.m_Name, path, surface.MaterialName));
                        if (isAuxiliary || isShadowsOnly)
                        {
                            if (!rendererCounted) skippedAuxCount++;
                        }

                        bool itemActive = effectiveActive && !isAuxiliary;
                        var instanceOverrides = surface.InstanceOverrides ?? SceneMaterialResolver.BuildRendererInstanceOverrides(renderer, matSlot);
                        int texIdx = InternTexture(surface.TextureAssetId, surface.PreserveAlpha, surface.DirectTexture, isNormalMap: false, surface.BaseSampler);
                        int normalTexIdx = InternTexture(surface.NormalTextureAssetId, preserveAlpha: true, surface.DirectNormalTexture, isNormalMap: true, surface.NormalSampler, surface.NormalMapDescriptor);
                        int maskTexIdx = InternTexture(surface.MaskTextureAssetId, preserveAlpha: true, surface.DirectMaskTexture, isNormalMap: false, surface.MaskSampler);
                        int emissionTexIdx = InternTexture(surface.EmissionTextureAssetId, preserveAlpha: false, surface.DirectEmissionTexture, isNormalMap: false, surface.EmissionSampler);
                        int detailAlbedoTexIdx = InternTexture(surface.DetailAlbedoTextureAssetId, preserveAlpha: false, surface.DirectDetailAlbedoTexture, isNormalMap: false, surface.DetailAlbedoSampler);
                        int detailNormalTexIdx = InternTexture(surface.DetailNormalTextureAssetId, preserveAlpha: true, surface.DirectDetailNormalTexture, isNormalMap: true, surface.DetailNormalSampler, surface.DetailNormalMapDescriptor);
                        int heightTexIdx = InternTexture(surface.HeightTextureAssetId, preserveAlpha: false, surface.DirectHeightTexture, isNormalMap: false, surface.HeightSampler);

                        var tint = itemActive
                            ? surface.BaseColor
                            : new System.Numerics.Vector4(0.55f, 0.62f, 0.78f, 0.40f);
                        if (itemActive && texIdx >= 0 && tint.X < 0.08f && tint.Y < 0.08f && tint.Z < 0.08f)
                        {
                            // Prevent dark uninitialized material colors from blacking out a valid diffuse texture.
                            tint = new System.Numerics.Vector4(1f, 1f, 1f, tint.W);
                        }

                        var shadingMode = surface.IsUnlit
                            ? Scene3DShadingMode.Unlit
                            : (surface.IsToon ? Scene3DShadingMode.ToonApproximation : surface.ShadingMode);

                        items.Add(new Scene3DRenderItem
                        {
                            Index = items.Count,
                            MeshIndex = uniqueIdx,
                            TextureIndex = texIdx,
                            NormalTextureIndex = normalTexIdx,
                            NormalScale = float.IsFinite(surface.NormalScale) ? Math.Clamp(surface.NormalScale, 0f, 4f) : 1f,
                            OcclusionStrength = surface.OcclusionStrength,
                            MaskTextureIndex = maskTexIdx,
                            MaskPackingKind = maskTexIdx >= 0 ? surface.MaskPackingKind : 0,
                            HdrpLit = surface.HdrpLit?.ResolveMaps(map => map with
                            {
                                TextureIndex = InternTexture(map.AssetId, true, map.Texture),
                                Texture = null
                            }),
                            ReconstructedMaterial = surface.ReconstructedMaterial,
                            EmissionTextureIndex = emissionTexIdx,
                            DetailAlbedoTextureIndex = detailAlbedoTexIdx,
                            DetailNormalTextureIndex = detailNormalTexIdx,
                            HeightTextureIndex = heightTexIdx,
                            BaseSampler = surface.BaseSampler,
                            NormalSampler = surface.NormalSampler,
                            MaskSampler = surface.MaskSampler,
                            EmissionSampler = surface.EmissionSampler,
                            DetailAlbedoSampler = surface.DetailAlbedoSampler,
                            DetailNormalSampler = surface.DetailNormalSampler,
                            HeightSampler = surface.HeightSampler,
                            NormalMapDescriptor = surface.NormalMapDescriptor,
                            DetailNormalMapDescriptor = surface.DetailNormalMapDescriptor,
                            MaskPackedLayout = surface.MaskPackedLayout,
                            NormalUvScaleOffset = surface.NormalUvScaleOffset,
                            MaskUvScaleOffset = surface.MaskUvScaleOffset,
                            EmissionUvScaleOffset = surface.EmissionUvScaleOffset,
                            DetailUvScaleOffset = surface.DetailUvScaleOffset,
                            HeightUvScaleOffset = surface.HeightUvScaleOffset,
                            BaseUvChannel = surface.BaseUvChannel,
                            DetailUvChannel = surface.DetailUvChannel,
                            SmoothnessFromAlbedoAlpha = surface.SmoothnessFromAlbedoAlpha,
                            MetallicRemap = surface.MetallicRemap,
                            AoRemap = surface.AoRemap,
                            SmoothnessRemap = surface.SmoothnessRemap,
                            IsSpecularWorkflow = surface.IsSpecularWorkflow,
                            SpecularColor = surface.SpecularColor,
                            DetailAlbedoScale = surface.DetailAlbedoScale,
                            DetailNormalScale = surface.DetailNormalScale,
                            HeightScale = surface.HeightScale,
                            ParallaxScale = surface.ParallaxScale,
                            ClearCoat = surface.ClearCoat,
                            ClearCoatRoughness = surface.ClearCoatRoughness,
                            Anisotropy = surface.Anisotropy,
                            Transmission = surface.Transmission,
                            Ior = surface.Ior,
                            SubsurfaceMask = surface.SubsurfaceMask,
                            SubsurfaceColor = surface.SubsurfaceColor,
                            EmissiveExposureWeight = surface.EmissiveExposureWeight,
                            InstanceOverrides = instanceOverrides,
                            Name = stringPool.Intern(string.IsNullOrWhiteSpace(go.m_Name) ? resolvedMesh.m_Name : go.m_Name),
                            HierarchyPath = path,
                            Layer = layer,
                            LayerName = layerName,
                            IsActive = itemActive,
                            IsCollider = false,
                            PreserveAlpha = surface.PreserveAlpha,
                            Metallic = surface.Metallic,
                            Roughness = surface.Roughness,
                            AlphaCutoff = surface.AlphaCutoff,
                            AlphaMode = surface.AlphaMode,
                            IsUnlit = surface.IsUnlit,
                            IsDoubleSided = surface.IsDoubleSided,
                            IsToon = surface.IsToon,
                            ShadingMode = shadingMode,
                            EmissionColor = surface.EmissionColor,
                            MaterialName = stringPool.Intern(surface.MaterialName),
                            ShaderName = stringPool.Intern(surface.ShaderName),
                            MaterialSourceFileName = stringPool.Intern(surface.MaterialSourceFileName),
                            MaterialAssetId = stringPool.Intern(surface.MaterialAssetId),
                            MaterialPathId = surface.MaterialPathId,
                            MeshSourceFileName = uMesh.MeshSourceFileName,
                            MeshPathId = uMesh.MeshPathId,
                            SourceMesh = resolvedMesh,
                            WorldMatrix = effectiveWorld,
                            WorldMin = wMin,
                            WorldMax = wMax,
                            Tint = tint,
                            UvScaleOffset = surface.UvScaleOffset,
                            CastShadows = renderer.m_CastShadows,
                            ReceiveShadows = renderer.m_ReceiveShadows,
                            LightmapIndex = lightmapIdx,
                            LightmapScaleOffset = lightmapSt,
                            DynamicLightmapIndex = dynamicLightmapIdx,
                            DynamicLightmapScaleOffset = dynamicLightmapSt,
                            ReflectionProbeUsage = renderer.m_ReflectionProbeUsage,
                            LightProbeUsage = renderer.m_LightProbeUsage,
                            StaticShadowCaster = rendererStaticShadowCaster,
                            HasProbeAnchor = rendererHasProbeAnchor,
                            ProbeAnchorWorldPos = rendererProbeAnchorWorldPos,
                            LightProbeVolumeOverride = rendererLppvOverride,
                            RenderingLayerMask = renderer.m_RenderingLayerMask,
                            SortingLayerID = renderer.m_SortingLayerID,
                            SortingLayer = renderer.m_SortingLayer,
                            SortingOrder = renderer.m_SortingOrder,
                            RendererPriority = renderer.m_RendererPriority,
                            IsVertexColorMaterial = surface.IsVertexColorMaterial,
                            LodGroupIndex = rendererLodGroupIndex,
                            LodMask = rendererLodMask,
                            GameObjectPathId = go.m_PathID,
                            SourceFileName = sourceFile
                        });
                        if (!isShadowsOnly)
                        {
                            ExpandSceneBounds(wMin, wMax, ref sceneMin, ref sceneMax, ref hasBounds);
                        }
                        layerCounts[layer]++;
                        rendererCount++;
                        rendererCounted = true;
                    }
                    }
                    finally
                    {
                        if (temporarilyProcessed && resolvedMesh.CanReleaseProcessedData)
                        {
                            resolvedMesh.ReleaseProcessedData();
                        }
                    }
                }
            }

        CollectColliders:
            if (colliders != null)
            {
                for (int ci = 0; ci < colliders.Count; ci++)
                {
                    var comp = colliders[ci];
                    var colGeom = ColliderMeshConverter.TryBuildColliderMesh(comp, go.m_Name ?? string.Empty, meshResolver: colliderMeshResolver);
                    if (colGeom == null || colGeom.Positions.Length == 0 || colGeom.TriangleIndices.Length < 3)
                    {
                        continue;
                    }

                    ComputeLocalBoundsFromPoints(colGeom.Positions, out var clMin, out var clMax);
                    int colMeshIdx = uniqueMeshes.Count;
                    uniqueMeshes.Add(new Scene3DUniqueMesh
                    {
                        MeshIndex = colMeshIdx,
                        Name = $"{go.m_Name}_{colGeom.ColliderKind}",
                        ColliderGeometry = colGeom,
                        LocalMin = clMin,
                        LocalMax = clMax
                    });

                    TransformAabb(clMin, clMax, world, out var cMin, out var cMax);
                    var colTint = colGeom.IsTrigger
                        ? new System.Numerics.Vector4(1.0f, 0.68f, 0.15f, 0.42f)
                        : new System.Numerics.Vector4(0.18f, 0.92f, 0.35f, 0.42f);

                    items.Add(new Scene3DRenderItem
                    {
                        Index = items.Count,
                        MeshIndex = colMeshIdx,
                        Name = $"{(string.IsNullOrWhiteSpace(go.m_Name) ? "Collider" : go.m_Name)} [{colGeom.ColliderKind}]",
                        HierarchyPath = path,
                        Layer = layer,
                        LayerName = layerName,
                        IsActive = effectiveActive,
                        IsCollider = true,
                        ColliderKind = colGeom.ColliderKind,
                        IsTrigger = colGeom.IsTrigger,
                        ColliderGeometry = colGeom,
                        WorldMatrix = world,
                        WorldMin = cMin,
                        WorldMax = cMax,
                        Tint = colTint,
                        GameObjectPathId = go.m_PathID,
                        SourceFileName = sourceFile
                    });
                    ExpandSceneBounds(cMin, cMax, ref sceneMin, ref sceneMax, ref hasBounds);
                    layerCounts[layer]++;
                    colliderCount++;
                }
            }
        }

        if (pendingTerrains.Count > 0)
        {
            var tileNodes = new TerrainTileNode[pendingTerrains.Count];
            for (int ti = 0; ti < pendingTerrains.Count; ti++)
            {
                var entry = pendingTerrains[ti];
                tileNodes[ti] = new TerrainTileNode(
                    ti,
                    entry.Data,
                    entry.Placement.World,
                    entry.Tile.m_GroupingID,
                    entry.Tile.m_AllowAutoConnect,
                    entry.Tile.m_HeightmapPixelError,
                    entry.Tile.m_HeightmapMinimumLODSimplification,
                    entry.Tile.m_HeightmapMaximumLOD);
            }

            var neighborGraph = Scene3DTerrainNeighborGraph.Build(tileNodes, isRightHandedWorld: true);
            var foliageMeshCache = new Dictionary<(SerializedFile? File, long PathId, int SubMesh), int>();
            for (int ti = 0; ti < pendingTerrains.Count; ti++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = pendingTerrains[ti];
                var neighborLinks = neighborGraph.GetNeighborHeightmaps(ti, alignBoundaryHeights: true);
                try
                {
                    int added = terrainGeometry.Append(
                        entry.Placement,
                        entry.Data,
                        entry.Surface,
                        true,
                        uniqueMeshes,
                        items,
                        uniqueTextures,
                        (id, alpha, direct, isNormal) => InternTexture(id, alpha, direct, isNormal),
                        ref sceneMin,
                        ref sceneMax,
                        ref hasBounds,
                        cancellationToken,
                        neighbors: neighborLinks,
                        lodSpec: default);
                    layerCounts[entry.Placement.Layer] += added;
                    rendererCount += added;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Skipped terrain geometry '{entry.Placement.Path}' ({entry.Data.m_Name}#{entry.Data.m_PathID}): {ex.Message}");
                    continue;
                }

                if (entry.Tile.m_DrawTreesAndFoliage && entry.Data.m_DetailDatabase != null)
                {
                    int foliageItemStart = items.Count;
                    var foliageMinStart = sceneMin;
                    var foliageMaxStart = sceneMax;
                    bool foliageHasBoundsStart = hasBounds;
                    try
                    {
                        int foliageAdded = Scene3DTerrainFoliageAppendHelper.AppendTerrainFoliage(
                            entry.Placement,
                            entry.Data,
                            entry.Tile.m_DrawTreesAndFoliage,
                            entry.Tile.m_DetailObjectDensity,
                            entry.Tile.m_DetailObjectDistance,
                            entry.Tile.m_TreeDistance,
                            uniqueMeshes,
                            items,
                            uniqueTextures,
                            (id, alpha, normal) => InternTexture(id, alpha, null, normal),
                            foliageMeshCache,
                            ref sceneMin,
                            ref sceneMax,
                            ref hasBounds,
                            cancellationToken,
                            internDirectTexture: (id, alpha, direct, normal) => InternTexture(id, alpha, direct, normal));
                        layerCounts[entry.Placement.Layer] += foliageAdded;
                        rendererCount += foliageAdded;
                    }
                    catch (OperationCanceledException)
                    {
                        if (items.Count > foliageItemStart)
                            items.RemoveRange(foliageItemStart, items.Count - foliageItemStart);
                        sceneMin = foliageMinStart;
                        sceneMax = foliageMaxStart;
                        hasBounds = foliageHasBoundsStart;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (items.Count > foliageItemStart)
                            items.RemoveRange(foliageItemStart, items.Count - foliageItemStart);
                        sceneMin = foliageMinStart;
                        sceneMax = foliageMaxStart;
                        hasBounds = foliageHasBoundsStart;
                        Logger.Warning($"Skipped terrain foliage '{entry.Placement.Path}' ({entry.Data.m_Name}#{entry.Data.m_PathID}): {ex.Message}");
                    }
                }
            }
        }

        if (!hasBounds)
        {
            sceneMin = new System.Numerics.Vector3(-1f, -1f, -1f);
            sceneMax = new System.Numerics.Vector3(1f, 1f, 1f);
        }

        ComputeRobustFocusBounds(items, sceneMin, sceneMax, out var focusMin, out var focusMax);

        var layers = new List<SceneLayerSummary>();
        for (int l = 0; l < 32; l++)
        {
            if (layerCounts[l] > 0)
            {
                layers.Add(new SceneLayerSummary(l, GetUnityLayerName(l), layerCounts[l]));
            }
        }

        ExtractSceneEnvironmentAndLightmaps(
            seenSceneFiles,
            ResolveDirectPPtrAssetRef,
            collectedLights,
            out var environment,
            out var lightmaps,
            cancellationToken: cancellationToken,
            reflectionProbes: collectedProbes,
            lightProbeProxyVolumes: collectedLppvs,
            urpVolumeContext: urpVolumeContext);

        AvaloniaAdaptiveMemoryBridge.TryEvaluateActivePressure(cancellationToken);

        var sortingCandidateFiles = new HashSet<SerializedFile>(seenSceneFiles, ReferenceEqualityComparer.Instance);
        foreach (var sf in seenSceneFiles)
        {
            if (sf.assetsManager is { } am)
            {
                lock (am.loadLock)
                {
                    if (am.assetsFileList != null)
                    {
                        for (int afi = 0; afi < am.assetsFileList.Count; afi++)
                        {
                            var loaded = am.assetsFileList[afi];
                            if (loaded != null && UnityPlayerScope.IsSamePlayer(sf.originalPath, loaded.originalPath))
                            {
                                sortingCandidateFiles.Add(loaded);
                            }
                        }
                    }
                }
            }
        }
        var sortingLayersRegistry = SceneSortingLayerRegistry.LoadFromSerializedFiles(sortingCandidateFiles);
        var sortingLayerModels = sortingLayersRegistry.Count > 0
            ? sortingLayersRegistry.Entries.Select(e => new Scene3DSortingLayerEntry(e.UniqueId, e.Name, e.Order, e.Locked)).ToArray()
            : Array.Empty<Scene3DSortingLayerEntry>();

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = string.IsNullOrWhiteSpace(sceneTitle) ? "Scene 3D Preview" : sceneTitle!,
            UniqueMeshes = uniqueMeshes,
            UniqueTextures = uniqueTextures,
            DirectTexturesByIndex = directTexturesByIndex.Count > 0 ? directTexturesByIndex : null,
            Items = items,
            Layers = layers,
            SortingLayers = sortingLayerModels,
            SceneLights = FinalizeSceneLights(collectedLights, environment),
            Environment = environment,
            Lightmaps = lightmaps,
            ReflectionProbes = collectedProbes,
            LodGroups = lodExtraction.LodGroups.Count > 0 ? lodExtraction.LodGroups : null,
            TerrainColliders = terrainColliderInfos.Count > 0 ? terrainColliderInfos : Array.Empty<Scene3DTerrainColliderInfo>(),
            ParticleSystems = collectedParticleSystems.Count > 0 ? collectedParticleSystems : Array.Empty<Scene3DAssetRef>(),
            TrailAndLineRenderers = collectedTrailAndLines.Count > 0 ? collectedTrailAndLines : Array.Empty<Scene3DAssetRef>(),
            Canvases = collectedCanvases.Count > 0 ? collectedCanvases : Array.Empty<Scene3DAssetRef>(),
            UiDocuments = collectedUiDocuments.Count > 0 ? collectedUiDocuments : Array.Empty<Scene3DAssetRef>(),
            BoundsMin = sceneMin,
            BoundsMax = sceneMax,
            FocusBoundsMin = focusMin,
            FocusBoundsMax = focusMax,
            RendererItemCount = rendererCount,
            ColliderItemCount = colliderCount,
            SkippedLodRendererCount = skippedLodCount,
            UnassignedMeshRendererCount = unassignedMeshRenderers,
            SkippedAuxiliaryRendererCount = skippedAuxCount
        };
    }

    public static Scene3DVisibilityResult EvaluateVisibility(
        IReadOnlyList<Scene3DRenderItem> items,
        Scene3DFilterOptions filters,
        ViewFrustum? frustum)
    {
        var visible = new List<Scene3DRenderItem>(items.Count);
        int culledFilter = 0;
        int culledFrustum = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!PassesFilter(item, filters))
            {
                culledFilter++;
                continue;
            }

            if (filters.EnableFrustumCulling && frustum.HasValue && !frustum.Value.IntersectsAabb(item.WorldMin, item.WorldMax))
            {
                culledFrustum++;
                continue;
            }

            visible.Add(item);
        }

        return new Scene3DVisibilityResult(visible, culledFrustum, culledFilter);
    }

    public static Scene3DVisibilityResult EvaluateVisibility(
        IReadOnlyList<Scene3DRenderItem> items,
        Scene3DFilterOptions filters,
        ViewFrustum? frustum,
        Scene3DOcclusionCuller? occlusionCuller,
        IReadOnlyList<Scene3DOccluderMesh?>? occluderMeshes,
        in Matrix4x4 viewProj,
        System.Numerics.Vector3 cameraPos,
        float nearPlane,
        float viewportWidth,
        float viewportHeight,
        bool[]? textureHasAlpha = null)
    {
        var baseResult = EvaluateVisibility(items, filters, frustum);
        if (!filters.EnableOcclusionCulling || occlusionCuller == null || baseResult.VisibleItems.Count == 0)
        {
            return baseResult;
        }

        var candidates = baseResult.VisibleItems;
        occlusionCuller.BeginFrame(viewProj, cameraPos, nearPlane, viewportWidth, viewportHeight);
        if (occluderMeshes != null && occluderMeshes.Count > 0)
        {
            occlusionCuller.RasterizeOccluders(candidates, occluderMeshes, textureHasAlpha);
        }

        var finalVisible = new List<Scene3DRenderItem>(candidates.Count);
        int culledOcclusion = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            var item = candidates[i];
            if (occlusionCuller.IsOccluded(item, enableSmallFeatureCulling: true))
            {
                culledOcclusion++;
                continue;
            }
            finalVisible.Add(item);
        }

        return new Scene3DVisibilityResult(
            finalVisible,
            baseResult.CulledByFrustumCount,
            baseResult.CulledByFilterCount,
            culledOcclusion);
    }

    public static bool PassesFilter(Scene3DRenderItem item, Scene3DFilterOptions filters)
    {
        if (item.IsShadowsOnly) return false;
        if (!item.IsActive && !filters.ShowInactiveObjects) return false;
        if (item.IsCollider)
        {
            if (!filters.ShowColliders) return false;
            if (item.IsTrigger && !filters.ShowTriggers) return false;
        }
        else if (!filters.ShowRenderers)
        {
            return false;
        }

        if (filters.VisibleLayers != null && !filters.VisibleLayers.Contains(item.Layer))
        {
            return false;
        }

        return true;
    }

    public static bool PassesShadowCasterFilter(Scene3DRenderItem item, Scene3DFilterOptions filters)
    {
        if (item.IsCollider || item.CastShadows == Renderer.ShadowCastingModeOff) return false;
        if (!filters.ShowRenderers) return false;
        if (!item.IsActive && !filters.ShowInactiveObjects) return false;
        if (filters.VisibleLayers != null && !filters.VisibleLayers.Contains(item.Layer))
        {
            return false;
        }
        return true;
    }

    internal static void ComputeRobustFocusBounds(
        List<Scene3DRenderItem> items,
        System.Numerics.Vector3 fallbackMin,
        System.Numerics.Vector3 fallbackMax,
        out System.Numerics.Vector3 focusMin,
        out System.Numerics.Vector3 focusMax)
    {
        var candidates = new List<Scene3DRenderItem>(Math.Min(items.Count, 4096));
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!item.IsCollider && !item.IsShadowsOnly && item.IsActive)
            {
                candidates.Add(item);
            }
        }
        if (candidates.Count == 0)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (!item.IsCollider && !item.IsShadowsOnly)
                {
                    candidates.Add(item);
                }
            }
        }
        if (candidates.Count == 0)
        {
            candidates = items;
        }
        if (candidates.Count < 4)
        {
            focusMin = fallbackMin;
            focusMax = fallbackMax;
            return;
        }

        // Compute median & IQR of item centers so a single distant skybox/minimap/helper never breaks camera framing
        int n = candidates.Count;
        var xs = new float[n];
        var ys = new float[n];
        var zs = new float[n];
        for (int i = 0; i < n; i++)
        {
            var c = (candidates[i].WorldMin + candidates[i].WorldMax) * 0.5f;
            xs[i] = c.X;
            ys[i] = c.Y;
            zs[i] = c.Z;
        }
        Array.Sort(xs);
        Array.Sort(ys);
        Array.Sort(zs);

        int p10 = Math.Clamp((int)(n * 0.10f), 0, n - 1);
        int p90 = Math.Clamp((int)(n * 0.90f), 0, n - 1);
        float padX = Math.Max(10f, (xs[p90] - xs[p10]) * 1.25f);
        float padY = Math.Max(10f, (ys[p90] - ys[p10]) * 1.25f);
        float padZ = Math.Max(10f, (zs[p90] - zs[p10]) * 1.25f);
        float minX = xs[p10] - padX, maxX = xs[p90] + padX;
        float minY = ys[p10] - padY, maxY = ys[p90] + padY;
        float minZ = zs[p10] - padZ, maxZ = zs[p90] + padZ;

        focusMin = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        focusMax = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool anyInlier = false;

        for (int i = 0; i < n; i++)
        {
            var item = candidates[i];
            var c = (item.WorldMin + item.WorldMax) * 0.5f;
            var ext = item.WorldMax - item.WorldMin;
            if (ext.Length() > 2500f) continue; // skip giant skybox domes from framing
            if (c.X < minX || c.X > maxX || c.Y < minY || c.Y > maxY || c.Z < minZ || c.Z > maxZ) continue;
            ExpandSceneBounds(item.WorldMin, item.WorldMax, ref focusMin, ref focusMax, ref anyInlier);
        }

        if (!anyInlier)
        {
            focusMin = new System.Numerics.Vector3(xs[p10], ys[p10], zs[p10]);
            focusMax = new System.Numerics.Vector3(xs[p90], ys[p90], zs[p90]);
            if ((focusMax - focusMin).LengthSquared() < 1e-4f)
            {
                focusMin = fallbackMin;
                focusMax = fallbackMax;
            }
        }
    }

    private static Material? TryResolveDirectMaterial(Renderer renderer, int slotIndex)
    {
        if (renderer.m_Materials == null || renderer.m_Materials.Length == 0) return null;
        int idx = Math.Clamp(slotIndex, 0, renderer.m_Materials.Length - 1);
        return renderer.m_Materials[idx].TryGet(out var mat) ? mat : null;
    }

    private static System.Numerics.Vector4 ResolveMaterialTint(
        Material? mat,
        bool isActive,
        Dictionary<Material, System.Numerics.Vector4> cache)
    {
        if (!isActive)
        {
            return new System.Numerics.Vector4(0.55f, 0.62f, 0.78f, 0.40f);
        }

        if (mat == null)
        {
            return new System.Numerics.Vector4(0.80f, 0.82f, 0.86f, 1.0f);
        }

        if (cache.TryGetValue(mat, out var cached))
        {
            return cached;
        }

        var tint = new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f);
        if (mat.m_SavedProperties?.m_Colors != null)
        {
            foreach (var propName in MaterialColorPropertyNames)
            {
                for (int i = 0; i < mat.m_SavedProperties.m_Colors.Length; i++)
                {
                    var kv = mat.m_SavedProperties.m_Colors[i];
                    if (string.Equals(kv.Key, propName, StringComparison.OrdinalIgnoreCase))
                    {
                        var c = kv.Value;
                        if (float.IsFinite(c.R) && float.IsFinite(c.G) && float.IsFinite(c.B))
                        {
                            float r = MathF.Max(0f, c.R);
                            float g = MathF.Max(0f, c.G);
                            float b = MathF.Max(0f, c.B);
                            float a = float.IsFinite(c.A) ? Math.Clamp(c.A, 0f, 1.0f) : 1.0f;
                            tint = new System.Numerics.Vector4(r, g, b, a);
                            cache[mat] = tint;
                            return tint;
                        }
                    }
                }
            }
        }

        cache[mat] = tint;
        return tint;
    }

    private static Scene3DResolvedSurface BuildDefaultSurfaceFromMaterial(
        Material? mat,
        Dictionary<Material, System.Numerics.Vector4> colorCache)
    {
        return BuildResolvedSurfaceFromMaterial(mat);
    }

    public static Scene3DResolvedSurface BuildResolvedSurfaceFromMaterial(
        Material? mat,
        string? shaderNameOverride = null)
    {
        if (mat == null)
        {
            return new Scene3DResolvedSurface(
                BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
                TextureAssetId: string.Empty,
                UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                PreserveAlpha: false,
                MaterialName: string.Empty,
                ShadingMode: Scene3DShadingMode.BasicFallback);
        }

        Texture2D? mainTex = null;
        Texture2D? normalTex = null;
        Texture2D? maskTex = null;
        Texture2D? emissionTex = null;
        Texture2D? detailAlbedoTex = null;
        Texture2D? detailNormalTex = null;
        Texture2D? heightTex = null;
        UnityTexEnv? baseEnv = null;
        UnityTexEnv? normalEnv = null;
        UnityTexEnv? maskEnv = null;
        UnityTexEnv? emissionEnv = null;
        UnityTexEnv? detailAlbedoEnv = null;
        UnityTexEnv? detailNormalEnv = null;
        UnityTexEnv? heightEnv = null;
        int maskPackingKind = 0;

        static string BuildTexId(Texture2D? tex)
            => tex?.assetsFile != null ? AssetHandle.BuildUniqueID(tex.assetsFile, tex.m_PathID) : string.Empty;

        static Texture2D? TryFindDirectTexInSlot(
            Dictionary<string, UnityTexEnv> envs,
            string slotName,
            out UnityTexEnv? matchedEnv)
        {
            matchedEnv = null;
            if (envs.Count == 0 || string.IsNullOrWhiteSpace(slotName))
            {
                return null;
            }

            if (envs.TryGetValue(slotName, out var env)
                && env?.m_Texture != null
                && !env.m_Texture.IsNull
                && env.m_Texture.TryGet(out var t)
                && t is Texture2D t2d)
            {
                matchedEnv = env;
                return t2d;
            }
            return null;
        }

        // Merge child + parent Material Variant texture environments so child scale/offset overrides
        // pair cleanly with inherited ancestor textures without losing child ST or parent PPtr.
        var mergedTexEnvs = MaterialPbrApproximationResolver.CollectEffectiveTexEnvs(mat);
        var reconstructed = UnifiedMaterialReconstructor.Reconstruct(mat, resolvedShaderName: shaderNameOverride);
        var pbr = reconstructed.ToPbrSurface();
        PackedChannelLayout? maskLayout = null;

        if (mergedTexEnvs.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(pbr.BaseColorSlot?.PropertyName))
            {
                mainTex = TryFindDirectTexInSlot(mergedTexEnvs, pbr.BaseColorSlot!.PropertyName, out baseEnv);
            }

            if (mainTex == null)
            {
                foreach (var preferredSlot in MaterialPreviewBuilder.PreferredTextureSlots)
                {
                    mainTex = TryFindDirectTexInSlot(mergedTexEnvs, preferredSlot, out baseEnv);
                    if (mainTex != null) break;
                }
            }

            if (mainTex == null)
            {
                foreach (var customSlot in CustomDiffuseTextureSlotOrder)
                {
                    mainTex = TryFindDirectTexInSlot(mergedTexEnvs, customSlot, out baseEnv);
                    if (mainTex != null) break;
                }
            }

            if (mainTex == null)
            {
                foreach (var kv in mergedTexEnvs)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                    var env = kv.Value;
                    if (env?.m_Texture != null && !env.m_Texture.IsNull && env.m_Texture.TryGet(out var t) && t is Texture2D t2d)
                    {
                        int dest = ModelConverter.GetTextureDestination(kv.Key);
                        bool explicitDiffuseAsset = ShaderPropertyMetadata.HasExplicitDiffuseTextureAssetSuffix(t2d.m_Name);
                        if ((dest == 0 && !ModelConverter.IsLikelyNormalMapTextureAssetName(t2d.m_Name))
                            || (explicitDiffuseAsset && (dest < 0 || dest == 2 || dest == 7)
                                && !kv.Key.Equals("_SpecGlossMap", StringComparison.OrdinalIgnoreCase)
                                && !kv.Key.Equals("_MaskMap", StringComparison.OrdinalIgnoreCase)
                                && !kv.Key.Equals("_DetailAlbedoMap", StringComparison.OrdinalIgnoreCase)))
                        {
                            mainTex = t2d;
                            baseEnv = env;
                            break;
                        }
                    }
                }
            }

            if (mainTex == null)
            {
                foreach (var kv in mergedTexEnvs)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || MaterialPreviewBuilder.IsNonDiffuseTextureSlot(kv.Key)) continue;
                    var env = kv.Value;
                    if (env?.m_Texture != null && !env.m_Texture.IsNull && env.m_Texture.TryGet(out var t) && t is Texture2D t2d
                        && !ModelConverter.IsLikelyNonDiffuseTextureAssetName(t2d.m_Name))
                    {
                        mainTex = t2d;
                        baseEnv = env;
                        break;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(pbr.NormalSlot?.PropertyName))
            {
                normalTex = TryFindDirectTexInSlot(mergedTexEnvs, pbr.NormalSlot!.PropertyName, out normalEnv);
            }
            if (normalTex == null)
            {
                foreach (var slot in SceneMaterialResolver.PrimaryNormalTextureSlotOrder)
                {
                    normalTex = TryFindDirectTexInSlot(mergedTexEnvs, slot, out normalEnv);
                    if (normalTex != null) break;
                }
            }

            if (!string.IsNullOrWhiteSpace(pbr.MetallicRoughnessOrMaskSlot?.PropertyName))
            {
                maskTex = TryFindDirectTexInSlot(mergedTexEnvs, pbr.MetallicRoughnessOrMaskSlot!.PropertyName, out maskEnv);
                if (maskTex != null)
                {
                    maskLayout = reconstructed.GetTextureBinding("MetallicRoughness")?.PackedLayout
                        ?? reconstructed.GetTextureBinding("MaskMap")?.PackedLayout
                        ?? reconstructed.GetTextureBinding("Specular")?.PackedLayout;
                    maskPackingKind = SceneMaterialResolver.MapMaskPackingKind(reconstructed.MaskPacking, pbr.MetallicRoughnessOrMaskSlot!.PropertyName, maskLayout);
                }
            }
            if (maskTex == null)
            {
                (string[] Slots, int Kind)[] maskOrders =
                [
                    (HdrpMaskTextureSlotOrder, 2),
                    (SceneMaterialResolver.MraoMaskTextureSlotOrder, 8),
                    (SceneMaterialResolver.RmaMaskTextureSlotOrder, 7),
                    (SceneMaterialResolver.OrmMaskTextureSlotOrder, 5),
                    (GltfMetallicRoughnessSlotOrder, 3),
                    (SceneMaterialResolver.SpecGlossMaskTextureSlotOrder, 6),
                    (UnityMetallicGlossSlotOrder, 1)
                ];
                for (int o = 0; o < maskOrders.Length && maskTex == null; o++)
                {
                    foreach (var slot in maskOrders[o].Slots)
                    {
                        maskTex = TryFindDirectTexInSlot(mergedTexEnvs, slot, out maskEnv);
                        if (maskTex != null)
                        {
                            maskPackingKind = maskOrders[o].Kind;
                            break;
                        }
                    }
                }
            }
            if (maskTex == null && !string.IsNullOrWhiteSpace(pbr.OcclusionSlot?.PropertyName))
            {
                maskTex = TryFindDirectTexInSlot(mergedTexEnvs, pbr.OcclusionSlot!.PropertyName, out maskEnv);
                if (maskTex != null)
                {
                    maskLayout = reconstructed.GetTextureBinding("Occlusion")?.PackedLayout;
                    maskPackingKind = 4;
                }
            }
            if (maskTex == null)
            {
                foreach (var slot in OcclusionTextureSlotOrder)
                {
                    maskTex = TryFindDirectTexInSlot(mergedTexEnvs, slot, out maskEnv);
                    if (maskTex != null) { maskPackingKind = 4; break; }
                }
            }

            if (!string.IsNullOrWhiteSpace(pbr.EmissionSlot?.PropertyName))
            {
                emissionTex = TryFindDirectTexInSlot(mergedTexEnvs, pbr.EmissionSlot!.PropertyName, out emissionEnv);
            }
            if (emissionTex == null)
            {
                foreach (var slot in EmissionTextureSlotOrder)
                {
                    emissionTex = TryFindDirectTexInSlot(mergedTexEnvs, slot, out emissionEnv);
                    if (emissionTex != null) break;
                }
            }

            var detailAlbedoProp = reconstructed.GetTextureBinding("DetailAlbedo")?.PropertyName;
            if (!string.IsNullOrWhiteSpace(detailAlbedoProp))
            {
                detailAlbedoTex = TryFindDirectTexInSlot(mergedTexEnvs, detailAlbedoProp!, out detailAlbedoEnv);
            }
            if (detailAlbedoTex == null)
            {
                foreach (var slot in SceneMaterialResolver.DetailAlbedoTextureSlotOrder)
                {
                    detailAlbedoTex = TryFindDirectTexInSlot(mergedTexEnvs, slot, out detailAlbedoEnv);
                    if (detailAlbedoTex != null) break;
                }
            }

            var detailNormalProp = reconstructed.GetTextureBinding("DetailNormal")?.PropertyName;
            if (!string.IsNullOrWhiteSpace(detailNormalProp))
            {
                detailNormalTex = TryFindDirectTexInSlot(mergedTexEnvs, detailNormalProp!, out detailNormalEnv);
                if (detailNormalTex != null && ReferenceEquals(detailNormalTex, normalTex))
                {
                    detailNormalTex = null;
                    detailNormalEnv = null;
                }
            }
            if (detailNormalTex == null)
            {
                foreach (var slot in SceneMaterialResolver.DetailNormalTextureSlotOrder)
                {
                    var candidate = TryFindDirectTexInSlot(mergedTexEnvs, slot, out var candidateEnv);
                    if (candidate != null && !ReferenceEquals(candidate, normalTex))
                    {
                        detailNormalTex = candidate;
                        detailNormalEnv = candidateEnv;
                        break;
                    }
                }
            }

            var heightProp = reconstructed.GetTextureBinding("Height")?.PropertyName;
            if (!string.IsNullOrWhiteSpace(heightProp))
            {
                heightTex = TryFindDirectTexInSlot(mergedTexEnvs, heightProp!, out heightEnv);
            }
            if (heightTex == null)
            {
                foreach (var slot in SceneMaterialResolver.HeightTextureSlotOrder)
                {
                    heightTex = TryFindDirectTexInSlot(mergedTexEnvs, slot, out heightEnv);
                    if (heightTex != null) break;
                }
            }
        }

        var effectiveShaderName = !string.IsNullOrWhiteSpace(shaderNameOverride)
            ? shaderNameOverride.Trim()
            : reconstructed.ShaderName;

        Dictionary<string, float>? floatMap = null;
        Dictionary<string, Color>? colorMap = null;
        Dictionary<string, string>? tagMap = null;
        HashSet<string>? keywordSet = null;
        HashSet<string>? invalidKeywordSet = null;
        int customRenderQueue = -1;
        var visitedMats = new HashSet<Material>(ReferenceEqualityComparer.Instance);
        Material? curMat = mat;
        while (curMat != null && visitedMats.Add(curMat))
        {
            if (customRenderQueue < 0 && curMat.m_CustomRenderQueue >= 0)
            {
                customRenderQueue = curMat.m_CustomRenderQueue;
            }

            var rawFloats = curMat.m_SavedProperties?.m_Floats;
            var rawInts = curMat.m_SavedProperties?.m_Ints;
            if ((rawFloats is { Length: > 0 }) || (rawInts is { Length: > 0 }))
            {
                floatMap ??= new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                if (rawFloats != null)
                {
                    for (int i = 0; i < rawFloats.Length; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(rawFloats[i].Key))
                        {
                            floatMap.TryAdd(rawFloats[i].Key, rawFloats[i].Value);
                        }
                    }
                }
                if (rawInts != null)
                {
                    for (int i = 0; i < rawInts.Length; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(rawInts[i].Key))
                        {
                            floatMap.TryAdd(rawInts[i].Key, rawInts[i].Value);
                        }
                    }
                }
            }

            var rawColors = curMat.m_SavedProperties?.m_Colors;
            if (rawColors is { Length: > 0 })
            {
                colorMap ??= new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < rawColors.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(rawColors[i].Key))
                    {
                        colorMap.TryAdd(rawColors[i].Key, rawColors[i].Value);
                    }
                }
            }

            if (curMat.stringTagMap is { Length: > 0 } stags)
            {
                tagMap ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < stags.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(stags[i].Key) && !string.IsNullOrWhiteSpace(stags[i].Value))
                    {
                        tagMap.TryAdd(stags[i].Key, stags[i].Value);
                    }
                }
            }

            if (curMat.m_InvalidKeywords is { Length: > 0 } invKws)
            {
                invalidKeywordSet ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < invKws.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(invKws[i]))
                    {
                        invalidKeywordSet.Add(invKws[i]);
                    }
                }
            }

            if (curMat.m_ValidKeywords is { Length: > 0 } kws)
            {
                keywordSet ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < kws.Length; i++)
                {
                    var kw = kws[i];
                    if (!string.IsNullOrWhiteSpace(kw) && (invalidKeywordSet == null || !invalidKeywordSet.Contains(kw)))
                    {
                        keywordSet.Add(kw);
                    }
                }
            }

            if (curMat.m_Parent != null && !curMat.m_Parent.IsNull && curMat.m_Parent.TryGet(out var parentMat))
            {
                curMat = parentMat;
            }
            else
            {
                break;
            }
        }

        InspectMaterialShaderSurfaceState(
            mat,
            resolvedShader: null,
            tagMap,
            customRenderQueue,
            out bool shaderHasCutoutTag,
            out bool shaderHasTransparentTag,
            out bool shaderForwardPassIsBlend,
            out bool shaderForwardPassIsAdditive,
            out bool shaderCullOff,
            floatMap);

        bool isUnlit = reconstructed.IsUnlit
            || pbr.Workflow == MaterialPbrWorkflow.Unlit
            || shaderForwardPassIsAdditive
            || IsAdditionalUnlitShaderName(effectiveShaderName);
        bool hasToonProps = HasToonMaterialProperties(colorMap, mergedTexEnvs);
        bool isToon = !isUnlit && (InferIsToon(pbr, mat.m_Name, effectiveShaderName) || hasToonProps);

        if (mainTex == null && isToon && mergedTexEnvs.Count > 0)
        {
            foreach (var shadeSlot in new[] { "_1st_ShadeMap", "_ShadeTexture", "_ShadeMap" })
            {
                mainTex = TryFindDirectTexInSlot(mergedTexEnvs, shadeSlot, out baseEnv);
                if (mainTex != null && !ModelConverter.IsLikelyNonDiffuseTextureAssetName(mainTex.m_Name))
                {
                    break;
                }
                mainTex = null;
                baseEnv = null;
            }
        }

        string matSfName = mat.assetsFile?.fileName ?? string.Empty;
        string matAssetId = mat.assetsFile != null ? AssetHandle.BuildUniqueID(mat.assetsFile, mat.m_PathID) : string.Empty;
        var resolvedHdrpLit = pbr.HdrpLit?.ResolveMaps(map =>
        {
            var texture = TryFindDirectTexInSlot(mergedTexEnvs, map.Property, out _);
            return map with { AssetId = BuildTexId(texture), Texture = texture };
        });

        var resolvedSurface = SceneMaterialResolver.BuildResolvedSurfaceFromReconstructed(
            rootMat: mat,
            reconstructed: reconstructed,
            pbr: pbr,
            materialName: mat.m_Name ?? string.Empty,
            materialSourceFileName: matSfName,
            materialPathId: mat.m_PathID,
            materialAssetId: matAssetId,
            baseTexAssetId: BuildTexId(mainTex),
            directBaseTex: mainTex,
            normalTexAssetId: BuildTexId(normalTex),
            directNormalTex: normalTex,
            maskTexAssetId: BuildTexId(maskTex),
            directMaskTex: maskTex,
            maskPackingKind: maskPackingKind,
            maskPackedLayoutOverride: maskLayout,
            emissionTexAssetId: BuildTexId(emissionTex),
            directEmissionTex: emissionTex,
            detailAlbedoTexAssetId: BuildTexId(detailAlbedoTex),
            directDetailAlbedoTex: detailAlbedoTex,
            detailNormalTexAssetId: BuildTexId(detailNormalTex),
            directDetailNormalTex: detailNormalTex,
            heightTexAssetId: BuildTexId(heightTex),
            directHeightTex: heightTex,
            preserveAlpha: false,
            shaderHasCutoutTag: shaderHasCutoutTag,
            shaderHasTransparentTag: shaderHasTransparentTag,
            shaderForwardPassIsBlend: shaderForwardPassIsBlend,
            shaderForwardPassIsAdditive: shaderForwardPassIsAdditive,
            shaderCullOff: shaderCullOff,
            floatMap: floatMap,
            colorMap: colorMap,
            keywordSet: keywordSet,
            textureSlotNames: mergedTexEnvs.Keys,
            hasToonProps: hasToonProps,
            baseUvOverride: baseEnv != null ? ExtractUvScaleOffset(baseEnv) : null,
            normalUvOverride: normalEnv != null ? ExtractUvScaleOffset(normalEnv) : null,
            maskUvOverride: maskEnv != null ? ExtractUvScaleOffset(maskEnv) : null,
            emissionUvOverride: emissionEnv != null ? ExtractUvScaleOffset(emissionEnv) : null,
            detailUvOverride: detailAlbedoEnv != null ? ExtractUvScaleOffset(detailAlbedoEnv) : (detailNormalEnv != null ? ExtractUvScaleOffset(detailNormalEnv) : null),
            heightUvOverride: heightEnv != null ? ExtractUvScaleOffset(heightEnv) : null,
            hdrpLitOverride: resolvedHdrpLit);

        if ((mat.m_LightmapFlags & 4u) != 0 && emissionTex == null && !HasExplicitEmissionKeyword(keywordSet))
        {
            resolvedSurface = resolvedSurface with { EmissionColor = System.Numerics.Vector3.Zero };
        }
        return resolvedSurface;
    }

    public static ShaderPreviewFallbackSummary BuildShaderFallbackSummary(Scene3DPreviewSnapshot snapshot)
        => BuildShaderFallbackSummary(snapshot, shaderSession: null);

    internal static ShaderPreviewFallbackSummary BuildShaderFallbackSummary(
        Scene3DPreviewSnapshot snapshot,
        Scene3DShaderAssetSession? shaderSession)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (shaderSession != null)
        {
            var sessionSummary = shaderSession.GetShaderFallbackSummary();
            if (sessionSummary.TotalMaterials > 0)
            {
                return sessionSummary;
            }
        }

        int approximated = 0;
        int basicFallback = 0;
        var counts = new Dictionary<(string MaterialName, string ShaderName, ShaderPreviewFallbackKind Kind, string Reason), int>();

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (item == null)
            {
                continue;
            }

            ShaderPreviewFallbackKind kind;
            string reason;
            if (item.ShadingMode == Scene3DShadingMode.BasicFallback)
            {
                kind = ShaderPreviewFallbackKind.BasicFallback;
                reason = string.IsNullOrWhiteSpace(item.ShaderName)
                    ? "Material or shader could not be resolved; rendered with basic fallback."
                    : "Rendered with basic fallback shading.";
                basicFallback++;
            }
            else if (item.ShadingMode == Scene3DShadingMode.ToonApproximation)
            {
                kind = ShaderPreviewFallbackKind.ApproximatedPbr;
                reason = "Stylized/toon shader approximated in Scene 3D preview.";
                approximated++;
            }
            else if (item.ShadingMode == Scene3DShadingMode.Unlit)
            {
                kind = ShaderPreviewFallbackKind.ApproximatedPbr;
                reason = "Unlit/effect shader rendered via Scene 3D preview approximation.";
                approximated++;
            }
            else
            {
                kind = ShaderPreviewFallbackKind.ApproximatedPbr;
                reason = string.IsNullOrWhiteSpace(item.ShaderName)
                    ? "Unresolved shader approximated via Scene 3D PBR fallback."
                    : "Shader approximated via Scene 3D PBR preview.";
                approximated++;
            }

            string matName = string.IsNullOrWhiteSpace(item.MaterialName) ? item.Name : item.MaterialName;
            string shaderName = string.IsNullOrWhiteSpace(item.ShaderName) ? "<unresolved>" : item.ShaderName;
            var key = (matName ?? "<unnamed>", shaderName, kind, reason);
            counts[key] = counts.TryGetValue(key, out int existing) ? existing + 1 : 1;
        }

        var entries = new List<ShaderPreviewFallbackEntry>(counts.Count);
        foreach (var kv in counts)
        {
            entries.Add(new ShaderPreviewFallbackEntry(
                kv.Key.MaterialName,
                kv.Key.ShaderName,
                kv.Key.Kind,
                kv.Key.Reason,
                kv.Value));
        }

        entries.Sort(static (a, b) =>
        {
            int cmp = b.Kind.CompareTo(a.Kind);
            if (cmp != 0) return cmp;
            cmp = b.OccurrenceCount.CompareTo(a.OccurrenceCount);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.ShaderName, b.ShaderName);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.MaterialName, b.MaterialName);
        });

        return new ShaderPreviewFallbackSummary(
            NativeCompiledCount: 0,
            RelaxedCompiledCount: 0,
            ApproximatedPbrCount: approximated,
            BasicFallbackCount: basicFallback,
            FallbackEntries: entries);
    }

    internal static void InspectMaterialShaderSurfaceState(
        Material mat,
        Shader? resolvedShader,
        Dictionary<string, string>? materialTags,
        int customRenderQueue,
        out bool shaderHasCutoutTag,
        out bool shaderHasTransparentTag,
        out bool shaderForwardPassIsBlend,
        out bool shaderForwardPassIsAdditive,
        out bool shaderCullOff,
        IReadOnlyDictionary<string, float>? floatMap = null)
    {
        shaderHasCutoutTag = false;
        shaderHasTransparentTag = false;
        shaderForwardPassIsBlend = false;
        shaderForwardPassIsAdditive = false;
        shaderCullOff = false;

        string? renderType = null;
        string? queueTag = null;
        if (materialTags != null)
        {
            materialTags.TryGetValue("RenderType", out renderType);
            materialTags.TryGetValue("Queue", out queueTag);
        }

        IReadOnlyDictionary<string, float>? effectiveFloats = floatMap;
        var shader = resolvedShader ?? ShaderPropertyMetadata.ResolveMaterialShader(mat);
        var subShaders = shader?.m_ParsedForm?.m_SubShaders;
        if (subShaders is { Length: > 0 })
        {
            SerializedSubShader? activeSub = null;
            for (int s = 0; s < subShaders.Length; s++)
            {
                var candidate = subShaders[s];
                if (candidate?.m_Passes == null)
                {
                    continue;
                }

                for (int p = 0; p < candidate.m_Passes.Length; p++)
                {
                    var pass = candidate.m_Passes[p];
                    if (pass != null && pass.m_Type == PassType.Normal && !IsAuxiliaryShaderPass(pass))
                    {
                        activeSub = candidate;
                        break;
                    }
                }
                if (activeSub != null)
                {
                    break;
                }
            }
            activeSub ??= subShaders.FirstOrDefault(static s => s != null);

            if (activeSub != null)
            {
                if (activeSub.m_Tags?.tags != null)
                {
                    for (int i = 0; i < activeSub.m_Tags.tags.Length; i++)
                    {
                        var kv = activeSub.m_Tags.tags[i];
                        if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        {
                            continue;
                        }
                        if (renderType == null && kv.Key.Equals("RenderType", StringComparison.OrdinalIgnoreCase))
                        {
                            renderType = kv.Value;
                        }
                        else if (queueTag == null && kv.Key.Equals("Queue", StringComparison.OrdinalIgnoreCase))
                        {
                            queueTag = kv.Value;
                        }
                    }
                }

                if (activeSub.m_Passes != null)
                {
                    for (int p = 0; p < activeSub.m_Passes.Length; p++)
                    {
                        var pass = activeSub.m_Passes[p];
                        if (pass == null || pass.m_Type != PassType.Normal || IsAuxiliaryShaderPass(pass))
                        {
                            continue;
                        }

                        var state = pass.m_State;
                        if (state == null)
                        {
                            continue;
                        }

                        if (effectiveFloats == null && HasAnyNamedStateProperty(state))
                        {
                            effectiveFloats = BuildMaterialNumericLookup(mat);
                        }

                        bool writesColor = true;
                        if (state.rtBlend is { Length: > 0 } && state.rtBlend[0] != null)
                        {
                            var blend0 = state.rtBlend[0];
                            if (TryResolveShaderStateFloat(blend0.colMask, effectiveFloats, out float colMaskVal) && colMaskVal <= 0.5f)
                            {
                                writesColor = false;
                            }

                            if (writesColor && TryResolveShaderStateFloat(blend0.destBlend, effectiveFloats, out float dstVal) && dstVal >= 0.5f)
                            {
                                float srcVal = TryResolveShaderStateFloat(blend0.srcBlend, effectiveFloats, out float parsedSrc) ? parsedSrc : 5f;
                                float blendOpVal = TryResolveShaderStateFloat(blend0.blendOp, effectiveFloats, out float parsedOp) ? parsedOp : 0f;
                                if (blendOpVal >= 0f)
                                {
                                    shaderForwardPassIsBlend = true;
                                }
                                if (MathF.Abs(blendOpVal) < 0.25f
                                    && MathF.Abs(dstVal - 1f) < 0.25f
                                    && (MathF.Abs(srcVal - 1f) < 0.25f || MathF.Abs(srcVal - 5f) < 0.25f))
                                {
                                    shaderForwardPassIsAdditive = true;
                                }
                            }
                        }

                        if (writesColor && TryResolveShaderStateFloat(state.culling, effectiveFloats, out float cullVal) && cullVal <= 0.5f)
                        {
                            shaderCullOff = true;
                        }
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(renderType))
        {
            if (renderType.Equals("TransparentCutout", StringComparison.OrdinalIgnoreCase)
                || renderType.Equals("AlphaTest", StringComparison.OrdinalIgnoreCase)
                || renderType.Equals("TreeTransparentCutout", StringComparison.OrdinalIgnoreCase))
            {
                shaderHasCutoutTag = true;
            }
            else if (renderType.Equals("Transparent", StringComparison.OrdinalIgnoreCase)
                || renderType.Equals("Fade", StringComparison.OrdinalIgnoreCase)
                || renderType.Equals("Overlay", StringComparison.OrdinalIgnoreCase))
            {
                shaderHasTransparentTag = true;
            }
        }

        int? effectiveQueue = customRenderQueue >= 0 ? customRenderQueue : TryParseQueueTag(queueTag);
        if (!shaderHasCutoutTag && !shaderHasTransparentTag && effectiveQueue.HasValue)
        {
            if (effectiveQueue.Value >= 2900)
            {
                shaderHasTransparentTag = true;
            }
            else if (effectiveQueue.Value >= 2450 && effectiveQueue.Value < 2900)
            {
                shaderHasCutoutTag = true;
            }
        }
    }

    internal static bool TryResolveShaderStateFloat(
        SerializedShaderFloatValue? stateValue,
        IReadOnlyDictionary<string, float>? floatMap,
        out float resolved)
    {
        if (stateValue == null)
        {
            resolved = 0f;
            return false;
        }

        if (string.IsNullOrEmpty(stateValue.name))
        {
            resolved = stateValue.val;
            return float.IsFinite(resolved);
        }

        if (floatMap == null)
        {
            resolved = 0f;
            return false;
        }

        string propName = stateValue.name.Trim();
        if (propName.Length >= 2 && propName[0] == '[' && propName[^1] == ']')
        {
            propName = propName[1..^1].Trim();
        }

        if (floatMap.TryGetValue(propName, out float mapped) && float.IsFinite(mapped))
        {
            resolved = mapped;
            return true;
        }

        resolved = 0f;
        return false;
    }

    private static bool HasAnyNamedStateProperty(SerializedShaderState state)
    {
        if (state.culling is { name.Length: > 0 } || state.zWrite is { name.Length: > 0 })
        {
            return true;
        }

        if (state.rtBlend is { Length: > 0 } && state.rtBlend[0] is { } b0)
        {
            return b0.srcBlend is { name.Length: > 0 }
                || b0.destBlend is { name.Length: > 0 }
                || b0.blendOp is { name.Length: > 0 }
                || b0.colMask is { name.Length: > 0 };
        }

        return false;
    }

    private static Dictionary<string, float> BuildMaterialNumericLookup(Material mat)
    {
        var map = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
        Material? cur = mat;
        while (cur != null && visited.Add(cur))
        {
            if (cur.m_SavedProperties?.m_Floats is { } floats)
            {
                for (int i = 0; i < floats.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(floats[i].Key))
                    {
                        map.TryAdd(floats[i].Key, floats[i].Value);
                    }
                }
            }
            if (cur.m_SavedProperties?.m_Ints is { } ints)
            {
                for (int i = 0; i < ints.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(ints[i].Key))
                    {
                        map.TryAdd(ints[i].Key, ints[i].Value);
                    }
                }
            }
            if (cur.m_Parent != null && !cur.m_Parent.IsNull && cur.m_Parent.TryGet(out var parent))
            {
                cur = parent;
            }
            else
            {
                break;
            }
        }
        return map;
    }

    internal static bool IsAuxiliaryShaderPass(SerializedPass pass)
    {
        var passName = pass.m_Name ?? string.Empty;
        if (passName.Equals("ShadowCaster", StringComparison.OrdinalIgnoreCase)
            || passName.Equals("DepthOnly", StringComparison.OrdinalIgnoreCase)
            || passName.Equals("DepthNormals", StringComparison.OrdinalIgnoreCase)
            || passName.Equals("DepthNormalsOnly", StringComparison.OrdinalIgnoreCase)
            || passName.Equals("Meta", StringComparison.OrdinalIgnoreCase)
            || passName.Equals("MotionVectors", StringComparison.OrdinalIgnoreCase)
            || passName.Equals("SceneSelectionPass", StringComparison.OrdinalIgnoreCase)
            || passName.Equals("ScenePickingPass", StringComparison.OrdinalIgnoreCase)
            || passName.Equals("Universal2D", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (pass.m_Tags?.tags != null)
        {
            for (int i = 0; i < pass.m_Tags.tags.Length; i++)
            {
                var kv = pass.m_Tags.tags[i];
                if (string.Equals(kv.Key, "LightMode", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(kv.Value, "ShadowCaster", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Value, "DepthOnly", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Value, "DepthNormals", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Value, "DepthNormalsOnly", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Value, "Meta", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Value, "MotionVectors", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Value, "Picking", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Value, "SceneSelectionPass", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int? TryParseQueueTag(string? queueTag)
    {
        if (string.IsNullOrWhiteSpace(queueTag))
        {
            return null;
        }

        var trimmed = queueTag.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int direct))
        {
            return direct;
        }

        int signIdx = trimmed.IndexOfAny(['+', '-']);
        string baseName = signIdx >= 0 ? trimmed[..signIdx].Trim() : trimmed;
        int offset = 0;
        if (signIdx >= 0 && !int.TryParse(trimmed[signIdx..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out offset))
        {
            offset = 0;
        }

        int? baseVal = baseName.ToLowerInvariant() switch
        {
            "background" => 1000,
            "geometry" => 2000,
            "alphatest" => 2450,
            "transparent" => 3000,
            "overlay" => 4000,
            _ => null
        };
        return baseVal.HasValue ? baseVal.Value + offset : null;
    }

    internal static bool IsAdditionalUnlitShaderName(string? shaderName)
    {
        if (string.IsNullOrWhiteSpace(shaderName))
        {
            return false;
        }

        if (shaderName.StartsWith("Particles/Standard Surface", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return shaderName.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Legacy Shaders/Particles/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Mobile/Particles/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Mobile/Unlit", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Skybox/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("GUI/", StringComparison.OrdinalIgnoreCase)
            || shaderName.Equals("Font", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("TextMeshPro/", StringComparison.OrdinalIgnoreCase)
            || shaderName.IndexOf("Particle Add", StringComparison.OrdinalIgnoreCase) >= 0
            || shaderName.IndexOf("Particle Alpha Blend", StringComparison.OrdinalIgnoreCase) >= 0
            || shaderName.IndexOf("Particle Multiply", StringComparison.OrdinalIgnoreCase) >= 0
            || shaderName.IndexOf("Particle Premultiply", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool HasToonMaterialProperties(
        Dictionary<string, Color>? colorMap,
        Dictionary<string, UnityTexEnv> texEnvs)
    {
        if (colorMap != null && (colorMap.ContainsKey("_1st_ShadeColor")
            || colorMap.ContainsKey("_2nd_ShadeColor")
            || colorMap.ContainsKey("_ShadeColor")))
        {
            return true;
        }

        return texEnvs.ContainsKey("_1st_ShadeMap")
            || texEnvs.ContainsKey("_ShadeTexture")
            || texEnvs.ContainsKey("_ToonRamp")
            || texEnvs.ContainsKey("_RampTex")
            || texEnvs.ContainsKey("_ShadowRampTex");
    }

    internal static MaterialPbrAlphaMode ResolveEffectiveSceneAlphaMode(
        MaterialPbrSurface pbr,
        string? materialName,
        string? shaderName,
        bool shaderHasCutoutTag,
        bool shaderHasTransparentTag,
        bool shaderForwardPassIsBlend,
        IReadOnlyDictionary<string, float>? floats,
        IReadOnlySet<string>? keywords,
        IEnumerable<string>? textureSlotNames)
    {
        // Guard against stale HDRP _SurfaceType=1 on URP/Shader Graph materials whose _Surface=0 (Opaque/Cutout).
        bool urpOpaqueOverridesStaleHdrpSurfaceType = floats != null
            && floats.TryGetValue("_Surface", out var urpSurface) && urpSurface < 0.5f
            && floats.TryGetValue("_SurfaceType", out var hdrpSurface) && hdrpSurface >= 0.5f
            && !ShaderConversionClassifier.IsHdrpShader(shaderName);

        bool explicitAlphaClipDisabled = floats != null
            && ((floats.TryGetValue("_UseAlphaClip", out var uac) && uac < 0.5f)
                || (floats.TryGetValue("_AlphaClipping", out var acp) && acp < 0.5f
                    && !(floats.TryGetValue("_AlphaClip", out var ac) && ac >= 0.5f)));

        bool hasExplicitCutoutKeyword = keywords != null
            && (keywords.Contains("_ALPHATEST_ON")
                || keywords.Contains("_ALPHA_CLIP")
                || keywords.Contains("_MK_ALPHA_CLIPPING")
                || keywords.Contains("_CUTOUT_TOGGLE_ON")
                || keywords.Contains("_IS_CLIPPING_MODE")
                || keywords.Contains("_IS_CLIPPING_TRANSMODE")
                || keywords.Contains("UNITY_UI_ALPHACLIP"));

        bool hasExplicitCutoutFloat = floats != null
            && ((floats.TryGetValue("_UseAlphaClip", out var useClip)
                    ? useClip >= 0.5f
                    : (floats.TryGetValue("_AlphaClip", out var clip) && clip >= 0.5f))
                || (floats.TryGetValue("_AlphaClipping", out var clipping) && clipping >= 0.5f)
                || (floats.TryGetValue("_AlphaCutoffEnable", out var cutEnable) && cutEnable >= 0.5f)
                || (floats.TryGetValue("_AlphaTest", out var alphaTest) && alphaTest >= 0.5f)
                || (floats.TryGetValue("_UseClip", out var useClip2) && useClip2 >= 0.5f)
                || (floats.TryGetValue("_Cutout_toggle", out var cutoutToggle) && cutoutToggle >= 0.5f)
                || (floats.TryGetValue("_AClip", out var aClip) && aClip >= 0.5f));

        if (urpOpaqueOverridesStaleHdrpSurfaceType)
        {
            if (hasExplicitCutoutKeyword || hasExplicitCutoutFloat || shaderHasCutoutTag)
            {
                return MaterialPbrAlphaMode.Mask;
            }
            return MaterialPbrAlphaMode.Opaque;
        }

        if (explicitAlphaClipDisabled
            && !hasExplicitCutoutKeyword
            && !hasExplicitCutoutFloat
            && !shaderHasCutoutTag
            && !shaderHasTransparentTag
            && !shaderForwardPassIsBlend
            && pbr.AlphaMode != MaterialPbrAlphaMode.Blend)
        {
            return MaterialPbrAlphaMode.Opaque;
        }

        if (hasExplicitCutoutKeyword || hasExplicitCutoutFloat)
        {
            if (pbr.AlphaMode == MaterialPbrAlphaMode.Blend && !shaderHasCutoutTag)
            {
                return MaterialPbrAlphaMode.Blend;
            }
            return MaterialPbrAlphaMode.Mask;
        }

        return InferSceneAlphaMode(
            pbr,
            materialName,
            shaderName,
            shaderHasCutoutTag: shaderHasCutoutTag,
            shaderHasTransparentTag: shaderHasTransparentTag,
            shaderForwardPassIsBlend: shaderForwardPassIsBlend,
            floats: floats,
            textureSlotNames: textureSlotNames);
    }

    internal static float ResolveEffectiveAlphaCutoff(float pbrCutoff, IReadOnlyDictionary<string, float>? floats)
    {
        float resolved = float.IsFinite(pbrCutoff) ? Math.Clamp(pbrCutoff, 0f, 1f) : 0.5f;
        if (floats == null)
        {
            return resolved;
        }

        if (floats.TryGetValue("_Cutoff", out var primary) && float.IsFinite(primary))
        {
            return Math.Clamp(primary, 0f, 1f);
        }
        if (floats.TryGetValue("_AlphaCutoff", out var alphaCutoff) && float.IsFinite(alphaCutoff))
        {
            return Math.Clamp(alphaCutoff, 0f, 1f);
        }
        if (floats.TryGetValue("_Clipping_Level", out var clipLevel) && float.IsFinite(clipLevel))
        {
            return Math.Clamp(clipLevel, 0f, 1f);
        }
        if (floats.TryGetValue("_MaskClipValue", out var maskClip) && float.IsFinite(maskClip))
        {
            return Math.Clamp(maskClip, 0f, 1f);
        }
        if (floats.TryGetValue("_AlphaClipThreshold", out var alphaClipThresh) && float.IsFinite(alphaClipThresh))
        {
            return Math.Clamp(alphaClipThresh, 0f, 1f);
        }
        if (floats.TryGetValue("_ClipThreshold", out var clipThresh) && float.IsFinite(clipThresh))
        {
            return Math.Clamp(clipThresh, 0f, 1f);
        }
        if (floats.TryGetValue("_AlphaCutoffThreshold", out var alphaCutThresh) && float.IsFinite(alphaCutThresh))
        {
            return Math.Clamp(alphaCutThresh, 0f, 1f);
        }
        if (floats.TryGetValue("_UseAlphaClip", out var uac) && uac >= 0.5f
            && floats.TryGetValue("_AlphaClip", out var ac) && float.IsFinite(ac) && ac > 0f && ac < 1f)
        {
            return Math.Clamp(ac, 0f, 1f);
        }

        return resolved;
    }

    internal static float ResolveEffectiveNormalScale(float pbrNormalScale, IReadOnlyDictionary<string, float>? floats)
    {
        float resolved = float.IsFinite(pbrNormalScale) ? Math.Clamp(pbrNormalScale, 0f, 4f) : 1f;
        if (floats == null || MathF.Abs(resolved - 1f) > 1e-4f)
        {
            return resolved;
        }

        foreach (var key in new[] { "_NormalStrength", "_NormalIntensity", "_NormalMapIntensity", "_NormalMapScale", "_Normal_Power", "_Base_NormalStrength" })
        {
            if (floats.TryGetValue(key, out var val) && float.IsFinite(val))
            {
                return Math.Clamp(val, 0f, 4f);
            }
        }

        return resolved;
    }

    internal static bool HasExplicitEmissionKeyword(IReadOnlySet<string>? keywords) =>
        keywords != null
        && (keywords.Contains("_EMISSION")
            || keywords.Contains("EMISSION")
            || keywords.Contains("_EMISSION_ON")
            || keywords.Contains("EMISSION_ON")
            || keywords.Contains("_EMISSION_TOGGLE_ON")
            || keywords.Contains("_EMISSIVE_ON")
            || keywords.Contains("_USE_EMISSION")
            || keywords.Contains("_MK_EMISSION")
            || keywords.Contains("_MK_EMISSION_MAP")
            || keywords.Contains("GLOW_ON")
            || keywords.Contains("GLOW11_GLOW_GLOWTEX")
            || keywords.Contains("_EMISSIVE_COLOR_MAP"));

    internal static System.Numerics.Vector3 ResolveEffectiveEmissionColor(
        System.Numerics.Vector3 pbrEmission,
        string? shaderName,
        IReadOnlyDictionary<string, Color>? colors,
        IReadOnlyDictionary<string, float>? floats,
        IReadOnlySet<string>? keywords,
        bool hasEmissionTexture,
        uint? lightmapFlags = null)
    {
        bool isTmpShader = !string.IsNullOrWhiteSpace(shaderName)
            && shaderName.StartsWith("TextMeshPro/", StringComparison.OrdinalIgnoreCase);

        bool hasEmissionKeyword = HasExplicitEmissionKeyword(keywords);
        if (lightmapFlags.HasValue
            && (lightmapFlags.Value & 4u) != 0
            && !hasEmissionTexture
            && !hasEmissionKeyword)
        {
            return System.Numerics.Vector3.Zero;
        }

        float? explicitToggle = null;
        if (floats != null)
        {
            if (floats.TryGetValue("_UseEmission", out var t0)) explicitToggle = t0;
            else if (floats.TryGetValue("_EnableEmission", out var t1)) explicitToggle = t1;
            else if (floats.TryGetValue("_EmissionEnabled", out var t2)) explicitToggle = t2;
            else if (floats.TryGetValue("_Emission_toggle", out var t3)) explicitToggle = t3;
        }

        if (explicitToggle.HasValue && explicitToggle.Value < 0.5f && !hasEmissionTexture && !hasEmissionKeyword)
        {
            return System.Numerics.Vector3.Zero;
        }

        // Prevent TextMeshPro _GlowColor from lighting up glyphs when GLOW_ON keyword is absent.
        if (isTmpShader && !hasEmissionTexture && (keywords == null || !keywords.Contains("GLOW_ON")))
        {
            bool hasExplicitStdEmission = colors != null && (colors.ContainsKey("_EmissionColor") || colors.ContainsKey("_EmissiveColor"));
            if (!hasExplicitStdEmission)
            {
                return System.Numerics.Vector3.Zero;
            }
        }

        var emission = pbrEmission;
        bool isSrgbLdrEmission = false;
        float useEmIntRaw = 0f;
        bool hasHdrpUseEmissiveIntensity = floats != null && floats.TryGetValue("_UseEmissiveIntensity", out useEmIntRaw);
        bool useHdrpEmissiveIntensity = hasHdrpUseEmissiveIntensity && float.IsFinite(useEmIntRaw) && useEmIntRaw >= 0.5f;

        if (emission.LengthSquared() <= 1e-6f && colors != null)
        {
            Color? customCol = null;
            if (colors.TryGetValue("_EmissionCol", out var c1)) customCol = c1;
            else if (colors.TryGetValue("_EmisColor", out var c2)) customCol = c2;
            else if (colors.TryGetValue("_EmmisiveColor", out var c3)) customCol = c3;
            else if (hasHdrpUseEmissiveIntensity && !useHdrpEmissiveIntensity && colors.TryGetValue("_EmissiveColor", out var cHdr))
            {
                customCol = cHdr;
            }
            else if (colors.TryGetValue("_EmissiveColorLDR", out var c4))
            {
                customCol = c4;
                isSrgbLdrEmission = true;
            }
            else if (colors.TryGetValue("_EmissiveColor", out var cHdrFallback))
            {
                customCol = cHdrFallback;
            }
            else if ((!isTmpShader || (keywords != null && keywords.Contains("GLOW_ON"))) && colors.TryGetValue("_GlowColor", out var c5)) customCol = c5;

            if (customCol.HasValue && (hasEmissionTexture || hasEmissionKeyword || (explicitToggle ?? 1f) >= 0.5f))
            {
                float er = float.IsFinite(customCol.Value.R) ? MathF.Max(0f, customCol.Value.R) : 0f;
                float eg = float.IsFinite(customCol.Value.G) ? MathF.Max(0f, customCol.Value.G) : 0f;
                float eb = float.IsFinite(customCol.Value.B) ? MathF.Max(0f, customCol.Value.B) : 0f;
                emission = isSrgbLdrEmission
                    ? new System.Numerics.Vector3(
                        ShaderPreviewRenderer.SrgbToLinearChannel(er),
                        ShaderPreviewRenderer.SrgbToLinearChannel(eg),
                        ShaderPreviewRenderer.SrgbToLinearChannel(eb))
                    : new System.Numerics.Vector3(er, eg, eb);
            }
        }

        if (emission.LengthSquared() > 1e-6f && floats != null)
        {
            float ResolveHdrpEmissiveLuminance(float rawIntensity)
            {
                int unit = 0;
                if (floats.TryGetValue("_EmissiveIntensityUnit", out float rawUnit) && float.IsFinite(rawUnit))
                {
                    unit = (int)MathF.Round(rawUnit);
                }
                return unit == 1
                    ? MathF.Pow(2f, rawIntensity - 3f)
                    : MathF.Max(0f, rawIntensity);
            }

            if (useHdrpEmissiveIntensity
                && isSrgbLdrEmission
                && floats.TryGetValue("_EmissiveIntensity", out var hdrpEmInt)
                && float.IsFinite(hdrpEmInt))
            {
                emission *= ResolveHdrpEmissiveLuminance(hdrpEmInt);
            }
            else if (!hasHdrpUseEmissiveIntensity && pbrEmission.LengthSquared() <= 1e-6f)
            {
                float intensity = 1f;
                if (isSrgbLdrEmission && floats.TryGetValue("_EmissiveIntensity", out var iHdrp) && float.IsFinite(iHdrp))
                    intensity = ResolveHdrpEmissiveLuminance(iHdrp);
                else if (floats.TryGetValue("_EmissionIntensity", out var i0) && float.IsFinite(i0) && i0 > 0f) intensity = i0;
                else if (floats.TryGetValue("_EmissionStrength", out var i1) && float.IsFinite(i1) && i1 > 0f) intensity = i1;
                else if (floats.TryGetValue("_EmisIntensity", out var i2) && float.IsFinite(i2) && i2 > 0f) intensity = i2;
                else if (floats.TryGetValue("_EmissionPower", out var i3) && float.IsFinite(i3) && i3 > 0f) intensity = i3;
                if (MathF.Abs(intensity - 1f) > 1e-4f)
                {
                    emission *= intensity;
                }
            }
        }

        if (hasEmissionTexture && emission.LengthSquared() <= 1e-6f)
        {
            emission = System.Numerics.Vector3.One;
        }

        return emission;
    }

    internal static float ResolveEmissiveExposureWeight(IReadOnlyDictionary<string, float>? floats)
    {
        if (floats != null
            && floats.TryGetValue("_EmissiveExposureWeight", out float weight)
            && float.IsFinite(weight))
        {
            return Math.Clamp(weight, 0f, 1f);
        }

        return 1f;
    }

    public static int MapMaskPackingKind(MaskMapPackingKind packing, string? slotName = null) =>
        SceneMaterialResolver.MapMaskPackingKind(packing, slotName);

    public static bool InferIsToon(MaterialPbrSurface? pbr, string? materialName, string? shaderName)
    {
        if (pbr != null
            && (pbr.Workflow == MaterialPbrWorkflow.ToonApproximation
                || pbr.SubFamily == ShaderPreviewSubFamily.CustomToon))
        {
            return true;
        }

        return ContainsToonHint(shaderName) || ContainsToonHint(materialName);
    }

    public static bool InferIsDoubleSided(
        MaterialPbrSurface? pbr,
        MaterialPbrAlphaMode alphaMode,
        string? materialName,
        string? shaderName,
        IReadOnlyDictionary<string, float>? floats = null,
        bool shaderCullOff = false,
        IEnumerable<string>? textureSlotNames = null)
    {
        if (shaderCullOff || pbr?.IsDoubleSided == true)
        {
            return true;
        }

        if (floats != null)
        {
            if (floats.TryGetValue("_DoubleSidedEnable", out var dsEnable) && dsEnable >= 0.5f) return true;
            if (floats.TryGetValue("_Cull", out var cull) && float.IsFinite(cull)) return cull < 0.5f;
            if (floats.TryGetValue("_CullMode", out var cullMode) && float.IsFinite(cullMode)) return cullMode < 0.5f;
            if (floats.TryGetValue("_CULL_MODE", out var cullModeUs) && float.IsFinite(cullModeUs)) return cullModeUs < 0.5f;
            if (floats.TryGetValue("_CULLINGMODE", out var cullingMode) && float.IsFinite(cullingMode)) return cullingMode < 0.5f;
            if (floats.TryGetValue("_CullModeForward", out var cullFwd) && float.IsFinite(cullFwd)) return cullFwd < 0.5f;
            if (floats.TryGetValue("_RenderFace", out var renderFace) && float.IsFinite(renderFace)) return renderFace < 0.5f;
        }

        if (alphaMode == MaterialPbrAlphaMode.Mask)
        {
            return true;
        }

        if (HasFoliageTextureSlot(pbr, textureSlotNames))
        {
            return true;
        }

        return ContainsDoubleSidedHint(shaderName)
            || ContainsDoubleSidedHint(materialName)
            || ContainsFoliageHint(shaderName)
            || ContainsFoliageHint(materialName);
    }

    public static bool InferIsVertexColorMaterial(
        string? shaderName,
        IReadOnlyDictionary<string, float>? floats = null,
        IReadOnlySet<string>? keywords = null)
    {
        if (!string.IsNullOrWhiteSpace(shaderName)
            && !shaderName.StartsWith("Mobile/VertexLit", StringComparison.OrdinalIgnoreCase)
            && (shaderName.Contains("VertexColor", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("VertexColour", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("VertexLit", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Vertex_Color", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Vertex-Color", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Legacy Shaders/Particles/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Mobile/Particles/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("UI/", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (keywords != null
            && (keywords.Contains("_VERTEXCOLOR")
                || keywords.Contains("_VERTEX_COLOR")
                || keywords.Contains("_USE_VERTEX_COLOR")
                || keywords.Contains("VERTEXCOLOR_ON")))
        {
            return true;
        }

        if (floats != null)
        {
            if (floats.TryGetValue("_UseVertexColor", out var uvc) && uvc >= 0.5f) return true;
            if (floats.TryGetValue("_VertexColor", out var vc) && vc >= 0.5f) return true;
            if (floats.TryGetValue("_VertexColors", out var vcs) && vcs >= 0.5f) return true;
            if (floats.TryGetValue("_EnableVertexColor", out var evc) && evc >= 0.5f) return true;
        }

        return false;
    }

    public static Scene3DShadingMode ClassifyShadingMode(
        bool isUnlit,
        bool isToon,
        bool hasDiffuseTexture,
        bool hasSecondaryPbrMaps,
        bool hasMaterialOrShaderIdentity)
    {
        if (isUnlit)
        {
            return Scene3DShadingMode.Unlit;
        }

        if (isToon)
        {
            return Scene3DShadingMode.ToonApproximation;
        }

        if (!hasDiffuseTexture && !hasSecondaryPbrMaps && !hasMaterialOrShaderIdentity)
        {
            return Scene3DShadingMode.BasicFallback;
        }

        return Scene3DShadingMode.PbrApproximation;
    }

    private static Scene3DShadingMode InferCachedItemShadingMode(CachedScene3DInstanceEntry entry)
    {
        if (entry.IsUnlit)
        {
            return Scene3DShadingMode.Unlit;
        }

        bool hasTexture = entry.TextureIndex >= 0;
        bool hasCustomPbr = entry.Metallic > 0.001f
            || MathF.Abs(entry.Roughness - 0.65f) > 0.001f
            || entry.EmissionColor.LengthSquared() > 1e-6f
            || entry.AlphaMode != 0;

        if (!hasTexture && !hasCustomPbr)
        {
            return Scene3DShadingMode.BasicFallback;
        }

        return Scene3DShadingMode.PbrApproximation;
    }

    private static bool ContainsToonHint(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("toon", StringComparison.OrdinalIgnoreCase)
            || name.Contains("mtoon", StringComparison.OrdinalIgnoreCase)
            || name.Contains("liltoon", StringComparison.OrdinalIgnoreCase)
            || name.Contains("flatlit", StringComparison.OrdinalIgnoreCase)
            || name.Contains("celshade", StringComparison.OrdinalIgnoreCase)
            || ContainsTokenWord(name, "cel")
            || ContainsTokenWord(name, "uts")
            || ContainsTokenWord(name, "npr");
    }

    private static bool ContainsDoubleSidedHint(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("doublesided", StringComparison.OrdinalIgnoreCase)
            || name.Contains("double_sided", StringComparison.OrdinalIgnoreCase)
            || name.Contains("twosided", StringComparison.OrdinalIgnoreCase)
            || name.Contains("two_sided", StringComparison.OrdinalIgnoreCase)
            || name.Contains("culloff", StringComparison.OrdinalIgnoreCase)
            || name.Contains("cull_off", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsTokenWord(string source, string token)
    {
        int idx = source.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(source[idx - 1]);
            int end = idx + token.Length;
            bool rightOk = end >= source.Length || !char.IsLetterOrDigit(source[end]);
            if (leftOk && rightOk)
            {
                return true;
            }
            idx = source.IndexOf(token, idx + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    /// <summary>
    /// Converts a Unity left-handed transform matrix into right-handed OpenGL space by conjugating
    /// with the X-reflection matrix F = diag(-1, 1, 1, 1), matching ModelConverter.cs's exact
    /// position (-X, Y, Z) and quaternion (qx, -qy, -qz, qw) conversion so signs and geometry are never mirrored.
    /// </summary>
    public static Matrix4x4 ConvertLeftHandedMatrixToRightHanded(Matrix4x4 m) => new(
        m.M11, -m.M12, -m.M13, m.M14,
        -m.M21, m.M22, m.M23, m.M24,
        -m.M31, m.M32, m.M33, m.M34,
        -m.M41, m.M42, m.M43, m.M44);

    /// <summary>
    /// Prevents Unity PBR map multipliers (e.g. _Metallic = 1.0 and _Smoothness = 1.0 when driven by a
    /// _MetallicGlossMap or _MaskMap) from rendering matte architectural surfaces as mirror chrome in
    /// the single-texture instanced scene shader.
    /// </summary>
    public static void ClampSceneInstancedPbrScalars(MaterialPbrSurface pbr, out float metallic, out float roughness)
    {
        ArgumentNullException.ThrowIfNull(pbr);
        metallic = float.IsFinite(pbr.Metallic) ? Math.Clamp(pbr.Metallic, 0f, 1f) : 0f;
        if (ShaderConversionClassifier.IsHdrpShader(pbr.ShaderName) && pbr.MetallicRoughnessOrMaskSlot is not { HasAssignedTexture: true })
        {
            roughness = Math.Clamp(pbr.Roughness, 0f, 1f);
            return;
        }
        roughness = float.IsFinite(pbr.Roughness) ? Math.Clamp(pbr.Roughness, 0.08f, 1f) : 0.65f;

        bool drivenByMaskMap = pbr.MetallicRoughnessOrMaskSlot != null;
        if (drivenByMaskMap && pbr.SubFamily != ShaderPreviewSubFamily.CustomWaterOrGlass)
        {
            if (metallic >= 0.90f)
            {
                metallic = 0.15f;
            }
            else
            {
                metallic = Math.Min(metallic, 0.35f);
            }

            roughness = Math.Max(roughness, 0.68f);
        }
        else if (pbr.SubFamily == ShaderPreviewSubFamily.CustomWaterOrGlass)
        {
            metallic = Math.Min(metallic, 0.15f);
            roughness = Math.Min(roughness, 0.25f);
        }
        else
        {
            roughness = Math.Max(roughness, 0.28f);
        }
    }

    public static MaterialPbrAlphaMode InferSceneAlphaMode(
        MaterialPbrSurface pbr,
        string? materialName,
        string? shaderName,
        bool shaderHasCutoutTag = false,
        bool shaderHasTransparentTag = false,
        bool shaderForwardPassIsBlend = false,
        IReadOnlyDictionary<string, float>? floats = null,
        IEnumerable<string>? textureSlotNames = null)
    {
        if (pbr.AlphaMode != MaterialPbrAlphaMode.Opaque)
        {
            return pbr.AlphaMode;
        }

        if (shaderHasCutoutTag)
        {
            return MaterialPbrAlphaMode.Mask;
        }

        if (shaderHasTransparentTag || shaderForwardPassIsBlend)
        {
            return MaterialPbrAlphaMode.Blend;
        }

        if (pbr.SubFamily == ShaderPreviewSubFamily.CustomFoliage)
        {
            return MaterialPbrAlphaMode.Mask;
        }

        bool hasFoliageSlot = HasFoliageTextureSlot(pbr, textureSlotNames);
        if (hasFoliageSlot)
        {
            return MaterialPbrAlphaMode.Mask;
        }

        if (floats != null)
        {
            bool useAlphaClipPresent = floats.TryGetValue("_UseAlphaClip", out var useAlphaClipVal);
            bool alphaClipActive = useAlphaClipPresent
                ? useAlphaClipVal >= 0.5f
                : (floats.TryGetValue("_AlphaClip", out var alphaClip) && alphaClip >= 0.5f);
            if (alphaClipActive
                || (floats.TryGetValue("_AlphaClipping", out var alphaClipping) && alphaClipping >= 0.5f)
                || (floats.TryGetValue("_AlphaCutoffEnable", out var alphaCutoffEnable) && alphaCutoffEnable >= 0.5f)
                || (floats.TryGetValue("_AlphaTest", out var alphaTest) && alphaTest >= 0.5f)
                || (floats.TryGetValue("_UseClip", out var useClip) && useClip >= 0.5f)
                || (floats.TryGetValue("_Cutout_toggle", out var cutoutToggle) && cutoutToggle >= 0.5f)
                || (floats.TryGetValue("_AClip", out var aClip) && aClip >= 0.5f))
            {
                return MaterialPbrAlphaMode.Mask;
            }

            if ((floats.TryGetValue("_ClipThreshold", out var clipThresh) && float.IsFinite(clipThresh) && clipThresh > 0.001f && clipThresh < 0.999f)
                || (floats.TryGetValue("_AlphaClipThreshold", out var alphaClipThresh) && float.IsFinite(alphaClipThresh) && alphaClipThresh > 0.001f && alphaClipThresh < 0.999f)
                || (floats.TryGetValue("_Clipping_Level", out var clipLevel) && float.IsFinite(clipLevel) && clipLevel > 0.001f && clipLevel < 0.999f)
                || (floats.TryGetValue("_MaskClipValue", out var maskClipVal) && float.IsFinite(maskClipVal) && maskClipVal > 0.001f && maskClipVal < 0.999f))
            {
                return MaterialPbrAlphaMode.Mask;
            }

            if ((ContainsFoliageHint(shaderName) || ContainsFoliageHint(materialName))
                && ((floats.TryGetValue("_Cutoff", out var cutoff) && float.IsFinite(cutoff) && cutoff > 0.001f && cutoff < 0.999f)
                    || (floats.TryGetValue("_AlphaCutoff", out var alphaCutoff) && float.IsFinite(alphaCutoff) && alphaCutoff > 0.001f && alphaCutoff < 0.999f)))
            {
                return MaterialPbrAlphaMode.Mask;
            }
        }

        if (ContainsCutoutHint(shaderName) || ContainsCutoutHint(materialName))
        {
            return MaterialPbrAlphaMode.Mask;
        }

        if (ContainsTransparentHint(shaderName) || ContainsTransparentHint(materialName))
        {
            return MaterialPbrAlphaMode.Blend;
        }

        return MaterialPbrAlphaMode.Opaque;
    }

    private static bool HasFoliageTextureSlot(MaterialPbrSurface? pbr, IEnumerable<string>? textureSlotNames)
    {
        if (!string.IsNullOrWhiteSpace(pbr?.BaseColorSlot?.PropertyName)
            && IsFoliageLeafSlotName(pbr!.BaseColorSlot!.PropertyName))
        {
            return true;
        }

        if (textureSlotNames != null)
        {
            foreach (var slot in textureSlotNames)
            {
                if (!string.IsNullOrWhiteSpace(slot) && IsFoliageLeafSlotName(slot))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsFoliageLeafSlotName(string slotName) =>
        string.Equals(slotName, "_LeafTex", StringComparison.OrdinalIgnoreCase)
        || string.Equals(slotName, "_LeavesMap", StringComparison.OrdinalIgnoreCase)
        || string.Equals(slotName, "_LeavesTex", StringComparison.OrdinalIgnoreCase)
        || string.Equals(slotName, "_FoliageMap", StringComparison.OrdinalIgnoreCase)
        || string.Equals(slotName, "_FoliageTex", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] FoliageHintTokens =
    [
        "foliage", "leaf", "leaves", "tree", "trees", "vegetation", "speedtree",
        "grass", "bush", "bushes", "fern", "ferns", "frond", "fronds",
        "canopy", "shrub", "shrubs", "hedge", "hedges", "vine", "vines"
    ];

    private static readonly string[] CutoutExtraHintTokens =
    [
        "cutout", "alphatest", "alphaclip", "billboard",
        "fence", "fences", "grate", "grates", "grating",
        "chainlink", "wire", "wires", "branch", "branches", "flower", "flowers"
    ];

    internal static bool ContainsHintToken(string? name, ReadOnlySpan<string> tokens)
    {
        if (string.IsNullOrWhiteSpace(name) || tokens.IsEmpty)
        {
            return false;
        }

        static bool MatchesAny(ReadOnlySpan<char> candidate, ReadOnlySpan<string> allowed)
        {
            for (int t = 0; t < allowed.Length; t++)
            {
                if (candidate.Equals(allowed[t].AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        static bool MatchesPair(ReadOnlySpan<char> first, ReadOnlySpan<char> second, ReadOnlySpan<string> allowed)
        {
            int total = first.Length + second.Length;
            if (total <= 0 || total > 64)
            {
                return false;
            }

            Span<char> combined = stackalloc char[total];
            first.CopyTo(combined);
            second.CopyTo(combined[first.Length..]);
            return MatchesAny(combined, allowed);
        }

        ReadOnlySpan<char> span = name.AsSpan();
        int prevSubStart = -1;
        int prevSubLen = 0;
        int i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && !char.IsLetter(span[i]))
            {
                i++;
            }

            if (i >= span.Length)
            {
                break;
            }

            int segStart = i;
            while (i < span.Length && char.IsLetter(span[i]))
            {
                i++;
            }

            ReadOnlySpan<char> segment = span[segStart..i];
            if (MatchesAny(segment, tokens))
            {
                return true;
            }

            // Split CamelCase / PascalCase sub-tokens within each letter segment (e.g. TreeLeaf -> Tree, Leaf;
            // StreetRoad -> Street, Road; pineTree -> pine, Tree).
            int subStart = 0;
            for (int j = 1; j <= segment.Length; j++)
            {
                bool isBoundary = j == segment.Length
                    || (char.IsLower(segment[j - 1]) && char.IsUpper(segment[j]))
                    || (j + 1 < segment.Length && char.IsUpper(segment[j - 1]) && char.IsUpper(segment[j]) && char.IsLower(segment[j + 1]));
                if (!isBoundary)
                {
                    continue;
                }

                ReadOnlySpan<char> sub = segment[subStart..j];
                if (MatchesAny(sub, tokens))
                {
                    return true;
                }

                if (prevSubStart >= 0 && MatchesPair(span.Slice(prevSubStart, prevSubLen), sub, tokens))
                {
                    return true;
                }

                prevSubStart = segStart + subStart;
                prevSubLen = sub.Length;
                subStart = j;
            }
        }

        return false;
    }

    internal static bool ContainsFoliageHint(string? name) =>
        ContainsHintToken(name, FoliageHintTokens);

    internal static bool ContainsCutoutHint(string? name) =>
        ContainsHintToken(name, FoliageHintTokens) || ContainsHintToken(name, CutoutExtraHintTokens);

    private static bool ContainsTransparentHint(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("decal", StringComparison.OrdinalIgnoreCase)
            || name.Contains("transparent", StringComparison.OrdinalIgnoreCase)
            || name.Contains("glass", StringComparison.OrdinalIgnoreCase)
            || MaterialPbrApproximationResolver.IsWaterName(name);
    }

    public static System.Numerics.Vector4 ExtractUvScaleOffset(UnityTexEnv? env)
    {
        if (env == null) return new System.Numerics.Vector4(1f, 1f, 0f, 0f);
        float sx = float.IsFinite(env.m_Scale.X) && MathF.Abs(env.m_Scale.X) > 1e-5f ? env.m_Scale.X : 1f;
        float sy = float.IsFinite(env.m_Scale.Y) && MathF.Abs(env.m_Scale.Y) > 1e-5f ? env.m_Scale.Y : 1f;
        float ox = float.IsFinite(env.m_Offset.X) ? env.m_Offset.X : 0f;
        float oy = float.IsFinite(env.m_Offset.Y) ? env.m_Offset.Y : 0f;
        return new System.Numerics.Vector4(sx, sy, ox, oy);
    }

    internal static bool IsLikelyAuxiliaryHelper(string? goName, string hierarchyPath, string? matName)
    {
        if (!string.IsNullOrEmpty(goName) && goName.AsSpan().ContainsAny(AuxiliaryNameSearchValues))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(hierarchyPath) && hierarchyPath.AsSpan().ContainsAny(AuxiliaryNameSearchValues))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(matName) && matName.AsSpan().ContainsAny(AuxiliaryMaterialSearchValues))
        {
            return true;
        }
        return false;
    }

    internal static bool ResolveEffectiveActive(GameObject go, Transform tr, Dictionary<Transform, bool> cache)
    {
        if (cache.TryGetValue(tr, out bool cached)) return cached;
        bool active = go.m_IsActive;
        if (active && tr.m_Father != null && tr.m_Father.TryGet(out var parentTr) && parentTr != null)
        {
            if (parentTr.m_GameObject != null && parentTr.m_GameObject.TryGet(out var parentGo) && parentGo != null)
            {
                active = ResolveEffectiveActive(parentGo, parentTr, cache);
            }
        }
        cache[tr] = active;
        return active;
    }

    internal static Transform? ResolveTransform(GameObject go)
    {
        if (go.m_Transform != null) return go.m_Transform;
        if (go.m_Components == null) return null;
        foreach (var compPtr in go.m_Components)
        {
            if (compPtr.TryGet(out var comp) && comp is Transform tr)
            {
                return tr;
            }
        }
        return null;
    }

    internal static Matrix4x4 ResolveWorldMatrix(Transform tr, Dictionary<Transform, Matrix4x4> cache, HashSet<Transform> visiting)
    {
        if (cache.TryGetValue(tr, out var cached)) return cached;
        visiting.Clear();
        return ResolveWorldMatrixCore(tr, cache, visiting);
    }

    private static Matrix4x4 ResolveWorldMatrixCore(Transform tr, Dictionary<Transform, Matrix4x4> cache, HashSet<Transform> visiting)
    {
        if (cache.TryGetValue(tr, out var cached)) return cached;
        if (!visiting.Add(tr)) return Matrix4x4.Identity;

        var local = BuildLocalMatrix(tr);
        Matrix4x4 world = local;
        if (tr.m_Father != null && tr.m_Father.TryGet(out var parent) && parent != null)
        {
            world = local * ResolveWorldMatrixCore(parent, cache, visiting);
        }

        visiting.Remove(tr);
        cache[tr] = world;
        return world;
    }

    private static Matrix4x4 BuildLocalMatrix(Transform tr)
        => Scene3DFlatTransformSolver.BuildLocalMatrixDirect(tr);

    internal static string ResolveHierarchyPath(Transform tr, Dictionary<Transform, string> cache, HashSet<Transform> visiting)
    {
        if (cache.TryGetValue(tr, out var cached)) return cached;
        visiting.Clear();
        return ResolveHierarchyPathCore(tr, cache, visiting);
    }

    private static string ResolveHierarchyPathCore(Transform tr, Dictionary<Transform, string> cache, HashSet<Transform> visiting)
    {
        if (cache.TryGetValue(tr, out var cached)) return cached;
        if (!visiting.Add(tr)) return string.Empty;

        string selfName = tr.m_GameObject != null && tr.m_GameObject.TryGet(out var go) && !string.IsNullOrWhiteSpace(go?.m_Name)
            ? go!.m_Name
            : "GameObject";
        string path = selfName;
        if (tr.m_Father != null && tr.m_Father.TryGet(out var parent) && parent != null)
        {
            string parentPath = ResolveHierarchyPathCore(parent, cache, visiting);
            if (!string.IsNullOrEmpty(parentPath)) path = parentPath + "/" + selfName;
        }

        visiting.Remove(tr);
        cache[tr] = path;
        return path;
    }

    private static void ComputeLocalBoundsForSubMeshes(
        Mesh mesh,
        int firstSubMesh,
        int subMeshCount,
        out System.Numerics.Vector3 min,
        out System.Numerics.Vector3 max)
    {
        if (subMeshCount > 0 && mesh.m_SubMeshes != null && firstSubMesh < mesh.m_SubMeshes.Length)
        {
            min = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            max = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            bool any = false;
            int end = Math.Min(mesh.m_SubMeshes.Length, firstSubMesh + subMeshCount);
            for (int s = firstSubMesh; s < end; s++)
            {
                var sm = mesh.m_SubMeshes[s];
                if (sm.localAABB != null)
                {
                    // Mirror X into right-handed space to match BuildUniqueMeshCpuPayload (-x, y, z)
                    var c = new System.Numerics.Vector3(-sm.localAABB.m_Center.X, sm.localAABB.m_Center.Y, sm.localAABB.m_Center.Z);
                    var e = new System.Numerics.Vector3(MathF.Abs(sm.localAABB.m_Extent.X), MathF.Abs(sm.localAABB.m_Extent.Y), MathF.Abs(sm.localAABB.m_Extent.Z));
                    if (e.LengthSquared() > 1e-8f)
                    {
                        ExpandSceneBounds(c - e, c + e, ref min, ref max, ref any);
                    }
                }
            }
            if (any) return;
        }

        min = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        max = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        var verts = mesh.m_Vertices;
        if (verts == null || verts.Length < 3)
        {
            min = System.Numerics.Vector3.Zero;
            max = System.Numerics.Vector3.Zero;
            return;
        }
        int posStride = verts.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        int count = Math.Min(mesh.m_VertexCount, verts.Length / posStride);
        for (int i = 0; i < count; i++)
        {
            int po = i * posStride;
            float x = -verts[po + 0];
            float y = verts[po + 1];
            float z = verts[po + 2];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
            if (x < min.X) min.X = x;
            if (y < min.Y) min.Y = y;
            if (z < min.Z) min.Z = z;
            if (x > max.X) max.X = x;
            if (y > max.Y) max.Y = y;
            if (z > max.Z) max.Z = z;
        }
        if (float.IsInfinity(min.X))
        {
            min = System.Numerics.Vector3.Zero;
            max = System.Numerics.Vector3.Zero;
        }
    }

    internal static void ComputeLocalBoundsFromPoints(Vector3[] points, out System.Numerics.Vector3 min, out System.Numerics.Vector3 max)
    {
        min = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        max = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        for (int i = 0; i < points.Length; i++)
        {
            var p = new System.Numerics.Vector3(-points[i].X, points[i].Y, points[i].Z);
            min = System.Numerics.Vector3.Min(min, p);
            max = System.Numerics.Vector3.Max(max, p);
        }
        if (float.IsInfinity(min.X))
        {
            min = System.Numerics.Vector3.Zero;
            max = System.Numerics.Vector3.Zero;
        }
    }

    internal static void TransformAabb(
        System.Numerics.Vector3 localMin,
        System.Numerics.Vector3 localMax,
        Matrix4x4 world,
        out System.Numerics.Vector3 worldMin,
        out System.Numerics.Vector3 worldMax)
    {
        var center = (localMin + localMax) * 0.5f;
        var extent = (localMax - localMin) * 0.5f;
        var wc = System.Numerics.Vector3.Transform(center, world);
        float ex = MathF.Abs(world.M11) * extent.X + MathF.Abs(world.M21) * extent.Y + MathF.Abs(world.M31) * extent.Z;
        float ey = MathF.Abs(world.M12) * extent.X + MathF.Abs(world.M22) * extent.Y + MathF.Abs(world.M32) * extent.Z;
        float ez = MathF.Abs(world.M13) * extent.X + MathF.Abs(world.M23) * extent.Y + MathF.Abs(world.M33) * extent.Z;
        var we = new System.Numerics.Vector3(ex, ey, ez);
        worldMin = wc - we;
        worldMax = wc + we;
    }

    internal static void ExpandSceneBounds(
        System.Numerics.Vector3 min,
        System.Numerics.Vector3 max,
        ref System.Numerics.Vector3 sceneMin,
        ref System.Numerics.Vector3 sceneMax,
        ref bool hasBounds)
    {
        if (!float.IsFinite(min.X) || !float.IsFinite(max.X)) return;
        if (!hasBounds)
        {
            sceneMin = min;
            sceneMax = max;
            hasBounds = true;
            return;
        }
        sceneMin = System.Numerics.Vector3.Min(sceneMin, min);
        sceneMax = System.Numerics.Vector3.Max(sceneMax, max);
    }
}

/// <summary>
/// Pure, headless-testable 3D ray picker supporting slab AABB broad-phase sorting
/// and exact Möller–Trumbore ray-triangle narrow-phase hit testing against deduplicated
/// right-handed occluder meshes.
/// </summary>
public static class Scene3DRayPicker
{
    public readonly struct AabbCandidate
    {
        public AabbCandidate(
            Scene3DRenderItem item,
            float tEnter,
            float tExit,
            float aabbVolume,
            Matrix4x4 world)
        {
            Item = item;
            TEnter = tEnter;
            TExit = tExit;
            TAabb = tEnter >= 0f ? tEnter : 0f;
            AabbVolume = aabbVolume;
            World = world;
        }

        public Scene3DRenderItem Item { get; }
        public float TEnter { get; }
        public float TExit { get; }
        public float TAabb { get; }
        public bool IsEnclosing => TEnter < 0f;
        public float AabbVolume { get; }
        public Matrix4x4 World { get; }
    }

    public static bool CreateCameraRayFromViewportPoint(
        float x,
        float y,
        float viewportWidth,
        float viewportHeight,
        in Matrix4x4 viewProj,
        out System.Numerics.Vector3 rayOrigin,
        out System.Numerics.Vector3 rayDirection)
    {
        rayOrigin = System.Numerics.Vector3.Zero;
        rayDirection = System.Numerics.Vector3.UnitZ;
        if (viewportWidth <= 1e-4f || viewportHeight <= 1e-4f)
        {
            return false;
        }

        if (!Matrix4x4.Invert(viewProj, out var invVp))
        {
            return false;
        }

        float ndcX = (2f * x / viewportWidth) - 1f;
        float ndcY = 1f - (2f * y / viewportHeight);

        var nearClip = new System.Numerics.Vector4(ndcX, ndcY, -1f, 1f);
        var farClip = new System.Numerics.Vector4(ndcX, ndcY, 1f, 1f);
        var nearWorld4 = System.Numerics.Vector4.Transform(nearClip, invVp);
        var farWorld4 = System.Numerics.Vector4.Transform(farClip, invVp);
        if (MathF.Abs(nearWorld4.W) < 1e-7f || MathF.Abs(farWorld4.W) < 1e-7f)
        {
            return false;
        }

        var nearWorld = new System.Numerics.Vector3(nearWorld4.X, nearWorld4.Y, nearWorld4.Z) / nearWorld4.W;
        var farWorld = new System.Numerics.Vector3(farWorld4.X, farWorld4.Y, farWorld4.Z) / farWorld4.W;
        var dir = farWorld - nearWorld;
        float lenSq = dir.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-12f)
        {
            return false;
        }

        rayOrigin = nearWorld;
        rayDirection = dir / MathF.Sqrt(lenSq);
        return true;
    }

    public static List<AabbCandidate> CollectRayAabbCandidates(
        System.Numerics.Vector3 rayOrigin,
        System.Numerics.Vector3 normalizedRayDirection,
        Scene3DPreviewSnapshot snapshot,
        Func<Scene3DRenderItem, bool>? visibilityFilter = null,
        Func<Scene3DRenderItem, Matrix4x4?>? worldMatrixOverride = null,
        float minDistance = 0f)
    {
        var candidates = new List<AabbCandidate>(32);
        if (snapshot == null || snapshot.Items.Count == 0)
        {
            return candidates;
        }

        var items = snapshot.Items;
        float clampedMinDist = float.IsFinite(minDistance) && minDistance > 0f ? minDistance : 0f;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null || item.IsShadowsOnly) continue;
            if (visibilityFilter != null && !visibilityFilter(item)) continue;

            var world = item.WorldMatrix;
            var worldMin = item.WorldMin;
            var worldMax = item.WorldMax;
            if (worldMatrixOverride != null && worldMatrixOverride(item) is { } overriddenWorld)
            {
                var uniqueMeshes = snapshot.UniqueMeshes;
                if ((uint)item.MeshIndex < (uint)uniqueMeshes.Count
                    && uniqueMeshes[item.MeshIndex] is { } mesh
                    && IsValidLocalBounds(mesh.LocalMin, mesh.LocalMax))
                {
                    Scene3DSceneBuilder.TransformAabb(mesh.LocalMin, mesh.LocalMax, overriddenWorld, out worldMin, out worldMax);
                }
                else if (Matrix4x4.Invert(item.WorldMatrix, out var invOriginal))
                {
                    Scene3DSceneBuilder.TransformAabb(item.WorldMin, item.WorldMax, invOriginal * overriddenWorld, out worldMin, out worldMax);
                }
                else
                {
                    var delta = overriddenWorld.Translation - item.WorldMatrix.Translation;
                    worldMin += delta;
                    worldMax += delta;
                }
                world = overriddenWorld;
            }

            if (TryIntersectRayAabb(rayOrigin, normalizedRayDirection, worldMin, worldMax, out float tEnter, out float tExit))
            {
                if (tExit < clampedMinDist) continue;
                var size = System.Numerics.Vector3.Max(worldMax - worldMin, System.Numerics.Vector3.Zero);
                float volume = size.X * size.Y * size.Z;
                if (!float.IsFinite(volume))
                {
                    volume = float.PositiveInfinity;
                }
                candidates.Add(new AabbCandidate(item, tEnter, tExit, volume, world));
            }
        }

        candidates.Sort(static (a, b) =>
        {
            int cmp = a.TAabb.CompareTo(b.TAabb);
            if (cmp != 0) return cmp;
            return a.TExit.CompareTo(b.TExit);
        });

        return candidates;
    }

    private static bool IsValidLocalBounds(System.Numerics.Vector3 min, System.Numerics.Vector3 max) =>
        float.IsFinite(min.X) && float.IsFinite(min.Y) && float.IsFinite(min.Z)
        && float.IsFinite(max.X) && float.IsFinite(max.Y) && float.IsFinite(max.Z)
        && max.X >= min.X && max.Y >= min.Y && max.Z >= min.Z
        && (max - min).LengthSquared() > 0f;

    public static Scene3DPickHit? PickClosestItem(
        System.Numerics.Vector3 rayOrigin,
        System.Numerics.Vector3 rayDirection,
        Scene3DPreviewSnapshot snapshot,
        Func<Scene3DRenderItem, bool>? visibilityFilter = null,
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluderMeshesByMeshIndex = null,
        Func<Scene3DRenderItem, Matrix4x4?>? worldMatrixOverride = null,
        Func<int, Scene3DOccluderMesh?>? resolveMeshTriangles = null,
        float minDistance = 0f)
    {
        if (snapshot == null || snapshot.Items.Count == 0)
        {
            return null;
        }

        float dirLenSq = rayDirection.LengthSquared();
        if (!float.IsFinite(dirLenSq) || dirLenSq < 1e-12f)
        {
            return null;
        }

        var dir = rayDirection / MathF.Sqrt(dirLenSq);
        float clampedMinDist = float.IsFinite(minDistance) && minDistance > 0f ? minDistance : 0f;
        var candidates = CollectRayAabbCandidates(rayOrigin, dir, snapshot, visibilityFilter, worldMatrixOverride, clampedMinDist);
        if (candidates.Count == 0)
        {
            return null;
        }

        var uniqueMeshes = snapshot.UniqueMeshes;
        float bestFrontTriDist = float.PositiveInfinity;
        Scene3DPickHit? bestFrontTriHit = null;

        float bestBackTriDist = float.PositiveInfinity;
        Scene3DPickHit? bestBackTriHit = null;

        float bestNonEnclosingAabbDist = float.PositiveInfinity;
        Scene3DPickHit? bestNonEnclosingAabbHit = null;

        float bestEnclosingAabbExitDist = float.PositiveInfinity;
        float bestEnclosingAabbVolume = float.PositiveInfinity;
        Scene3DPickHit? bestEnclosingAabbHit = null;

        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            // Only early-out once a real front-facing triangle hit is closer than all remaining AABBs.
            // Never allow an AABB fallback or an enclosing room box (TAabb == 0) to abort testing interior objects!
            if (candidate.TAabb > bestFrontTriDist)
            {
                break;
            }

            var item = candidate.Item;
            Scene3DOccluderMesh? occMesh = null;
            if (occluderMeshesByMeshIndex != null && occluderMeshesByMeshIndex.TryGetValue(item.MeshIndex, out var providedMesh) && providedMesh is { IsValid: true })
            {
                occMesh = providedMesh;
            }
            else if ((uint)item.MeshIndex < (uint)uniqueMeshes.Count)
            {
                var prepared = uniqueMeshes[item.MeshIndex].PreparedGeometry?.OccluderMesh;
                if (prepared is { IsValid: true })
                {
                    occMesh = prepared;
                }
            }

            if (occMesh == null && resolveMeshTriangles != null)
            {
                var resolved = resolveMeshTriangles(item.MeshIndex);
                if (resolved is { IsValid: true })
                {
                    occMesh = resolved;
                }
            }

            var candidateWorld = candidate.World;
            if (occMesh != null && Matrix4x4.Invert(candidateWorld, out var invWorld))
            {
                var localOrigin = System.Numerics.Vector3.Transform(rayOrigin, invWorld);
                var localDirUnnorm = System.Numerics.Vector3.TransformNormal(dir, invWorld);
                float localDirLenSq = localDirUnnorm.LengthSquared();
                if (float.IsFinite(localDirLenSq) && localDirLenSq > 1e-12f)
                {
                    var localDir = localDirUnnorm / MathF.Sqrt(localDirLenSq);
                    bool isDoubleSided = item.IsDoubleSided || item.AlphaMode != 0 || item.IsCollider;
                    bool flipWinding = Scene3DOcclusionCuller.ComputeUpper3x3Determinant(in candidateWorld) < 0f;

                    if (TryIntersectOccluderMesh(
                        localOrigin,
                        localDir,
                        occMesh,
                        isDoubleSided,
                        flipWinding,
                        out float frontLocalT,
                        out float backLocalT))
                    {
                        if (float.IsFinite(frontLocalT))
                        {
                            var localHit = localOrigin + localDir * frontLocalT;
                            var worldHit = System.Numerics.Vector3.Transform(localHit, candidateWorld);
                            float worldDist = System.Numerics.Vector3.Dot(worldHit - rayOrigin, dir);
                            if (float.IsFinite(worldDist) && worldDist >= clampedMinDist && worldDist < bestFrontTriDist)
                            {
                                bestFrontTriDist = worldDist;
                                bestFrontTriHit = new Scene3DPickHit(item, worldDist, worldHit, UsedTriangleTest: true);
                            }
                        }

                        if (float.IsFinite(backLocalT))
                        {
                            var localHit = localOrigin + localDir * backLocalT;
                            var worldHit = System.Numerics.Vector3.Transform(localHit, candidateWorld);
                            float worldDist = System.Numerics.Vector3.Dot(worldHit - rayOrigin, dir);
                            if (float.IsFinite(worldDist) && worldDist >= clampedMinDist && worldDist < bestBackTriDist)
                            {
                                bestBackTriDist = worldDist;
                                bestBackTriHit = new Scene3DPickHit(item, worldDist, worldHit, UsedTriangleTest: true);
                            }
                        }
                    }

                    // Mesh triangles existed: a miss on all triangles means the ray passed through empty AABB space.
                    continue;
                }
            }

            // Fallback to AABB hit distance ONLY when mesh triangles are unavailable.
            // Strictly separate non-enclosing interior/foreground boxes from enclosing room/house boxes so
            // standing inside a room AABB (tEnter < 0) NEVER steals clicks from objects inside the room!
            if (!candidate.IsEnclosing)
            {
                float hitDist = MathF.Max(candidate.TEnter, clampedMinDist);
                if (hitDist < bestNonEnclosingAabbDist)
                {
                    bestNonEnclosingAabbDist = hitDist;
                    bestNonEnclosingAabbHit = new Scene3DPickHit(
                        item,
                        hitDist,
                        rayOrigin + dir * hitDist,
                        UsedTriangleTest: false);
                }
            }
            else
            {
                float exitDist = MathF.Max(candidate.TExit, clampedMinDist);
                bool isCloserEnclosing = exitDist < bestEnclosingAabbExitDist - 1e-3f
                    || (MathF.Abs(exitDist - bestEnclosingAabbExitDist) <= 1e-3f && candidate.AabbVolume < bestEnclosingAabbVolume);
                if (isCloserEnclosing)
                {
                    bestEnclosingAabbExitDist = exitDist;
                    bestEnclosingAabbVolume = candidate.AabbVolume;
                    bestEnclosingAabbHit = new Scene3DPickHit(
                        item,
                        exitDist,
                        rayOrigin + dir * exitDist,
                        UsedTriangleTest: false);
                }
            }
        }

        if (bestFrontTriHit != null)
        {
            return bestFrontTriHit;
        }

        if (bestBackTriHit != null)
        {
            return bestBackTriHit;
        }

        return bestNonEnclosingAabbHit ?? bestEnclosingAabbHit;
    }

    public static bool TryIntersectRayAabb(
        System.Numerics.Vector3 origin,
        System.Numerics.Vector3 dir,
        System.Numerics.Vector3 min,
        System.Numerics.Vector3 max,
        out float tMin,
        out float tMax)
    {
        tMin = float.NegativeInfinity;
        tMax = float.PositiveInfinity;

        if (!IntersectSlab(origin.X, dir.X, min.X, max.X, ref tMin, ref tMax)) return false;
        if (!IntersectSlab(origin.Y, dir.Y, min.Y, max.Y, ref tMin, ref tMax)) return false;
        if (!IntersectSlab(origin.Z, dir.Z, min.Z, max.Z, ref tMin, ref tMax)) return false;

        return tMax >= MathF.Max(tMin, 0f);
    }

    private static bool IntersectSlab(float origin, float dir, float min, float max, ref float tMin, ref float tMax)
    {
        if (MathF.Abs(dir) < 1e-8f)
        {
            return origin >= min && origin <= max;
        }

        float invD = 1f / dir;
        float t0 = (min - origin) * invD;
        float t1 = (max - origin) * invD;
        if (t0 > t1)
        {
            (t0, t1) = (t1, t0);
        }

        if (t0 > tMin) tMin = t0;
        if (t1 < tMax) tMax = t1;
        return tMax >= tMin;
    }

    private static bool TryIntersectOccluderMesh(
        System.Numerics.Vector3 localOrigin,
        System.Numerics.Vector3 localDir,
        Scene3DOccluderMesh mesh,
        bool isDoubleSided,
        bool flipWinding,
        out float bestFrontLocalT,
        out float bestBackLocalT)
    {
        bestFrontLocalT = float.PositiveInfinity;
        bestBackLocalT = float.PositiveInfinity;
        var positions = mesh.Positions;
        var indices = mesh.Indices;
        int vertexCount = positions.Length / 3;
        bool hitAny = false;

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int i0 = indices[i];
            int i1 = indices[i + 1];
            int i2 = indices[i + 2];
            if ((uint)i0 >= (uint)vertexCount || (uint)i1 >= (uint)vertexCount || (uint)i2 >= (uint)vertexCount)
            {
                continue;
            }

            int o0 = i0 * 3;
            int o1 = i1 * 3;
            int o2 = i2 * 3;
            var v0 = new System.Numerics.Vector3(positions[o0], positions[o0 + 1], positions[o0 + 2]);
            var v1 = new System.Numerics.Vector3(positions[o1], positions[o1 + 1], positions[o1 + 2]);
            var v2 = new System.Numerics.Vector3(positions[o2], positions[o2 + 1], positions[o2 + 2]);

            if (TryIntersectRayTriangle(localOrigin, localDir, v0, v1, v2, out float t, out float det))
            {
                bool isFront = isDoubleSided || (flipWinding ? det < 0f : det > 0f);
                if (isFront)
                {
                    if (t < bestFrontLocalT)
                    {
                        bestFrontLocalT = t;
                    }
                }
                else if (t < bestBackLocalT)
                {
                    bestBackLocalT = t;
                }
                hitAny = true;
            }
        }

        return hitAny;
    }

    /// <summary>
    /// Two-sided Möller–Trumbore ray-triangle intersection (handles double-sided and mirrored geometry cleanly).
    /// </summary>
    public static bool TryIntersectRayTriangle(
        System.Numerics.Vector3 origin,
        System.Numerics.Vector3 dir,
        System.Numerics.Vector3 v0,
        System.Numerics.Vector3 v1,
        System.Numerics.Vector3 v2,
        out float t)
        => TryIntersectRayTriangle(origin, dir, v0, v1, v2, out t, out _);

    public static bool TryIntersectRayTriangle(
        System.Numerics.Vector3 origin,
        System.Numerics.Vector3 dir,
        System.Numerics.Vector3 v0,
        System.Numerics.Vector3 v1,
        System.Numerics.Vector3 v2,
        out float t,
        out float det)
    {
        t = 0f;
        det = 0f;
        const float epsilon = 1e-7f;
        var edge1 = v1 - v0;
        var edge2 = v2 - v0;
        var pvec = System.Numerics.Vector3.Cross(dir, edge2);
        det = System.Numerics.Vector3.Dot(edge1, pvec);
        if (MathF.Abs(det) < epsilon)
        {
            return false;
        }

        float invDet = 1f / det;
        var tvec = origin - v0;
        float u = System.Numerics.Vector3.Dot(tvec, pvec) * invDet;
        if (u < -1e-5f || u > 1f + 1e-5f)
        {
            return false;
        }

        var qvec = System.Numerics.Vector3.Cross(tvec, edge1);
        float v = System.Numerics.Vector3.Dot(dir, qvec) * invDet;
        if (v < -1e-5f || u + v > 1f + 1e-5f)
        {
            return false;
        }

        float hitT = System.Numerics.Vector3.Dot(edge2, qvec) * invDet;
        if (hitT < 0f || !float.IsFinite(hitT))
        {
            return false;
        }

        t = hitT;
        return true;
    }
}
