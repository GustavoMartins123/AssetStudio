#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// Optional GPU mesh inspection shader modes (0 bytes and 0 draw overhead when <see cref="None"/>).
/// </summary>
public enum Scene3DMeshDebugMode : byte
{
    None = 0,
    Uvs = 1,
    Tangents = 2,
    BoneWeights = 3
}

/// <summary>
/// Toggleable spatial wireframe overlay layers rendered in a single batched GPU line draw call.
/// When <see cref="None"/>, 0 bytes are allocated and 0 draw calls are issued.
/// </summary>
[Flags]
public enum Scene3DSpatialOverlayFlags : byte
{
    None = 0,
    Colliders = 1 << 0,
    Volumes = 1 << 1,
    Cameras = 1 << 2,
    Lights = 1 << 3
}

/// <summary>
/// Pooled, single-VBO batched line vertex buffer ([x, y, z, r, g, b] * 2 per segment) for optional
/// spatial overlays (Colliders, Volumes, Cameras, Lights). Allocates 0 bytes when no overlay is active
/// and deterministically returns pooled arrays on <see cref="Dispose"/> or <see cref="ClearAndRelease"/>.
/// </summary>
public sealed class Scene3DSpatialOverlayBuffer : IDisposable
{
    public const int VertexFloatStride = 6; // x, y, z, r, g, b
    public const int FloatsPerSegment = VertexFloatStride * 2; // 12 floats per segment
    private const int CircleSegments = 20;
    private const int TerrainWireMaxDivisions = 48;

    private float[]? _vertices;
    private int _floatCount;
    private bool _disposed;

    public int ColliderSegmentCount { get; private set; }
    public int VolumeSegmentCount { get; private set; }
    public int CameraSegmentCount { get; private set; }
    public int LightSegmentCount { get; private set; }

    public int TotalSegmentCount => _floatCount / FloatsPerSegment;
    public int VertexCount => _floatCount / VertexFloatStride;
    public int FloatCount => _floatCount;
    public bool IsEmpty => _floatCount <= 0;
    public bool IsDisposed => _disposed;

    public long EstimatedRetainedBytes => _disposed || _vertices == null
        ? 0L
        : (long)_vertices.Length * sizeof(float);

    public ReadOnlySpan<float> VertexData => _disposed || _vertices == null || _floatCount <= 0
        ? ReadOnlySpan<float>.Empty
        : _vertices.AsSpan(0, _floatCount);

    /// <summary>
    /// Clears all segments and immediately returns any pooled vertex buffer to <see cref="ArrayPool{T}.Shared"/>.
    /// Guarantees 0 retained bytes when overlays are turned OFF.
    /// </summary>
    public void ClearAndRelease()
    {
        if (_vertices != null)
        {
            Scene3DMemoryLessPool.Return(_vertices);
            _vertices = null;
        }
        _floatCount = 0;
        ColliderSegmentCount = 0;
        VolumeSegmentCount = 0;
        CameraSegmentCount = 0;
        LightSegmentCount = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearAndRelease();
    }

