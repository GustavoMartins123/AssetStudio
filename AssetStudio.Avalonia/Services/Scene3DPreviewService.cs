#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;

/// <summary>
/// Compact right-handed GPU-ready vertex/index payload and position-only occluder mesh.
/// Holds zero references to <see cref="Mesh"/>, <see cref="SerializedFile"/>, or bundle streams,
/// and is immediately discarded after OpenGL VBO/EBO upload.
/// </summary>
public sealed class Scene3DMeshGeometryPayload
{
    public static readonly Scene3DMeshGeometryPayload Empty = new();

    public float[] InterleavedPosNormUv { get; init; } = Array.Empty<float>(); // [px,py,pz, nx,ny,nz, u,v] * vCount
    public int[] Indices { get; init; } = Array.Empty<int>();
    public Scene3DOccluderMesh? OccluderMesh { get; init; }
    public bool IsValid => InterleavedPosNormUv.Length >= Scene3DMeshGeometryBuilder.VertexFloatStride && Indices.Length >= 3;
    public long EstimatedCpuBytes => (long)InterleavedPosNormUv.Length * sizeof(float) + (long)Indices.Length * sizeof(int);
}

/// <summary>
/// Deduplicated GPU-ready mesh geometry shared by 1..N <see cref="Scene3DRenderItem"/> instances
/// (matching SceneGlbExporter's unique-mesh instancing model so 2,000+ renderers upload only ~100-300 meshes).
/// </summary>
public sealed class Scene3DUniqueMesh
{
    public int MeshIndex { get; init; }
    public string Name { get; init; } = string.Empty;
    public Mesh? SourceMesh { get; set; }
    public Scene3DMeshGeometryPayload? PreparedGeometry { get; set; }
    public ColliderMeshGeometry? ColliderGeometry { get; init; }
    public string MeshSourceFileName { get; init; } = string.Empty;
    public long MeshPathId { get; init; }
    public int FirstSubMesh { get; init; }
    public int SubMeshCount { get; init; } // <= 0 means all submeshes
    public System.Numerics.Vector3 LocalMin { get; init; }
    public System.Numerics.Vector3 LocalMax { get; init; }
}

public sealed record Scene3DTextureRef(
    int TextureIndex,
    string AssetUniqueId,
    bool PreserveAlpha);

public sealed record Scene3DResolvedSurface(
    System.Numerics.Vector4 BaseColor,
    string TextureAssetId,
    System.Numerics.Vector4 UvScaleOffset,
    bool PreserveAlpha,
    string MaterialName,
    Texture2D? DirectTexture = null,
    float Metallic = 0f,
    float Roughness = 0.65f,
    float AlphaCutoff = 0.5f,
    int AlphaMode = 0, // 0=Opaque, 1=Mask/Cutout, 2=Blend
    bool IsUnlit = false,
    System.Numerics.Vector3 EmissionColor = default);

public sealed class Scene3DRenderItem
{
    public int Index { get; init; }
    public int MeshIndex { get; init; } = -1;
    public int TextureIndex { get; init; } = -1;
    public string Name { get; init; } = string.Empty;
    public string HierarchyPath { get; init; } = string.Empty;
    public int Layer { get; init; }
    public string LayerName { get; init; } = "Default";
    public bool IsActive { get; init; } = true;
    public bool IsCollider { get; init; }
    public ColliderKind? ColliderKind { get; init; }
    public bool IsTrigger { get; init; }
    public bool PreserveAlpha { get; init; }
    public float Metallic { get; init; }
    public float Roughness { get; init; } = 0.65f;
    public float AlphaCutoff { get; init; } = 0.5f;
    public int AlphaMode { get; init; } // 0=Opaque, 1=Mask, 2=Blend
    public bool IsUnlit { get; init; }
    public System.Numerics.Vector3 EmissionColor { get; init; }
    public Mesh? SourceMesh { get; set; }
    public ColliderMeshGeometry? ColliderGeometry { get; init; }
    public Matrix4x4 WorldMatrix { get; init; } = Matrix4x4.Identity;
    public System.Numerics.Vector3 WorldMin { get; init; }
    public System.Numerics.Vector3 WorldMax { get; init; }
    public System.Numerics.Vector4 Tint { get; init; } = new(0.80f, 0.82f, 0.86f, 1.0f);
    public System.Numerics.Vector4 UvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public long GameObjectPathId { get; init; }
    public string SourceFileName { get; init; } = string.Empty;
}

public sealed record SceneLayerSummary(int Layer, string Name, int ItemCount);

public sealed class Scene3DPreviewSnapshot
{
    public string SceneTitle { get; init; } = string.Empty;
    public IReadOnlyList<Scene3DUniqueMesh> UniqueMeshes { get; init; } = Array.Empty<Scene3DUniqueMesh>();
    public IReadOnlyList<Scene3DTextureRef> UniqueTextures { get; init; } = Array.Empty<Scene3DTextureRef>();
    public IReadOnlyDictionary<int, Texture2D>? DirectTexturesByIndex { get; set; }
    public IReadOnlyList<Scene3DRenderItem> Items { get; init; } = Array.Empty<Scene3DRenderItem>();
    public IReadOnlyList<SceneLayerSummary> Layers { get; init; } = Array.Empty<SceneLayerSummary>();
    public System.Numerics.Vector3 BoundsMin { get; init; }
    public System.Numerics.Vector3 BoundsMax { get; init; }
    /// <summary>
    /// Outlier-resistant framing bounds (IQR/percentile filtered) so a single far skybox or helper
    /// never pushes the camera kilometers away from the dense scene geometry.
    /// </summary>
    public System.Numerics.Vector3 FocusBoundsMin { get; init; }
    public System.Numerics.Vector3 FocusBoundsMax { get; init; }
    public int RendererItemCount { get; init; }
    public int ColliderItemCount { get; init; }
    public int UniqueMeshCount => UniqueMeshes.Count;
    public int UniqueTextureCount => UniqueTextures.Count;
    public int SkippedLodRendererCount { get; init; }
    public int SkippedAuxiliaryRendererCount { get; init; }

    /// <summary>
    /// Clears all strong references to Unity <see cref="Mesh"/> and <see cref="Texture2D"/> objects
    /// so their parent <see cref="SerializedFile"/> and bundle streams can be garbage-collected immediately.
    /// </summary>
    public void ReleaseRetainedUnityAssets()
    {
        for (int i = 0; i < UniqueMeshes.Count; i++)
        {
            UniqueMeshes[i].SourceMesh = null;
        }
        for (int i = 0; i < Items.Count; i++)
        {
            Items[i].SourceMesh = null;
        }
        DirectTexturesByIndex = null;
    }

    /// <summary>
    /// Releases temporary CPU vertex/index arrays on unique meshes after GPU VBO/EBO upload completes.
    /// </summary>
    public void ReleasePreparedMeshGeometries()
    {
        for (int i = 0; i < UniqueMeshes.Count; i++)
        {
            UniqueMeshes[i].PreparedGeometry = null;
        }
    }
}

/// <summary>
/// Pure CPU geometry packer converting Unity <see cref="Mesh"/> or <see cref="ColliderMeshGeometry"/>
/// into compact right-handed GPU-ready vertex/index buffers plus position-only occluder geometry.
/// </summary>
public static class Scene3DMeshGeometryBuilder
{
    public const int VertexFloatStride = 8; // 3 pos + 3 normal + 2 uv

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

        if (unique.ColliderGeometry != null)
        {
            return BuildFromCollider(unique.ColliderGeometry);
        }