    /// <summary>
    /// Rebuilds the batched wireframe buffer for the requested <paramref name="flags"/>.
    /// When <paramref name="flags"/> is <see cref="Scene3DSpatialOverlayFlags.None"/>, releases any pooled buffer
    /// immediately and allocates 0 bytes.
    /// </summary>
    public void Build(
        Scene3DSpatialOverlayFlags flags,
        Scene3DPreviewSnapshot? snapshot,
        Scene3DColliderIndex? colliderIndex,
        bool includeTriggerColliders = true,
        bool includeInactiveColliders = false,
        uint visibleLayerMask = uint.MaxValue,
        bool rejectAllLayers = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (flags == Scene3DSpatialOverlayFlags.None)
        {
            ClearAndRelease();
            return;
        }

        _floatCount = 0;
        ColliderSegmentCount = 0;
        VolumeSegmentCount = 0;
        CameraSegmentCount = 0;
        LightSegmentCount = 0;

        if ((flags & Scene3DSpatialOverlayFlags.Colliders) != 0 && !rejectAllLayers && colliderIndex != null && colliderIndex.ColliderCount > 0)
        {
            int before = TotalSegmentCount;
            AppendColliderOverlays(colliderIndex, includeTriggerColliders, includeInactiveColliders, visibleLayerMask);
            ColliderSegmentCount = TotalSegmentCount - before;
        }

        if (snapshot != null)
        {
            if ((flags & Scene3DSpatialOverlayFlags.Volumes) != 0)
            {
                int before = TotalSegmentCount;
                AppendVolumeOverlays(snapshot);
                VolumeSegmentCount = TotalSegmentCount - before;
            }

            if ((flags & Scene3DSpatialOverlayFlags.Cameras) != 0)
            {
                int before = TotalSegmentCount;
                AppendCameraOverlays(snapshot);
                CameraSegmentCount = TotalSegmentCount - before;
            }

            if ((flags & Scene3DSpatialOverlayFlags.Lights) != 0)
            {
                int before = TotalSegmentCount;
                AppendLightOverlays(snapshot);
                LightSegmentCount = TotalSegmentCount - before;
            }
        }

        // If nothing emitted any segments, release pooled array so empty overlays retain 0 bytes
        if (_floatCount == 0 && _vertices != null)
        {
            Scene3DMemoryLessPool.Return(_vertices);
            _vertices = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int additionalFloats)
    {
        int needed = _floatCount + additionalFloats;
        if (_vertices != null && needed <= _vertices.Length)
        {
            return;
        }

        int nextSize = _vertices == null
            ? Math.Max(4096, needed)
            : Math.Max(_vertices.Length * 2, needed);
        var grown = Scene3DMemoryLessPool.Rent<float>(nextSize);
        if (_vertices != null)
        {
            if (_floatCount > 0)
            {
                Array.Copy(_vertices, 0, grown, 0, _floatCount);
            }
            Scene3DMemoryLessPool.Return(_vertices);
        }
        _vertices = grown;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddSegment(Vector3 a, Vector3 b, Vector3 color)
    {
        if (!IsFiniteVec3(a) || !IsFiniteVec3(b)) return;
        EnsureCapacity(FloatsPerSegment);
        var buf = _vertices!;
        int o = _floatCount;
        buf[o + 0] = a.X; buf[o + 1] = a.Y; buf[o + 2] = a.Z;
        buf[o + 3] = color.X; buf[o + 4] = color.Y; buf[o + 5] = color.Z;
        buf[o + 6] = b.X; buf[o + 7] = b.Y; buf[o + 8] = b.Z;
        buf[o + 9] = color.X; buf[o + 10] = color.Y; buf[o + 11] = color.Z;
        _floatCount = o + FloatsPerSegment;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFiniteVec3(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    // =========================================================================
    // 1. Collider Wireframe Overlays (Box, Sphere, Capsule, Mesh, Terrain)
    // =========================================================================

    private void AppendColliderOverlays(Scene3DColliderIndex index, bool includeTriggers, bool includeInactive, uint visibleLayerMask = uint.MaxValue)
    {
        using var read = index.AcquireRead(includeOverlay: false);
        if (!read.IsAcquired) return;

        var solidColor = new Vector3(0.22f, 0.92f, 0.42f);
        var triggerColor = new Vector3(1.00f, 0.72f, 0.16f);
        var meshColor = new Vector3(0.24f, 0.85f, 0.96f);
        var terrainColor = new Vector3(0.18f, 0.94f, 0.76f);
        var fallbackColor = new Vector3(0.55f, 0.72f, 0.96f);
        uint effectiveLayerMask = visibleLayerMask == 0 ? uint.MaxValue : visibleLayerMask;

        // Pre-reserve exact capacity for primitive colliders in one shot (eliminates repeated ArrayPool copies)
        long estSegments = (long)index.BoxCount * 12L
            + (long)index.SphereCount * (CircleSegments * 3L)
            + (long)index.CapsuleCount * (CircleSegments * 4L + 4L)
            + (long)index.TerrainColliderCount * (12L + (TerrainWireMaxDivisions + 1) * TerrainWireMaxDivisions * 2L);
        if (estSegments > 0 && estSegments * FloatsPerSegment < int.MaxValue / 2)
        {
            EnsureCapacity((int)(estSegments * FloatsPerSegment));
        }

        // Cache pooled deduplicated edge arrays per unique mesh collider BVH asset during this build call only.
        Dictionary<int, (int[] Buffer, int Length)>? uniqueMeshEdges = null;
        try
        {
            int count = index.ColliderCount;
            for (int i = 0; i < count; i++)
            {
                var flags = index.GetFlags(i);
                if (!includeInactive && (flags & Scene3DColliderFlags.IsActive) == 0) continue;
                bool isTrigger = (flags & Scene3DColliderFlags.IsTrigger) != 0;
                if (!includeTriggers && isTrigger) continue;
                byte layer = index.GetLayer(i);
                if ((effectiveLayerMask & (1u << (layer & 31))) == 0) continue;
                bool isFallback = (flags & Scene3DColliderFlags.IsVisualFallback) != 0;

                var shape = index.GetShapeType(i);
                var color = isTrigger
                    ? triggerColor
                    : isFallback
                        ? fallbackColor
                        : shape switch
                        {
                            Scene3DColliderShapeType.Mesh => meshColor,
                            Scene3DColliderShapeType.Terrain => terrainColor,
                            _ => solidColor
                        };

                switch (shape)
                {
                    case Scene3DColliderShapeType.Box:
                    {
                        ref readonly var box = ref index.GetBox(i);
                        AddOrientedBox(box.LocalCenter, box.LocalHalfExtents, in box.WorldMatrix, color);
                        break;
                    }
                    case Scene3DColliderShapeType.Sphere:
                    {
                        ref readonly var sphere = ref index.GetSphere(i);
                        AddSphereWireframe(sphere.LocalCenter, sphere.LocalRadius, in sphere.WorldMatrix, color);
                        break;
                    }
                    case Scene3DColliderShapeType.Capsule:
                    {
                        ref readonly var cap = ref index.GetCapsule(i);
                        AddCapsuleWireframe(cap.LocalP0, cap.LocalP1, cap.LocalRadius, cap.Direction, in cap.WorldMatrix, color);
                        break;
                    }
                    case Scene3DColliderShapeType.Mesh:
                    {
                        ref readonly var inst = ref index.GetMeshInstance(i);
                        uniqueMeshEdges ??= new Dictionary<int, (int[] Buffer, int Length)>();
                        var bvh = index.GetMeshBvh(inst.BvhAssetIndex);
                        if (!uniqueMeshEdges.TryGetValue(inst.BvhAssetIndex, out var edges))
                        {
                            edges = ExtractUniqueMeshEdgesPooled(bvh);
                            uniqueMeshEdges[inst.BvhAssetIndex] = edges;
                        }
                        AppendMeshEdgesTransformed(bvh.Positions, edges.Buffer.AsSpan(0, edges.Length), in inst.WorldMatrix, color);
                        break;
                    }
                    case Scene3DColliderShapeType.Terrain:
                    {
                        ref readonly var inst = ref index.GetTerrainInstance(i);
                        var asset = index.GetTerrainAsset(inst.TerrainAssetIndex);
                        AppendTerrainWireframe(asset, in inst.WorldMatrix, color);
                        break;
                    }
                }
            }
        }
        finally
        {
            if (uniqueMeshEdges != null)
            {
                foreach (var entry in uniqueMeshEdges.Values)
                {
                    if (entry.Buffer.Length > 0)
                    {
                        Scene3DMemoryLessPool.Return(entry.Buffer);
                    }
                }
            }
        }
    }

    private static (int[] Buffer, int Length) ExtractUniqueMeshEdgesPooled(CompactMeshColliderBvh bvh)
    {
        var indices = bvh.Indices;
        int triCount = indices.Length / 3;
        if (triCount <= 0) return (Array.Empty<int>(), 0);

        // Open-addressed power-of-2 pooled hash table (0 GC allocations on <=256 KiB, immediate drop on giant meshes)
        int maxEdges = triCount * 3;
        int tableSize = 16;
        while (tableSize < maxEdges * 2 && tableSize < (1 << 28))
        {
            tableSize <<= 1;
        }
        int mask = tableSize - 1;
        ulong[] table = Scene3DMemoryLessPool.Rent<ulong>(tableSize);
        table.AsSpan(0, tableSize).Clear();
        int[] edgeBuf = Scene3DMemoryLessPool.Rent<int>(maxEdges * 2);
        int edgeCursor = 0;

        try
        {
            for (int t = 0; t < triCount; t++)
            {
                int o = t * 3;
                int i0 = indices[o];
                int i1 = indices[o + 1];
                int i2 = indices[o + 2];
                TryInsertEdge(table, mask, edgeBuf, ref edgeCursor, i0, i1);
                TryInsertEdge(table, mask, edgeBuf, ref edgeCursor, i1, i2);
                TryInsertEdge(table, mask, edgeBuf, ref edgeCursor, i2, i0);
            }
            return (edgeBuf, edgeCursor);
        }
        catch
        {
            Scene3DMemoryLessPool.Return(edgeBuf);
            throw;
        }
        finally
        {
            Scene3DMemoryLessPool.Return(table);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void TryInsertEdge(ulong[] tbl, int msk, int[] dst, ref int cursor, int a, int b)
        {
            if (a == b) return;
            uint lo = (uint)(a < b ? a : b);
            uint hi = (uint)(a < b ? b : a);
            // Offset by +1 so 0 remains the empty-slot sentinel
            ulong key = (((ulong)lo << 32) | hi) + 1UL;
            ulong hash = key * 0x9E3779B97F4A7C15UL;
            int slot = (int)(hash >> 32) & msk;
            while (true)
            {
                ulong cur = tbl[slot];
                if (cur == key) return;
                if (cur == 0UL)
                {
                    tbl[slot] = key;
                    dst[cursor++] = a;
                    dst[cursor++] = b;
                    return;
                }
                slot = (slot + 1) & msk;
            }
        }
    }

    private void AppendMeshEdgesTransformed(ReadOnlySpan<float> positions, ReadOnlySpan<int> edges, in Matrix4x4 worldMatrix, Vector3 color)
    {
        int edgePairs = edges.Length / 2;
        if (edgePairs <= 0) return;
        EnsureCapacity(edgePairs * FloatsPerSegment);

        var buf = _vertices!;
        int o = _floatCount;
        int posLen = positions.Length;
        float cr = color.X, cg = color.Y, cb = color.Z;

        for (int e = 0; e < edges.Length; e += 2)
        {
            int ia = edges[e] * 3;
            int ib = edges[e + 1] * 3;
            if ((uint)(ia + 2) >= (uint)posLen || (uint)(ib + 2) >= (uint)posLen)
                continue;

            var pa = Vector3.Transform(new Vector3(positions[ia], positions[ia + 1], positions[ia + 2]), worldMatrix);
            var pb = Vector3.Transform(new Vector3(positions[ib], positions[ib + 1], positions[ib + 2]), worldMatrix);
            if (!IsFiniteVec3(pa) || !IsFiniteVec3(pb)) continue;

            buf[o + 0] = pa.X; buf[o + 1] = pa.Y; buf[o + 2] = pa.Z;
            buf[o + 3] = cr;   buf[o + 4] = cg;   buf[o + 5] = cb;
            buf[o + 6] = pb.X; buf[o + 7] = pb.Y; buf[o + 8] = pb.Z;
            buf[o + 9] = cr;   buf[o + 10] = cg;  buf[o + 11] = cb;
            o += FloatsPerSegment;
        }
        _floatCount = o;
    }

    private void AppendTerrainWireframe(Scene3DTerrainColliderAsset asset, in Matrix4x4 worldMatrix, Vector3 color)
    {
        // 1. Outer terrain bounds wireframe (slightly dimmer)
        var center = (asset.LocalMin + asset.LocalMax) * 0.5f;
        var half = (asset.LocalMax - asset.LocalMin) * 0.5f;
        AddOrientedBox(center, half, in worldMatrix, color * 0.55f);

        // 2. Clean surface heightfield wireframe grid via direct O(1) grid lookups (zero full-mesh tessellation!)
        int cellsX = asset.Width - 1;
        int cellsZ = asset.Height - 1;
        int stepX = Math.Max(1, (cellsX + TerrainWireMaxDivisions - 1) / TerrainWireMaxDivisions);
        int stepZ = Math.Max(1, (cellsZ + TerrainWireMaxDivisions - 1) / TerrainWireMaxDivisions);

        for (int gz = 0; gz <= cellsZ; gz += stepZ)
        {
            int z = Math.Min(gz, cellsZ);
            float lz = z * asset.ScaleZ;
            Vector3? prev = null;
            for (int gx = 0; gx <= cellsX; gx += stepX)
            {
                int x = Math.Min(gx, cellsX);
                bool hole = x < cellsX && z < cellsZ && asset.IsCellHole(x, z);
                if (hole)
                {
                    prev = null;
                    continue;
                }
                var pt = Vector3.Transform(new Vector3(-x * asset.ScaleX, asset.GetGridHeight(x, z), lz), worldMatrix);
                if (prev.HasValue) AddSegment(prev.Value, pt, color);
                prev = pt;
            }
            if (cellsX % stepX != 0 && prev.HasValue)
            {
                var pt = Vector3.Transform(new Vector3(-cellsX * asset.ScaleX, asset.GetGridHeight(cellsX, z), lz), worldMatrix);
                AddSegment(prev.Value, pt, color);
            }
        }

        for (int gx = 0; gx <= cellsX; gx += stepX)
        {
            int x = Math.Min(gx, cellsX);
            float lx = -x * asset.ScaleX;
            Vector3? prev = null;
            for (int gz = 0; gz <= cellsZ; gz += stepZ)
            {
                int z = Math.Min(gz, cellsZ);
                bool hole = x < cellsX && z < cellsZ && asset.IsCellHole(x, z);
                if (hole)
                {
                    prev = null;
                    continue;
                }
                var pt = Vector3.Transform(new Vector3(lx, asset.GetGridHeight(x, z), z * asset.ScaleZ), worldMatrix);
                if (prev.HasValue) AddSegment(prev.Value, pt, color);
                prev = pt;
            }
            if (cellsZ % stepZ != 0 && prev.HasValue)
            {
                var pt = Vector3.Transform(new Vector3(lx, asset.GetGridHeight(x, cellsZ), cellsZ * asset.ScaleZ), worldMatrix);
                AddSegment(prev.Value, pt, color);
            }
        }
    }

    // =========================================================================
    // 2. Volume Overlays (URP/PostProcess, HDRP, HeightFog)
    // =========================================================================

    private void AppendVolumeOverlays(Scene3DPreviewSnapshot snapshot)
    {
        var env = snapshot.Environment;
        if (env == null) return;

        var focusCenter = (snapshot.FocusBoundsMin + snapshot.FocusBoundsMax) * 0.5f;
        var focusSize = snapshot.FocusBoundsMax - snapshot.FocusBoundsMin;
        float markerRadius = Math.Clamp(focusSize.Length() * 0.03f, 0.5f, 3.0f);
        int globalIndex = 0;

        var urpColor = new Vector3(0.90f, 0.34f, 0.96f);
        var urpBlendColor = new Vector3(0.62f, 0.24f, 0.70f);
        if (env.CameraVolumes?.Volumes != null)
        {
            var vols = env.CameraVolumes.Volumes;
            for (int i = 0; i < vols.Count; i++)
            {
                var vol = vols[i];
                if (vol.Colliders is { Length: > 0 } colliders)
                {
                    for (int c = 0; c < colliders.Length; c++)
                    {
                        AppendUnityVolumeCollider(colliders[c], vol.BlendDistance, urpColor, urpBlendColor);
                    }
                }
                else
                {
                    AppendGlobalVolumeMarker(focusCenter, markerRadius, globalIndex++, urpColor);
                }
            }
        }

        var hdrpColor = new Vector3(0.58f, 0.44f, 1.00f);
        var hdrpBlendColor = new Vector3(0.38f, 0.30f, 0.72f);
        if (env.HdrpVolumes?.Volumes != null)
        {
            var vols = env.HdrpVolumes.Volumes;
            for (int i = 0; i < vols.Count; i++)
            {
                var vol = vols[i];
                if (!vol.IsGlobal && vol.Colliders is { Length: > 0 } colliders)
                {
                    for (int c = 0; c < colliders.Length; c++)
                    {
                        AppendUnityVolumeCollider(colliders[c], vol.BlendDistance, hdrpColor, hdrpBlendColor);
                    }
                }
                else
                {
                    AppendGlobalVolumeMarker(focusCenter, markerRadius, globalIndex++, hdrpColor);
                }
            }
        }

        var fogColor = new Vector3(0.56f, 0.80f, 1.00f);
        var fogBlendColor = new Vector3(0.36f, 0.56f, 0.74f);
        if (env.HeightFog?.Volumes is { Length: > 0 } fogVols)
        {
            for (int i = 0; i < fogVols.Length; i++)
            {
                AppendUnityVolumeCollider(fogVols[i].Collider, fogVols[i].FadeDistance, fogColor, fogBlendColor);
            }
        }
    }

    private void AppendUnityVolumeCollider(Scene3DVolumeCollider vol, float blendDistance, Vector3 innerColor, Vector3 blendColor)
    {
        // Scene3DVolumeCollider is stored in Unity LH space. Convert to Scene 3D RH via X reflection:
        // center_rh = (-cx, cy, cz), M_rh = Sx * R_lh * Sx
        var rLh = Matrix4x4.CreateFromQuaternion(vol.Rotation);
        var worldRh = new Matrix4x4(
             rLh.M11, -rLh.M12, -rLh.M13, 0f,
            -rLh.M21,  rLh.M22,  rLh.M23, 0f,
            -rLh.M31,  rLh.M32,  rLh.M33, 0f,
            -vol.Center.X, vol.Center.Y, vol.Center.Z, 1f);

        var ext = new Vector3(MathF.Abs(vol.Extents.X), MathF.Abs(vol.Extents.Y), MathF.Abs(vol.Extents.Z));
        float rad = MathF.Max(0f, vol.Radius);

        DrawVolumeShape(ext, rad, in worldRh, innerColor);

        if (float.IsFinite(blendDistance) && blendDistance > 0.02f)
        {
            float clampedBlend = MathF.Min(blendDistance, 250f);
            if (rad > 1e-4f && ext.LengthSquared() < 1e-8f)
            {
                AddSphereWireframe(Vector3.Zero, rad + clampedBlend, in worldRh, blendColor);
            }
            else
            {
                var outerExt = ext + new Vector3(rad + clampedBlend);
                AddOrientedBox(Vector3.Zero, outerExt, in worldRh, blendColor);
            }
        }
    }

    private void DrawVolumeShape(Vector3 ext, float rad, in Matrix4x4 worldRh, Vector3 color)
    {
        if (rad > 1e-4f && ext.LengthSquared() < 1e-8f)
        {
            AddSphereWireframe(Vector3.Zero, rad, in worldRh, color);
        }
        else if (rad > 1e-4f)
        {
            // Capsule volume: Extents has one dominant axis segment + Radius
            byte dir = 1;
            Vector3 p0, p1;
            if (ext.X >= ext.Y && ext.X >= ext.Z)
            {
                dir = 0; p0 = new Vector3(-ext.X, 0f, 0f); p1 = new Vector3(ext.X, 0f, 0f);
            }
            else if (ext.Z >= ext.Y && ext.Z >= ext.X)
            {
                dir = 2; p0 = new Vector3(0f, 0f, -ext.Z); p1 = new Vector3(0f, 0f, ext.Z);
            }
            else
            {
                dir = 1; p0 = new Vector3(0f, -ext.Y, 0f); p1 = new Vector3(0f, ext.Y, 0f);
            }
            AddCapsuleWireframe(p0, p1, rad, dir, in worldRh, color);
        }
        else
        {
            var safeExt = Vector3.Max(ext, new Vector3(0.05f));
            AddOrientedBox(Vector3.Zero, safeExt, in worldRh, color);
        }
    }

    private void AppendGlobalVolumeMarker(Vector3 focusCenter, float radius, int stackIndex, Vector3 color)
    {
        var center = focusCenter + new Vector3(stackIndex * radius * 2.4f, radius * 2.0f, 0f);
        var m = Matrix4x4.CreateTranslation(center);
        // Clean wireframe octahedron signifying a scene-wide global volume
        var top = center + new Vector3(0f, radius, 0f);
        var bot = center - new Vector3(0f, radius, 0f);
        var px = center + new Vector3(radius, 0f, 0f);
        var nx = center - new Vector3(radius, 0f, 0f);
        var pz = center + new Vector3(0f, 0f, radius);
        var nz = center - new Vector3(0f, 0f, radius);

        AddSegment(top, px, color); AddSegment(top, nx, color); AddSegment(top, pz, color); AddSegment(top, nz, color);
        AddSegment(bot, px, color); AddSegment(bot, nx, color); AddSegment(bot, pz, color); AddSegment(bot, nz, color);
        AddSegment(px, pz, color); AddSegment(pz, nx, color); AddSegment(nx, nz, color); AddSegment(nz, px, color);
        AddCircleWorld(center, Vector3.UnitX, Vector3.UnitZ, radius * 1.15f, color * 0.7f);
    }

    // =========================================================================
    // 3. Camera Frustum Overlays (Perspective & Orthographic)
    // =========================================================================

    private void AppendCameraOverlays(Scene3DPreviewSnapshot snapshot)
    {
        var cameras = snapshot.Environment?.Cameras;
        if (cameras == null || cameras.Length == 0) return;

        var sceneExtent = (snapshot.FocusBoundsMax - snapshot.FocusBoundsMin).Length();
        float maxVisualFar = Math.Clamp(sceneExtent * 0.22f, 4.0f, 24.0f);

        var mainColor = new Vector3(1.00f, 0.86f, 0.24f);
        var secondaryColor = new Vector3(0.76f, 0.90f, 1.00f);
        var inactiveColor = new Vector3(0.48f, 0.54f, 0.62f);

        for (int i = 0; i < cameras.Length; i++)
        {
            var cam = cameras[i];
            if (cam == null) continue;

            var pos = cam.PositionRH;
            var fwd = cam.ForwardRH.LengthSquared() > 1e-6f ? Vector3.Normalize(cam.ForwardRH) : -Vector3.UnitZ;
            var up = cam.UpRH.LengthSquared() > 1e-6f ? Vector3.Normalize(cam.UpRH) : Vector3.UnitY;
            var right = Vector3.Cross(fwd, up);
            if (right.LengthSquared() < 1e-6f)
            {
                right = Vector3.Cross(fwd, MathF.Abs(fwd.Y) < 0.95f ? Vector3.UnitY : Vector3.UnitX);
            }
            right = Vector3.Normalize(right);
            up = Vector3.Normalize(Vector3.Cross(right, fwd));

            float near = float.IsFinite(cam.NearClip) && cam.NearClip > 0.01f ? MathF.Min(cam.NearClip, 5.0f) : 0.25f;
            float farRaw = float.IsFinite(cam.FarClip) && cam.FarClip > near + 0.1f ? cam.FarClip : maxVisualFar;
            float far = Math.Clamp(farRaw, near + 0.5f, maxVisualFar);

            float effectiveAspect = cam.GetEffectiveAspectRatio(16f, 9f);
            float? displayOrthoSize = cam.OrthographicSize is { } orthoSize && float.IsFinite(orthoSize) && orthoSize > 1e-4f
                ? MathF.Min(orthoSize, maxVisualFar)
                : cam.OrthographicSize;
            var displayCam = cam with { NearClip = near, FarClip = far, OrthographicSize = displayOrthoSize };
            var proj = displayCam.Projection(effectiveAspect);
            if (!Matrix4x4.Invert(proj, out var invProj))
            {
                continue;
            }

            if (!TryUnprojectFrustumCorner(in invProj, pos, right, up, fwd, -1f, 1f, -1f, out var ntl)
                || !TryUnprojectFrustumCorner(in invProj, pos, right, up, fwd, 1f, 1f, -1f, out var ntr)
                || !TryUnprojectFrustumCorner(in invProj, pos, right, up, fwd, -1f, -1f, -1f, out var nbl)
                || !TryUnprojectFrustumCorner(in invProj, pos, right, up, fwd, 1f, -1f, -1f, out var nbr)
                || !TryUnprojectFrustumCorner(in invProj, pos, right, up, fwd, -1f, 1f, 1f, out var ftl)
                || !TryUnprojectFrustumCorner(in invProj, pos, right, up, fwd, 1f, 1f, 1f, out var ftr)
                || !TryUnprojectFrustumCorner(in invProj, pos, right, up, fwd, -1f, -1f, 1f, out var fbl)
                || !TryUnprojectFrustumCorner(in invProj, pos, right, up, fwd, 1f, -1f, 1f, out var fbr))
            {
                continue;
            }

            var color = !cam.IsActive ? inactiveColor : (cam.IsMain ? mainColor : secondaryColor);

            // Near plane rectangle
            AddSegment(ntl, ntr, color);
            AddSegment(ntr, nbr, color);
            AddSegment(nbr, nbl, color);
            AddSegment(nbl, ntl, color);

            // Far plane rectangle
            AddSegment(ftl, ftr, color);
            AddSegment(ftr, fbr, color);
            AddSegment(fbr, fbl, color);
            AddSegment(fbl, ftl, color);

            // Frustum edges from origin to near and near to far
            AddSegment(pos, ntl, color * 0.7f);
            AddSegment(pos, ntr, color * 0.7f);
            AddSegment(pos, nbl, color * 0.7f);
            AddSegment(pos, nbr, color * 0.7f);

            AddSegment(ntl, ftl, color);
            AddSegment(ntr, ftr, color);
            AddSegment(nbl, fbl, color);
            AddSegment(nbr, fbr, color);

            // Up-direction triangle indicator above the far top edge
            var topMid = (ftl + ftr) * 0.5f;
            float farHalfHeight = (ftl - fbl).Length() * 0.5f;
            float triSize = MathF.Max(0.15f, farHalfHeight * 0.35f);
            var triLeft = topMid - right * (triSize * 0.7f) + up * (triSize * 0.12f);
            var triRight = topMid + right * (triSize * 0.7f) + up * (triSize * 0.12f);
            var triApex = topMid + up * (triSize * 0.95f);
            AddSegment(triLeft, triRight, color);
            AddSegment(triRight, triApex, color);
            AddSegment(triApex, triLeft, color);
        }
    }

    private static bool TryUnprojectFrustumCorner(
        in Matrix4x4 invProj,
        Vector3 origin,
        Vector3 right,
        Vector3 up,
        Vector3 forward,
        float ndcX,
        float ndcY,
        float ndcZ,
        out Vector3 worldPoint)
    {
        var viewH = System.Numerics.Vector4.Transform(new System.Numerics.Vector4(ndcX, ndcY, ndcZ, 1f), invProj);
        if (!float.IsFinite(viewH.W) || MathF.Abs(viewH.W) <= 1e-6f)
        {
            worldPoint = default;
            return false;
        }

        float invW = 1f / viewH.W;
        float vx = viewH.X * invW;
        float vy = viewH.Y * invW;
        float vz = viewH.Z * invW;
        worldPoint = origin + right * vx + up * vy - forward * vz;
        return float.IsFinite(worldPoint.X) && float.IsFinite(worldPoint.Y) && float.IsFinite(worldPoint.Z);
    }

    // =========================================================================
    // 4. Light Gizmo Overlays (Directional, Point, Spot, Area)
    // =========================================================================

    private void AppendLightOverlays(Scene3DPreviewSnapshot snapshot)
    {
        var lights = snapshot.SceneLights;
        if (lights == null || lights.Count == 0) return;

        var focusCenter = (snapshot.FocusBoundsMin + snapshot.FocusBoundsMax) * 0.5f;
        var focusSize = snapshot.FocusBoundsMax - snapshot.FocusBoundsMin;
        float dirAnchorOffset = Math.Clamp(focusSize.Length() * 0.25f, 3.0f, 30.0f);

        for (int i = 0; i < lights.Count; i++)
        {
            var light = lights[i];
            if (light == null) continue;

            var color = NormalizeGizmoColor(light.EffectiveColorRgb, light.IsEnabled);

            switch (light.Kind)
            {
                case LightType.Directional:
                {
                    var dir = light.EffectiveDirectionRH;
                    // Place directional sun gizmo slightly above scene focus along opposite of light travel direction
                    var anchor = focusCenter - dir * MathF.Min(dirAnchorOffset, 10f) + new Vector3(0f, 2.0f, 0f);
                    BuildOrthonormalBasis(dir, out var right, out var up);

                    float discR = 0.65f;
                    float rayLen = 2.6f;
                    AddCircleWorld(anchor, right, up, discR, color);
                    // 8 sun direction rays parallel to directional light travel vector
                    for (int r = 0; r < 8; r++)
                    {
                        float ang = r * (MathF.PI * 0.25f);
                        var offset = right * (MathF.Cos(ang) * discR) + up * (MathF.Sin(ang) * discR);
                        var start = anchor + offset;
                        AddSegment(start, start + dir * rayLen, color * 0.85f);
                    }
                    // Bold central arrow with chevron head
                    var tip = anchor + dir * (rayLen * 1.35f);
                    AddSegment(anchor, tip, color);
                    AddSegment(tip, tip - dir * 0.45f + right * 0.22f, color);
                    AddSegment(tip, tip - dir * 0.45f - right * 0.22f, color);
                    AddSegment(tip, tip - dir * 0.45f + up * 0.22f, color);
                    AddSegment(tip, tip - dir * 0.45f - up * 0.22f, color);
                    break;
                }
                case LightType.Point:
                {
                    var pos = light.DirectionOrPositionRH;
                    float range = float.IsFinite(light.Range) && light.Range > 0.05f ? MathF.Min(light.Range, 120f) : 5.0f;
                    float core = Math.Clamp(range * 0.08f, 0.12f, 0.5f);

                    // Bright center star
                    AddSegment(pos - Vector3.UnitX * core, pos + Vector3.UnitX * core, color);
                    AddSegment(pos - Vector3.UnitY * core, pos + Vector3.UnitY * core, color);
                    AddSegment(pos - Vector3.UnitZ * core, pos + Vector3.UnitZ * core, color);

                    // 3 orthogonal range rings
                    var ringColor = color * 0.78f;
                    AddCircleWorld(pos, Vector3.UnitX, Vector3.UnitY, range, ringColor);
                    AddCircleWorld(pos, Vector3.UnitX, Vector3.UnitZ, range, ringColor);
                    AddCircleWorld(pos, Vector3.UnitY, Vector3.UnitZ, range, ringColor);
                    break;
                }
                case LightType.Spot:
                {
                    var pos = light.DirectionOrPositionRH;
                    var dir = light.EffectiveDirectionRH;
                    BuildOrthonormalBasis(dir, out var right, out var up);

                    float range = float.IsFinite(light.Range) && light.Range > 0.1f ? MathF.Min(light.Range, 80f) : 8.0f;
                    float outerHalfRad = Math.Clamp(float.IsFinite(light.SpotAngle) ? light.SpotAngle : 30f, 1f, 175f) * (MathF.PI / 360f);
                    float outerR = range * MathF.Tan(outerHalfRad);
                    var farCenter = pos + dir * range;

                    // Outer cone ring + 4 silhouette edges
                    AddCircleWorld(farCenter, right, up, outerR, color);
                    AddSegment(pos, farCenter + right * outerR, color);
                    AddSegment(pos, farCenter - right * outerR, color);
                    AddSegment(pos, farCenter + up * outerR, color);
                    AddSegment(pos, farCenter - up * outerR, color);

                    // Inner cone ring (if defined)
                    if (float.IsFinite(light.InnerSpotAngle) && light.InnerSpotAngle > 1f && light.InnerSpotAngle < light.SpotAngle)
                    {
                        float innerR = range * MathF.Tan(light.InnerSpotAngle * (MathF.PI / 360f));
                        AddCircleWorld(farCenter, right, up, innerR, color * 0.65f);
                    }
                    break;
                }
                default:
                {
                    // Area / Rectangle / Disc / Tube / Box light gizmos
                    var pos = light.DirectionOrPositionRH;
                    var dir = light.EffectiveDirectionRH;
                    BuildOrthonormalBasis(dir, out var right, out var up);

                    float halfW = light.Hdrp is { ShapeWidth: > 0.01f } h1 ? h1.ShapeWidth * 0.5f : 0.75f;
                    float halfH = light.Hdrp is { ShapeHeight: > 0.01f } h2 ? h2.ShapeHeight * 0.5f : 0.75f;

                    if (light.Kind == LightType.Disc)
                    {
                        AddCircleWorld(pos, right, up, halfW, color);
                    }
                    else
                    {
                        var c00 = pos - right * halfW - up * halfH;
                        var c10 = pos + right * halfW - up * halfH;
                        var c11 = pos + right * halfW + up * halfH;
                        var c01 = pos - right * halfW + up * halfH;
                        AddSegment(c00, c10, color);
                        AddSegment(c10, c11, color);
                        AddSegment(c11, c01, color);
                        AddSegment(c01, c00, color);
                        AddSegment(c00, c11, color * 0.55f);
                        AddSegment(c10, c01, color * 0.55f);
                    }

                    // Normal emission arrow
                    float arrowLen = Math.Clamp(MathF.Max(halfW, halfH) * 1.4f, 0.5f, 3.0f);
                    var tip = pos + dir * arrowLen;
                    AddSegment(pos, tip, color);
                    AddSegment(tip, tip - dir * 0.25f + right * 0.14f, color);
                    AddSegment(tip, tip - dir * 0.25f - right * 0.14f, color);
                    break;
                }
            }
        }
    }

    // =========================================================================
    // Wireframe Primitive Helpers
    // =========================================================================

    private void AddOrientedBox(Vector3 localCenter, Vector3 halfExtents, in Matrix4x4 worldMatrix, Vector3 color)
    {
        var min = localCenter - halfExtents;
        var max = localCenter + halfExtents;

        var c000 = Vector3.Transform(new Vector3(min.X, min.Y, min.Z), worldMatrix);
        var c100 = Vector3.Transform(new Vector3(max.X, min.Y, min.Z), worldMatrix);
        var c110 = Vector3.Transform(new Vector3(max.X, max.Y, min.Z), worldMatrix);
        var c010 = Vector3.Transform(new Vector3(min.X, max.Y, min.Z), worldMatrix);
        var c001 = Vector3.Transform(new Vector3(min.X, min.Y, max.Z), worldMatrix);
        var c101 = Vector3.Transform(new Vector3(max.X, min.Y, max.Z), worldMatrix);
        var c111 = Vector3.Transform(new Vector3(max.X, max.Y, max.Z), worldMatrix);
        var c011 = Vector3.Transform(new Vector3(min.X, max.Y, max.Z), worldMatrix);

        AddSegment(c000, c100, color); AddSegment(c100, c110, color); AddSegment(c110, c010, color); AddSegment(c010, c000, color);
        AddSegment(c001, c101, color); AddSegment(c101, c111, color); AddSegment(c111, c011, color); AddSegment(c011, c001, color);
        AddSegment(c000, c001, color); AddSegment(c100, c101, color); AddSegment(c110, c111, color); AddSegment(c010, c011, color);
    }

    private void AddSphereWireframe(Vector3 localCenter, float radius, in Matrix4x4 worldMatrix, Vector3 color)
    {
        AddCircleLocal(localCenter, Vector3.UnitX, Vector3.UnitY, radius, in worldMatrix, color);
        AddCircleLocal(localCenter, Vector3.UnitX, Vector3.UnitZ, radius, in worldMatrix, color);
        AddCircleLocal(localCenter, Vector3.UnitY, Vector3.UnitZ, radius, in worldMatrix, color);
    }

    private void AddCapsuleWireframe(Vector3 p0, Vector3 p1, float radius, byte direction, in Matrix4x4 worldMatrix, Vector3 color)
    {
        Vector3 axis, u, v;
        if (direction == 0)
        {
            axis = Vector3.UnitX; u = Vector3.UnitY; v = Vector3.UnitZ;
        }
        else if (direction == 2)
        {
            axis = Vector3.UnitZ; u = Vector3.UnitX; v = Vector3.UnitY;
        }
        else
        {
            axis = Vector3.UnitY; u = Vector3.UnitX; v = Vector3.UnitZ;
        }

        // Order endpoints so p0 is negative along axis and p1 is positive along axis
        if (Vector3.Dot(p1 - p0, axis) < 0f)
        {
            (p0, p1) = (p1, p0);
        }

        // 2 equator circles
        AddCircleLocal(p0, u, v, radius, in worldMatrix, color);
        AddCircleLocal(p1, u, v, radius, in worldMatrix, color);

        // 4 cylinder side rails
        AddSegment(Vector3.Transform(p0 + u * radius, worldMatrix), Vector3.Transform(p1 + u * radius, worldMatrix), color);
        AddSegment(Vector3.Transform(p0 - u * radius, worldMatrix), Vector3.Transform(p1 - u * radius, worldMatrix), color);
        AddSegment(Vector3.Transform(p0 + v * radius, worldMatrix), Vector3.Transform(p1 + v * radius, worldMatrix), color);
        AddSegment(Vector3.Transform(p0 - v * radius, worldMatrix), Vector3.Transform(p1 - v * radius, worldMatrix), color);

        // 4 hemisphere arches (2 on p1 top, 2 on p0 bottom)
        AddSemiCircleLocal(p1, u, axis, radius, in worldMatrix, color);
        AddSemiCircleLocal(p1, v, axis, radius, in worldMatrix, color);
        AddSemiCircleLocal(p0, u, -axis, radius, in worldMatrix, color);
        AddSemiCircleLocal(p0, v, -axis, radius, in worldMatrix, color);
    }

    private void AddCircleLocal(Vector3 center, Vector3 u, Vector3 v, float radius, in Matrix4x4 worldMatrix, Vector3 color)
    {
        float step = (MathF.PI * 2f) / CircleSegments;
        var prev = Vector3.Transform(center + u * radius, worldMatrix);
        for (int i = 1; i <= CircleSegments; i++)
        {
            float a = i * step;
            var cur = Vector3.Transform(center + (u * MathF.Cos(a) + v * MathF.Sin(a)) * radius, worldMatrix);
            AddSegment(prev, cur, color);
            prev = cur;
        }
    }

    private void AddSemiCircleLocal(Vector3 center, Vector3 u, Vector3 apexAxis, float radius, in Matrix4x4 worldMatrix, Vector3 color)
    {
        const int halfSegs = CircleSegments / 2;
        float step = MathF.PI / halfSegs;
        var prev = Vector3.Transform(center + u * radius, worldMatrix);
        for (int i = 1; i <= halfSegs; i++)
        {
            float a = i * step;
            var cur = Vector3.Transform(center + (u * MathF.Cos(a) + apexAxis * MathF.Sin(a)) * radius, worldMatrix);
            AddSegment(prev, cur, color);
            prev = cur;
        }
    }

    private void AddCircleWorld(Vector3 center, Vector3 u, Vector3 v, float radius, Vector3 color)
    {
        float step = (MathF.PI * 2f) / CircleSegments;
        var prev = center + u * radius;
        for (int i = 1; i <= CircleSegments; i++)
        {
            float a = i * step;
            var cur = center + (u * MathF.Cos(a) + v * MathF.Sin(a)) * radius;
            AddSegment(prev, cur, color);
            prev = cur;
        }
    }

    private static void BuildOrthonormalBasis(Vector3 forward, out Vector3 right, out Vector3 up)
    {
        var refUp = MathF.Abs(forward.Y) < 0.95f ? Vector3.UnitY : Vector3.UnitX;
        right = Vector3.Normalize(Vector3.Cross(forward, refUp));
        up = Vector3.Normalize(Vector3.Cross(right, forward));
    }

    private static Vector3 NormalizeGizmoColor(Vector3 rgb, bool enabled)
    {
        float maxC = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
        Vector3 c = maxC > 1e-4f
            ? rgb / MathF.Max(1f, maxC)
            : new Vector3(1.0f, 0.92f, 0.65f);
        // Ensure readable luminance on dark viewport backgrounds
        float lum = c.X * 0.299f + c.Y * 0.587f + c.Z * 0.114f;
        if (lum < 0.35f)
        {
            c = Vector3.Lerp(c, new Vector3(1.0f, 0.95f, 0.75f), 0.55f);
        }
        return enabled ? c : c * 0.45f;
    }
}

/// <summary>
/// On-demand, pooled auxiliary per-vertex debug attribute buffer (4 floats/vertex) for
/// <see cref="Scene3DMeshDebugMode.Tangents"/> and <see cref="Scene3DMeshDebugMode.BoneWeights"/>.
/// Allocated ONLY while those debug modes are active and disposed immediately when switched OFF.
/// </summary>
public sealed class Scene3DMeshDebugAttributeBuffer : IDisposable
{
    public const int FloatStride = 4;

    private float[]? _data;
    private int _vertexCount;
    private bool _disposed;

    public int VertexCount => _vertexCount;
    public int FloatCount => _vertexCount * FloatStride;
    public bool IsValid => !_disposed && _data != null && _vertexCount > 0;
    public bool IsDisposed => _disposed;
    public long EstimatedRetainedBytes => _disposed || _data == null ? 0L : (long)_data.Length * sizeof(float);

    public ReadOnlySpan<float> Values => IsValid ? _data.AsSpan(0, _vertexCount * FloatStride) : ReadOnlySpan<float>.Empty;

    private Scene3DMeshDebugAttributeBuffer(float[] data, int vertexCount)
    {
        _data = data;
        _vertexCount = vertexCount;
    }

    /// <summary>
    /// Extracts right-handed tangent vectors [tx, ty, tz, handedness] (4 floats/vertex) from a Unity <see cref="Mesh"/>.
    /// Applies Scene 3D's X-reflection (-tx, ty, tz, -tw). Returns null if the mesh carries no tangent channel.
    /// </summary>
    /// <summary>
    /// Extracts right-handed world/object tangent vectors [tx, ty, tz, handedness] (4 floats/vertex)
    /// from a Unity <see cref="Mesh"/>'s <see cref="Mesh.m_Tangents"/> channel, optionally remapped
    /// through <paramref name="sourceVertexIndices"/> for compacted submesh/static-batch slices.
    /// Restores lazy mesh state via <see cref="Mesh.ReleaseProcessedData"/> when this call triggered processing.
    /// </summary>
    public static Scene3DMeshDebugAttributeBuffer? TryBuildTangentsFromUnityMesh(
        Mesh? mesh,
        ReadOnlySpan<int> sourceVertexIndices = default)
    {
        if (mesh == null) return null;
        bool wasProcessed = mesh.IsDataProcessed;
        bool processedForExtract = false;
        try
        {
            if (!wasProcessed && mesh.assetsFile != null)
            {
                mesh.EnsureProcessed();
                processedForExtract = true;
            }
            return TryBuildTangentsCore(mesh, sourceVertexIndices);
        }
        finally
        {
            if (processedForExtract && !wasProcessed && mesh.CanReleaseProcessedData)
            {
                mesh.ReleaseProcessedData();
            }
        }
    }

    /// <summary>
    /// Extracts right-handed tangents for a specific submesh / static-batch slice (automatically
    /// resolving compacted vertex order to match <see cref="Scene3DMeshGeometryBuilder.BuildFromMesh"/>).
    /// Restores lazy mesh state via <see cref="Mesh.ReleaseProcessedData"/> when this call triggered processing.
    /// </summary>
    public static Scene3DMeshDebugAttributeBuffer? TryBuildTangentsFromUnityMesh(
        Mesh? mesh,
        int firstSubMesh,
        int subMeshCount,
        int expectedVertexCount = 0)
    {
        if (mesh == null) return null;
        bool wasProcessed = mesh.IsDataProcessed;
        bool processedForExtract = false;
        int[]? pooledRemap = null;
        try
        {
            if (!wasProcessed && mesh.assetsFile != null)
            {
                mesh.EnsureProcessed();
                processedForExtract = true;
            }

            ReadOnlySpan<int> remapSpan = default;
            if (TryResolveCompactedSubMeshSourceVerticesPooled(
                    mesh,
                    firstSubMesh,
                    subMeshCount,
                    expectedVertexCount,
                    out pooledRemap,
                    out int remapCount))
            {
                remapSpan = pooledRemap.AsSpan(0, remapCount);
            }

            return TryBuildTangentsCore(mesh, remapSpan);
        }
        finally
        {
            Scene3DMemoryLessPool.Return(pooledRemap);
            if (processedForExtract && !wasProcessed && mesh.CanReleaseProcessedData)
            {
                mesh.ReleaseProcessedData();
            }
        }
    }

    /// <summary>
    /// Extracts per-vertex bone-weight visualization colors [r, g, b, skinWeightSum] (4 floats/vertex)
    /// from a Unity <see cref="Mesh"/>'s <see cref="Mesh.m_Skin"/> channel, optionally remapped
    /// through <paramref name="sourceVertexIndices"/> for compacted submesh/static-batch slices.
    /// Restores lazy mesh state via <see cref="Mesh.ReleaseProcessedData"/> when this call triggered processing.
    /// Returns null if the mesh has no skinning data (shader renders unskinned fallback cleanly).
    /// </summary>
    public static Scene3DMeshDebugAttributeBuffer? TryBuildBoneWeightsFromUnityMesh(
        Mesh? mesh,
        ReadOnlySpan<int> sourceVertexIndices = default)
    {
        if (mesh == null) return null;
        bool wasProcessed = mesh.IsDataProcessed;
        bool processedForExtract = false;
        try
        {
            if (!wasProcessed && mesh.assetsFile != null)
            {
                mesh.EnsureProcessed();
                processedForExtract = true;
            }
            return TryBuildBoneWeightsCore(mesh, sourceVertexIndices);
        }
        finally
        {
            if (processedForExtract && !wasProcessed && mesh.CanReleaseProcessedData)
            {
                mesh.ReleaseProcessedData();
            }
        }
    }

    /// <summary>
    /// Extracts per-vertex bone-weight visualization colors for a specific submesh / static-batch slice
    /// (automatically resolving compacted vertex order to match <see cref="Scene3DMeshGeometryBuilder.BuildFromMesh"/>).
    /// Restores lazy mesh state via <see cref="Mesh.ReleaseProcessedData"/> when this call triggered processing.
    /// </summary>
    public static Scene3DMeshDebugAttributeBuffer? TryBuildBoneWeightsFromUnityMesh(
        Mesh? mesh,
        int firstSubMesh,
        int subMeshCount,
        int expectedVertexCount = 0)
    {
        if (mesh == null) return null;
        bool wasProcessed = mesh.IsDataProcessed;
        bool processedForExtract = false;
        int[]? pooledRemap = null;
        try
        {
            if (!wasProcessed && mesh.assetsFile != null)
            {
                mesh.EnsureProcessed();
                processedForExtract = true;
            }

            ReadOnlySpan<int> remapSpan = default;
            if (TryResolveCompactedSubMeshSourceVerticesPooled(
                    mesh,
                    firstSubMesh,
                    subMeshCount,
                    expectedVertexCount,
                    out pooledRemap,
                    out int remapCount))
            {
                remapSpan = pooledRemap.AsSpan(0, remapCount);
            }

            return TryBuildBoneWeightsCore(mesh, remapSpan);
        }
        finally
        {
            Scene3DMemoryLessPool.Return(pooledRemap);
            if (processedForExtract && !wasProcessed && mesh.CanReleaseProcessedData)
            {
                mesh.ReleaseProcessedData();
            }
        }
    }

    private static Scene3DMeshDebugAttributeBuffer? TryBuildTangentsCore(
        Mesh mesh,
        ReadOnlySpan<int> sourceVertexIndices)
    {
        int vCount = mesh.m_VertexCount;
        if (vCount <= 0 || mesh.m_Tangents == null || mesh.m_Tangents.Length < vCount * 4)
        {
            return null;
        }

        bool useRemap = !sourceVertexIndices.IsEmpty;
        int outCount = useRemap ? sourceVertexIndices.Length : vCount;
        if (outCount <= 0)
        {
            return null;
        }

        var src = mesh.m_Tangents;
        var buf = Scene3DMemoryLessPool.Rent<float>(outCount * FloatStride);
        for (int v = 0; v < outCount; v++)
        {
            int dst = v * 4;
            int srcVert = useRemap ? sourceVertexIndices[v] : v;
            if ((uint)srcVert >= (uint)vCount)
            {
                buf[dst + 0] = 1f;
                buf[dst + 1] = 0f;
                buf[dst + 2] = 0f;
                buf[dst + 3] = 1f;
                continue;
            }

            int o = srcVert * 4;
            float tx = float.IsFinite(src[o + 0]) ? -src[o + 0] : 1f;
            float ty = float.IsFinite(src[o + 1]) ? src[o + 1] : 0f;
            float tz = float.IsFinite(src[o + 2]) ? src[o + 2] : 0f;
            float tw = float.IsFinite(src[o + 3]) ? (src[o + 3] < 0f ? 1f : -1f) : 1f;
            float lenSq = tx * tx + ty * ty + tz * tz;
            if (lenSq > 1e-8f)
            {
                float inv = 1f / MathF.Sqrt(lenSq);
                tx *= inv; ty *= inv; tz *= inv;
            }
            else
            {
                tx = 1f; ty = 0f; tz = 0f;
            }

            buf[dst + 0] = tx;
            buf[dst + 1] = ty;
            buf[dst + 2] = tz;
            buf[dst + 3] = tw;
        }

        return new Scene3DMeshDebugAttributeBuffer(buf, outCount);
    }

    private static Scene3DMeshDebugAttributeBuffer? TryBuildBoneWeightsCore(
        Mesh mesh,
        ReadOnlySpan<int> sourceVertexIndices)
    {
        int vCount = mesh.m_VertexCount;
        if (vCount <= 0 || mesh.m_Skin == null || mesh.m_Skin.Length == 0)
        {
            return null;
        }

        bool useRemap = !sourceVertexIndices.IsEmpty;
        int outCount = useRemap ? sourceVertexIndices.Length : vCount;
        if (outCount <= 0)
        {
            return null;
        }

        int skinCount = Math.Min(vCount, mesh.m_Skin.Length);
        bool hasAnyWeight = false;
        var buf = Scene3DMemoryLessPool.Rent<float>(outCount * FloatStride);

        for (int v = 0; v < outCount; v++)
        {
            int dst = v * 4;
            int srcVert = useRemap ? sourceVertexIndices[v] : v;
            if ((uint)srcVert < (uint)skinCount && mesh.m_Skin[srcVert] is { weight: not null, boneIndex: not null } bw)
            {
                float r = 0f, g = 0f, b = 0f;
                float weightSum = 0f;
                int count = Math.Min(bw.weight.Length, bw.boneIndex.Length);
                for (int k = 0; k < count; k++)
                {
                    float w = bw.weight[k];
                    if (!float.IsFinite(w) || w <= 1e-4f) continue;
                    var boneColor = BoneIndexToPaletteColor(bw.boneIndex[k]);
                    r += boneColor.X * w;
                    g += boneColor.Y * w;
                    b += boneColor.Z * w;
                    weightSum += w;
                }

                if (weightSum > 1e-4f)
                {
                    hasAnyWeight = true;
                    float inv = 1f / MathF.Max(weightSum, 1e-4f);
                    buf[dst + 0] = Math.Clamp(r * inv, 0f, 1f);
                    buf[dst + 1] = Math.Clamp(g * inv, 0f, 1f);
                    buf[dst + 2] = Math.Clamp(b * inv, 0f, 1f);
                    buf[dst + 3] = Math.Clamp(weightSum, 0.05f, 1.0f);
                    continue;
                }
            }

            buf[dst + 0] = 0f;
            buf[dst + 1] = 0f;
            buf[dst + 2] = 0f;
            buf[dst + 3] = 0f;
        }

        if (!hasAnyWeight)
        {
            Scene3DMemoryLessPool.Return(buf);
            return null;
        }

        return new Scene3DMeshDebugAttributeBuffer(buf, outCount);
    }

    /// <summary>
    /// Computes the exact compacted source-vertex remap table matching
    /// <see cref="Scene3DMeshGeometryBuilder.BuildFromMesh"/> and
    /// <see cref="Mesh.TryExtractDirectSceneGeometry"/> for multi-submesh / static-batch slices.
    /// </summary>
    private static bool TryResolveCompactedSubMeshSourceVerticesPooled(
        Mesh mesh,
        int firstSubMesh,
        int subMeshCount,
        int expectedVertexCount,
        out int[]? pooledSourceVertices,
        out int count)
    {
        pooledSourceVertices = null;
        count = 0;

        int vCount = mesh.m_VertexCount;
        if (vCount <= 0
            || subMeshCount <= 0
            || mesh.m_SubMeshes is not { Length: > 1 }
            || mesh.m_Indices is not { Count: >= 3 })
        {
            return false;
        }

        if (expectedVertexCount > 0 && expectedVertexCount == vCount)
        {
            return false;
        }

        int startSub = Math.Max(0, firstSubMesh);
        if (startSub >= mesh.m_SubMeshes.Length)
        {
            return false;
        }

        int endSub = Math.Min(mesh.m_SubMeshes.Length, startSub + subMeshCount);
        int uvStride = mesh.Uv0Stride;
        bool filterNonFiniteUv0 = uvStride != 0;
        var srcIndices = mesh.m_Indices;

        // First count upper bound for pooled extraction buffer
        int maxExpected = 0;
        for (int s = startSub; s < endSub; s++)
        {
            int c = (int)mesh.m_SubMeshes[s].indexCount;
            if (c >= 3) maxExpected += c;
        }
        if (maxExpected < 3)
        {
            return false;
        }

        int[]? extracted = Scene3DMemoryLessPool.Rent<int>(maxExpected);
        int[]? remap = null;
        try
        {
            int writeCount = 0;
            int indexCursor = 0;
            for (int s = 0; s < endSub; s++)
            {
                int idxCount = (int)mesh.m_SubMeshes[s].indexCount;
                uint baseV = mesh.m_SubMeshes[s].baseVertex;
                if (s >= startSub && idxCount >= 3)
                {
                    int limit = Math.Min(srcIndices.Count, indexCursor + idxCount);
                    for (int i = indexCursor; i + 2 < limit; i += 3)
                    {
                        ulong i0 = (ulong)srcIndices[i + 0] + baseV;
                        ulong i1 = (ulong)srcIndices[i + 1] + baseV;
                        ulong i2 = (ulong)srcIndices[i + 2] + baseV;
                        if (i0 != i1 && i1 != i2 && i2 != i0
                            && i0 < (ulong)vCount && i1 < (ulong)vCount && i2 < (ulong)vCount
                            && (!filterNonFiniteUv0
                                || (mesh.HasFiniteUv0((int)i0, uvStride)
                                    && mesh.HasFiniteUv0((int)i1, uvStride)
                                    && mesh.HasFiniteUv0((int)i2, uvStride))))
                        {
                            // Match reversed right-handed winding (i0, i2, i1) so first-seen vertex order is bit-exact.
                            extracted[writeCount + 0] = (int)i0;
                            extracted[writeCount + 1] = (int)i2;
                            extracted[writeCount + 2] = (int)i1;
                            writeCount += 3;
                        }
                    }
                }
                indexCursor += idxCount;
            }

            if (writeCount < 3 || writeCount >= (long)vCount * 3)
            {
                return false;
            }

            int min = extracted[0];
            int max = extracted[0];
            for (int i = 1; i < writeCount; i++)
            {
                int idx = extracted[i];
                if (idx < min) min = idx;
                if (idx > max) max = idx;
            }

            int range = max - min + 1;
            remap = Scene3DMemoryLessPool.Rent<int>(range);
            remap.AsSpan(0, range).Clear();

            int usedCount = 0;
            for (int i = 0; i < writeCount; i++)
            {
                ref int slot = ref remap[extracted[i] - min];
                if (slot == 0)
                {
                    slot = ++usedCount;
                }
            }

            if ((long)usedCount * 4 >= (long)vCount * 3)
            {
                return false;
            }

            if (expectedVertexCount > 0 && usedCount != expectedVertexCount)
            {
                return false;
            }

            var sourceVertices = Scene3DMemoryLessPool.Rent<int>(usedCount);
            for (int i = 0; i < writeCount; i++)
            {
                int source = extracted[i];
                int packed = remap[source - min] - 1;
                sourceVertices[packed] = source;
            }

            pooledSourceVertices = sourceVertices;
            count = usedCount;
            return true;
        }
        finally
        {
            Scene3DMemoryLessPool.Return(extracted);
            Scene3DMemoryLessPool.Return(remap);
        }
    }

    /// <summary>
    /// Deterministic, perceptually distinct golden-angle HSV color per bone index.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector3 BoneIndexToPaletteColor(int boneIndex)
    {
        uint idx = (uint)Math.Max(0, boneIndex);
        float hue = (idx * 0.61803398875f) % 1.0f;
        float sat = 0.78f + 0.16f * ((idx % 3u) * 0.5f);
        float val = 0.88f - 0.14f * (((idx / 3u) % 2u));
        return HsvToRgb(hue, sat, val);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 HsvToRgb(float h, float s, float v)
    {
        float h6 = (h - MathF.Floor(h)) * 6f;
        int i = (int)MathF.Floor(h6);
        float f = h6 - i;
        float p = v * (1f - s);
        float q = v * (1f - s * f);
        float t = v * (1f - s * (1f - f));
        return (i % 6) switch
        {
            0 => new Vector3(v, t, p),
            1 => new Vector3(q, v, p),
            2 => new Vector3(p, v, t),
            3 => new Vector3(p, q, v),
            4 => new Vector3(t, p, v),
            _ => new Vector3(v, p, q)
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_data != null)
        {
            Scene3DMemoryLessPool.Return(_data);
            _data = null;
        }
        _vertexCount = 0;
    }
}