        return Scene3DMeshGeometryPayload.Empty;
    }

    public static Scene3DMeshGeometryPayload BuildFromMesh(Mesh? mesh, int firstSubMesh = 0, int subMeshCount = 0)
    {
        if (mesh == null)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        mesh.EnsureProcessed();
        if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Indices == null || mesh.m_Indices.Count < 3)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        // Reuse the exact 3/4-component vertex and normal stride rules from MeshPreviewControl.MeshProcessing
        // and ModelConverter (Unity 6 SNorm16x4 / Float16x4 streams decode as 4-float elements!).
        int posStride = mesh.m_Vertices.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        int vCount = Math.Min(mesh.m_VertexCount, mesh.m_Vertices.Length / posStride);
        if (vCount <= 0)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        int normStride = mesh.m_Normals != null && mesh.m_Normals.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        bool hasNormals = mesh.m_Normals != null && mesh.m_Normals.Length >= vCount * normStride;

        int uvStride = 0;
        if (mesh.m_UV0 != null && vCount > 0 && mesh.m_UV0.Length >= vCount * 2 && mesh.m_UV0.Length % vCount == 0)
        {
            int comps = mesh.m_UV0.Length / vCount;
            if (comps >= 2 && comps <= 4)
            {
                uvStride = comps;
            }
        }
        bool hasUvs = uvStride >= 2;

        int validNormalCount = 0;
        var verts = new float[vCount * VertexFloatStride];
        for (int v = 0; v < vCount; v++)
        {
            int o = v * VertexFloatStride;
            int po = v * posStride;
            float vx = mesh.m_Vertices[po + 0];
            float vy = mesh.m_Vertices[po + 1];
            float vz = mesh.m_Vertices[po + 2];
            // Convert Unity left-handed (+X right, +Y up, +Z forward) to right-handed OpenGL
            // matching ModelConverter.cs (-X, Y, Z) so signs, buildings, and text are never mirrored.
            verts[o + 0] = float.IsFinite(vx) ? -vx : 0f;
            verts[o + 1] = float.IsFinite(vy) ? vy : 0f;
            verts[o + 2] = float.IsFinite(vz) ? vz : 0f;
            if (hasNormals)
            {
                int no = v * normStride;
                float nx = mesh.m_Normals![no + 0];
                float ny = mesh.m_Normals[no + 1];
                float nz = mesh.m_Normals[no + 2];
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

            if (hasUvs)
            {
                int uo = v * uvStride;
                float u = mesh.m_UV0![uo + 0];
                float vv = mesh.m_UV0[uo + 1];
                verts[o + 6] = float.IsFinite(u) ? u : 0f;
                verts[o + 7] = float.IsFinite(vv) ? vv : 0f;
            }
        }

        int[] indices = ExtractMeshSubMeshIndices(mesh, firstSubMesh, subMeshCount, vCount);
        if (indices.Length < 3)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        // Compact vertices when a static-batched submesh slice references only a small subset of a large shared vertex buffer!
        // This dramatically cuts VRAM and CPU staging size for static-batched Unity levels.
        if (subMeshCount > 0 && mesh.m_SubMeshes is { Length: > 1 } && indices.Length < vCount * 3)
        {
            CompactInterleavedSubMesh(ref verts, indices);
        }

        if ((!hasNormals || validNormalCount == 0) && indices.Length >= 3)
        {
            ComputeSmoothNormalsInPlace(verts, indices);
        }

        var occluderMesh = Scene3DOccluderMesh.FromInterleavedPosNormUv(verts, indices, VertexFloatStride);
        return new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = verts,
            Indices = indices,
            OccluderMesh = occluderMesh.IsValid ? occluderMesh : null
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

    private static void CompactInterleavedSubMesh(ref float[] verts, int[] indices)
    {
        int srcVertexCount = verts.Length / VertexFloatStride;
        if (srcVertexCount <= 0)
        {
            return;
        }

        var remap = new int[srcVertexCount];
        Array.Fill(remap, -1);
        int usedCount = 0;
        for (int i = 0; i < indices.Length; i++)
        {
            int srcIdx = indices[i];
            if ((uint)srcIdx >= (uint)srcVertexCount) continue;
            if (remap[srcIdx] < 0)
            {
                remap[srcIdx] = usedCount++;
            }
        }

        // Only compact when it actually saves meaningful memory (at least 25% reduction).
        if (usedCount <= 0 || usedCount * 4 >= srcVertexCount * 3)
        {
            return;
        }

        var compact = new float[usedCount * VertexFloatStride];
        for (int s = 0; s < srcVertexCount; s++)
        {
            int dst = remap[s];
            if (dst < 0) continue;
            Array.Copy(verts, s * VertexFloatStride, compact, dst * VertexFloatStride, VertexFloatStride);
        }

        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = remap[indices[i]];
        }

        verts = compact;
    }

    private static int[] ExtractMeshSubMeshIndices(Mesh mesh, int firstSubMesh, int subMeshCount, int vertexCount)
    {
        var src = mesh.m_Indices;
        if (src == null || src.Count < 3) return Array.Empty<int>();

        if (subMeshCount > 0 && mesh.m_SubMeshes != null && firstSubMesh < mesh.m_SubMeshes.Length)
        {
            int indexCursor = 0;
            int endSub = Math.Min(mesh.m_SubMeshes.Length, firstSubMesh + subMeshCount);
            var sliced = new List<int>();
            for (int s = 0; s < endSub; s++)
            {
                int count = (int)mesh.m_SubMeshes[s].indexCount;
                if (s >= firstSubMesh)
                {
                    int limit = Math.Min(src.Count, indexCursor + count);
                    for (int i = indexCursor; i + 2 < limit; i += 3)
                    {
                        uint i0 = src[i + 0];
                        uint i1 = src[i + 1];
                        uint i2 = src[i + 2];
                        if (i0 < (uint)vertexCount && i1 < (uint)vertexCount && i2 < (uint)vertexCount)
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
            if (sliced.Count >= 3) return sliced.ToArray();
        }

        var all = new List<int>(src.Count);
        for (int i = 0; i + 2 < src.Count; i += 3)
        {
            uint i0 = src[i + 0];
            uint i1 = src[i + 1];
            uint i2 = src[i + 2];
            if (i0 < (uint)vertexCount && i1 < (uint)vertexCount && i2 < (uint)vertexCount)
            {
                all.Add((int)i0);
                all.Add((int)i2);
                all.Add((int)i1);
            }
        }
        return all.ToArray();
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
    bool EnableOcclusionCulling = true);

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
    private static readonly string[] AuxiliaryNameMarkers =
    [
        "occlude", "ocllude", "occlusion", "navmesh", "minimap", "shadowonly", "shadow_proxy",
        "shadowproxy", "trigger", "volume", "collision", "collider", "hit_", "_hit", "blockout",
        "portal", "invisiblewall", "inviswall", "lightprobe", "reflectionprobe"
    ];

    private static readonly string[] MaterialColorPropertyNames =
    [
        "_BaseColor", "_Color", "_MainColor", "_AlbedoColor", "_DiffuseColor", "_TintColor", "_Tint"
    ];

    private sealed record UniqueMeshKey(Mesh Mesh, int FirstSubMesh, int SubMeshCount);

    public static string GetUnityLayerName(int layer) => layer switch
    {
        0 => "Default",
        1 => "TransparentFX",
        2 => "Ignore Raycast",
        4 => "Water",
        5 => "UI",
        _ => $"Layer {layer}"
    };

    public static Scene3DPreviewSnapshot BuildFromSerializedFiles(
        IReadOnlyList<SerializedFile> files,
        string? sceneTitle = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        var gameObjects = files
            .SelectMany(static f => f.Objects.OfType<GameObject>())
            .ToList();
        string title = !string.IsNullOrWhiteSpace(sceneTitle)
            ? sceneTitle!
            : (files.Count == 1 ? files[0].fileName : $"Scene ({files.Count} files)");
        return BuildFromGameObjects(gameObjects, title);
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

        // Reuse SceneGlbExporter's exact component hydration & LOD0 exclusion pass!
        var collected = new List<GameObject>(Math.Max(roots.Count * 8, 64));
        var visited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<GameObject>(Math.Max(roots.Count, 64));
        bool hasAnyLodGroup = false;
        var seenFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);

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

            if (!hasAnyLodGroup && go.assetsFile != null && seenFiles.Add(go.assetsFile))
            {
                var sf = go.assetsFile;
                if (sf.Objects != null)
                {
                    for (int oi = 0; oi < sf.Objects.Count; oi++)
                    {
                        if (sf.Objects[oi] is LODGroup)
                        {
                            hasAnyLodGroup = true;
                            break;
                        }
                    }
                }
            }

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
        var lodExclusions = hasAnyLodGroup
            ? ModelConverter.ComputeLodGroupExclusions(roots, targetLodLevel: 0, includeInactive: true)
            : null;
        return BuildFromGameObjectsCore(
            collected,
            sceneTitle,
            meshResolver,
            materialResolver,
            colliderMeshResolver,
            lodExclusions,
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
            lodExclusions: null,
            alreadyLinked: false,
            cancellationToken,
            progressCallback: null,
            surfaceResolver: null);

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
                MeshSourceFileName = entry.MeshSourceFileName,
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

            items.Add(new Scene3DRenderItem
            {
                Index = items.Count,
                MeshIndex = mappedIdx,
                TextureIndex = entry.TextureIndex,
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
                EmissionColor = entry.EmissionColor,
                SourceMesh = null,
                ColliderGeometry = uMesh.ColliderGeometry,
                WorldMatrix = entry.WorldMatrix,
                WorldMin = entry.WorldMin,
                WorldMax = entry.WorldMax,
                Tint = entry.Tint,
                UvScaleOffset = entry.UvScaleOffset,
                GameObjectPathId = entry.GameObjectPathId,
                SourceFileName = entry.SourceFileName
            });

            if (entry.IsCollider) colliderCount++;
            else rendererCount++;
        }

        var uniqueTextures = new List<Scene3DTextureRef>(layout.UniqueTextures.Count);
        for (int t = 0; t < layout.UniqueTextures.Count; t++)
        {
            var ct = layout.UniqueTextures[t];
            uniqueTextures.Add(new Scene3DTextureRef(ct.TextureIndex, ct.AssetUniqueId, ct.PreserveAlpha));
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
            BoundsMin = layout.BoundsMin,
            BoundsMax = layout.BoundsMax,
            FocusBoundsMin = layout.FocusBoundsMin,
            FocusBoundsMax = layout.FocusBoundsMax,
            RendererItemCount = rendererCount,
            ColliderItemCount = colliderCount,
            SkippedLodRendererCount = layout.SkippedLodRendererCount,
            SkippedAuxiliaryRendererCount = layout.SkippedAuxiliaryRendererCount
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
        Action<int, int, string>? progressCallback = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(resolveUniqueMesh);

        var cachedMeshes = layout.UniqueMeshes;
        var uniqueMeshes = new List<Scene3DUniqueMesh>(cachedMeshes.Count);
        var meshIndexRemap = new int[cachedMeshes.Count];
        Array.Fill(meshIndexRemap, -1);

        int resolvedMeshCount = 0;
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

            if (entry.MeshPathId == 0)
            {
                continue;
            }

            var mesh = resolveUniqueMesh(entry.MeshSourceFileName, entry.MeshPathId);
            if (mesh == null)
            {
                continue;
            }

            mesh.EnsureProcessed();
            if (mesh.m_VertexCount <= 0 || mesh.m_Vertices is not { Length: >= 3 })
            {
                continue;
            }

            int idx = uniqueMeshes.Count;
            uniqueMeshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = idx,
                Name = entry.Name,
                SourceMesh = mesh,
                MeshSourceFileName = entry.MeshSourceFileName,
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

            items.Add(new Scene3DRenderItem
            {
                Index = items.Count,
                MeshIndex = mappedIdx,
                TextureIndex = entry.TextureIndex,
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
                EmissionColor = entry.EmissionColor,
                SourceMesh = uMesh.SourceMesh,
                ColliderGeometry = uMesh.ColliderGeometry,
                WorldMatrix = entry.WorldMatrix,
                WorldMin = entry.WorldMin,
                WorldMax = entry.WorldMax,
                Tint = entry.Tint,
                UvScaleOffset = entry.UvScaleOffset,
                GameObjectPathId = entry.GameObjectPathId,
                SourceFileName = entry.SourceFileName
            });

            if (entry.IsCollider) colliderCount++;
            else rendererCount++;
        }

        var uniqueTextures = new List<Scene3DTextureRef>(layout.UniqueTextures.Count);
        for (int t = 0; t < layout.UniqueTextures.Count; t++)
        {
            var ct = layout.UniqueTextures[t];
            uniqueTextures.Add(new Scene3DTextureRef(ct.TextureIndex, ct.AssetUniqueId, ct.PreserveAlpha));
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
            BoundsMin = layout.BoundsMin,
            BoundsMax = layout.BoundsMax,
            FocusBoundsMin = layout.FocusBoundsMin,
            FocusBoundsMax = layout.FocusBoundsMax,
            RendererItemCount = rendererCount,
            ColliderItemCount = colliderCount,
            SkippedLodRendererCount = layout.SkippedLodRendererCount,
            SkippedAuxiliaryRendererCount = layout.SkippedAuxiliaryRendererCount
        };
    }

    private static Scene3DPreviewSnapshot BuildFromGameObjectsCore(
        IReadOnlyList<GameObject> gameObjects,
        string? sceneTitle,
        Func<Renderer, Mesh?>? meshResolver,
        Func<Renderer, Mesh, int, Material?>? materialResolver,
        Func<PPtr<Mesh>, Mesh?>? colliderMeshResolver,
        LodGroupExclusionResult? lodExclusions,
        bool alreadyLinked,
        CancellationToken cancellationToken,
        Action<int, int, string>? progressCallback,
        Func<Renderer, Mesh, int, Scene3DResolvedSurface?>? surfaceResolver)
    {
        ArgumentNullException.ThrowIfNull(gameObjects);
        var uniqueMeshes = new List<Scene3DUniqueMesh>(256);
        var meshKeyToIndex = new Dictionary<UniqueMeshKey, int>(256);
        var uniqueTextures = new List<Scene3DTextureRef>(128);
        var textureKeyToIndex = new Dictionary<(string AssetId, bool PreserveAlpha), int>();
        var directTexturesByIndex = new Dictionary<int, Texture2D>();
        var items = new List<Scene3DRenderItem>(Math.Max(64, gameObjects.Count / 3));
        var worldMatrixCache = new Dictionary<Transform, Matrix4x4>(Math.Max(64, gameObjects.Count / 2), ReferenceEqualityComparer.Instance);
        var hierarchyPathCache = new Dictionary<Transform, string>(Math.Max(64, gameObjects.Count / 3), ReferenceEqualityComparer.Instance);
        var activeHierarchyCache = new Dictionary<Transform, bool>(Math.Max(64, gameObjects.Count / 2), ReferenceEqualityComparer.Instance);
        var materialColorCache = new Dictionary<Material, System.Numerics.Vector4>(128, ReferenceEqualityComparer.Instance);
        var visitingScratch = new HashSet<Transform>(ReferenceEqualityComparer.Instance);
        var layerCounts = new int[32];

        int InternTexture(string? assetUniqueId, bool preserveAlpha, Texture2D? directTexture)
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

            var key = (effectiveId!, preserveAlpha);
            if (!textureKeyToIndex.TryGetValue(key, out int texIdx))
            {
                texIdx = uniqueTextures.Count;
                uniqueTextures.Add(new Scene3DTextureRef(texIdx, effectiveId!, preserveAlpha));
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
            if (!alreadyLinked)
            {
                SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
            }

            // Fast pre-check: skip empty transform-only GameObjects (often 70%+ of a 50k-object scene!)
            // WITHOUT computing WorldMatrix, HierarchyPath, or EffectiveActive!
            Renderer? renderer = go.m_MeshRenderer as Renderer ?? go.m_SkinnedMeshRenderer;
            var components = go.m_Components;
            bool hasMultiComponents = components is { Length: > 1 };
            if (renderer == null && go.m_MeshFilter == null && !hasMultiComponents)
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

            // Detect colliders only if needed; skip GameObjects with neither renderer, meshFilter, nor collider.
            List<Component>? colliders = null;
            if (components != null && hasMultiComponents)
            {
                for (int c = 0; c < components.Length; c++)
                {
                    if (!components[c].TryGet(out var comp)) continue;
                    if (comp.type is ClassIDType.BoxCollider or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider or ClassIDType.MeshCollider)
                    {
                        colliders ??= new List<Component>(2);
                        colliders.Add(comp);
                    }
                }
            }

            if (renderer == null && go.m_MeshFilter == null && colliders == null)
            {
                continue;
            }

            Transform? transform = ResolveTransform(go);
            Matrix4x4 world = transform != null
                ? ConvertLeftHandedMatrixToRightHanded(ResolveWorldMatrix(transform, worldMatrixCache, visitingScratch))
                : Matrix4x4.Identity;
            string path = transform != null ? ResolveHierarchyPath(transform, hierarchyPathCache, visitingScratch) : (go.m_Name ?? "GameObject");
            bool effectiveActive = transform != null ? ResolveEffectiveActive(go, transform, activeHierarchyCache) : go.m_IsActive;
            int layer = Math.Clamp(go.m_Layer, 0, 31);
            string layerName = GetUnityLayerName(layer);
            string sourceFile = go.assetsFile?.fileName ?? string.Empty;

            if (renderer != null)
            {
                // Skip non-LOD0 renderers (same LODGroup filter as SceneGlbExporter)
                if (lodExclusions != null && lodExclusions.IsExcluded(renderer))
                {
                    skippedLodCount++;
                    goto CollectColliders;
                }

                // Skip shadow-only renderers (ShadowCastingMode.ShadowsOnly == 3)
                if (renderer.m_CastShadows == 3)
                {
                    skippedAuxCount++;
                    goto CollectColliders;
                }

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
                    resolvedMesh.EnsureProcessed();
                    if (resolvedMesh.m_VertexCount <= 0 || resolvedMesh.m_Vertices is not { Length: >= 3 })
                    {
                        goto CollectColliders;
                    }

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
                                Name = string.IsNullOrWhiteSpace(resolvedMesh.m_Name) ? $"Mesh_{uniqueIdx}" : resolvedMesh.m_Name,
                                SourceMesh = resolvedMesh,
                                MeshSourceFileName = resolvedMesh.assetsFile?.fileName ?? string.Empty,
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
                        var surface = surfaceResolver?.Invoke(renderer, resolvedMesh, slice);
                        Material? fallbackMat = null;
                        if (surface == null)
                        {
                            fallbackMat = materialResolver?.Invoke(renderer, resolvedMesh, slice)
                                ?? TryResolveDirectMaterial(renderer, slice);
                            surface = BuildDefaultSurfaceFromMaterial(fallbackMat, materialColorCache);
                        }

                        bool isAuxiliary = !renderer.m_Enabled || IsLikelyAuxiliaryHelper(go.m_Name, path, surface.MaterialName);
                        if (isAuxiliary)
                        {
                            if (!rendererCounted) skippedAuxCount++;
                        }

                        bool itemActive = effectiveActive && !isAuxiliary;
                        int texIdx = InternTexture(surface.TextureAssetId, surface.PreserveAlpha, surface.DirectTexture);

                        var tint = itemActive
                            ? surface.BaseColor
                            : new System.Numerics.Vector4(0.55f, 0.62f, 0.78f, 0.40f);
                        if (itemActive && texIdx >= 0 && tint.X < 0.08f && tint.Y < 0.08f && tint.Z < 0.08f)
                        {
                            // Prevent dark uninitialized material colors from blacking out a valid diffuse texture.
                            tint = new System.Numerics.Vector4(1f, 1f, 1f, tint.W);
                        }

                        items.Add(new Scene3DRenderItem
                        {
                            Index = items.Count,
                            MeshIndex = uniqueIdx,
                            TextureIndex = texIdx,
                            Name = string.IsNullOrWhiteSpace(go.m_Name) ? resolvedMesh.m_Name : go.m_Name,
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
                            EmissionColor = surface.EmissionColor,
                            SourceMesh = resolvedMesh,
                            WorldMatrix = effectiveWorld,
                            WorldMin = wMin,
                            WorldMax = wMax,
                            Tint = tint,
                            UvScaleOffset = surface.UvScaleOffset,
                            GameObjectPathId = go.m_PathID,
                            SourceFileName = sourceFile
                        });
                        ExpandSceneBounds(wMin, wMax, ref sceneMin, ref sceneMax, ref hasBounds);
                        layerCounts[layer]++;
                        rendererCount++;
                        rendererCounted = true;
                    }
                }
            }
            else if (go.m_MeshFilter != null && go.m_MeshFilter.m_Mesh.TryGet(out var orphanMesh))
            {
                // MeshFilter without explicit Renderer (e.g. minimal test fixture)
                var key = new UniqueMeshKey(orphanMesh, 0, 0);
                if (!meshKeyToIndex.TryGetValue(key, out int uniqueIdx))
                {
                    orphanMesh.EnsureProcessed();
                    if (orphanMesh.m_VertexCount <= 0 || orphanMesh.m_Vertices is not { Length: >= 3 })
                    {
                        goto CollectColliders;
                    }
                    ComputeLocalBoundsForSubMeshes(orphanMesh, 0, 0, out var localMin, out var localMax);
                    uniqueIdx = uniqueMeshes.Count;
                    uniqueMeshes.Add(new Scene3DUniqueMesh
                    {
                        MeshIndex = uniqueIdx,
                        Name = orphanMesh.m_Name ?? $"Mesh_{uniqueIdx}",
                        SourceMesh = orphanMesh,
                        MeshSourceFileName = orphanMesh.assetsFile?.fileName ?? string.Empty,
                        MeshPathId = orphanMesh.m_PathID,
                        LocalMin = localMin,
                        LocalMax = localMax
                    });
                    meshKeyToIndex[key] = uniqueIdx;
                }

                var uMesh = uniqueMeshes[uniqueIdx];
                TransformAabb(uMesh.LocalMin, uMesh.LocalMax, world, out var wMin, out var wMax);
                items.Add(new Scene3DRenderItem
                {
                    Index = items.Count,
                    MeshIndex = uniqueIdx,
                    Name = string.IsNullOrWhiteSpace(go.m_Name) ? (orphanMesh.m_Name ?? string.Empty) : go.m_Name,
                    HierarchyPath = path,
                    Layer = layer,
                    LayerName = layerName,
                    IsActive = effectiveActive,
                    IsCollider = false,
                    SourceMesh = orphanMesh,
                    WorldMatrix = world,
                    WorldMin = wMin,
                    WorldMax = wMax,
                    Tint = effectiveActive
                        ? new System.Numerics.Vector4(0.80f, 0.82f, 0.86f, 1.0f)
                        : new System.Numerics.Vector4(0.55f, 0.60f, 0.72f, 0.45f),
                    GameObjectPathId = go.m_PathID,
                    SourceFileName = sourceFile
                });
                ExpandSceneBounds(wMin, wMax, ref sceneMin, ref sceneMax, ref hasBounds);
                layerCounts[layer]++;
                rendererCount++;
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

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = string.IsNullOrWhiteSpace(sceneTitle) ? "Scene 3D Preview" : sceneTitle!,
            UniqueMeshes = uniqueMeshes,
            UniqueTextures = uniqueTextures,
            DirectTexturesByIndex = directTexturesByIndex.Count > 0 ? directTexturesByIndex : null,
            Items = items,
            Layers = layers,
            BoundsMin = sceneMin,
            BoundsMax = sceneMax,
            FocusBoundsMin = focusMin,
            FocusBoundsMax = focusMax,
            RendererItemCount = rendererCount,
            ColliderItemCount = colliderCount,
            SkippedLodRendererCount = skippedLodCount,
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

    internal static void ComputeRobustFocusBounds(
        List<Scene3DRenderItem> items,
        System.Numerics.Vector3 fallbackMin,
        System.Numerics.Vector3 fallbackMax,
        out System.Numerics.Vector3 focusMin,
        out System.Numerics.Vector3 focusMax)
    {
        var candidates = items.Where(static i => !i.IsCollider && i.IsActive).ToList();
        if (candidates.Count == 0)
        {
            candidates = items.Where(static i => !i.IsCollider).ToList();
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
                            float r = Math.Clamp(c.R, 0.08f, 1.0f);
                            float g = Math.Clamp(c.G, 0.08f, 1.0f);
                            float b = Math.Clamp(c.B, 0.08f, 1.0f);
                            float a = float.IsFinite(c.A) ? Math.Clamp(c.A, 0.25f, 1.0f) : 1.0f;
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
        if (mat == null)
        {
            return new Scene3DResolvedSurface(
                BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
                TextureAssetId: string.Empty,
                UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                PreserveAlpha: false,
                MaterialName: string.Empty);
        }

        Texture2D? mainTex = null;
        var uvScaleOffset = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
        var texEnvs = mat.m_SavedProperties?.m_TexEnvs;
        if (texEnvs != null && texEnvs.Length > 0)
        {
            foreach (var preferredSlot in MaterialPreviewBuilder.PreferredTextureSlots)
            {
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    if (!string.Equals(texEnvs[i].Key, preferredSlot, StringComparison.OrdinalIgnoreCase)) continue;
                    var env = texEnvs[i].Value;
                    if (env?.m_Texture != null && !env.m_Texture.IsNull && env.m_Texture.TryGet(out var t) && t is Texture2D t2d)
                    {
                        mainTex = t2d;
                        uvScaleOffset = ExtractUvScaleOffset(env);
                        break;
                    }
                }
                if (mainTex != null) break;
            }

            if (mainTex == null)
            {
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(texEnvs[i].Key) || MaterialPreviewBuilder.IsNonDiffuseTextureSlot(texEnvs[i].Key)) continue;
                    var env = texEnvs[i].Value;
                    if (env?.m_Texture != null && !env.m_Texture.IsNull && env.m_Texture.TryGet(out var t) && t is Texture2D t2d)
                    {
                        mainTex = t2d;
                        uvScaleOffset = ExtractUvScaleOffset(env);
                        break;
                    }
                }
            }
        }

        var pbr = MaterialPbrApproximationResolver.Resolve(mat);
        var color = pbr.BaseColor;
        if (color.X < 0.01f && color.Y < 0.01f && color.Z < 0.01f && mainTex != null)
        {
            color = new System.Numerics.Vector4(1f, 1f, 1f, Math.Clamp(color.W, 0.2f, 1f));
        }

        ClampSceneInstancedPbrScalars(pbr, out float metallic, out float roughness);
        var alphaMode = InferSceneAlphaMode(pbr, mat.m_Name, pbr.ShaderName);

        string texId = mainTex?.assetsFile != null
            ? AssetHandle.BuildUniqueID(mainTex.assetsFile, mainTex.m_PathID)
            : string.Empty;

        return new Scene3DResolvedSurface(
            BaseColor: color,
            TextureAssetId: texId,
            UvScaleOffset: uvScaleOffset,
            PreserveAlpha: alphaMode != MaterialPbrAlphaMode.Opaque,
            MaterialName: mat.m_Name ?? string.Empty,
            DirectTexture: mainTex,
            Metallic: metallic,
            Roughness: roughness,
            AlphaCutoff: pbr.AlphaCutoff,
            AlphaMode: (int)alphaMode,
            IsUnlit: pbr.IsUnlit || pbr.Workflow == MaterialPbrWorkflow.Unlit,
            EmissionColor: pbr.EmissionColor);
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
        roughness = float.IsFinite(pbr.Roughness) ? Math.Clamp(pbr.Roughness, 0.08f, 1f) : 0.65f;

        bool drivenByMaskMap = pbr.MetallicRoughnessOrMaskSlot != null;
        if (drivenByMaskMap)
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
        else if (pbr.SubFamily != ShaderPreviewSubFamily.CustomWaterOrGlass)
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
        bool shaderForwardPassIsBlend = false)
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

    private static bool ContainsCutoutHint(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("cutout", StringComparison.OrdinalIgnoreCase)
            || name.Contains("alphatest", StringComparison.OrdinalIgnoreCase)
            || name.Contains("alphaclip", StringComparison.OrdinalIgnoreCase)
            || name.Contains("foliage", StringComparison.OrdinalIgnoreCase)
            || name.Contains("leaf", StringComparison.OrdinalIgnoreCase)
            || name.Contains("leaves", StringComparison.OrdinalIgnoreCase)
            || name.Contains("tree", StringComparison.OrdinalIgnoreCase)
            || name.Contains("grass", StringComparison.OrdinalIgnoreCase)
            || name.Contains("bush", StringComparison.OrdinalIgnoreCase)
            || name.Contains("vegetation", StringComparison.OrdinalIgnoreCase)
            || name.Contains("billboard", StringComparison.OrdinalIgnoreCase)
            || name.Contains("fence", StringComparison.OrdinalIgnoreCase)
            || name.Contains("grate", StringComparison.OrdinalIgnoreCase)
            || name.Contains("chainlink", StringComparison.OrdinalIgnoreCase)
            || name.Contains("wire", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsTransparentHint(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("decal", StringComparison.OrdinalIgnoreCase)
            || name.Contains("transparent", StringComparison.OrdinalIgnoreCase)
            || name.Contains("glass", StringComparison.OrdinalIgnoreCase);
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
        string combined = $"{goName} {hierarchyPath}";
        foreach (var marker in AuxiliaryNameMarkers)
        {
            if (combined.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        if (!string.IsNullOrEmpty(matName))
        {
            if (matName.Contains("occlude", StringComparison.OrdinalIgnoreCase)
                || matName.Contains("collider", StringComparison.OrdinalIgnoreCase)
                || matName.Contains("invisible", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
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
    {
        var s = Matrix4x4.CreateScale(tr.m_LocalScale.X, tr.m_LocalScale.Y, tr.m_LocalScale.Z);
        var q = new System.Numerics.Quaternion(tr.m_LocalRotation.X, tr.m_LocalRotation.Y, tr.m_LocalRotation.Z, tr.m_LocalRotation.W);
        if (q.LengthSquared() < 1e-8f) q = System.Numerics.Quaternion.Identity;
        else q = System.Numerics.Quaternion.Normalize(q);
        var r = Matrix4x4.CreateFromQuaternion(q);
        var t = Matrix4x4.CreateTranslation(tr.m_LocalPosition.X, tr.m_LocalPosition.Y, tr.m_LocalPosition.Z);
        return s * r * t;
    }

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
