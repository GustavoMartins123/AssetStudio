#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Viewport;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

internal static class Scene3DMemoryLessPool
{
    private const int BigPoolThresholdBytes = 1024 * 1024;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetMaxPooledLength<T>(int byteCap) where T : unmanaged
    {
        int elemSize = Unsafe.SizeOf<T>();
        if (elemSize <= 0 || elemSize > byteCap)
            return 0;
        int raw = byteCap / elemSize;
        if (raw < 16)
            return 0;
        return 1 << (31 - BitOperations.LeadingZeroCount((uint)raw));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T[] Rent<T>(int minLength) where T : unmanaged
    {
        if (minLength <= 0)
            return Array.Empty<T>();
        int maxSharedLen = GetMaxPooledLength<T>(BigPoolThresholdBytes);
        if (minLength <= maxSharedLen)
            return ArrayPool<T>.Shared.Rent(minLength);
        return BigArrayPool<T>.Shared.Rent(minLength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Return<T>(T[]? array) where T : unmanaged
    {
        if (array == null || array.Length == 0)
            return;
        int maxSharedLen = GetMaxPooledLength<T>(BigPoolThresholdBytes);
        if (array.Length <= maxSharedLen)
        {
            ArrayPool<T>.Shared.Return(array, clearArray: false);
            return;
        }
        BigArrayPool<T>.Shared.Return(array, clearArray: false);
    }
}

public enum Scene3DColliderShapeType : byte
{
    Box = 0,
    Sphere = 1,
    Capsule = 2,
    Mesh = 3,
    Terrain = 4
}

[Flags]
public enum Scene3DColliderFlags : byte
{
    None = 0,
    IsTrigger = 1 << 0,
    IsActive = 1 << 1,
    IsVisualFallback = 1 << 2,
    HasNonUniformScale = 1 << 3
}

public readonly struct ColliderQueryFilter
{
    public uint LayerMask { get; init; }
    public bool IncludeTriggers { get; init; }
    public bool IncludeInactive { get; init; }
    public bool IncludeVisualFallback { get; init; }
    public bool OnlyVisualFallback { get; init; }
    public bool RejectAllLayers { get; init; }

    public static ColliderQueryFilter SolidWalkDefault => new()
    {
        LayerMask = uint.MaxValue,
        IncludeTriggers = false,
        IncludeInactive = false,
        IncludeVisualFallback = true
    };

    public static ColliderQueryFilter VisualMeshOnlyDefault => new()
    {
        LayerMask = uint.MaxValue,
        IncludeTriggers = false,
        IncludeInactive = false,
        IncludeVisualFallback = true,
        OnlyVisualFallback = true
    };

    public static ColliderQueryFilter All => new()
    {
        LayerMask = uint.MaxValue,
        IncludeTriggers = true,
        IncludeInactive = true,
        IncludeVisualFallback = true
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Matches(Scene3DColliderFlags flags, byte layer)
    {
        if (RejectAllLayers) return false;
        if (!IncludeInactive && (flags & Scene3DColliderFlags.IsActive) == 0) return false;
        if (!IncludeTriggers && (flags & Scene3DColliderFlags.IsTrigger) != 0) return false;
        bool isVisual = (flags & Scene3DColliderFlags.IsVisualFallback) != 0;
        if (OnlyVisualFallback)
        {
            if (!isVisual) return false;
        }
        else if (!IncludeVisualFallback && isVisual)
        {
            return false;
        }
        uint mask = LayerMask == 0 ? uint.MaxValue : LayerMask;
        return (mask & (1u << (layer & 31))) != 0;
    }
}

public readonly struct ColliderContact
{
    public readonly Vector3 Point;
    public readonly Vector3 Normal; // Outward push normal separating capsule from collider
    public readonly Vector3 SurfaceNormal; // Underlying triangle/surface face normal oriented toward Normal
    public readonly float PenetrationDepth;
    public readonly int ColliderIndex;
    public readonly Scene3DColliderShapeType ShapeType;

    public ColliderContact(Vector3 point, Vector3 normal, float penetrationDepth, int colliderIndex, Scene3DColliderShapeType shapeType)
        : this(point, normal, normal, penetrationDepth, colliderIndex, shapeType)
    {
    }

    public ColliderContact(Vector3 point, Vector3 normal, Vector3 surfaceNormal, float penetrationDepth, int colliderIndex, Scene3DColliderShapeType shapeType)
    {
        Point = point;
        Normal = normal;
        SurfaceNormal = surfaceNormal;
        PenetrationDepth = penetrationDepth;
        ColliderIndex = colliderIndex;
        ShapeType = shapeType;
    }
}

public readonly struct ColliderRaycastHit
{
    public readonly float Distance;
    public readonly Vector3 Point;
    public readonly Vector3 Normal;
    public readonly int ColliderIndex;
    public readonly Scene3DColliderShapeType ShapeType;

    public ColliderRaycastHit(float distance, Vector3 point, Vector3 normal, int colliderIndex, Scene3DColliderShapeType shapeType)
    {
        Distance = distance;
        Point = point;
        Normal = normal;
        ColliderIndex = colliderIndex;
        ShapeType = shapeType;
    }
}

public readonly struct ColliderSweepHit
{
    public readonly float Fraction;
    public readonly Vector3 Point;
    public readonly Vector3 Normal;
    public readonly int ColliderIndex;
    public readonly Scene3DColliderShapeType ShapeType;

    public ColliderSweepHit(float fraction, Vector3 point, Vector3 normal, int colliderIndex, Scene3DColliderShapeType shapeType)
    {
        Fraction = fraction;
        Point = point;
        Normal = normal;
        ColliderIndex = colliderIndex;
        ShapeType = shapeType;
    }
}

/// <summary>
/// Compact local-space collider descriptors kept in flat typed arrays (zero per-collider object headers).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct Scene3DBoxColliderData
{
    public readonly Vector3 LocalCenter;
    public readonly Vector3 LocalHalfExtents;
    public readonly Matrix4x4 WorldMatrix;
    public readonly Matrix4x4 InvWorldMatrix;
    public readonly Vector3 WorldCenter;
    public readonly Vector3 WorldAxisX;
    public readonly Vector3 WorldAxisY;
    public readonly Vector3 WorldAxisZ;
    public readonly Vector3 WorldHalfExtents;
    public readonly bool HasValidWorldBasis;

    public Scene3DBoxColliderData(Vector3 localCenter, Vector3 localHalfExtents, in Matrix4x4 worldMatrix, in Matrix4x4 invWorldMatrix)
    {
        LocalCenter = localCenter;
        LocalHalfExtents = localHalfExtents;
        WorldMatrix = worldMatrix;
        InvWorldMatrix = invWorldMatrix;

        var ax = new Vector3(worldMatrix.M11, worldMatrix.M12, worldMatrix.M13);
        var ay = new Vector3(worldMatrix.M21, worldMatrix.M22, worldMatrix.M23);
        var az = new Vector3(worldMatrix.M31, worldMatrix.M32, worldMatrix.M33);
        float sx = ax.Length();
        float sy = ay.Length();
        float sz = az.Length();
        if (sx >= 1e-6f && sy >= 1e-6f && sz >= 1e-6f)
        {
            WorldAxisX = ax / sx;
            WorldAxisY = ay / sy;
            WorldAxisZ = az / sz;
            WorldCenter = Vector3.Transform(localCenter, worldMatrix);
            WorldHalfExtents = new Vector3(localHalfExtents.X * sx, localHalfExtents.Y * sy, localHalfExtents.Z * sz);
            HasValidWorldBasis = true;
        }
        else
        {
            WorldAxisX = Vector3.UnitX;
            WorldAxisY = Vector3.UnitY;
            WorldAxisZ = Vector3.UnitZ;
            WorldCenter = Vector3.Zero;
            WorldHalfExtents = Vector3.Zero;
            HasValidWorldBasis = false;
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct Scene3DSphereColliderData
{
    public readonly Vector3 LocalCenter;
    public readonly float LocalRadius;
    public readonly Vector3 WorldCenter;
    public readonly float WorldRadius;
    public readonly Matrix4x4 WorldMatrix;
    public readonly Matrix4x4 InvWorldMatrix;

    public Scene3DSphereColliderData(
        Vector3 localCenter,
        float localRadius,
        Vector3 worldCenter,
        float worldRadius,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 invWorldMatrix)
    {
        LocalCenter = localCenter;
        LocalRadius = localRadius;
        WorldCenter = worldCenter;
        WorldRadius = worldRadius;
        WorldMatrix = worldMatrix;
        InvWorldMatrix = invWorldMatrix;
    }
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct Scene3DCapsuleColliderData
{
    public readonly Vector3 LocalP0;
    public readonly Vector3 LocalP1;
    public readonly float LocalRadius;
    public readonly byte Direction; // 0=X, 1=Y, 2=Z
    public readonly Matrix4x4 WorldMatrix;
    public readonly Matrix4x4 InvWorldMatrix;

    public Scene3DCapsuleColliderData(
        Vector3 localP0,
        Vector3 localP1,
        float localRadius,
        byte direction,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 invWorldMatrix)
    {
        LocalP0 = localP0;
        LocalP1 = localP1;
        LocalRadius = localRadius;
        Direction = direction;
        WorldMatrix = worldMatrix;
        InvWorldMatrix = invWorldMatrix;
    }
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct Scene3DMeshColliderInstanceData
{
    public readonly int BvhAssetIndex;
    public readonly float MaxWorldScale;
    public readonly float MinWorldScale;
    public readonly Matrix4x4 WorldMatrix;
    public readonly Matrix4x4 InvWorldMatrix;

    public Scene3DMeshColliderInstanceData(
        int bvhAssetIndex,
        float maxWorldScale,
        float minWorldScale,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 invWorldMatrix)
    {
        BvhAssetIndex = bvhAssetIndex;
        MaxWorldScale = maxWorldScale;
        MinWorldScale = minWorldScale;
        WorldMatrix = worldMatrix;
        InvWorldMatrix = invWorldMatrix;
    }
}

/// <summary>
/// Direct O(1) bilinear heightfield collider entry with zero triangle tessellation.
/// Coordinates follow Scene 3D's right-handed X-mirrored local convention:
/// localRH = (-gx * ScaleX, height, gz * ScaleZ).
/// </summary>
public sealed class Scene3DTerrainColliderAsset : IDisposable
{
    private short[]? _heights;
    private byte[]? _holes;
    private readonly bool _ownsPooledHeights;
    private readonly bool _ownsPooledHoles;
    private int _refCount = 1;
    private int _disposed;

    public int Width { get; }
    public int Height { get; }
    public float ScaleX { get; }
    public float ScaleZ { get; }
    public float HeightUnit { get; }
    public float Thickness { get; }
    public Vector3 LocalMin { get; }
    public Vector3 LocalMax { get; }
    public bool HasHoles => _holes != null && _holes.Length >= (Width - 1) * (Height - 1);
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public long EstimatedRetainedBytes => IsDisposed
        ? 0L
        : (_ownsPooledHeights && _heights != null ? (long)_heights.Length * sizeof(short) : 0L)
          + (_ownsPooledHoles && _holes != null ? (long)_holes.Length : 0L)
          + 96L;

    public Scene3DTerrainColliderAsset(
        short[] heights,
        byte[]? holes,
        int width,
        int height,
        float scaleX,
        float scaleZ,
        float heightUnit,
        float thickness = 2.0f,
        bool copyIntoPool = false)
    {
        if (width < 2 || height < 2)
            throw new ArgumentOutOfRangeException(nameof(width), "Terrain heightfield must be at least 2x2.");
        int expected = checked(width * height);
        if (heights == null || heights.Length < expected)
            throw new ArgumentException("Height array is smaller than width * height.", nameof(heights));

        Width = width;
        Height = height;
        ScaleX = float.IsFinite(scaleX) && scaleX > 1e-6f ? scaleX : 1f;
        ScaleZ = float.IsFinite(scaleZ) && scaleZ > 1e-6f ? scaleZ : 1f;
        HeightUnit = float.IsFinite(heightUnit) ? heightUnit : 1f / 32766f;
        Thickness = float.IsFinite(thickness) && thickness > 0.05f ? thickness : 2.0f;

        if (copyIntoPool)
        {
            _heights = Scene3DMemoryLessPool.Rent<short>(expected);
            Array.Copy(heights, 0, _heights, 0, expected);
            _ownsPooledHeights = true;
        }
        else
        {
            _heights = heights;
            _ownsPooledHeights = false;
        }

        int holeExpected = (width - 1) * (height - 1);
        if (holes != null && holes.Length >= holeExpected)
        {
            if (copyIntoPool)
            {
                _holes = Scene3DMemoryLessPool.Rent<byte>(holeExpected);
                Array.Copy(holes, 0, _holes, 0, holeExpected);
                _ownsPooledHoles = true;
            }
            else
            {
                _holes = holes;
                _ownsPooledHoles = false;
            }
        }

        short minH = short.MaxValue;
        short maxH = 0;
        var hSpan = _heights.AsSpan(0, expected);
        for (int i = 0; i < hSpan.Length; i++)
        {
            short v = hSpan[i];
            if (v < minH) minH = v;
            if (v > maxH) maxH = v;
        }

        float yMin = Math.Max((short)0, minH) * HeightUnit;
        float yMax = Math.Max((short)0, maxH) * HeightUnit;
        if (yMin > yMax) (yMin, yMax) = (yMax, yMin);

        float maxX = (width - 1) * ScaleX;
        float maxZ = (height - 1) * ScaleZ;
        // Right-handed X-mirrored local coordinates: x in [-maxX, 0], z in [0, maxZ]
        LocalMin = new Vector3(-maxX, yMin - Thickness, 0f);
        LocalMax = new Vector3(0f, yMax, maxZ);
    }

    public static Scene3DTerrainColliderAsset? TryCreateFromTerrainData(TerrainData? data, bool copyIntoPool = false)
    {
        if (data == null || !data.HasValidHeightmap || data.IsTruncated)
        {
            return null;
        }

        var map = data.m_Heightmap;
        int w = map.EffectiveWidth;
        int h = map.EffectiveHeight;
        if (w < 2 || h < 2 || map.m_Heights.Length < w * h)
        {
            return null;
        }

        float unit = TerrainMeshConverter.HeightUnit(map);
        return new Scene3DTerrainColliderAsset(
            map.m_Heights,
            map.m_Holes.Length >= (w - 1) * (h - 1) ? map.m_Holes : null,
            w,
            h,
            map.m_Scale.X,
            map.m_Scale.Z,
            unit,
            map.m_Thickness > 0.05f ? map.m_Thickness : 2.0f,
            copyIntoPool);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float GetGridHeight(int gx, int gz)
    {
        var heights = _heights!;
        short raw = heights[gz * Width + gx];
        return (raw > 0 ? raw : 0) * HeightUnit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsCellHole(int cellX, int cellZ)
    {
        var holes = _holes;
        if (holes == null) return false;
        return holes[cellZ * (Width - 1) + cellX] == 0;
    }

    /// <summary>
    /// O(1) bilinear/triangulated heightfield evaluation at RH local coordinates (localX in [-maxX..0], localZ in [0..maxZ]).
    /// Zero allocations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TrySampleLocalHeight(float localX, float localZ, out float heightY, out Vector3 localNormal)
    {
        heightY = 0f;
        localNormal = Vector3.UnitY;
        if (IsDisposed || _heights == null) return false;

        float fx = -localX / ScaleX;
        float fz = localZ / ScaleZ;
        int cellsX = Width - 1;
        int cellsZ = Height - 1;
        if (fx < 0f || fx > cellsX || fz < 0f || fz > cellsZ)
        {
            return false;
        }

        int gx = Math.Min((int)MathF.Floor(fx), cellsX - 1);
        int gz = Math.Min((int)MathF.Floor(fz), cellsZ - 1);
        if (gx < 0) gx = 0;
        if (gz < 0) gz = 0;

        if (IsCellHole(gx, gz))
        {
            return false;
        }

        float tx = fx - gx;
        float tz = fz - gz;

        float h00 = GetGridHeight(gx, gz);
        float h10 = GetGridHeight(gx + 1, gz);
        float h01 = GetGridHeight(gx, gz + 1);
        float h11 = GetGridHeight(gx + 1, gz + 1);

        // Exact triangle interpolation matching Unity's diagonal split (00-11)
        float dhdx;
        float dhdz;
        if (tx <= tz)
        {
            // Triangle (00, 01, 11): heightY = h00 + tz*(h01 - h00) + tx*(h11 - h01)
            heightY = h00 + tz * (h01 - h00) + tx * (h11 - h01);
            // Since x_rh = -gx * ScaleX, d/dx_rh = -(1/ScaleX) * d/dgx
            dhdx = -(h11 - h01) / ScaleX;
            dhdz = (h01 - h00) / ScaleZ;
        }
        else
        {
            // Triangle (00, 11, 10): heightY = h00 + tx*(h10 - h00) + tz*(h11 - h10)
            heightY = h00 + tx * (h10 - h00) + tz * (h11 - h10);
            dhdx = -(h10 - h00) / ScaleX;
            dhdz = (h11 - h10) / ScaleZ;
        }

        var n = new Vector3(-dhdx, 1f, -dhdz);
        float lenSq = n.LengthSquared();
        localNormal = lenSq > 1e-10f ? n / MathF.Sqrt(lenSq) : Vector3.UnitY;
        return true;
    }

    internal bool TryAddRef()
    {
        while (true)
        {
            int current = Volatile.Read(ref _refCount);
            if (current <= 0)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    internal void ReleaseRef()
    {
        while (true)
        {
            int current = Volatile.Read(ref _refCount);
            if (current <= 0)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _refCount, current - 1, current) == current)
            {
                if (current == 1)
                {
                    DisposeCore();
                }
                return;
            }
        }
    }

    public void Dispose() => ReleaseRef();

    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_ownsPooledHeights && _heights != null)
        {
            Scene3DMemoryLessPool.Return(_heights);
        }
        if (_ownsPooledHoles && _holes != null)
        {
            Scene3DMemoryLessPool.Return(_holes);
        }
        _heights = null;
        _holes = null;
    }
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct Scene3DTerrainColliderInstanceData
{
    public readonly int TerrainAssetIndex;
    public readonly Matrix4x4 WorldMatrix;
    public readonly Matrix4x4 InvWorldMatrix;

    public Scene3DTerrainColliderInstanceData(int terrainAssetIndex, in Matrix4x4 worldMatrix, in Matrix4x4 invWorldMatrix)
    {
        TerrainAssetIndex = terrainAssetIndex;
        WorldMatrix = worldMatrix;
        InvWorldMatrix = invWorldMatrix;
    }
}

/// <summary>
/// Compact memory-less flat 30-bit Morton LBVH over deduplicated collider triangle geometry
/// in right-handed local space. Every array is rented from <see cref="ArrayPool{T}.Shared"/>
/// and returned deterministically on <see cref="Dispose"/>.
/// </summary>
public sealed class CompactMeshColliderBvh : IDisposable
{
    public const int DefaultLeafSize = 8;
    public const float DefaultVisualMeshBubbleRadius = 48.0f;
    public const float DefaultVisualMeshBubbleRecenterThreshold = 16.0f;

    private float[]? _positions;        // [x0,y0,z0, ...] length >= VertexCount * 3
    private int[]? _indices;            // [i0,i1,i2, ...] length >= TriangleCount * 3
    private int[]? _orderedTriangles;   // length >= TriangleCount
    private Scene3DLbvhNode[]? _nodes;  // length >= NodeCount
    private int _vertexCount;
    private int _triangleCount;
    private int _nodeCount;
    private int _refCount = 1;
    private int _disposed;

    public int VertexCount => _vertexCount;
    public int TriangleCount => _triangleCount;
    public int NodeCount => _nodeCount;
    public Vector3 LocalMin { get; private set; }
    public Vector3 LocalMax { get; private set; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public long EstimatedRetainedBytes => IsDisposed
        ? 0L
        : (long)_vertexCount * 3 * sizeof(float)
          + (long)_triangleCount * 3 * sizeof(int)
          + (long)_triangleCount * sizeof(int)
          + (long)_nodeCount * Unsafe.SizeOf<Scene3DLbvhNode>();

    internal ReadOnlySpan<float> Positions => IsDisposed || _positions == null ? ReadOnlySpan<float>.Empty : _positions.AsSpan(0, _vertexCount * 3);
    internal ReadOnlySpan<int> Indices => IsDisposed || _indices == null ? ReadOnlySpan<int>.Empty : _indices.AsSpan(0, _triangleCount * 3);

    private CompactMeshColliderBvh()
    {
    }

    public static CompactMeshColliderBvh? BuildFromRightHandedTriangles(
        ReadOnlySpan<float> positionsRgb3,
        ReadOnlySpan<int> indices,
        int floatStride = 3,
        int leafSize = DefaultLeafSize)
    {
        if (floatStride < 3 || positionsRgb3.Length < floatStride * 3 || indices.Length < 3)
        {
            return null;
        }

        int srcVertCount = positionsRgb3.Length / floatStride;
        int rawTriCount = indices.Length / 3;
        if (rawTriCount <= 0)
        {
            return null;
        }

        // First pass: validate triangles and compute tight vertex compaction (strip unused vertices on static batches).
        int[] remap = Scene3DMemoryLessPool.Rent<int>(srcVertCount);
        int[] triIndicesTemp = Scene3DMemoryLessPool.Rent<int>(rawTriCount * 3);
        try
        {
            remap.AsSpan(0, srcVertCount).Fill(-1);
            int usedVerts = 0;
            int validTris = 0;

            for (int t = 0; t < rawTriCount; t++)
            {
                int i0 = indices[t * 3 + 0];
                int i1 = indices[t * 3 + 1];
                int i2 = indices[t * 3 + 2];
                if ((uint)i0 >= (uint)srcVertCount || (uint)i1 >= (uint)srcVertCount || (uint)i2 >= (uint)srcVertCount)
                    continue;
                if (i0 == i1 || i1 == i2 || i2 == i0)
                    continue;

                int o0 = i0 * floatStride;
                int o1 = i1 * floatStride;
                int o2 = i2 * floatStride;
                float x0 = positionsRgb3[o0], y0 = positionsRgb3[o0 + 1], z0 = positionsRgb3[o0 + 2];
                float x1 = positionsRgb3[o1], y1 = positionsRgb3[o1 + 1], z1 = positionsRgb3[o1 + 2];
                float x2 = positionsRgb3[o2], y2 = positionsRgb3[o2 + 1], z2 = positionsRgb3[o2 + 2];
                if (!float.IsFinite(x0) || !float.IsFinite(y0) || !float.IsFinite(z0)
                    || !float.IsFinite(x1) || !float.IsFinite(y1) || !float.IsFinite(z1)
                    || !float.IsFinite(x2) || !float.IsFinite(y2) || !float.IsFinite(z2))
                    continue;

                int r0 = remap[i0];
                if (r0 < 0) { r0 = usedVerts++; remap[i0] = r0; }
                int r1 = remap[i1];
                if (r1 < 0) { r1 = usedVerts++; remap[i1] = r1; }
                int r2 = remap[i2];
                if (r2 < 0) { r2 = usedVerts++; remap[i2] = r2; }

                int dst = validTris * 3;
                triIndicesTemp[dst] = r0;
                triIndicesTemp[dst + 1] = r1;
                triIndicesTemp[dst + 2] = r2;
                validTris++;
            }

            if (validTris == 0 || usedVerts < 3)
            {
                return null;
            }

            float[] compactPositions = Scene3DMemoryLessPool.Rent<float>(usedVerts * 3);
            int[] compactIndices = Scene3DMemoryLessPool.Rent<int>(validTris * 3);
            Array.Copy(triIndicesTemp, 0, compactIndices, 0, validTris * 3);

            var lMin = new Vector3(float.PositiveInfinity);
            var lMax = new Vector3(float.NegativeInfinity);
            for (int v = 0; v < srcVertCount; v++)
            {
                int r = remap[v];
                if (r < 0) continue;
                int so = v * floatStride;
                int d = r * 3;
                float px = positionsRgb3[so];
                float py = positionsRgb3[so + 1];
                float pz = positionsRgb3[so + 2];
                compactPositions[d] = px;
                compactPositions[d + 1] = py;
                compactPositions[d + 2] = pz;
                if (px < lMin.X) lMin.X = px;
                if (py < lMin.Y) lMin.Y = py;
                if (pz < lMin.Z) lMin.Z = pz;
                if (px > lMax.X) lMax.X = px;
                if (py > lMax.Y) lMax.Y = py;
                if (pz > lMax.Z) lMax.Z = pz;
            }

            var bvh = new CompactMeshColliderBvh
            {
                _positions = compactPositions,
                _indices = compactIndices,
                _vertexCount = usedVerts,
                _triangleCount = validTris,
                LocalMin = lMin,
                LocalMax = lMax
            };
            bvh.BuildLbvh(Math.Max(1, leafSize));
            return bvh;
        }
        finally
        {
            Scene3DMemoryLessPool.Return(remap);
            Scene3DMemoryLessPool.Return(triIndicesTemp);
        }
    }

    public static CompactMeshColliderBvh? BuildFromUnityColliderMesh(ColliderMeshGeometry? geom, int leafSize = DefaultLeafSize)
    {
        if (geom == null || geom.Positions.Length < 3 || geom.TriangleIndices.Length < 3)
        {
            return null;
        }

        int vCount = geom.Positions.Length;
        int idxCount = (geom.TriangleIndices.Length / 3) * 3;
        float[] rhPositions = Scene3DMemoryLessPool.Rent<float>(vCount * 3);
        int[] rhIndices = Scene3DMemoryLessPool.Rent<int>(idxCount);
        try
        {
            for (int i = 0; i < vCount; i++)
            {
                var p = geom.Positions[i];
                rhPositions[i * 3 + 0] = -p.X;
                rhPositions[i * 3 + 1] = p.Y;
                rhPositions[i * 3 + 2] = p.Z;
            }
            for (int i = 0; i < idxCount; i += 3)
            {
                rhIndices[i + 0] = geom.TriangleIndices[i + 0];
                rhIndices[i + 1] = geom.TriangleIndices[i + 2];
                rhIndices[i + 2] = geom.TriangleIndices[i + 1];
            }
            return BuildFromRightHandedTriangles(rhPositions.AsSpan(0, vCount * 3), rhIndices.AsSpan(0, idxCount), 3, leafSize);
        }
        finally
        {
            Scene3DMemoryLessPool.Return(rhPositions);
            Scene3DMemoryLessPool.Return(rhIndices);
        }
    }

    public static CompactMeshColliderBvh? BuildFromOccluderMesh(Scene3DOccluderMesh? occluder, int leafSize = DefaultLeafSize)
    {
        if (occluder == null || !occluder.IsValid)
        {
            return null;
        }

        return BuildFromRightHandedTriangles(occluder.Positions, occluder.Indices, 3, leafSize);
    }

    private void BuildLbvh(int leafSize)
    {
        int triCount = _triangleCount;
        var positions = _positions!;
        var indices = _indices!;

        int[] ordered = Scene3DMemoryLessPool.Rent<int>(triCount);
        uint[] mortonCodes = Scene3DMemoryLessPool.Rent<uint>(triCount);
        uint[] scratchCodes = Scene3DMemoryLessPool.Rent<uint>(triCount);
        int[] scratchSlots = Scene3DMemoryLessPool.Rent<int>(triCount);
        try
        {
            float cMinX = float.PositiveInfinity, cMinY = float.PositiveInfinity, cMinZ = float.PositiveInfinity;
            float cMaxX = float.NegativeInfinity, cMaxY = float.NegativeInfinity, cMaxZ = float.NegativeInfinity;

            for (int t = 0; t < triCount; t++)
            {
                int i0 = indices[t * 3] * 3;
                int i1 = indices[t * 3 + 1] * 3;
                int i2 = indices[t * 3 + 2] * 3;
                float cx = (positions[i0] + positions[i1] + positions[i2]) * (1f / 3f);
                float cy = (positions[i0 + 1] + positions[i1 + 1] + positions[i2 + 1]) * (1f / 3f);
                float cz = (positions[i0 + 2] + positions[i1 + 2] + positions[i2 + 2]) * (1f / 3f);
                if (cx < cMinX) cMinX = cx;
                if (cy < cMinY) cMinY = cy;
                if (cz < cMinZ) cMinZ = cz;
                if (cx > cMaxX) cMaxX = cx;
                if (cy > cMaxY) cMaxY = cy;
                if (cz > cMaxZ) cMaxZ = cz;
            }

            float extX = cMaxX - cMinX;
            float extY = cMaxY - cMinY;
            float extZ = cMaxZ - cMinZ;
            float invX = extX > 1e-6f ? 1023f / extX : 0f;
            float invY = extY > 1e-6f ? 1023f / extY : 0f;
            float invZ = extZ > 1e-6f ? 1023f / extZ : 0f;

            for (int t = 0; t < triCount; t++)
            {
                int i0 = indices[t * 3] * 3;
                int i1 = indices[t * 3 + 1] * 3;
                int i2 = indices[t * 3 + 2] * 3;
                float cx = (positions[i0] + positions[i1] + positions[i2]) * (1f / 3f);
                float cy = (positions[i0 + 1] + positions[i1 + 1] + positions[i2 + 1]) * (1f / 3f);
                float cz = (positions[i0 + 2] + positions[i1 + 2] + positions[i2 + 2]) * (1f / 3f);
                uint qx = (uint)Math.Clamp((int)((cx - cMinX) * invX), 0, 1023);
                uint qy = (uint)Math.Clamp((int)((cy - cMinY) * invY), 0, 1023);
                uint qz = (uint)Math.Clamp((int)((cz - cMinZ) * invZ), 0, 1023);
                mortonCodes[t] = Scene3DColliderIndex.EncodeMorton30(qx, qy, qz);
                ordered[t] = t;
            }

            Scene3DColliderIndex.RadixSortMorton30(mortonCodes, ordered, scratchCodes, scratchSlots, triCount);

            _orderedTriangles = ordered;
            ordered = null!; // ownership transferred

            int maxNodes = Math.Max(4, (triCount / Math.Max(1, leafSize)) * 2 + 64);
            _nodes = Scene3DMemoryLessPool.Rent<Scene3DLbvhNode>(maxNodes);
            _nodeCount = 0;
            BuildNodeRecursive(mortonCodes, 0, triCount, leafSize);
        }
        finally
        {
            if (ordered != null) Scene3DMemoryLessPool.Return(ordered);
            Scene3DMemoryLessPool.Return(mortonCodes);
            Scene3DMemoryLessPool.Return(scratchCodes);
            Scene3DMemoryLessPool.Return(scratchSlots);
        }
    }

    private int BuildNodeRecursive(uint[] mortonCodes, int first, int count, int leafSize)
    {
        int nodeIdx = _nodeCount++;
        if (nodeIdx >= _nodes!.Length)
        {
            var grown = Scene3DMemoryLessPool.Rent<Scene3DLbvhNode>(_nodes.Length * 2);
            Array.Copy(_nodes, 0, grown, 0, nodeIdx);
            Scene3DMemoryLessPool.Return(_nodes);
            _nodes = grown;
        }

        if (count <= leafSize)
        {
            var positions = _positions!;
            var indices = _indices!;
            var ordered = _orderedTriangles!;
            float mnX = float.PositiveInfinity, mnY = float.PositiveInfinity, mnZ = float.PositiveInfinity;
            float mxX = float.NegativeInfinity, mxY = float.NegativeInfinity, mxZ = float.NegativeInfinity;
            int end = first + count;
            for (int i = first; i < end; i++)
            {
                int t = ordered[i] * 3;
                for (int k = 0; k < 3; k++)
                {
                    int vo = indices[t + k] * 3;
                    float x = positions[vo];
                    float y = positions[vo + 1];
                    float z = positions[vo + 2];
                    if (x < mnX) mnX = x;
                    if (y < mnY) mnY = y;
                    if (z < mnZ) mnZ = z;
                    if (x > mxX) mxX = x;
                    if (y > mxY) mxY = y;
                    if (z > mxZ) mxZ = z;
                }
            }

            _nodes[nodeIdx] = new Scene3DLbvhNode
            {
                MinX = mnX, MinY = mnY, MinZ = mnZ,
                MaxX = mxX, MaxY = mxY, MaxZ = mxZ,
                FirstOrRight = first,
                Count = count
            };
            return nodeIdx;
        }

        int split = Scene3DColliderIndex.FindMortonSplit(mortonCodes, first, first + count - 1);
        int leftIdx = BuildNodeRecursive(mortonCodes, first, split - first, leafSize);
        int rightIdx = BuildNodeRecursive(mortonCodes, split, first + count - split, leafSize);

        ref readonly var left = ref _nodes[leftIdx];
        ref readonly var right = ref _nodes[rightIdx];
        _nodes[nodeIdx] = new Scene3DLbvhNode
        {
            MinX = left.MinX < right.MinX ? left.MinX : right.MinX,
            MinY = left.MinY < right.MinY ? left.MinY : right.MinY,
            MinZ = left.MinZ < right.MinZ ? left.MinZ : right.MinZ,
            MaxX = left.MaxX > right.MaxX ? left.MaxX : right.MaxX,
            MaxY = left.MaxY > right.MaxY ? left.MaxY : right.MaxY,
            MaxZ = left.MaxZ > right.MaxZ ? left.MaxZ : right.MaxZ,
            FirstOrRight = rightIdx,
            Count = 0
        };
        return nodeIdx;
    }

    /// <summary>
    /// Zero-allocation local-space ray intersection against the compact triangle LBVH.
    /// </summary>
    public bool RaycastLocal(
        Vector3 localOrigin,
        Vector3 localDir,
        float maxDist,
        out float hitT,
        out Vector3 hitNormal)
    {
        hitT = maxDist;
        hitNormal = Vector3.UnitY;
        if (IsDisposed || _nodeCount <= 0 || _nodes == null || _positions == null || _indices == null || _orderedTriangles == null)
            return false;

        var nodes = _nodes;
        var positions = _positions;
        var indices = _indices;
        var ordered = _orderedTriangles;

        float invDirX = MathF.Abs(localDir.X) > 1e-8f ? 1f / localDir.X : float.PositiveInfinity;
        float invDirY = MathF.Abs(localDir.Y) > 1e-8f ? 1f / localDir.Y : float.PositiveInfinity;
        float invDirZ = MathF.Abs(localDir.Z) > 1e-8f ? 1f / localDir.Z : float.PositiveInfinity;

        Span<int> stack = stackalloc int[128];
        int[]? pooledStack = null;
        int sp = 0;
        stack[sp++] = 0;
        bool hitAny = false;
        float bestT = maxDist;
        Vector3 bestNormal = Vector3.UnitY;

        try
        {
            while (sp > 0)
            {
                int nodeIdx = stack[--sp];
                ref readonly var node = ref nodes[nodeIdx];
                if (!Scene3DColliderIndex.RayIntersectsAabbFast(
                    localOrigin, invDirX, invDirY, invDirZ,
                    node.MinX, node.MinY, node.MinZ, node.MaxX, node.MaxY, node.MaxZ,
                    bestT, out _))
                {
                    continue;
                }

                if (node.Count > 0)
                {
                    int end = node.FirstOrRight + node.Count;
                    for (int i = node.FirstOrRight; i < end; i++)
                    {
                        int t = ordered[i] * 3;
                        int o0 = indices[t] * 3;
                        int o1 = indices[t + 1] * 3;
                        int o2 = indices[t + 2] * 3;
                        var v0 = new Vector3(positions[o0], positions[o0 + 1], positions[o0 + 2]);
                        var v1 = new Vector3(positions[o1], positions[o1 + 1], positions[o1 + 2]);
                        var v2 = new Vector3(positions[o2], positions[o2 + 1], positions[o2 + 2]);
                        if (Scene3DRayPicker.TryIntersectRayTriangle(localOrigin, localDir, v0, v1, v2, out float hitDist, out float det)
                            && hitDist >= 0f && hitDist < bestT)
                        {
                            bestT = hitDist;
                            var n = Vector3.Cross(v1 - v0, v2 - v0);
                            float lenSq = n.LengthSquared();
                            if (lenSq > 1e-12f)
                            {
                                n /= MathF.Sqrt(lenSq);
                                if (Vector3.Dot(n, localDir) > 0f) n = -n;
                                bestNormal = n;
                            }
                            else
                            {
                                bestNormal = -localDir;
                            }
                            hitAny = true;
                        }
                    }
                }
                else
                {
                    int leftIdx = nodeIdx + 1;
                    int rightIdx = node.FirstOrRight;
                    bool hitLeft = Scene3DColliderIndex.RayIntersectsAabbFast(
                        localOrigin, invDirX, invDirY, invDirZ,
                        nodes[leftIdx].MinX, nodes[leftIdx].MinY, nodes[leftIdx].MinZ,
                        nodes[leftIdx].MaxX, nodes[leftIdx].MaxY, nodes[leftIdx].MaxZ,
                        bestT, out float tLeft);
                    bool hitRight = Scene3DColliderIndex.RayIntersectsAabbFast(
                        localOrigin, invDirX, invDirY, invDirZ,
                        nodes[rightIdx].MinX, nodes[rightIdx].MinY, nodes[rightIdx].MinZ,
                        nodes[rightIdx].MaxX, nodes[rightIdx].MaxY, nodes[rightIdx].MaxZ,
                        bestT, out float tRight);

                    if (hitLeft && hitRight)
                    {
                        if (sp + 2 > stack.Length)
                        {
                            pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                            stack = pooledStack;
                        }
                        // Push farther child first so nearer child pops first and tightens bestT faster.
                        if (tLeft < tRight)
                        {
                            stack[sp++] = rightIdx;
                            stack[sp++] = leftIdx;
                        }
                        else
                        {
                            stack[sp++] = leftIdx;
                            stack[sp++] = rightIdx;
                        }
                    }
                    else if (hitLeft)
                    {
                        if (sp >= stack.Length)
                        {
                            pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                            stack = pooledStack;
                        }
                        stack[sp++] = leftIdx;
                    }
                    else if (hitRight)
                    {
                        if (sp >= stack.Length)
                        {
                            pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                            stack = pooledStack;
                        }
                        stack[sp++] = rightIdx;
                    }
                }
            }
        }
        finally
        {
            if (pooledStack != null)
            {
                ArrayPool<int>.Shared.Return(pooledStack, clearArray: false);
            }
        }

        if (hitAny)
        {
            hitT = bestT;
            hitNormal = bestNormal;
        }
        return hitAny;
    }

    /// <summary>
    /// Zero-allocation local-space AABB query invoking a capsule-triangle contact test directly on every leaf triangle.
    /// </summary>
    public void CollectCapsuleContactsWorld(
        Vector3 worldP0,
        Vector3 worldP1,
        float worldRadius,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 invWorldMatrix,
        int colliderIndex,
        Span<ColliderContact> outContacts,
        ref int contactCount)
    {
        if (IsDisposed || _nodeCount <= 0 || _nodes == null || _positions == null || _indices == null || _orderedTriangles == null)
            return;

        // Compute world AABB of the capsule and transform into local space for exact BVH pruning.
        var wMin = Vector3.Min(worldP0, worldP1) - new Vector3(worldRadius);
        var wMax = Vector3.Max(worldP0, worldP1) + new Vector3(worldRadius);
        Scene3DSceneBuilder.TransformAabb(wMin, wMax, invWorldMatrix, out var qMin, out var qMax);

        var nodes = _nodes;
        var positions = _positions;
        var indices = _indices;
        var ordered = _orderedTriangles;

        Span<int> stack = stackalloc int[128];
        int[]? pooledStack = null;
        int sp = 0;
        stack[sp++] = 0;
        float radiusSq = worldRadius * worldRadius;

        try
        {
            while (sp > 0)
            {
                int nodeIdx = stack[--sp];
                ref readonly var node = ref nodes[nodeIdx];
                if (node.MaxX < qMin.X || node.MinX > qMax.X
                    || node.MaxY < qMin.Y || node.MinY > qMax.Y
                    || node.MaxZ < qMin.Z || node.MinZ > qMax.Z)
                {
                    continue;
                }

                if (node.Count > 0)
                {
                    int end = node.FirstOrRight + node.Count;
                    for (int i = node.FirstOrRight; i < end; i++)
                    {
                        int t = ordered[i] * 3;
                        int o0 = indices[t] * 3;
                        int o1 = indices[t + 1] * 3;
                        int o2 = indices[t + 2] * 3;
                        var v0 = Vector3.Transform(new Vector3(positions[o0], positions[o0 + 1], positions[o0 + 2]), worldMatrix);
                        var v1 = Vector3.Transform(new Vector3(positions[o1], positions[o1 + 1], positions[o1 + 2]), worldMatrix);
                        var v2 = Vector3.Transform(new Vector3(positions[o2], positions[o2 + 1], positions[o2 + 2]), worldMatrix);

                        if (Scene3DColliderIndex.TestCapsuleTriangleWorld(
                            worldP0, worldP1, worldRadius, radiusSq, v0, v1, v2,
                            out var contactPt, out var contactNormal, out var surfaceNormal, out float penDepth))
                        {
                            Scene3DColliderIndex.InsertContact(
                                outContacts,
                                ref contactCount,
                                new ColliderContact(contactPt, contactNormal, surfaceNormal, penDepth, colliderIndex, Scene3DColliderShapeType.Mesh));
                        }
                    }
                }
                else
                {
                    if (sp + 2 > stack.Length)
                    {
                        pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                        stack = pooledStack;
                    }
                    stack[sp++] = node.FirstOrRight;
                    stack[sp++] = nodeIdx + 1;
                }
            }
        }
        finally
        {
            if (pooledStack != null)
            {
                ArrayPool<int>.Shared.Return(pooledStack, clearArray: false);
            }
        }
    }

    internal void AppendOcclusionTrianglesInLocalAabb(
        Vector3 qMin,
        Vector3 qMax,
        in Matrix4x4 worldMatrix,
        Scene3DDepthOcclusionTriangleBuffer dst)
    {
        if (IsDisposed || _nodeCount <= 0 || _nodes == null || _positions == null || _indices == null || _orderedTriangles == null)
            return;

        if (LocalMax.X < qMin.X || LocalMin.X > qMax.X
            || LocalMax.Y < qMin.Y || LocalMin.Y > qMax.Y
            || LocalMax.Z < qMin.Z || LocalMin.Z > qMax.Z)
        {
            return;
        }

        var nodes = _nodes;
        var positions = _positions;
        var indices = _indices;
        var ordered = _orderedTriangles;

        float qMinX = qMin.X, qMinY = qMin.Y, qMinZ = qMin.Z;
        float qMaxX = qMax.X, qMaxY = qMax.Y, qMaxZ = qMax.Z;

        Span<int> stack = stackalloc int[128];
        int[]? pooledStack = null;
        int sp = 0;
        stack[sp++] = 0;

        try
        {
            while (sp > 0)
            {
                int nodeIdx = stack[--sp];
                ref readonly var node = ref nodes[nodeIdx];
                if (node.MaxX < qMinX || node.MinX > qMaxX
                    || node.MaxY < qMinY || node.MinY > qMaxY
                    || node.MaxZ < qMinZ || node.MinZ > qMaxZ)
                {
                    continue;
                }

                if (node.Count > 0)
                {
                    dst.EnsureAdditionalFloats(node.Count * 9);
                    int end = node.FirstOrRight + node.Count;
                    for (int i = node.FirstOrRight; i < end; i++)
                    {
                        int ti = ordered[i] * 3;
                        int o0 = indices[ti] * 3;
                        int o1 = indices[ti + 1] * 3;
                        int o2 = indices[ti + 2] * 3;

                        float x0 = positions[o0], y0 = positions[o0 + 1], z0 = positions[o0 + 2];
                        float x1 = positions[o1], y1 = positions[o1 + 1], z1 = positions[o1 + 2];
                        float x2 = positions[o2], y2 = positions[o2 + 1], z2 = positions[o2 + 2];

                        float tMinX = MathF.Min(x0, MathF.Min(x1, x2));
                        float tMaxX = MathF.Max(x0, MathF.Max(x1, x2));
                        if (tMaxX < qMinX || tMinX > qMaxX) continue;

                        float tMinY = MathF.Min(y0, MathF.Min(y1, y2));
                        float tMaxY = MathF.Max(y0, MathF.Max(y1, y2));
                        if (tMaxY < qMinY || tMinY > qMaxY) continue;

                        float tMinZ = MathF.Min(z0, MathF.Min(z1, z2));
                        float tMaxZ = MathF.Max(z0, MathF.Max(z1, z2));
                        if (tMaxZ < qMinZ || tMinZ > qMaxZ) continue;

                        var w0 = Vector3.Transform(new Vector3(x0, y0, z0), worldMatrix);
                        var w1 = Vector3.Transform(new Vector3(x1, y1, z1), worldMatrix);
                        var w2 = Vector3.Transform(new Vector3(x2, y2, z2), worldMatrix);
                        dst.AddTriangleUnchecked(w0, w1, w2);
                    }
                }
                else
                {
                    if (sp + 2 > stack.Length)
                    {
                        pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                        stack = pooledStack;
                    }
                    stack[sp++] = node.FirstOrRight;
                    stack[sp++] = nodeIdx + 1;
                }
            }
        }
        finally
        {
            if (pooledStack != null)
            {
                ArrayPool<int>.Shared.Return(pooledStack, clearArray: false);
            }
        }
    }

    internal bool TryAddRef()
    {
        while (true)
        {
            int current = Volatile.Read(ref _refCount);
            if (current <= 0)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    internal void ReleaseRef()
    {
        while (true)
        {
            int current = Volatile.Read(ref _refCount);
            if (current <= 0)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _refCount, current - 1, current) == current)
            {
                if (current == 1)
                {
                    DisposeCore();
                }
                return;
            }
        }
    }

    public void Dispose() => ReleaseRef();

    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_positions != null)
        {
            Scene3DMemoryLessPool.Return(_positions);
            _positions = null;
        }
        if (_indices != null)
        {
            Scene3DMemoryLessPool.Return(_indices);
            _indices = null;
        }
        if (_orderedTriangles != null)
        {
            Scene3DMemoryLessPool.Return(_orderedTriangles);
            _orderedTriangles = null;
        }
        if (_nodes != null)
        {
            Scene3DMemoryLessPool.Return(_nodes);
            _nodes = null;
        }
        _vertexCount = 0;
        _triangleCount = 0;
        _nodeCount = 0;
    }
}

public enum WalkCollisionResidencyState
{
    Unloaded = 0,
    Loading = 1,
    Resident = 2,
    Failed = 3
}

/// <summary>
/// Immutable, background-prepared visual-mesh proximity collision bubble ready for atomic
/// O(1) swap onto a <see cref="Scene3DColliderIndex"/>. If discarded without being applied,
/// <see cref="Dispose"/> deterministically releases 100% of owned buffers and shared references.
/// </summary>
public sealed class PreparedVisualMeshProximityBubble : IDisposable
{
    private Scene3DColliderIndex? _overlay;
    private int _disposed;

    internal PreparedVisualMeshProximityBubble(
        Scene3DColliderIndex overlay,
        Scene3DPreviewSnapshot snapshot,
        Vector3 center,
        float radius,
        bool includeInactive,
        uint layerMask,
        int reusedMeshBvhCount,
        int builtMeshBvhCount,
        int reusedTerrainAssetCount,
        int builtTerrainAssetCount,
        Vector3 boundsMin = default,
        Vector3 boundsMax = default,
        int failedTerrainCount = 0,
        int missingTerrainCount = 0,
        bool usedTemporaryProxy = false)
    {
        _overlay = overlay;
        Snapshot = snapshot;
        Center = center;
        Radius = radius;
        BoundsMin = boundsMin == default && boundsMax == default
            ? center - new Vector3(radius, MathF.Max(radius, 96f), radius)
            : boundsMin;
        BoundsMax = boundsMin == default && boundsMax == default
            ? center + new Vector3(radius, MathF.Max(radius, 96f), radius)
            : boundsMax;
        IncludeInactive = includeInactive;
        LayerMask = layerMask;
        ReusedMeshBvhCount = reusedMeshBvhCount;
        BuiltMeshBvhCount = builtMeshBvhCount;
        ReusedTerrainAssetCount = reusedTerrainAssetCount;
        BuiltTerrainAssetCount = builtTerrainAssetCount;
        FailedTerrainCount = failedTerrainCount;
        MissingTerrainCount = missingTerrainCount;
        UsedTemporaryProxy = usedTemporaryProxy;
    }

    public Scene3DPreviewSnapshot Snapshot { get; }
    public Vector3 Center { get; }
    public float Radius { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public bool IncludeInactive { get; }
    public uint LayerMask { get; }
    public int ColliderCount => IsDisposed ? 0 : (_overlay?.ColliderCount ?? 0);
    public int ReusedMeshBvhCount { get; }
    public int BuiltMeshBvhCount { get; }
    public int ReusedTerrainAssetCount { get; }
    public int BuiltTerrainAssetCount { get; }
    public int FailedTerrainCount { get; }
    public int MissingTerrainCount { get; }
    public bool UsedTemporaryProxy { get; }
    public long EstimatedRetainedBytes => IsDisposed ? 0L : (_overlay?.EstimatedRetainedBytes ?? 0L);
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public bool IsApplied { get; private set; }

    internal Scene3DColliderIndex? TryTakeOverlayOwnership()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return null;
        }
        var taken = Interlocked.Exchange(ref _overlay, null);
        IsApplied = taken != null;
        return taken;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        var overlay = Interlocked.Exchange(ref _overlay, null);
        overlay?.Dispose();
    }
}

/// <summary>
/// Memory-less flat SoA + 30-bit Morton LBVH spatial index covering Unity's 5 3D collider types
/// (<see cref="BoxCollider"/>, <see cref="SphereCollider"/>, <see cref="CapsuleCollider"/>,
/// <see cref="MeshCollider"/>, and <see cref="TerrainCollider"/>) plus optional visual-mesh fallback.
/// Built on demand when Walk Mode or Collider Overlay is activated and freed deterministically
/// on <see cref="Dispose"/> returning all pooled buffers with ~0 retained heap delta.
/// </summary>
public sealed class Scene3DColliderIndex : IDisposable
{
    public const int DefaultLeafSize = 8;
    public const float DefaultVisualMeshBubbleRadius = 48.0f;
    public const float DefaultVisualMeshBubbleRecenterThreshold = 16.0f;

    private float[]? _minX;
    private float[]? _minY;
    private float[]? _minZ;
    private float[]? _maxX;
    private float[]? _maxY;
    private float[]? _maxZ;
    private byte[]? _shapeTypes;
    private byte[]? _flags;
    private byte[]? _layers;
    private int[]? _payloadIndices;
    private int[]? _sourceItemIndices;

    private Scene3DBoxColliderData[]? _boxes;
    private Scene3DSphereColliderData[]? _spheres;
    private Scene3DCapsuleColliderData[]? _capsules;
    private Scene3DMeshColliderInstanceData[]? _meshInstances;
    private Scene3DTerrainColliderInstanceData[]? _terrainInstances;

    private CompactMeshColliderBvh[]? _meshBvhs;
    private int[]? _meshBvhUniqueKeys;
    private Scene3DTerrainColliderAsset[]? _terrainAssets;
    private string?[]? _terrainAssetKeys;

    private Scene3DLbvhNode[]? _nodes;
    private int[]? _orderedSlots;
    private int[]? _terrainSlots;

    private int _colliderCount;
    private int _boxCount;
    private int _sphereCount;
    private int _capsuleCount;
    private int _meshInstanceCount;
    private int _terrainInstanceCount;
    private int _meshBvhCount;
    private int _terrainAssetCount;
    private int _nodeCount;
    private long _totalMeshTriangles;
    private readonly bool _hasVisualFallbackEntries;

    // The sign bit closes admission. The other bits count readers still using pooled buffers.
    private int _readState;

    // On-demand memory-less proximity-windowed visual-mesh collision bubble (0 bytes when OFF)
    private readonly object _bubbleSync = new();
    private Scene3DColliderIndex? _visualMeshOverlay;
    private Scene3DPreviewSnapshot? _visualBubbleSnapshot;
    private Vector3 _visualBubbleCenter;
    private float _visualBubbleRadius;
    private Vector3 _visualBubbleBoundsMin;
    private Vector3 _visualBubbleBoundsMax;
    private bool _visualBubbleInitialized;
    private bool _visualBubbleIncludeInactive;
    private uint _visualBubbleLayerMask;
    private int _visualBubbleFailedTerrainCount;
    private int _visualBubbleMissingTerrainCount;
    private bool _visualBubbleUsedTemporaryProxy;
    private int _visualMeshBubbleVersion;
    private int _lastVisualMeshBubbleReusedBvhCount;
    private int _lastVisualMeshBubbleBuiltBvhCount;
    private int _lastVisualMeshBubbleReusedTerrainCount;
    private int _lastVisualMeshBubbleBuiltTerrainCount;
    private int _failedTerrainCount;
    private WeakReference<Scene3DPreviewSnapshot>? _cachedSpatialSnapshotRef;
    private Scene3DSpatialIndex? _cachedSpatialIndex;
    private WeakReference<Scene3DPreviewSnapshot>? _cachedOverrideSnapshotRef;
    private WeakReference<IReadOnlyList<Scene3DLiveTransformOverride>>? _cachedOverrideListRef;
    private int[]? _cachedOverrideItemIndices;

    public int ColliderCount => _colliderCount;
    public int ExplicitColliderCount => _colliderCount;
    public int VisualMeshBubbleColliderCount => Volatile.Read(ref _visualMeshOverlay)?.ColliderCount ?? 0;
    public int TotalEffectiveColliderCount => _colliderCount + (Volatile.Read(ref _visualMeshOverlay)?.ColliderCount ?? 0);
    public bool HasAnyColliders
    {
        get
        {
            if (_colliderCount > 0) return true;
            var overlay = Volatile.Read(ref _visualMeshOverlay);
            return overlay != null && overlay.ColliderCount > 0;
        }
    }
    public bool HasVisualMeshProximityBubble => Volatile.Read(ref _visualMeshOverlay) != null;
    public int VisualMeshBubbleVersion => Volatile.Read(ref _visualMeshBubbleVersion);
    public int LastVisualMeshBubbleReusedBvhCount => Volatile.Read(ref _lastVisualMeshBubbleReusedBvhCount);
    public int LastVisualMeshBubbleBuiltBvhCount => Volatile.Read(ref _lastVisualMeshBubbleBuiltBvhCount);
    public int LastVisualMeshBubbleReusedTerrainCount => Volatile.Read(ref _lastVisualMeshBubbleReusedTerrainCount);
    public int LastVisualMeshBubbleBuiltTerrainCount => Volatile.Read(ref _lastVisualMeshBubbleBuiltTerrainCount);
    public int FailedTerrainCount => Volatile.Read(ref _failedTerrainCount);
    public bool HasFailedTerrainInBubble
    {
        get { lock (_bubbleSync) return _visualBubbleFailedTerrainCount > 0; }
    }
    public bool VisualMeshBubbleUsedTemporaryProxy
    {
        get { lock (_bubbleSync) return _visualBubbleUsedTemporaryProxy; }
    }
    public Vector3 VisualMeshBubbleCenter
    {
        get { lock (_bubbleSync) return _visualBubbleCenter; }
    }
    public float VisualMeshBubbleRadius
    {
        get { lock (_bubbleSync) return _visualBubbleRadius; }
    }
    public Vector3 VisualMeshBubbleBoundsMin
    {
        get { lock (_bubbleSync) return _visualBubbleBoundsMin; }
    }
    public Vector3 VisualMeshBubbleBoundsMax
    {
        get { lock (_bubbleSync) return _visualBubbleBoundsMax; }
    }

    public bool TryGetVisualMeshBubbleBounds(out Vector3 min, out Vector3 max)
    {
        lock (_bubbleSync)
        {
            if (!_visualBubbleInitialized || _visualMeshOverlay == null || _visualMeshOverlay.IsDisposed)
            {
                min = default;
                max = default;
                return false;
            }
            min = _visualBubbleBoundsMin;
            max = _visualBubbleBoundsMax;
            return true;
        }
    }

    public bool IsPositionInsideVisualMeshBubbleMargin(Vector3 position, float horizontalMargin, float verticalMargin = 0f)
    {
        lock (_bubbleSync)
        {
            if (!_visualBubbleInitialized || _visualMeshOverlay == null || _visualMeshOverlay.IsDisposed)
            {
                return false;
            }

            float hMargin = float.IsFinite(horizontalMargin) && horizontalMargin >= 0f ? horizontalMargin : 0f;
            float vMargin = float.IsFinite(verticalMargin) && verticalMargin >= 0f ? verticalMargin : 0f;
            return position.X >= _visualBubbleBoundsMin.X + hMargin
                && position.X <= _visualBubbleBoundsMax.X - hMargin
                && position.Z >= _visualBubbleBoundsMin.Z + hMargin
                && position.Z <= _visualBubbleBoundsMax.Z - hMargin
                && position.Y >= _visualBubbleBoundsMin.Y + vMargin
                && position.Y <= _visualBubbleBoundsMax.Y - vMargin;
        }
    }
    public long VisualMeshBubbleRetainedBytes
    {
        get
        {
            using var read = AcquireRead(includeOverlay: true);
            return read.Overlay?.EstimateLocalBytes() ?? 0L;
        }
    }
    public int BoxCount => _boxCount;
    public int SphereCount => _sphereCount;
    public int CapsuleCount => _capsuleCount;
    public int MeshColliderCount => _meshInstanceCount;
    public int TerrainColliderCount => _terrainInstanceCount;
    public int UniqueMeshColliderBvhCount => _meshBvhCount;
    public int UniqueTerrainAssetCount => _terrainAssetCount;
    public long TotalMeshColliderTriangles => _totalMeshTriangles;
    public int LbvhNodeCount => _nodeCount;
    public bool IsDisposed => Volatile.Read(ref _readState) < 0;
    public Vector3 BoundsMin { get; private set; }
    public Vector3 BoundsMax { get; private set; }

    public long EstimatedRetainedBytes
    {
        get
        {
            using var read = AcquireRead(includeOverlay: true);
            if (!read.IsAcquired) return 0L;
            return EstimateLocalBytes() + (read.Overlay?.EstimateLocalBytes() ?? 0L);
        }
    }

    private long EstimateLocalBytes()
    {
        long bytes =
            (long)_colliderCount * (6 * sizeof(float) + 3 * sizeof(byte) + 2 * sizeof(int))
            + (long)_boxCount * Unsafe.SizeOf<Scene3DBoxColliderData>()
            + (long)_sphereCount * Unsafe.SizeOf<Scene3DSphereColliderData>()
            + (long)_capsuleCount * Unsafe.SizeOf<Scene3DCapsuleColliderData>()
            + (long)_meshInstanceCount * Unsafe.SizeOf<Scene3DMeshColliderInstanceData>()
            + (long)_terrainInstanceCount * Unsafe.SizeOf<Scene3DTerrainColliderInstanceData>()
            + (long)_nodeCount * Unsafe.SizeOf<Scene3DLbvhNode>()
            + (long)_colliderCount * sizeof(int);

        if (_meshBvhs != null)
        {
            for (int i = 0; i < _meshBvhCount; i++)
            {
                bytes += _meshBvhs[i]?.EstimatedRetainedBytes ?? 0L;
            }
        }
        if (_terrainAssets != null)
        {
            for (int i = 0; i < _terrainAssetCount; i++)
            {
                bytes += _terrainAssets[i]?.EstimatedRetainedBytes ?? 0L;
            }
        }
        return bytes;
    }

    // Capture the overlay once for a whole query. An evicted overlay is retired immediately,
    // but cannot return its arrays to the pool while a reader is traversing its LBVH.
    internal readonly ref struct ReadLease
    {
        private readonly Scene3DColliderIndex? _owner;

        internal ReadLease(Scene3DColliderIndex owner, bool includeOverlay)
        {
            _owner = owner.TryEnterRead() ? owner : null;
            Overlay = null;
            if (_owner == null || !includeOverlay) return;

            while (Volatile.Read(ref owner._visualMeshOverlay) is { } overlay)
            {
                if (overlay.TryEnterRead())
                {
                    Overlay = overlay;
                    break;
                }
                // A concurrent swap retired the pointer before we could retain it.
                if (ReferenceEquals(overlay, Volatile.Read(ref owner._visualMeshOverlay))) break;
            }
        }

        internal bool IsAcquired => _owner != null;
        internal Scene3DColliderIndex? Overlay { get; }

        public void Dispose()
        {
            Overlay?.ExitRead();
            _owner?.ExitRead();
        }
    }

    internal ReadLease AcquireRead(bool includeOverlay) => new(this, includeOverlay);

    private bool TryEnterRead()
    {
        int state = Volatile.Read(ref _readState);
        while (state >= 0)
        {
            int previous = Interlocked.CompareExchange(ref _readState, state + 1, state);
            if (previous == state) return true;
            state = previous;
        }
        return false;
    }

    private void ExitRead()
    {
        if (Interlocked.Decrement(ref _readState) == int.MinValue)
            ReleaseBuffers();
    }

    internal Scene3DColliderIndex(
        float[] minX, float[] minY, float[] minZ,
        float[] maxX, float[] maxY, float[] maxZ,
        byte[] shapeTypes, byte[] flags, byte[] layers,
        int[] payloadIndices, int[] sourceItemIndices, int colliderCount,
        Scene3DBoxColliderData[]? boxes, int boxCount,
        Scene3DSphereColliderData[]? spheres, int sphereCount,
        Scene3DCapsuleColliderData[]? capsules, int capsuleCount,
        Scene3DMeshColliderInstanceData[]? meshInstances, int meshInstanceCount,
        Scene3DTerrainColliderInstanceData[]? terrainInstances, int terrainInstanceCount,
        CompactMeshColliderBvh[]? meshBvhs, int meshBvhCount, long totalMeshTriangles,
        Scene3DTerrainColliderAsset[]? terrainAssets, int terrainAssetCount,
        Vector3 boundsMin, Vector3 boundsMax,
        int[]? meshBvhUniqueKeys = null,
        string?[]? terrainAssetKeys = null)
    {
        _minX = minX; _minY = minY; _minZ = minZ;
        _maxX = maxX; _maxY = maxY; _maxZ = maxZ;
        _shapeTypes = shapeTypes; _flags = flags; _layers = layers;
        _payloadIndices = payloadIndices; _sourceItemIndices = sourceItemIndices;
        _colliderCount = colliderCount;
        _boxes = boxes; _boxCount = boxCount;
        _spheres = spheres; _sphereCount = sphereCount;
        _capsules = capsules; _capsuleCount = capsuleCount;
        _meshInstances = meshInstances; _meshInstanceCount = meshInstanceCount;
        _terrainInstances = terrainInstances; _terrainInstanceCount = terrainInstanceCount;
        _meshBvhs = meshBvhs; _meshBvhCount = meshBvhCount;
        _meshBvhUniqueKeys = meshBvhUniqueKeys;
        _totalMeshTriangles = totalMeshTriangles;
        _terrainAssets = terrainAssets; _terrainAssetCount = terrainAssetCount;
        _terrainAssetKeys = terrainAssetKeys;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;

        bool hasVisualFallback = false;
        if (flags != null)
        {
            for (int i = 0; i < colliderCount; i++)
            {
                if (((Scene3DColliderFlags)flags[i] & Scene3DColliderFlags.IsVisualFallback) != 0)
                {
                    hasVisualFallback = true;
                    break;
                }
            }
        }
        _hasVisualFallbackEntries = hasVisualFallback;

        if (_terrainInstanceCount > 0 && shapeTypes != null)
        {
            var terrainSlots = Scene3DMemoryLessPool.Rent<int>(_terrainInstanceCount);
            int terrainWrite = 0;
            for (int i = 0; i < colliderCount && terrainWrite < _terrainInstanceCount; i++)
            {
                if ((Scene3DColliderShapeType)shapeTypes[i] == Scene3DColliderShapeType.Terrain)
                {
                    terrainSlots[terrainWrite++] = i;
                }
            }
            _terrainSlots = terrainSlots;
            _terrainInstanceCount = terrainWrite;
        }

        if (_colliderCount > 0)
        {
            BuildBroadPhaseLbvh(DefaultLeafSize);
        }
    }

    // Read-only accessors for zero-copy spatial overlay rendering
    internal Scene3DColliderShapeType GetShapeType(int index) => (Scene3DColliderShapeType)_shapeTypes![index];
    internal Scene3DColliderFlags GetFlags(int index) => (Scene3DColliderFlags)_flags![index];
    internal byte GetLayer(int index) => _layers![index];
    internal int GetSourceItemIndex(int index) => _sourceItemIndices![index];
    internal ref readonly Scene3DBoxColliderData GetBox(int index) => ref _boxes![_payloadIndices![index]];
    internal ref readonly Scene3DSphereColliderData GetSphere(int index) => ref _spheres![_payloadIndices![index]];
    internal ref readonly Scene3DCapsuleColliderData GetCapsule(int index) => ref _capsules![_payloadIndices![index]];
    internal ref readonly Scene3DMeshColliderInstanceData GetMeshInstance(int index) => ref _meshInstances![_payloadIndices![index]];
    internal ref readonly Scene3DTerrainColliderInstanceData GetTerrainInstance(int index) => ref _terrainInstances![_payloadIndices![index]];
    internal CompactMeshColliderBvh GetMeshBvh(int bvhAssetIndex) => _meshBvhs![bvhAssetIndex];
    internal int GetMeshBvhUniqueKey(int bvhAssetIndex) => _meshBvhUniqueKeys != null && (uint)bvhAssetIndex < (uint)_meshBvhUniqueKeys.Length ? _meshBvhUniqueKeys[bvhAssetIndex] : -1;
    internal Scene3DTerrainColliderAsset GetTerrainAsset(int terrainAssetIndex) => _terrainAssets![terrainAssetIndex];
    internal Scene3DColliderIndex? ActiveVisualMeshOverlay => Volatile.Read(ref _visualMeshOverlay);

    internal void GetWorldBounds(int index, out Vector3 min, out Vector3 max)
    {
        min = new Vector3(_minX![index], _minY![index], _minZ![index]);
        max = new Vector3(_maxX![index], _maxY![index], _maxZ![index]);
    }

    private static TerrainData? ResolveTerrainData(
        string sourceFileName,
        string? originalPath,
        long pathId,
        Func<string, long, TerrainData?>? resolveTerrainData,
        Func<string, string?, long, TerrainData?>? resolveTerrainDataWithPath)
    {
        if (string.IsNullOrWhiteSpace(sourceFileName) || pathId == 0)
        {
            return null;
        }

        if (resolveTerrainDataWithPath != null)
        {
            return resolveTerrainDataWithPath(sourceFileName, originalPath, pathId);
        }

        return resolveTerrainData?.Invoke(sourceFileName, pathId);
    }

    private static Scene3DLiveTransformOverride? FindOverrideForKey(
        IReadOnlyList<Scene3DLiveTransformOverride>? overrides,
        string? sourceFileName,
        long gameObjectPathId)
    {
        if (overrides == null || overrides.Count == 0 || gameObjectPathId == 0)
        {
            return null;
        }

        for (int i = 0; i < overrides.Count; i++)
        {
            var ov = overrides[i];
            if (ov == null || ov.GameObjectPathId != gameObjectPathId)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(ov.SourceFileName) || string.IsNullOrWhiteSpace(sourceFileName))
            {
                return ov;
            }

            if (string.Equals(
                    SceneItemOverrides.GetFileNameCrossPlatform(sourceFileName),
                    SceneItemOverrides.GetFileNameCrossPlatform(ov.SourceFileName),
                    StringComparison.OrdinalIgnoreCase))
            {
                return ov;
            }
        }

        return null;
    }

    private static Scene3DLiveTransformOverride? FindOverrideForItem(
        IReadOnlyList<Scene3DLiveTransformOverride>? overrides,
        Scene3DRenderItem item)
    {
        if (overrides == null || overrides.Count == 0)
        {
            return null;
        }

        for (int i = 0; i < overrides.Count; i++)
        {
            var ov = overrides[i];
            if (SceneItemOverrides.MatchesSceneItemTransformOverride(item, ov))
            {
                return ov;
            }
        }

        return null;
    }

    /// <summary>
    /// Builds a memory-less collider index on demand from an existing <see cref="Scene3DPreviewSnapshot"/>.
    /// Reuses existing collider and terrain metadata without retaining full Unity Mesh objects.
    /// </summary>
    public static Scene3DColliderIndex BuildFromSnapshot(
        Scene3DPreviewSnapshot snapshot,
        bool includeVisualMeshFallbackWhenNoColliders = false,
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluderMeshes = null,
        Func<string, long, TerrainData?>? resolveTerrainData = null,
        bool skipNativeColliders = false,
        Func<Scene3DUniqueMesh, Mesh?>? resolveMesh = null,
        IReadOnlyList<Scene3DLiveTransformOverride>? liveTransformOverrides = null,
        Func<string, string?, long, TerrainData?>? resolveTerrainDataWithPath = null) =>
        BuildFromSnapshot(
            snapshot,
            includeVisualMeshFallbackWhenNoColliders,
            occluderMeshes,
            resolveTerrainData,
            skipNativeColliders,
            resolveMesh,
            liveTransformOverrides,
            resolveTerrainDataWithPath,
            resolveTreePrototypeColliders: null);

    public static Scene3DColliderIndex BuildFromSnapshot(
        Scene3DPreviewSnapshot snapshot,
        bool includeVisualMeshFallbackWhenNoColliders,
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluderMeshes,
        Func<string, long, TerrainData?>? resolveTerrainData,
        bool skipNativeColliders,
        Func<Scene3DUniqueMesh, Mesh?>? resolveMesh,
        IReadOnlyList<Scene3DLiveTransformOverride>? liveTransformOverrides,
        Func<string, string?, long, TerrainData?>? resolveTerrainDataWithPath,
        Func<TerrainData, int, TerrainTreePrototype, IReadOnlyList<TerrainTreePrototypeCollider>?>? resolveTreePrototypeColliders)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        using var builder = new Scene3DColliderIndexBuilder(
            skipNativeColliders ? 0 : Math.Max(16, snapshot.ColliderItemCount + snapshot.TerrainColliders.Count));

        var items = snapshot.Items;
        var uniqueMeshes = snapshot.UniqueMeshes;
        var terrainColliders = snapshot.TerrainColliders;

        // Deduplicate MeshCollider BVHs by UniqueMesh index or ColliderGeometry reference.
        Dictionary<int, int>? meshBvhByUniqueIdx = null;
        Dictionary<ColliderMeshGeometry, int>? meshBvhByGeomRef = null;
        Dictionary<(string TerrainId, Matrix4x4 World), int>? seenTerrainInstances = null;
        HashSet<(string TerrainId, Matrix4x4 World)>? disabledTerrainInstances = null;
        Dictionary<string, int>? terrainAssetById = null;
        Dictionary<string, TerrainData>? decodedTerrainById = null;
        HashSet<string>? failedTerrainIdsInPass = null;
        Dictionary<object, int>? treeColliderBvhCache = null;
        int failedTerrainCount = 0;

        int explicitColliderCount = 0;

        // Standalone TerrainCollider components win over visual Terrain entries when both share the same TerrainData + transform.
        if (!skipNativeColliders && terrainColliders.Count > 0)
        {
            Dictionary<string, TerrainData>? sourceTerrainByDataId = null;
            for (int u = 0; u < uniqueMeshes.Count; u++)
            {
                var um = uniqueMeshes[u];
                if (um.SourceTerrain != null && !string.IsNullOrEmpty(um.TerrainDataId))
                {
                    sourceTerrainByDataId ??= new Dictionary<string, TerrainData>(StringComparer.OrdinalIgnoreCase);
                    sourceTerrainByDataId.TryAdd(um.TerrainDataId, um.SourceTerrain);
                }
            }

            for (int t = 0; t < terrainColliders.Count; t++)
            {
                var tc = terrainColliders[t];
                if (tc == null || string.IsNullOrEmpty(tc.TerrainDataId))
                {
                    continue;
                }

                var ov = FindOverrideForKey(liveTransformOverrides, tc.SourceFileName, tc.GameObjectPathId);
                var worldMatrix = ov != null ? ov.WorldMatrix : tc.WorldMatrix;
                bool isActive = ov != null ? ov.IsActive : tc.IsActive;

                if (!tc.IsEnabled)
                {
                    disabledTerrainInstances ??= new HashSet<(string, Matrix4x4)>();
                    disabledTerrainInstances.Add((tc.TerrainDataId, worldMatrix));
                    disabledTerrainInstances.Add((tc.TerrainDataId, tc.WorldMatrix));
                    continue;
                }

                seenTerrainInstances ??= new Dictionary<(string, Matrix4x4), int>();
                var instKey = (tc.TerrainDataId, worldMatrix);
                if (seenTerrainInstances.ContainsKey(instKey))
                {
                    continue;
                }

                TerrainData? td = null;
                decodedTerrainById?.TryGetValue(tc.TerrainDataId, out td);
                terrainAssetById ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                if (!terrainAssetById.TryGetValue(tc.TerrainDataId, out int terrainAssetIdx))
                {
                    if (failedTerrainIdsInPass != null && failedTerrainIdsInPass.Contains(tc.TerrainDataId))
                    {
                        continue;
                    }

                    sourceTerrainByDataId?.TryGetValue(tc.TerrainDataId, out td);
                    if (td == null && tc.TerrainDataPathId != 0)
                    {
                        td = ResolveTerrainData(
                            tc.TerrainDataSourceFileName,
                            tc.TerrainDataOriginalPath,
                            tc.TerrainDataPathId,
                            resolveTerrainData,
                            resolveTerrainDataWithPath);
                    }

                    var asset = Scene3DTerrainColliderAsset.TryCreateFromTerrainData(td, copyIntoPool: true);
                    if (asset != null)
                    {
                        terrainAssetIdx = builder.RegisterTerrainAsset(asset, tc.TerrainDataId);
                        terrainAssetById[tc.TerrainDataId] = terrainAssetIdx;
                        if (td != null)
                        {
                            decodedTerrainById ??= new Dictionary<string, TerrainData>(StringComparer.OrdinalIgnoreCase);
                            decodedTerrainById[tc.TerrainDataId] = td;
                        }
                    }
                    else
                    {
                        failedTerrainIdsInPass ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        failedTerrainIdsInPass.Add(tc.TerrainDataId);
                        failedTerrainCount++;
                        Logger.Warning($"TerrainCollider '{tc.Name}' ({tc.TerrainDataSourceFileName}#{tc.TerrainDataPathId}) could not decode TerrainData (null or truncated).");
                        continue;
                    }
                }

                builder.AddTerrainColliderInstance(
                    terrainAssetIdx,
                    worldMatrix,
                    layer: tc.Layer,
                    isActive: isActive,
                    isTrigger: tc.IsTrigger,
                    sourceItemIndex: -1);
                seenTerrainInstances[instKey] = terrainAssetIdx;
                explicitColliderCount++;

                if (tc.EnableTreeColliders && isActive && td != null)
                {
                    explicitColliderCount += RegisterTerrainTreeColliders(
                        builder,
                        td,
                        in worldMatrix,
                        tc.Layer,
                        isActive,
                        tc.IsTrigger,
                        resolveTreePrototypeColliders,
                        ref treeColliderBvhCache,
                        cullMin: null,
                        cullMax: null,
                        isVisualFallback: false);
                }
            }
        }

        for (int i = 0; !skipNativeColliders && i < items.Count; i++)
        {
            var item = items[i];
            if (item == null) continue;

            var ov = FindOverrideForItem(liveTransformOverrides, item);
            SceneItemOverrides.ComputeEffectiveWorldBounds(
                item,
                snapshot,
                ov,
                out var effectiveWorldMatrix,
                out _,
                out _,
                out bool effectiveIsActive);

            // Check Terrain render items that carry a TerrainData heightmap (O(1) heightfield collider).
            if (!string.IsNullOrEmpty(item.TerrainDataId))
            {
                var uMesh = (uint)item.MeshIndex < (uint)uniqueMeshes.Count ? uniqueMeshes[item.MeshIndex] : null;
                seenTerrainInstances ??= new Dictionary<(string, Matrix4x4), int>();
                var instKey = (item.TerrainDataId, effectiveWorldMatrix);
                if (disabledTerrainInstances != null && disabledTerrainInstances.Contains(instKey))
                {
                    continue;
                }
                if (!seenTerrainInstances.ContainsKey(instKey))
                {
                    terrainAssetById ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    if (!terrainAssetById.TryGetValue(item.TerrainDataId, out int terrainAssetIdx))
                    {
                        if (failedTerrainIdsInPass != null && failedTerrainIdsInPass.Contains(item.TerrainDataId))
                        {
                            continue;
                        }

                        var td = uMesh?.SourceTerrain;
                        if (td == null && uMesh != null && uMesh.MeshPathId != 0)
                        {
                            td = ResolveTerrainData(
                                uMesh.MeshSourceFileName,
                                uMesh.MeshOriginalPath,
                                uMesh.MeshPathId,
                                resolveTerrainData,
                                resolveTerrainDataWithPath);
                        }

                        var asset = Scene3DTerrainColliderAsset.TryCreateFromTerrainData(td, copyIntoPool: true);
                        if (asset != null)
                        {
                            terrainAssetIdx = builder.RegisterTerrainAsset(asset, item.TerrainDataId);
                            terrainAssetById[item.TerrainDataId] = terrainAssetIdx;
                        }
                        else
                        {
                            failedTerrainIdsInPass ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            failedTerrainIdsInPass.Add(item.TerrainDataId);
                            failedTerrainCount++;
                            Logger.Warning($"Terrain '{item.Name}' ({uMesh?.MeshSourceFileName}#{uMesh?.MeshPathId ?? 0}) could not decode TerrainData (null or truncated).");
                            continue;
                        }
                    }

                    builder.AddTerrainColliderInstance(
                        terrainAssetIdx,
                        effectiveWorldMatrix,
                        layer: item.Layer,
                        isActive: effectiveIsActive,
                        isTrigger: item.IsCollider && item.IsTrigger,
                        sourceItemIndex: item.Index);
                    seenTerrainInstances[instKey] = terrainAssetIdx;
                    explicitColliderCount++;
                }
                continue;
            }

            if (!item.IsCollider) continue;

            var geom = item.ColliderGeometry
                ?? ((uint)item.MeshIndex < (uint)uniqueMeshes.Count ? uniqueMeshes[item.MeshIndex].ColliderGeometry : null);
            var kind = item.ColliderKind ?? geom?.ColliderKind ?? ColliderKind.Box;

            switch (kind)
            {
                case ColliderKind.Box:
                {
                    ResolveColliderLocalBounds(item, uniqueMeshes, geom, out var lMin, out var lMax);
                    var center = (lMin + lMax) * 0.5f;
                    var half = Vector3.Max((lMax - lMin) * 0.5f, new Vector3(1e-4f));
                    builder.AddBoxCollider(center, half, effectiveWorldMatrix, item.Layer, effectiveIsActive, item.IsTrigger, item.Index);
                    explicitColliderCount++;
                    break;
                }
                case ColliderKind.Sphere:
                {
                    ResolveColliderLocalBounds(item, uniqueMeshes, geom, out var lMin, out var lMax);
                    var center = (lMin + lMax) * 0.5f;
                    var ext = (lMax - lMin) * 0.5f;
                    float radius = MathF.Max(1e-4f, MathF.Max(ext.X, MathF.Max(ext.Y, ext.Z)));
                    builder.AddSphereCollider(center, radius, effectiveWorldMatrix, item.Layer, effectiveIsActive, item.IsTrigger, item.Index);
                    explicitColliderCount++;
                    break;
                }
                case ColliderKind.Capsule:
                {
                    ResolveColliderLocalBounds(item, uniqueMeshes, geom, out var lMin, out var lMax);
                    var center = (lMin + lMax) * 0.5f;
                    var size = lMax - lMin;
                    byte dir = 1;
                    float radius;
                    float height;
                    if (size.X >= size.Y && size.X >= size.Z)
                    {
                        dir = 0;
                        height = MathF.Max(1e-4f, size.X);
                        radius = MathF.Max(1e-4f, MathF.Min(size.Y, size.Z) * 0.5f);
                    }
                    else if (size.Z >= size.Y && size.Z >= size.X)
                    {
                        dir = 2;
                        height = MathF.Max(1e-4f, size.Z);
                        radius = MathF.Max(1e-4f, MathF.Min(size.X, size.Y) * 0.5f);
                    }
                    else
                    {
                        dir = 1;
                        height = MathF.Max(1e-4f, size.Y);
                        radius = MathF.Max(1e-4f, MathF.Min(size.X, size.Z) * 0.5f);
                    }
                    builder.AddCapsuleCollider(center, radius, height, dir, effectiveWorldMatrix, item.Layer, effectiveIsActive, item.IsTrigger, item.Index);
                    explicitColliderCount++;
                    break;
                }
                case ColliderKind.Mesh:
                {
                    int bvhIdx = -1;
                    meshBvhByUniqueIdx ??= new Dictionary<int, int>();
                    if (item.MeshIndex >= 0 && meshBvhByUniqueIdx.TryGetValue(item.MeshIndex, out int cachedIdx))
                    {
                        bvhIdx = cachedIdx;
                    }
                    else if (geom != null)
                    {
                        meshBvhByGeomRef ??= new Dictionary<ColliderMeshGeometry, int>(ReferenceEqualityComparer.Instance);
                        if (!meshBvhByGeomRef.TryGetValue(geom, out bvhIdx))
                        {
                            var bvh = CompactMeshColliderBvh.BuildFromUnityColliderMesh(geom);
                            bvhIdx = bvh != null ? builder.RegisterMeshColliderBvh(bvh) : -1;
                            meshBvhByGeomRef[geom] = bvhIdx;
                        }
                        if (item.MeshIndex >= 0) meshBvhByUniqueIdx[item.MeshIndex] = bvhIdx;
                    }
                    else if (item.MeshIndex >= 0)
                    {
                        var bvh = TryBuildMeshBvhForUniqueMesh(item.MeshIndex, uniqueMeshes, occluderMeshes, resolveMesh);
                        bvhIdx = bvh != null ? builder.RegisterMeshColliderBvh(bvh) : -1;
                        meshBvhByUniqueIdx[item.MeshIndex] = bvhIdx;
                    }

                    if (bvhIdx >= 0)
                    {
                        builder.AddMeshColliderInstance(bvhIdx, effectiveWorldMatrix, item.Layer, effectiveIsActive, item.IsTrigger, isVisualFallback: false, item.Index);
                        explicitColliderCount++;
                    }
                    else
                    {
                        // Fallback to tight box if mesh collider triangles are missing
                        ResolveColliderLocalBounds(item, uniqueMeshes, geom, out var lMin, out var lMax);
                        var center = (lMin + lMax) * 0.5f;
                        var half = Vector3.Max((lMax - lMin) * 0.5f, new Vector3(1e-4f));
                        builder.AddBoxCollider(center, half, effectiveWorldMatrix, item.Layer, effectiveIsActive, item.IsTrigger, item.Index);
                        explicitColliderCount++;
                    }
                    break;
                }
            }
        }

        // Optional visual-mesh fallback when a scene has zero colliders
        if (explicitColliderCount == 0 && includeVisualMeshFallbackWhenNoColliders)
        {
            meshBvhByUniqueIdx ??= new Dictionary<int, int>();
            var fallbackCandidates = new List<(Scene3DRenderItem Item, Matrix4x4 EffectiveWorld, bool EffectiveActive, int BvhIdx)>();
            HashSet<int>? resolvedLodGroupsWithLod0 = null;
            HashSet<int>? resolvedFullQualityLodGroups = null;

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null || item.IsCollider || item.IsShadowsOnly || item.MeshIndex < 0)
                    continue;
                var ov = FindOverrideForItem(liveTransformOverrides, item);
                SceneItemOverrides.ComputeEffectiveWorldBounds(
                    item,
                    snapshot,
                    ov,
                    out var effectiveWorldMatrix,
                    out _,
                    out _,
                    out bool effectiveIsActive);
                if (!effectiveIsActive)
                    continue;
                if (ShouldSkipNonSolidVisualMeshSurfaceOnly(item))
                    continue;

                if (!meshBvhByUniqueIdx.TryGetValue(item.MeshIndex, out int bvhIdx))
                {
                    var bvh = TryBuildMeshBvhForUniqueMesh(item.MeshIndex, uniqueMeshes, occluderMeshes, resolveMesh);
                    bvhIdx = bvh != null ? builder.RegisterMeshColliderBvh(bvh) : -1;
                    meshBvhByUniqueIdx[item.MeshIndex] = bvhIdx;
                }

                // Only track LOD0 / FullQuality presence after surface filtering AND valid BVH resolution
                // so a skipped or unresolved LOD0 never suppresses a walkable LOD1 fallback.
                if (bvhIdx < 0)
                {
                    continue;
                }

                fallbackCandidates.Add((item, effectiveWorldMatrix, effectiveIsActive, bvhIdx));
                var uMesh = (uint)item.MeshIndex < (uint)uniqueMeshes.Count ? uniqueMeshes[item.MeshIndex] : null;
                bool isTemp = uMesh != null && uMesh.IsTemporaryRepresentation;
                if (!isTemp && item.LodGroupIndex >= 0)
                {
                    resolvedFullQualityLodGroups ??= new HashSet<int>();
                    resolvedFullQualityLodGroups.Add(item.LodGroupIndex);
                    if (item.LodMask == 0 || (item.LodMask & 1u) != 0)
                    {
                        resolvedLodGroupsWithLod0 ??= new HashSet<int>();
                        resolvedLodGroupsWithLod0.Add(item.LodGroupIndex);
                    }
                }
            }

            for (int c = 0; c < fallbackCandidates.Count; c++)
            {
                var entry = fallbackCandidates[c];
                var item = entry.Item;
                if (ShouldSkipNonSolidVisualMeshForWalk(item, uniqueMeshes, resolvedLodGroupsWithLod0, resolvedFullQualityLodGroups, hasCanonicalCollision: false))
                    continue;

                builder.AddMeshColliderInstance(entry.BvhIdx, entry.EffectiveWorld, item.Layer, entry.EffectiveActive, isTrigger: false, isVisualFallback: true, item.Index);
            }
        }

        var result = builder.Build();
        result._failedTerrainCount = failedTerrainCount;
        return result;
    }

    /// <summary>
    /// Zero-allocation thread-safe check determining whether the proximity-windowed visual-mesh collision bubble
    /// needs initial build or re-centering around <paramref name="centerPosition"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool NeedsVisualMeshBubbleUpdate(
        Scene3DPreviewSnapshot? snapshot,
        Vector3 centerPosition,
        float recenterThreshold = DefaultVisualMeshBubbleRecenterThreshold,
        bool includeInactive = false,
        uint layerMask = uint.MaxValue)
    {
        if (IsDisposed || snapshot == null)
            return false;

        bool initialized;
        Scene3DPreviewSnapshot? currentSnapshot;
        bool currentInactive;
        uint currentMask;
        Vector3 currentCenter;
        lock (_bubbleSync)
        {
            initialized = _visualBubbleInitialized;
            currentSnapshot = _visualBubbleSnapshot;
            currentInactive = _visualBubbleIncludeInactive;
            currentMask = _visualBubbleLayerMask;
            currentCenter = _visualBubbleCenter;
        }

        if (!initialized
            || !ReferenceEquals(currentSnapshot, snapshot)
            || currentInactive != includeInactive
            || currentMask != layerMask)
        {
            return true;
        }
        float thresh = float.IsFinite(recenterThreshold) && recenterThreshold > 0.5f
            ? recenterThreshold
            : DefaultVisualMeshBubbleRecenterThreshold;
        return Vector3.DistanceSquared(centerPosition, currentCenter) > thresh * thresh;
    }

    private Scene3DSpatialIndex GetOrBuildLocalSpatialIndex(Scene3DPreviewSnapshot snapshot)
    {
        lock (_bubbleSync)
        {
            if (_cachedSpatialIndex != null
                && _cachedSpatialSnapshotRef != null
                && _cachedSpatialSnapshotRef.TryGetTarget(out var cachedSnap)
                && ReferenceEquals(cachedSnap, snapshot))
            {
                return _cachedSpatialIndex;
            }
        }

        var items = snapshot.Items;
        int count = items.Count;
        var mins = ArrayPool<Vector3>.Shared.Rent(count);
        var maxs = ArrayPool<Vector3>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                var item = items[i];
                if (item != null)
                {
                    mins[i] = item.WorldMin;
                    maxs[i] = item.WorldMax;
                }
                else
                {
                    mins[i] = default;
                    maxs[i] = default;
                }
            }

            var built = new Scene3DSpatialIndex(Scene3DSpatialIndex.DefaultRegionSize);
            built.Build(mins.AsSpan(0, count), maxs.AsSpan(0, count));
            lock (_bubbleSync)
            {
                if (_cachedSpatialIndex != null
                    && _cachedSpatialSnapshotRef != null
                    && _cachedSpatialSnapshotRef.TryGetTarget(out var cachedSnap)
                    && ReferenceEquals(cachedSnap, snapshot))
                {
                    return _cachedSpatialIndex;
                }

                _cachedSpatialSnapshotRef = new WeakReference<Scene3DPreviewSnapshot>(snapshot);
                _cachedSpatialIndex = built;
                return built;
            }
        }
        finally
        {
            ArrayPool<Vector3>.Shared.Return(mins, clearArray: false);
            ArrayPool<Vector3>.Shared.Return(maxs, clearArray: false);
        }
    }

    private int[] GetOrBuildOverrideItemIndices(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Scene3DLiveTransformOverride> overrides)
    {
        lock (_bubbleSync)
        {
            if (_cachedOverrideItemIndices != null
                && _cachedOverrideSnapshotRef != null
                && _cachedOverrideSnapshotRef.TryGetTarget(out var snap)
                && ReferenceEquals(snap, snapshot)
                && _cachedOverrideListRef != null
                && _cachedOverrideListRef.TryGetTarget(out var prevList)
                && ReferenceEquals(prevList, overrides))
            {
                return _cachedOverrideItemIndices;
            }
        }

        var items = snapshot.Items;
        var matched = new List<int>(Math.Min(overrides.Count * 2, Math.Max(4, items.Count)));
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item != null && FindOverrideForItem(overrides, item) != null)
            {
                matched.Add(i);
            }
        }

        var result = matched.Count > 0 ? matched.ToArray() : Array.Empty<int>();
        lock (_bubbleSync)
        {
            _cachedOverrideSnapshotRef = new WeakReference<Scene3DPreviewSnapshot>(snapshot);
            _cachedOverrideListRef = new WeakReference<IReadOnlyList<Scene3DLiveTransformOverride>>(overrides);
            _cachedOverrideItemIndices = result;
        }
        return result;
    }

    /// <summary>
    /// Prepares a proximity-windowed visual-mesh collision bubble off the UI thread (or synchronously),
    /// querying via <see cref="Scene3DSpatialIndex"/> instead of scanning the full snapshot, honoring
    /// live transform overrides, supporting standalone <see cref="Scene3DTerrainColliderInfo"/> entries,
    /// and carrying forward surviving BVH and terrain handles without re-reading them.
    /// </summary>
    public PreparedVisualMeshProximityBubble? PrepareVisualMeshProximityBubble(
        Scene3DPreviewSnapshot snapshot,
        Vector3 centerPosition,
        float bubbleRadius = DefaultVisualMeshBubbleRadius,
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluderMeshes = null,
        Func<Scene3DUniqueMesh, Mesh?>? resolveMesh = null,
        bool includeInactive = false,
        uint layerMask = uint.MaxValue,
        Func<string, long, TerrainData?>? resolveTerrainData = null,
        CancellationToken cancellationToken = default,
        Vector3? envelopeBoundsMin = null,
        Vector3? envelopeBoundsMax = null,
        Vector3? lookAheadVelocity = null,
        float lookAheadSeconds = 0f,
        Scene3DCullingAccelerator? cullingAccelerator = null,
        IReadOnlyList<Scene3DLiveTransformOverride>? liveTransformOverrides = null,
        Func<string, string?, long, TerrainData?>? resolveTerrainDataWithPath = null) =>
        PrepareVisualMeshProximityBubble(
            snapshot,
            centerPosition,
            bubbleRadius,
            occluderMeshes,
            resolveMesh,
            includeInactive,
            layerMask,
            resolveTerrainData,
            cancellationToken,
            envelopeBoundsMin,
            envelopeBoundsMax,
            lookAheadVelocity,
            lookAheadSeconds,
            cullingAccelerator,
            liveTransformOverrides,
            resolveTerrainDataWithPath,
            resolveTreePrototypeColliders: null);

    public PreparedVisualMeshProximityBubble? PrepareVisualMeshProximityBubble(
        Scene3DPreviewSnapshot snapshot,
        Vector3 centerPosition,
        float bubbleRadius,
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluderMeshes,
        Func<Scene3DUniqueMesh, Mesh?>? resolveMesh,
        bool includeInactive,
        uint layerMask,
        Func<string, long, TerrainData?>? resolveTerrainData,
        CancellationToken cancellationToken,
        Vector3? envelopeBoundsMin,
        Vector3? envelopeBoundsMax,
        Vector3? lookAheadVelocity,
        float lookAheadSeconds,
        Scene3DCullingAccelerator? cullingAccelerator,
        IReadOnlyList<Scene3DLiveTransformOverride>? liveTransformOverrides,
        Func<string, string?, long, TerrainData?>? resolveTerrainDataWithPath,
        Func<TerrainData, int, TerrainTreePrototype, IReadOnlyList<TerrainTreePrototypeCollider>?>? resolveTreePrototypeColliders)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (IsDisposed || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        Dictionary<int, CompactMeshColliderBvh>? reusableBvhs = null;
        Dictionary<string, Scene3DTerrainColliderAsset>? reusableTerrains = null;

        // Snapshot surviving BVH/terrain handles with atomic refcount retention so the active bubble
        // can continue serving 60 FPS queries or be disposed independently while background prep runs.
        lock (_bubbleSync)
        {
            if (IsDisposed)
            {
                return null;
            }

            var currentOverlay = _visualMeshOverlay;
            if (currentOverlay != null
                && !currentOverlay.IsDisposed
                && ReferenceEquals(_visualBubbleSnapshot, snapshot))
            {
                var srcBvhs = currentOverlay._meshBvhs;
                var srcBvhKeys = currentOverlay._meshBvhUniqueKeys;
                int srcBvhCount = currentOverlay._meshBvhCount;
                if (srcBvhs != null && srcBvhKeys != null && srcBvhCount > 0)
                {
                    reusableBvhs = new Dictionary<int, CompactMeshColliderBvh>(srcBvhCount);
                    int keyLimit = Math.Min(srcBvhCount, srcBvhKeys.Length);
                    for (int k = 0; k < keyLimit; k++)
                    {
                        int meshKey = srcBvhKeys[k];
                        var bvh = srcBvhs[k];
                        if (meshKey >= 0 && bvh != null && !reusableBvhs.ContainsKey(meshKey) && bvh.TryAddRef())
                        {
                            reusableBvhs[meshKey] = bvh;
                        }
                    }
                }

                var srcTerrains = currentOverlay._terrainAssets;
                var srcTerrainKeys = currentOverlay._terrainAssetKeys;
                int srcTerrainCount = currentOverlay._terrainAssetCount;
                if (srcTerrains != null && srcTerrainKeys != null && srcTerrainCount > 0)
                {
                    reusableTerrains = new Dictionary<string, Scene3DTerrainColliderAsset>(srcTerrainCount, StringComparer.OrdinalIgnoreCase);
                    int keyLimit = Math.Min(srcTerrainCount, srcTerrainKeys.Length);
                    for (int k = 0; k < keyLimit; k++)
                    {
                        string? terrainKey = srcTerrainKeys[k];
                        var terrain = srcTerrains[k];
                        if (!string.IsNullOrEmpty(terrainKey) && terrain != null && !reusableTerrains.ContainsKey(terrainKey) && terrain.TryAddRef())
                        {
                            reusableTerrains[terrainKey] = terrain;
                        }
                    }
                }
            }
        }

        try
        {
            if (cancellationToken.IsCancellationRequested || IsDisposed)
            {
                return null;
            }

            if (!float.IsFinite(centerPosition.X) || !float.IsFinite(centerPosition.Y) || !float.IsFinite(centerPosition.Z))
            {
                return null;
            }

            float safeRadius = float.IsFinite(bubbleRadius) && bubbleRadius >= 4f
                ? bubbleRadius
                : DefaultVisualMeshBubbleRadius;
            uint effectiveLayerMask = layerMask == 0 ? uint.MaxValue : layerMask;
            float safeLookAhead = float.IsFinite(lookAheadSeconds) && lookAheadSeconds > 0f ? lookAheadSeconds : 0f;
            var vel = lookAheadVelocity.HasValue
                && float.IsFinite(lookAheadVelocity.Value.X)
                && float.IsFinite(lookAheadVelocity.Value.Y)
                && float.IsFinite(lookAheadVelocity.Value.Z)
                ? lookAheadVelocity.Value
                : Vector3.Zero;

            // Dynamic vertical extent derived from velocity and look-ahead without a fixed vertical ceiling.
            float baseVerticalReach = MathF.Max(safeRadius, 96f);
            float vertReachUp = MathF.Max(baseVerticalReach, MathF.Max(0f, vel.Y) * safeLookAhead + safeRadius);
            float vertReachDown = MathF.Max(baseVerticalReach, MathF.Max(0f, -vel.Y) * safeLookAhead + safeRadius);
            var bMin = new Vector3(centerPosition.X - safeRadius, centerPosition.Y - vertReachDown, centerPosition.Z - safeRadius);
            var bMax = new Vector3(centerPosition.X + safeRadius, centerPosition.Y + vertReachUp, centerPosition.Z + safeRadius);

            if (safeLookAhead > 0f && (vel.X != 0f || vel.Z != 0f))
            {
                float tipX = centerPosition.X + vel.X * safeLookAhead;
                float tipZ = centerPosition.Z + vel.Z * safeLookAhead;
                bMin.X = MathF.Min(bMin.X, tipX - safeRadius);
                bMax.X = MathF.Max(bMax.X, tipX + safeRadius);
                bMin.Z = MathF.Min(bMin.Z, tipZ - safeRadius);
                bMax.Z = MathF.Max(bMax.Z, tipZ + safeRadius);
            }

            if (envelopeBoundsMin.HasValue && envelopeBoundsMax.HasValue)
            {
                var envMin = envelopeBoundsMin.Value;
                var envMax = envelopeBoundsMax.Value;
                if (float.IsFinite(envMin.X) && float.IsFinite(envMin.Y) && float.IsFinite(envMin.Z)
                    && float.IsFinite(envMax.X) && float.IsFinite(envMax.Y) && float.IsFinite(envMax.Z))
                {
                    bMin = Vector3.Min(bMin, Vector3.Min(envMin, envMax));
                    bMax = Vector3.Max(bMax, Vector3.Max(envMin, envMax));
                }
            }

            float bMinX = bMin.X, bMinY = bMin.Y, bMinZ = bMin.Z;
            float bMaxX = bMax.X, bMaxY = bMax.Y, bMaxZ = bMax.Z;

            var items = snapshot.Items;
            var uniqueMeshes = snapshot.UniqueMeshes;
            var terrainColliders = snapshot.TerrainColliders;
            bool hasLiveOverrides = liveTransformOverrides != null && liveTransformOverrides.Count > 0;
            bool hasCanonicalExplicitColliders = _colliderCount > 0 && !_hasVisualFallbackEntries;

            List<int>? candidateIndices = null;
            HashSet<int>? seenCandidateIndices = null;
            if (items.Count > 128)
            {
                var spatialIndex = cullingAccelerator != null
                    ? cullingAccelerator.GetOrBuildSpatialIndex()
                    : GetOrBuildLocalSpatialIndex(snapshot);
                candidateIndices = new List<int>(128);
                spatialIndex.QueryBox(bMin, bMax, candidateIndices);
                if (safeLookAhead > 0f && vel.LengthSquared() > 0.25f)
                {
                    var sweptIndices = new List<int>(64);
                    float vertPad = MathF.Max(safeRadius, MathF.Abs(vel.Y) * safeLookAhead + safeRadius);
                    spatialIndex.QuerySweptEnvelope(centerPosition, vel, safeLookAhead, safeRadius, vertPad, sweptIndices);
                    if (sweptIndices.Count > 0)
                    {
                        seenCandidateIndices = new HashSet<int>(candidateIndices);
                        for (int s = 0; s < sweptIndices.Count; s++)
                        {
                            int idx = sweptIndices[s];
                            if (seenCandidateIndices.Add(idx))
                            {
                                candidateIndices.Add(idx);
                            }
                        }
                    }
                }

                if (hasLiveOverrides)
                {
                    var overrideItemIndices = GetOrBuildOverrideItemIndices(snapshot, liveTransformOverrides!);
                    if (overrideItemIndices.Length > 0)
                    {
                        seenCandidateIndices ??= new HashSet<int>(candidateIndices);
                        for (int o = 0; o < overrideItemIndices.Length; o++)
                        {
                            int ovIdx = overrideItemIndices[o];
                            if (seenCandidateIndices.Add(ovIdx))
                            {
                                candidateIndices.Add(ovIdx);
                            }
                        }
                    }
                }
            }

            // First gather raw in-bounds candidates with effective live transforms.
            int rawCount = candidateIndices != null ? candidateIndices.Count : items.Count;
            var rawCandidates = new List<(Scene3DRenderItem Item, Matrix4x4 EffectiveWorld, bool EffectiveActive)>(Math.Min(128, rawCount));

            for (int ri = 0; ri < rawCount; ri++)
            {
                if ((ri & 255) == 0 && cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                int itemIndex = candidateIndices != null ? candidateIndices[ri] : ri;
                if ((uint)itemIndex >= (uint)items.Count)
                {
                    continue;
                }

                var item = items[itemIndex];
                if (item == null || item.IsShadowsOnly || item.MeshIndex < 0)
                    continue;
                if (item.IsCollider && string.IsNullOrEmpty(item.TerrainDataId))
                    continue;
                if ((effectiveLayerMask & (1u << (item.Layer & 31))) == 0)
                    continue;

                Matrix4x4 effectiveWorldMatrix;
                Vector3 effectiveWorldMin;
                Vector3 effectiveWorldMax;
                bool effectiveActive;
                if (hasLiveOverrides)
                {
                    var ov = FindOverrideForItem(liveTransformOverrides, item);
                    SceneItemOverrides.ComputeEffectiveWorldBounds(
                        item,
                        snapshot,
                        ov,
                        out effectiveWorldMatrix,
                        out effectiveWorldMin,
                        out effectiveWorldMax,
                        out effectiveActive);
                }
                else
                {
                    effectiveWorldMatrix = item.WorldMatrix;
                    effectiveWorldMin = item.WorldMin;
                    effectiveWorldMax = item.WorldMax;
                    effectiveActive = item.IsActive;
                }

                if (!includeInactive && !effectiveActive)
                    continue;
                if (effectiveWorldMax.X < bMinX || effectiveWorldMin.X > bMaxX
                    || effectiveWorldMax.Y < bMinY || effectiveWorldMin.Y > bMaxY
                    || effectiveWorldMax.Z < bMinZ || effectiveWorldMin.Z > bMaxZ)
                    continue;

                rawCandidates.Add((item, effectiveWorldMatrix, effectiveActive));
            }

            var candidates = new List<(Scene3DRenderItem Item, Matrix4x4 EffectiveWorld, bool EffectiveActive)>(rawCandidates.Count);
            List<int>? newlyNeededMeshes = null;
            Dictionary<int, int>? meshBvhByUniqueIdx = null;
            List<(string TerrainId, string SourceFile, string? OriginalPath, long PathId, TerrainData? SourceTerrain)>? newlyNeededTerrains = null;
            HashSet<string>? scheduledTerrainIds = null;
            bool usedTemporaryProxy = false;

            using var builder = new Scene3DColliderIndexBuilder(Math.Max(64, rawCandidates.Count));
            int reusedMeshBvhCount = 0;
            int builtMeshBvhCount = 0;
            int reusedTerrainAssetCount = 0;
            int builtTerrainAssetCount = 0;
            int failedTerrainCount = 0;

            Dictionary<string, int>? terrainAssetById = null;
            Dictionary<string, TerrainData>? decodedTerrainById = null;
            HashSet<string>? failedTerrainIdsInPass = null;
            Dictionary<(string TerrainId, Matrix4x4 World), int>? seenTerrainInstances = null;
            HashSet<(string TerrainId, Matrix4x4 World)>? disabledTerrainInstances = null;
            Dictionary<object, int>? treeColliderBvhCache = null;
            var terrainColliderEntries = new List<(Scene3DTerrainColliderInfo Info, Matrix4x4 EffectiveWorld, bool EffectiveActive)>();

            // Gather in-bounds standalone TerrainCollider components so hidden visual terrains still collide.
            Dictionary<string, TerrainData>? sourceTerrainByDataId = null;
            if (terrainColliders.Count > 0)
            {
                for (int u = 0; u < uniqueMeshes.Count; u++)
                {
                    var um = uniqueMeshes[u];
                    if (um.SourceTerrain != null && !string.IsNullOrEmpty(um.TerrainDataId))
                    {
                        sourceTerrainByDataId ??= new Dictionary<string, TerrainData>(StringComparer.OrdinalIgnoreCase);
                        sourceTerrainByDataId.TryAdd(um.TerrainDataId, um.SourceTerrain);
                    }
                }
            }

            for (int t = 0; t < terrainColliders.Count; t++)
            {
                var tc = terrainColliders[t];
                if (tc == null || string.IsNullOrEmpty(tc.TerrainDataId))
                    continue;

                Matrix4x4 tcWorld = tc.WorldMatrix;
                Vector3 tcMin = tc.WorldMin;
                Vector3 tcMax = tc.WorldMax;
                bool tcActive = tc.IsActive;
                if (hasLiveOverrides)
                {
                    var ov = FindOverrideForKey(liveTransformOverrides, tc.SourceFileName, tc.GameObjectPathId);
                    if (ov != null)
                    {
                        tcWorld = ov.WorldMatrix;
                        if (Matrix4x4.Invert(tc.WorldMatrix, out var invOld))
                        {
                            var deltaMat = invOld * ov.WorldMatrix;
                            Scene3DSceneBuilder.TransformAabb(tc.WorldMin, tc.WorldMax, deltaMat, out tcMin, out tcMax);
                        }
                        else
                        {
                            var delta = ov.WorldMatrix.Translation - tc.WorldMatrix.Translation;
                            tcMin += delta;
                            tcMax += delta;
                        }
                        tcActive = ov.IsActive;
                    }
                }

                if (!tc.IsEnabled)
                {
                    disabledTerrainInstances ??= new HashSet<(string, Matrix4x4)>();
                    disabledTerrainInstances.Add((tc.TerrainDataId, tcWorld));
                    disabledTerrainInstances.Add((tc.TerrainDataId, tc.WorldMatrix));
                    continue;
                }

                if ((effectiveLayerMask & (1u << (tc.Layer & 31))) == 0)
                    continue;

                if (!includeInactive && !tcActive)
                    continue;
                if (tcMax.X < bMinX || tcMin.X > bMaxX
                    || tcMax.Y < bMinY || tcMin.Y > bMaxY
                    || tcMax.Z < bMinZ || tcMin.Z > bMaxZ)
                    continue;

                terrainColliderEntries.Add((tc, tcWorld, tcActive));

                terrainAssetById ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                if (!terrainAssetById.ContainsKey(tc.TerrainDataId))
                {
                    if (reusableTerrains != null && reusableTerrains.Remove(tc.TerrainDataId, out var reusedTerrain))
                    {
                        int reusedIdx = builder.RegisterTerrainAsset(reusedTerrain, tc.TerrainDataId);
                        terrainAssetById[tc.TerrainDataId] = reusedIdx;
                        reusedTerrainAssetCount++;
                    }
                    else
                    {
                        scheduledTerrainIds ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (scheduledTerrainIds.Add(tc.TerrainDataId))
                        {
                            TerrainData? sourceTd = null;
                            sourceTerrainByDataId?.TryGetValue(tc.TerrainDataId, out sourceTd);
                            newlyNeededTerrains ??= new List<(string, string, string?, long, TerrainData?)>(4);
                            newlyNeededTerrains.Add((tc.TerrainDataId, tc.TerrainDataSourceFileName, tc.TerrainDataOriginalPath, tc.TerrainDataPathId, sourceTd));
                        }
                    }
                }
            }

            // Filter non-solid items and schedule newly entered meshes and terrains.
            // Keep surface-valid LOD1+ fallback candidates alive until BVH resolution confirms LOD0 exists.
            for (int i = 0; i < rawCandidates.Count; i++)
            {
                if ((i & 255) == 0 && cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                var entry = rawCandidates[i];
                var item = entry.Item;
                if (string.IsNullOrEmpty(item.TerrainDataId))
                {
                    if (ShouldSkipNonSolidVisualMeshSurfaceOnly(item))
                        continue;

                    var uMesh = (uint)item.MeshIndex < (uint)uniqueMeshes.Count ? uniqueMeshes[item.MeshIndex] : null;
                    if (uMesh != null && uMesh.IsTemporaryRepresentation && hasCanonicalExplicitColliders)
                        continue;
                }

                candidates.Add(entry);

                if (string.IsNullOrEmpty(item.TerrainDataId))
                {
                    meshBvhByUniqueIdx ??= new Dictionary<int, int>(64);
                    if (!meshBvhByUniqueIdx.ContainsKey(item.MeshIndex))
                    {
                        if (reusableBvhs != null && reusableBvhs.Remove(item.MeshIndex, out var reusedBvh))
                        {
                            int reusedIdx = builder.RegisterMeshColliderBvh(reusedBvh, item.MeshIndex);
                            meshBvhByUniqueIdx[item.MeshIndex] = reusedIdx;
                            reusedMeshBvhCount++;
                        }
                        else
                        {
                            meshBvhByUniqueIdx[item.MeshIndex] = -1;
                            newlyNeededMeshes ??= new List<int>(32);
                            newlyNeededMeshes.Add(item.MeshIndex);
                        }
                    }
                }
                else
                {
                    terrainAssetById ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    if (!terrainAssetById.ContainsKey(item.TerrainDataId))
                    {
                        if (reusableTerrains != null && reusableTerrains.Remove(item.TerrainDataId, out var reusedTerrain))
                        {
                            int reusedIdx = builder.RegisterTerrainAsset(reusedTerrain, item.TerrainDataId);
                            terrainAssetById[item.TerrainDataId] = reusedIdx;
                            reusedTerrainAssetCount++;
                        }
                        else
                        {
                            scheduledTerrainIds ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            if (scheduledTerrainIds.Add(item.TerrainDataId))
                            {
                                var uMesh = (uint)item.MeshIndex < (uint)uniqueMeshes.Count ? uniqueMeshes[item.MeshIndex] : null;
                                newlyNeededTerrains ??= new List<(string, string, string?, long, TerrainData?)>(4);
                                newlyNeededTerrains.Add((
                                    item.TerrainDataId,
                                    uMesh?.MeshSourceFileName ?? string.Empty,
                                    uMesh?.MeshOriginalPath,
                                    uMesh?.MeshPathId ?? 0L,
                                    uMesh?.SourceTerrain));
                            }
                        }
                    }
                }
            }

            if (cancellationToken.IsCancellationRequested || IsDisposed)
            {
                return null;
            }

            // Build BVHs only for newly entered unique meshes, grouped by (OriginalPath, FileName, PathId).
            if (newlyNeededMeshes != null && newlyNeededMeshes.Count > 0)
            {
                if (newlyNeededMeshes.Count > 1 && resolveMesh != null)
                {
                    newlyNeededMeshes.Sort((a, b) =>
                    {
                        string? oa = (uint)a < (uint)uniqueMeshes.Count ? uniqueMeshes[a].MeshOriginalPath : null;
                        string? ob = (uint)b < (uint)uniqueMeshes.Count ? uniqueMeshes[b].MeshOriginalPath : null;
                        int cmp = string.Compare(oa, ob, StringComparison.OrdinalIgnoreCase);
                        if (cmp != 0) return cmp;
                        string? fa = (uint)a < (uint)uniqueMeshes.Count ? uniqueMeshes[a].MeshSourceFileName : null;
                        string? fb = (uint)b < (uint)uniqueMeshes.Count ? uniqueMeshes[b].MeshSourceFileName : null;
                        cmp = string.Compare(fa, fb, StringComparison.OrdinalIgnoreCase);
                        if (cmp != 0) return cmp;
                        long pa = (uint)a < (uint)uniqueMeshes.Count ? uniqueMeshes[a].MeshPathId : 0L;
                        long pb = (uint)b < (uint)uniqueMeshes.Count ? uniqueMeshes[b].MeshPathId : 0L;
                        return pa.CompareTo(pb);
                    });
                }

                for (int m = 0; m < newlyNeededMeshes.Count; m++)
                {
                    if (cancellationToken.IsCancellationRequested || IsDisposed)
                    {
                        return null;
                    }

                    int meshIdx = newlyNeededMeshes[m];
                    var bvh = TryBuildMeshBvhForUniqueMesh(meshIdx, uniqueMeshes, occluderMeshes, resolveMesh);
                    if (bvh != null)
                    {
                        int bvhIdx = builder.RegisterMeshColliderBvh(bvh, meshIdx);
                        meshBvhByUniqueIdx![meshIdx] = bvhIdx;
                        builtMeshBvhCount++;
                    }
                }
            }

            // Decode newly entered terrain heightfields grouped by (OriginalPath, FileName, PathId).
            if (newlyNeededTerrains != null && newlyNeededTerrains.Count > 0)
            {
                if (newlyNeededTerrains.Count > 1)
                {
                    newlyNeededTerrains.Sort((a, b) =>
                    {
                        int cmp = string.Compare(a.OriginalPath, b.OriginalPath, StringComparison.OrdinalIgnoreCase);
                        if (cmp != 0) return cmp;
                        cmp = string.Compare(a.SourceFile, b.SourceFile, StringComparison.OrdinalIgnoreCase);
                        if (cmp != 0) return cmp;
                        return a.PathId.CompareTo(b.PathId);
                    });
                }

                terrainAssetById ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int ti = 0; ti < newlyNeededTerrains.Count; ti++)
                {
                    if (cancellationToken.IsCancellationRequested || IsDisposed)
                    {
                        return null;
                    }

                    var tReq = newlyNeededTerrains[ti];
                    var td = tReq.SourceTerrain ?? ResolveTerrainData(
                        tReq.SourceFile,
                        tReq.OriginalPath,
                        tReq.PathId,
                        resolveTerrainData,
                        resolveTerrainDataWithPath);
                    var asset = Scene3DTerrainColliderAsset.TryCreateFromTerrainData(td, copyIntoPool: true);
                    if (asset != null)
                    {
                        int terrainAssetIdx = builder.RegisterTerrainAsset(asset, tReq.TerrainId);
                        terrainAssetById[tReq.TerrainId] = terrainAssetIdx;
                        if (td != null)
                        {
                            decodedTerrainById ??= new Dictionary<string, TerrainData>(StringComparer.OrdinalIgnoreCase);
                            decodedTerrainById[tReq.TerrainId] = td;
                        }
                        builtTerrainAssetCount++;
                    }
                    else
                    {
                        failedTerrainIdsInPass ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        failedTerrainIdsInPass.Add(tReq.TerrainId);
                        failedTerrainCount++;
                        Logger.Warning($"Walk bubble terrain '{tReq.TerrainId}' ({tReq.SourceFile}#{tReq.PathId}) failed to decode (null or truncated); will retry on next update.");
                    }
                }
            }

            // Register standalone TerrainCollider instances first so they take precedence over visual Terrain entries.
            for (int t = 0; t < terrainColliderEntries.Count; t++)
            {
                var entry = terrainColliderEntries[t];
                var tc = entry.Info;
                if (terrainAssetById == null || !terrainAssetById.TryGetValue(tc.TerrainDataId, out int terrainAssetIdx) || terrainAssetIdx < 0)
                {
                    continue;
                }

                seenTerrainInstances ??= new Dictionary<(string, Matrix4x4), int>();
                var instKey = (tc.TerrainDataId, entry.EffectiveWorld);
                if (seenTerrainInstances.ContainsKey(instKey))
                {
                    continue;
                }

                builder.AddTerrainColliderInstance(
                    terrainAssetIdx,
                    entry.EffectiveWorld,
                    layer: tc.Layer,
                    isActive: entry.EffectiveActive,
                    isTrigger: tc.IsTrigger,
                    sourceItemIndex: -1,
                    isVisualFallback: true);
                seenTerrainInstances[instKey] = terrainAssetIdx;

                if (tc.EnableTreeColliders && entry.EffectiveActive)
                {
                    TerrainData? treeTd = null;
                    decodedTerrainById?.TryGetValue(tc.TerrainDataId, out treeTd);
                    if (treeTd == null)
                    {
                        sourceTerrainByDataId?.TryGetValue(tc.TerrainDataId, out treeTd);
                    }
                    if (treeTd == null && tc.TerrainDataPathId != 0
                        && (failedTerrainIdsInPass == null || !failedTerrainIdsInPass.Contains(tc.TerrainDataId)))
                    {
                        treeTd = ResolveTerrainData(
                            tc.TerrainDataSourceFileName,
                            tc.TerrainDataOriginalPath,
                            tc.TerrainDataPathId,
                            resolveTerrainData,
                            resolveTerrainDataWithPath);
                        if (treeTd != null)
                        {
                            decodedTerrainById ??= new Dictionary<string, TerrainData>(StringComparer.OrdinalIgnoreCase);
                            decodedTerrainById[tc.TerrainDataId] = treeTd;
                        }
                        else
                        {
                            failedTerrainIdsInPass ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            failedTerrainIdsInPass.Add(tc.TerrainDataId);
                        }
                    }
                    if (treeTd != null)
                    {
                        RegisterTerrainTreeColliders(
                            builder,
                            treeTd,
                            in entry.EffectiveWorld,
                            tc.Layer,
                            entry.EffectiveActive,
                            tc.IsTrigger,
                            resolveTreePrototypeColliders,
                            ref treeColliderBvhCache,
                            cullMin: bMin,
                            cullMax: bMax,
                            isVisualFallback: true);
                    }
                }
            }

            // Build final LOD0 and FullQuality sets strictly from meshes that resolved to a valid BVH.
            HashSet<int>? resolvedLodGroupsWithLod0 = null;
            HashSet<int>? resolvedFullQualityLodGroups = null;
            if (meshBvhByUniqueIdx != null)
            {
                for (int c = 0; c < candidates.Count; c++)
                {
                    var item = candidates[c].Item;
                    if (!string.IsNullOrEmpty(item.TerrainDataId) || item.LodGroupIndex < 0)
                    {
                        continue;
                    }
                    if (!meshBvhByUniqueIdx.TryGetValue(item.MeshIndex, out int bvhIdx) || bvhIdx < 0)
                    {
                        continue;
                    }

                    var uMesh = (uint)item.MeshIndex < (uint)uniqueMeshes.Count ? uniqueMeshes[item.MeshIndex] : null;
                    if (uMesh != null && uMesh.IsTemporaryRepresentation)
                    {
                        continue;
                    }

                    resolvedFullQualityLodGroups ??= new HashSet<int>();
                    resolvedFullQualityLodGroups.Add(item.LodGroupIndex);
                    if (item.LodMask == 0 || (item.LodMask & 1u) != 0)
                    {
                        resolvedLodGroupsWithLod0 ??= new HashSet<int>();
                        resolvedLodGroupsWithLod0.Add(item.LodGroupIndex);
                    }
                }
            }

            // Register terrain and mesh collider instances in deterministic scene order.
            for (int c = 0; c < candidates.Count; c++)
            {
                if ((c & 63) == 0 && (cancellationToken.IsCancellationRequested || IsDisposed))
                {
                    return null;
                }

                var entry = candidates[c];
                var item = entry.Item;
                if (!string.IsNullOrEmpty(item.TerrainDataId))
                {
                    if (terrainAssetById != null && terrainAssetById.TryGetValue(item.TerrainDataId, out int terrainAssetIdx) && terrainAssetIdx >= 0)
                    {
                        seenTerrainInstances ??= new Dictionary<(string, Matrix4x4), int>();
                        var instKey = (item.TerrainDataId, entry.EffectiveWorld);
                        if (disabledTerrainInstances != null && disabledTerrainInstances.Contains(instKey))
                        {
                            continue;
                        }
                        if (!seenTerrainInstances.ContainsKey(instKey))
                        {
                            builder.AddTerrainColliderInstance(
                                terrainAssetIdx,
                                entry.EffectiveWorld,
                                layer: item.Layer,
                                isActive: entry.EffectiveActive,
                                isTrigger: item.IsCollider && item.IsTrigger,
                                sourceItemIndex: item.Index,
                                isVisualFallback: true);
                            seenTerrainInstances[instKey] = terrainAssetIdx;
                        }
                    }
                    continue;
                }

                if (ShouldSkipNonSolidVisualMeshForWalk(item, uniqueMeshes, resolvedLodGroupsWithLod0, resolvedFullQualityLodGroups, hasCanonicalExplicitColliders))
                {
                    continue;
                }

                if (meshBvhByUniqueIdx != null && meshBvhByUniqueIdx.TryGetValue(item.MeshIndex, out int bvhIdx) && bvhIdx >= 0)
                {
                    var uMesh = (uint)item.MeshIndex < (uint)uniqueMeshes.Count ? uniqueMeshes[item.MeshIndex] : null;
                    if (uMesh != null && uMesh.IsTemporaryRepresentation)
                    {
                        usedTemporaryProxy = true;
                    }

                    builder.AddMeshColliderInstance(
                        bvhIdx,
                        entry.EffectiveWorld,
                        item.Layer,
                        entry.EffectiveActive,
                        isTrigger: false,
                        isVisualFallback: true,
                        item.Index);
                }
            }

            if (cancellationToken.IsCancellationRequested || IsDisposed)
            {
                return null;
            }

            var builtOverlay = builder.Build();
            return new PreparedVisualMeshProximityBubble(
                builtOverlay,
                snapshot,
                centerPosition,
                safeRadius,
                includeInactive,
                layerMask,
                reusedMeshBvhCount,
                builtMeshBvhCount,
                reusedTerrainAssetCount,
                builtTerrainAssetCount,
                boundsMin: bMin,
                boundsMax: bMax,
                failedTerrainCount: failedTerrainCount,
                missingTerrainCount: failedTerrainIdsInPass?.Count ?? 0,
                usedTemporaryProxy: usedTemporaryProxy);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (reusableBvhs != null)
            {
                foreach (var bvh in reusableBvhs.Values)
                {
                    bvh.ReleaseRef();
                }
            }
            if (reusableTerrains != null)
            {
                foreach (var terrain in reusableTerrains.Values)
                {
                    terrain.ReleaseRef();
                }
            }
        }
    }

    /// <summary>
    /// Atomically swaps a background-prepared visual-mesh proximity bubble onto this index in O(1),
    /// disposing the evicted previous bubble outside the lock while keeping all surviving shared BVHs alive.
    /// </summary>
    public bool ApplyPreparedVisualMeshProximityBubble(PreparedVisualMeshProximityBubble? prepared)
    {
        if (prepared == null)
        {
            return false;
        }

        Scene3DColliderIndex? oldOverlay;
        lock (_bubbleSync)
        {
            if (IsDisposed)
            {
                prepared.Dispose();
                return false;
            }

            var nextOverlay = prepared.TryTakeOverlayOwnership();
            if (nextOverlay == null)
            {
                return false;
            }

            oldOverlay = _visualMeshOverlay;
            Volatile.Write(ref _visualMeshOverlay, nextOverlay);
            _visualBubbleSnapshot = prepared.Snapshot;
            _visualBubbleCenter = prepared.Center;
            _visualBubbleRadius = prepared.Radius;
            _visualBubbleBoundsMin = prepared.BoundsMin;
            _visualBubbleBoundsMax = prepared.BoundsMax;
            _visualBubbleIncludeInactive = prepared.IncludeInactive;
            _visualBubbleLayerMask = prepared.LayerMask;
            _visualBubbleFailedTerrainCount = prepared.FailedTerrainCount;
            _visualBubbleMissingTerrainCount = prepared.MissingTerrainCount;
            _visualBubbleUsedTemporaryProxy = prepared.UsedTemporaryProxy;
            _visualBubbleInitialized = true;
            Volatile.Write(ref _lastVisualMeshBubbleReusedBvhCount, prepared.ReusedMeshBvhCount);
            Volatile.Write(ref _lastVisualMeshBubbleBuiltBvhCount, prepared.BuiltMeshBvhCount);
            Volatile.Write(ref _lastVisualMeshBubbleReusedTerrainCount, prepared.ReusedTerrainAssetCount);
            Volatile.Write(ref _lastVisualMeshBubbleBuiltTerrainCount, prepared.BuiltTerrainAssetCount);
            Interlocked.Increment(ref _visualMeshBubbleVersion);
        }

        oldOverlay?.Dispose();
        return true;
    }

    /// <summary>
    /// Builds or re-centers a strictly memory-less proximity-windowed visual-mesh collision bubble
    /// indexing ONLY visual mesh instances whose world AABB intersects the dynamic envelope.
    /// Reuses surviving mesh BVHs and terrain heightfields from the previous bubble without rebuilding them,
    /// and always restores lazy <see cref="Mesh.ReleaseProcessedData"/> after extracting newly entered meshes.
    /// Returns <see langword="false"/> with zero heap allocations when <paramref name="centerPosition"/>
    /// remains inside <paramref name="recenterThreshold"/> of the current bubble center.
    /// </summary>
    public bool UpdateVisualMeshProximityBubble(
        Scene3DPreviewSnapshot snapshot,
        Vector3 centerPosition,
        float bubbleRadius = DefaultVisualMeshBubbleRadius,
        float recenterThreshold = DefaultVisualMeshBubbleRecenterThreshold,
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluderMeshes = null,
        Func<Scene3DUniqueMesh, Mesh?>? resolveMesh = null,
        bool includeInactive = false,
        uint layerMask = uint.MaxValue,
        Func<string, long, TerrainData?>? resolveTerrainData = null,
        Vector3? envelopeBoundsMin = null,
        Vector3? envelopeBoundsMax = null,
        Vector3? lookAheadVelocity = null,
        float lookAheadSeconds = 0f,
        Scene3DCullingAccelerator? cullingAccelerator = null,
        IReadOnlyList<Scene3DLiveTransformOverride>? liveTransformOverrides = null,
        Func<string, string?, long, TerrainData?>? resolveTerrainDataWithPath = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (IsDisposed)
            return false;

        if (!NeedsVisualMeshBubbleUpdate(snapshot, centerPosition, recenterThreshold, includeInactive, layerMask))
        {
            return false;
        }

        using var prepared = PrepareVisualMeshProximityBubble(
            snapshot,
            centerPosition,
            bubbleRadius,
            occluderMeshes,
            resolveMesh,
            includeInactive,
            layerMask,
            resolveTerrainData,
            cancellationToken: default,
            envelopeBoundsMin: envelopeBoundsMin,
            envelopeBoundsMax: envelopeBoundsMax,
            lookAheadVelocity: lookAheadVelocity,
            lookAheadSeconds: lookAheadSeconds,
            cullingAccelerator: cullingAccelerator,
            liveTransformOverrides: liveTransformOverrides,
            resolveTerrainDataWithPath: resolveTerrainDataWithPath);
        if (prepared == null)
        {
            return false;
        }

        return ApplyPreparedVisualMeshProximityBubble(prepared);
    }

    /// <summary>
    /// Filters non-solid visual renderers (transparent water/VFX/particles/fog, stacked non-LOD0 shells,
    /// IgnoreRaycast/Water/UI layers, and alpha-cutout grass/bushes/flowers/leaves) from visual-mesh Walk
    /// collision while preserving opaque floors, bridges, stairs, walls, buildings, rocks, and terrains.
    /// </summary>
    internal static bool ShouldSkipNonSolidVisualMeshForWalk(Scene3DRenderItem item)
        => ShouldSkipNonSolidVisualMeshForWalk(item, uniqueMeshes: null, lodGroupsWithLod0: null, fullQualityLodGroups: null, hasCanonicalCollision: false);

    private static bool ShouldSkipNonSolidVisualMeshSurfaceOnly(Scene3DRenderItem item)
    {
        if (item.AlphaMode == 2)
        {
            return true;
        }

        if (item.Layer is 2 or 4 or 5)
        {
            return true;
        }

        if (HasNonSolidShaderKeyword(item.ShaderName))
        {
            return true;
        }

        if (item.AlphaMode == 1)
        {
            if (item.IsDoubleSided
                || HasFoliageOrClutterKeyword(item.Name)
                || HasFoliageOrClutterKeyword(item.MaterialName)
                || HasFoliageOrClutterKeyword(item.ShaderName))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ShouldSkipNonSolidVisualMeshForWalk(
        Scene3DRenderItem item,
        IReadOnlyList<Scene3DUniqueMesh>? uniqueMeshes,
        HashSet<int>? lodGroupsWithLod0,
        HashSet<int>? fullQualityLodGroups,
        bool hasCanonicalCollision)
    {
        if (ShouldSkipNonSolidVisualMeshSurfaceOnly(item))
        {
            return true;
        }

        if (uniqueMeshes != null && (uint)item.MeshIndex < (uint)uniqueMeshes.Count)
        {
            var uMesh = uniqueMeshes[item.MeshIndex];
            if (uMesh.IsTemporaryRepresentation)
            {
                if (hasCanonicalCollision)
                {
                    return true;
                }
                if (item.LodGroupIndex >= 0 && fullQualityLodGroups != null && fullQualityLodGroups.Contains(item.LodGroupIndex))
                {
                    return true;
                }
            }
        }

        // Preserve walkable LOD1+ fallback geometry when LOD0 is absent or not yet resident.
        if (item.LodGroupIndex >= 0 && item.LodMask != 0 && (item.LodMask & 1u) == 0)
        {
            if (lodGroupsWithLod0 == null || lodGroupsWithLod0.Contains(item.LodGroupIndex))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasNonSolidShaderKeyword(string? shaderName)
    {
        if (string.IsNullOrEmpty(shaderName))
        {
            return false;
        }

        return shaderName.Contains("particle", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("vfx", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("skybox", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("water", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("decal", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("sprite", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("billboard", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("foliage", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("grass", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("speedtree", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("treecreator", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("leaves", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("vegetation", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("fog", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("cloud", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("ui/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasFoliageOrClutterKeyword(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        return text.Contains("grass", StringComparison.OrdinalIgnoreCase)
            || text.Contains("bush", StringComparison.OrdinalIgnoreCase)
            || text.Contains("leaf", StringComparison.OrdinalIgnoreCase)
            || text.Contains("leaves", StringComparison.OrdinalIgnoreCase)
            || text.Contains("foliage", StringComparison.OrdinalIgnoreCase)
            || text.Contains("flower", StringComparison.OrdinalIgnoreCase)
            || text.Contains("fern", StringComparison.OrdinalIgnoreCase)
            || text.Contains("plant", StringComparison.OrdinalIgnoreCase)
            || text.Contains("shrub", StringComparison.OrdinalIgnoreCase)
            || text.Contains("weed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("vine", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ivy", StringComparison.OrdinalIgnoreCase)
            || text.Contains("tree", StringComparison.OrdinalIgnoreCase)
            || text.Contains("canopy", StringComparison.OrdinalIgnoreCase)
            || text.Contains("crown", StringComparison.OrdinalIgnoreCase)
            || text.Contains("petal", StringComparison.OrdinalIgnoreCase)
            || text.Contains("reed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("moss", StringComparison.OrdinalIgnoreCase)
            || text.Contains("fx", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Detaches the bubble immediately and returns its buffers when the last active query finishes.
    /// </summary>
    public void ClearVisualMeshProximityBubble()
        => ClearVisualMeshProximityBubbleCore(bumpVersion: true);

    private void ClearVisualMeshProximityBubbleCore(bool bumpVersion)
    {
        Scene3DColliderIndex? oldOverlay;
        lock (_bubbleSync)
        {
            bool hadBubble = _visualMeshOverlay != null || _visualBubbleInitialized;
            oldOverlay = _visualMeshOverlay;
            Volatile.Write(ref _visualMeshOverlay, null);
            _visualBubbleSnapshot = null;
            _visualBubbleInitialized = false;
            _visualBubbleRadius = 0f;
            _visualBubbleCenter = Vector3.Zero;
            _visualBubbleBoundsMin = Vector3.Zero;
            _visualBubbleBoundsMax = Vector3.Zero;
            _visualBubbleFailedTerrainCount = 0;
            _visualBubbleMissingTerrainCount = 0;
            _visualBubbleUsedTemporaryProxy = false;
            Volatile.Write(ref _lastVisualMeshBubbleReusedBvhCount, 0);
            Volatile.Write(ref _lastVisualMeshBubbleBuiltBvhCount, 0);
            Volatile.Write(ref _lastVisualMeshBubbleReusedTerrainCount, 0);
            Volatile.Write(ref _lastVisualMeshBubbleBuiltTerrainCount, 0);
            if (bumpVersion && hadBubble)
            {
                Interlocked.Increment(ref _visualMeshBubbleVersion);
            }
        }
        oldOverlay?.Dispose();
    }

    /// <summary>
    /// Streams world-space occlusion triangles (3 floats/vertex, 9 floats/triangle) from the active
    /// visual-mesh proximity bubble and/or solid colliders into <paramref name="destination"/> with zero artificial count limits.
    /// </summary>
    public int ExportDepthOcclusionTriangles(
        Scene3DDepthOcclusionTriangleBuffer destination,
        ColliderQueryFilter filter,
        Vector3? regionCenter = null,
        float regionRadius = 0f)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();
        using var read = AcquireRead(filter.IncludeVisualFallback || filter.OnlyVisualFallback);
        if (!read.IsAcquired)
        {
            return 0;
        }

        bool hasRegion = regionCenter.HasValue && float.IsFinite(regionRadius) && regionRadius > 0f;
        Vector3 rMin = default;
        Vector3 rMax = default;
        if (hasRegion)
        {
            var c = regionCenter!.Value;
            var ext = new Vector3(regionRadius, MathF.Max(regionRadius, 96f), regionRadius);
            rMin = c - ext;
            rMax = c + ext;
        }

        if (!filter.OnlyVisualFallback || _hasVisualFallbackEntries)
        {
            AppendDepthOcclusionTrianglesFromIndex(this, destination, filter, hasRegion, rMin, rMax);
        }

        if (read.Overlay is { } overlay)
        {
            AppendDepthOcclusionTrianglesFromIndex(overlay, destination, filter, hasRegion, rMin, rMax);
        }

        return destination.TriangleCount;
    }

    private static void AppendDepthOcclusionTrianglesFromIndex(
        Scene3DColliderIndex source,
        Scene3DDepthOcclusionTriangleBuffer dst,
        ColliderQueryFilter filter,
        bool hasRegion,
        Vector3 rMin,
        Vector3 rMax)
    {
        int count = source._colliderCount;
        if (count <= 0)
        {
            return;
        }

        if (hasRegion
            && (source.BoundsMax.X < rMin.X || source.BoundsMin.X > rMax.X
                || source.BoundsMax.Y < rMin.Y || source.BoundsMin.Y > rMax.Y
                || source.BoundsMax.Z < rMin.Z || source.BoundsMin.Z > rMax.Z))
        {
            return;
        }

        var minX = source._minX!;
        var minY = source._minY!;
        var minZ = source._minZ!;
        var maxX = source._maxX!;
        var maxY = source._maxY!;
        var maxZ = source._maxZ!;
        var shapeTypes = source._shapeTypes!;
        var flagsArr = source._flags!;
        var layers = source._layers!;
        var payloadIndices = source._payloadIndices!;

        float rMinX = rMin.X, rMinY = rMin.Y, rMinZ = rMin.Z;
        float rMaxX = rMax.X, rMaxY = rMax.Y, rMaxZ = rMax.Z;

        if (hasRegion && source._nodeCount > 0 && count > 64)
        {
            var nodes = source._nodes!;
            var ordered = source._orderedSlots!;
            Span<int> stack = stackalloc int[128];
            int[]? pooledStack = null;
            int sp = 0;
            stack[sp++] = 0;

            try
            {
                while (sp > 0)
                {
                    int nodeIdx = stack[--sp];
                    ref readonly var node = ref nodes[nodeIdx];
                    if (node.MaxX < rMinX || node.MinX > rMaxX
                        || node.MaxY < rMinY || node.MinY > rMaxY
                        || node.MaxZ < rMinZ || node.MinZ > rMaxZ)
                    {
                        continue;
                    }

                    if (node.Count > 0)
                    {
                        int end = node.FirstOrRight + node.Count;
                        for (int i = node.FirstOrRight; i < end; i++)
                        {
                            int slot = ordered[i];
                            if (maxX[slot] < rMinX || minX[slot] > rMaxX
                                || maxY[slot] < rMinY || minY[slot] > rMaxY
                                || maxZ[slot] < rMinZ || minZ[slot] > rMaxZ)
                            {
                                continue;
                            }
                            if (!filter.Matches((Scene3DColliderFlags)flagsArr[slot], layers[slot]))
                            {
                                continue;
                            }

                            bool fullyInside = minX[slot] >= rMinX && maxX[slot] <= rMaxX
                                && minY[slot] >= rMinY && maxY[slot] <= rMaxY
                                && minZ[slot] >= rMinZ && maxZ[slot] <= rMaxZ;
                            EmitColliderOcclusionShape(
                                source,
                                (Scene3DColliderShapeType)shapeTypes[slot],
                                payloadIndices[slot],
                                dst,
                                hasRegion: true,
                                fullyInsideRegion: fullyInside,
                                rMin,
                                rMax);
                        }
                    }
                    else
                    {
                        if (sp + 2 > stack.Length)
                        {
                            pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                            stack = pooledStack;
                        }
                        stack[sp++] = node.FirstOrRight;
                        stack[sp++] = nodeIdx + 1;
                    }
                }
            }
            finally
            {
                if (pooledStack != null)
                {
                    ArrayPool<int>.Shared.Return(pooledStack, clearArray: false);
                }
            }
            return;
        }

        for (int i = 0; i < count; i++)
        {
            if (hasRegion
                && (maxX[i] < rMinX || minX[i] > rMaxX
                    || maxY[i] < rMinY || minY[i] > rMaxY
                    || maxZ[i] < rMinZ || minZ[i] > rMaxZ))
            {
                continue;
            }

            if (!filter.Matches((Scene3DColliderFlags)flagsArr[i], layers[i]))
            {
                continue;
            }

            bool fullyInside = !hasRegion
                || (minX[i] >= rMinX && maxX[i] <= rMaxX
                    && minY[i] >= rMinY && maxY[i] <= rMaxY
                    && minZ[i] >= rMinZ && maxZ[i] <= rMaxZ);
            EmitColliderOcclusionShape(
                source,
                (Scene3DColliderShapeType)shapeTypes[i],
                payloadIndices[i],
                dst,
                hasRegion,
                fullyInside,
                rMin,
                rMax);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitColliderOcclusionShape(
        Scene3DColliderIndex source,
        Scene3DColliderShapeType shapeType,
        int payload,
        Scene3DDepthOcclusionTriangleBuffer dst,
        bool hasRegion,
        bool fullyInsideRegion,
        Vector3 rMin,
        Vector3 rMax)
    {
        switch (shapeType)
        {
            case Scene3DColliderShapeType.Mesh:
                AppendMeshOcclusionTriangles(source, payload, dst, hasRegion, fullyInsideRegion, rMin, rMax);
                break;
            case Scene3DColliderShapeType.Box:
                AppendBoxOcclusionTriangles(in source._boxes![payload], dst);
                break;
            case Scene3DColliderShapeType.Sphere:
                AppendSphereOcclusionTriangles(in source._spheres![payload], dst);
                break;
            case Scene3DColliderShapeType.Capsule:
                AppendCapsuleOcclusionTriangles(in source._capsules![payload], dst);
                break;
            case Scene3DColliderShapeType.Terrain:
                AppendTerrainOcclusionTriangles(source, payload, dst, hasRegion, rMin, rMax);
                break;
        }
    }

    private static void AppendMeshOcclusionTriangles(
        Scene3DColliderIndex source,
        int payloadIndex,
        Scene3DDepthOcclusionTriangleBuffer dst,
        bool hasRegion,
        bool fullyInsideRegion,
        Vector3 rMin,
        Vector3 rMax)
    {
        ref readonly var inst = ref source._meshInstances![payloadIndex];
        var bvh = source._meshBvhs![inst.BvhAssetIndex];
        if (bvh.IsDisposed || bvh.TriangleCount <= 0)
        {
            return;
        }

        if (hasRegion && !fullyInsideRegion && bvh.TriangleCount > 64)
        {
            Scene3DSceneBuilder.TransformAabb(rMin, rMax, inst.InvWorldMatrix, out var qMin, out var qMax);
            bvh.AppendOcclusionTrianglesInLocalAabb(qMin, qMax, in inst.WorldMatrix, dst);
            return;
        }

        var positions = bvh.Positions;
        var indices = bvh.Indices;
        int triCount = bvh.TriangleCount;
        dst.EnsureAdditionalFloats(triCount * 9);

        var world = inst.WorldMatrix;
        for (int t = 0; t < triCount; t++)
        {
            int ti = t * 3;
            int o0 = indices[ti] * 3;
            int o1 = indices[ti + 1] * 3;
            int o2 = indices[ti + 2] * 3;
            var w0 = Vector3.Transform(new Vector3(positions[o0], positions[o0 + 1], positions[o0 + 2]), world);
            var w1 = Vector3.Transform(new Vector3(positions[o1], positions[o1 + 1], positions[o1 + 2]), world);
            var w2 = Vector3.Transform(new Vector3(positions[o2], positions[o2 + 1], positions[o2 + 2]), world);
            dst.AddTriangleUnchecked(w0, w1, w2);
        }
    }

    private static void AppendBoxOcclusionTriangles(
        in Scene3DBoxColliderData box,
        Scene3DDepthOcclusionTriangleBuffer dst)
    {
        Vector3 c = box.LocalCenter;
        Vector3 h = box.LocalHalfExtents;
        var m = box.WorldMatrix;

        var v000 = Vector3.Transform(new Vector3(c.X - h.X, c.Y - h.Y, c.Z - h.Z), m);
        var v100 = Vector3.Transform(new Vector3(c.X + h.X, c.Y - h.Y, c.Z - h.Z), m);
        var v110 = Vector3.Transform(new Vector3(c.X + h.X, c.Y + h.Y, c.Z - h.Z), m);
        var v010 = Vector3.Transform(new Vector3(c.X - h.X, c.Y + h.Y, c.Z - h.Z), m);
        var v001 = Vector3.Transform(new Vector3(c.X - h.X, c.Y - h.Y, c.Z + h.Z), m);
        var v101 = Vector3.Transform(new Vector3(c.X + h.X, c.Y - h.Y, c.Z + h.Z), m);
        var v111 = Vector3.Transform(new Vector3(c.X + h.X, c.Y + h.Y, c.Z + h.Z), m);
        var v011 = Vector3.Transform(new Vector3(c.X - h.X, c.Y + h.Y, c.Z + h.Z), m);

        dst.EnsureAdditionalFloats(12 * 9);
        // -Z, +Z
        dst.AddTriangleUnchecked(v000, v010, v110);
        dst.AddTriangleUnchecked(v000, v110, v100);
        dst.AddTriangleUnchecked(v001, v101, v111);
        dst.AddTriangleUnchecked(v001, v111, v011);
        // -X, +X
        dst.AddTriangleUnchecked(v000, v001, v011);
        dst.AddTriangleUnchecked(v000, v011, v010);
        dst.AddTriangleUnchecked(v100, v110, v111);
        dst.AddTriangleUnchecked(v100, v111, v101);
        // -Y, +Y
        dst.AddTriangleUnchecked(v000, v100, v101);
        dst.AddTriangleUnchecked(v000, v101, v001);
        dst.AddTriangleUnchecked(v010, v011, v111);
        dst.AddTriangleUnchecked(v010, v111, v110);
    }

    private static void AppendSphereOcclusionTriangles(
        in Scene3DSphereColliderData sphere,
        Scene3DDepthOcclusionTriangleBuffer dst)
    {
        const int rings = 6;
        const int segs = 12;
        Vector3 c = sphere.LocalCenter;
        float r = sphere.LocalRadius;
        var m = sphere.WorldMatrix;

        dst.EnsureAdditionalFloats(rings * segs * 2 * 9);
        for (int lat = 0; lat < rings; lat++)
        {
            float phi0 = -MathF.PI * 0.5f + (float)lat / rings * MathF.PI;
            float phi1 = -MathF.PI * 0.5f + (float)(lat + 1) / rings * MathF.PI;
            float cp0 = MathF.Cos(phi0), sp0 = MathF.Sin(phi0);
            float cp1 = MathF.Cos(phi1), sp1 = MathF.Sin(phi1);

            for (int lon = 0; lon < segs; lon++)
            {
                float t0 = (float)lon / segs * (MathF.PI * 2f);
                float t1 = (float)(lon + 1) / segs * (MathF.PI * 2f);
                float ct0 = MathF.Cos(t0), st0 = MathF.Sin(t0);
                float ct1 = MathF.Cos(t1), st1 = MathF.Sin(t1);

                var p00 = Vector3.Transform(c + new Vector3(cp0 * st0, sp0, cp0 * ct0) * r, m);
                var p10 = Vector3.Transform(c + new Vector3(cp0 * st1, sp0, cp0 * ct1) * r, m);
                var p01 = Vector3.Transform(c + new Vector3(cp1 * st0, sp1, cp1 * ct0) * r, m);
                var p11 = Vector3.Transform(c + new Vector3(cp1 * st1, sp1, cp1 * ct1) * r, m);

                if (lat > 0) dst.AddTriangleUnchecked(p00, p10, p11);
                if (lat < rings - 1) dst.AddTriangleUnchecked(p00, p11, p01);
            }
        }
    }

    private static void AppendCapsuleOcclusionTriangles(
        in Scene3DCapsuleColliderData cap,
        Scene3DDepthOcclusionTriangleBuffer dst)
    {
        const int hemiRings = 3;
        const int segs = 10;
        float r = cap.LocalRadius;
        Vector3 localP0 = cap.LocalP0;
        Vector3 localP1 = cap.LocalP1;
        var m = cap.WorldMatrix;

        Vector3 axis;
        Vector3 uAxis;
        Vector3 vAxis;
        switch (cap.Direction)
        {
            case 0:
                axis = Vector3.UnitX; uAxis = Vector3.UnitY; vAxis = Vector3.UnitZ;
                break;
            case 2:
                axis = Vector3.UnitZ; uAxis = Vector3.UnitX; vAxis = Vector3.UnitY;
                break;
            default:
                axis = Vector3.UnitY; uAxis = Vector3.UnitX; vAxis = Vector3.UnitZ;
                break;
        }

        int totalRings = hemiRings * 2 + 1;
        dst.EnsureAdditionalFloats(totalRings * segs * 2 * 9);

        Vector3 RingPoint(int ringIndex, int segIndex)
        {
            float theta = (float)segIndex / segs * (MathF.PI * 2f);
            float ct = MathF.Cos(theta);
            float st = MathF.Sin(theta);
            float phi;
            Vector3 center;
            if (ringIndex <= hemiRings)
            {
                phi = -MathF.PI * 0.5f + (float)ringIndex / hemiRings * (MathF.PI * 0.5f);
                center = localP0;
            }
            else
            {
                phi = (float)(ringIndex - hemiRings - 1) / hemiRings * (MathF.PI * 0.5f);
                center = localP1;
            }
            float cp = MathF.Cos(phi);
            float sp = MathF.Sin(phi);
            var local = center + (uAxis * (cp * ct) + vAxis * (cp * st) + axis * sp) * r;
            return Vector3.Transform(local, m);
        }

        for (int ring = 0; ring < totalRings; ring++)
        {
            for (int seg = 0; seg < segs; seg++)
            {
                int nextSeg = (seg + 1) % segs;
                var a0 = RingPoint(ring, seg);
                var a1 = RingPoint(ring, nextSeg);
                var b0 = RingPoint(ring + 1, seg);
                var b1 = RingPoint(ring + 1, nextSeg);
                if (ring > 0) dst.AddTriangleUnchecked(a0, a1, b1);
                if (ring < totalRings - 1) dst.AddTriangleUnchecked(a0, b1, b0);
            }
        }
    }

    private static void AppendTerrainOcclusionTriangles(
        Scene3DColliderIndex source,
        int payloadIndex,
        Scene3DDepthOcclusionTriangleBuffer dst,
        bool hasRegion,
        Vector3 rMin,
        Vector3 rMax)
    {
        ref readonly var inst = ref source._terrainInstances![payloadIndex];
        var terrain = source._terrainAssets![inst.TerrainAssetIndex];
        int cellsX = terrain.Width - 1;
        int cellsZ = terrain.Height - 1;
        if (cellsX <= 0 || cellsZ <= 0)
        {
            return;
        }

        int gxStart = 0;
        int gxEnd = cellsX;
        int gzStart = 0;
        int gzEnd = cellsZ;

        if (hasRegion)
        {
            var inv = inst.InvWorldMatrix;
            float lMinX = float.PositiveInfinity, lMaxX = float.NegativeInfinity;
            float lMinZ = float.PositiveInfinity, lMaxZ = float.NegativeInfinity;
            for (int c = 0; c < 8; c++)
            {
                var corner = new Vector3(
                    (c & 1) != 0 ? rMax.X : rMin.X,
                    (c & 2) != 0 ? rMax.Y : rMin.Y,
                    (c & 4) != 0 ? rMax.Z : rMin.Z);
                var lp = Vector3.Transform(corner, inv);
                if (lp.X < lMinX) lMinX = lp.X;
                if (lp.X > lMaxX) lMaxX = lp.X;
                if (lp.Z < lMinZ) lMinZ = lp.Z;
                if (lp.Z > lMaxZ) lMaxZ = lp.Z;
            }

            // Local terrain X runs along [-cellsX * ScaleX, 0]
            gxStart = Math.Clamp((int)MathF.Floor(-lMaxX / terrain.ScaleX), 0, cellsX);
            gxEnd = Math.Clamp((int)MathF.Ceiling(-lMinX / terrain.ScaleX), 0, cellsX);
            gzStart = Math.Clamp((int)MathF.Floor(lMinZ / terrain.ScaleZ), 0, cellsZ);
            gzEnd = Math.Clamp((int)MathF.Ceiling(lMaxZ / terrain.ScaleZ), 0, cellsZ);
            if (gxStart >= gxEnd || gzStart >= gzEnd)
            {
                return;
            }
        }

        int spanX = gxEnd - gxStart;
        int spanZ = gzEnd - gzStart;
        dst.EnsureAdditionalFloats(spanX * spanZ * 2 * 9);

        var world = inst.WorldMatrix;
        float sx = terrain.ScaleX;
        float sz = terrain.ScaleZ;
        bool hasHoles = terrain.HasHoles;

        for (int gz = gzStart; gz < gzEnd; gz++)
        {
            float z0 = gz * sz;
            float z1 = (gz + 1) * sz;
            for (int gx = gxStart; gx < gxEnd; gx++)
            {
                if (hasHoles && terrain.IsCellHole(gx, gz))
                {
                    continue;
                }

                float x0 = -gx * sx;
                float x1 = -(gx + 1) * sx;
                var p00 = Vector3.Transform(new Vector3(x0, terrain.GetGridHeight(gx, gz), z0), world);
                var p10 = Vector3.Transform(new Vector3(x1, terrain.GetGridHeight(gx + 1, gz), z0), world);
                var p01 = Vector3.Transform(new Vector3(x0, terrain.GetGridHeight(gx, gz + 1), z1), world);
                var p11 = Vector3.Transform(new Vector3(x1, terrain.GetGridHeight(gx + 1, gz + 1), z1), world);

                dst.AddTriangleUnchecked(p00, p10, p11);
                dst.AddTriangleUnchecked(p00, p11, p01);
            }
        }
    }

    private static CompactMeshColliderBvh? TryBuildMeshBvhForUniqueMesh(
        int meshIndex,
        IReadOnlyList<Scene3DUniqueMesh> uniqueMeshes,
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluderMeshes,
        Func<Scene3DUniqueMesh, Mesh?>? resolveMesh = null)
    {
        if (occluderMeshes != null && occluderMeshes.TryGetValue(meshIndex, out var occ) && occ.IsValid)
        {
            return CompactMeshColliderBvh.BuildFromOccluderMesh(occ);
        }

        if ((uint)meshIndex >= (uint)uniqueMeshes.Count)
            return null;

        var uMesh = uniqueMeshes[meshIndex];
        if (uMesh.ColliderGeometry != null)
            return CompactMeshColliderBvh.BuildFromUnityColliderMesh(uMesh.ColliderGeometry);

        if (uMesh.PreparedGeometry is { IsValid: true } prepared)
        {
            if (prepared.OccluderMesh is { IsValid: true } prepOcc)
                return CompactMeshColliderBvh.BuildFromOccluderMesh(prepOcc);
            return CompactMeshColliderBvh.BuildFromRightHandedTriangles(
                prepared.InterleavedPosNormUv,
                prepared.Indices,
                Scene3DMeshGeometryPayload.VertexFloatStride);
        }

        var srcMesh = uMesh.SourceMesh ?? resolveMesh?.Invoke(uMesh);
        if (srcMesh != null)
        {
            Scene3DOccluderMesh? occluder = null;
            // Serialize EnsureProcessed / vertex read / ReleaseProcessedData per Mesh instance
            // to prevent concurrent calls from clearing arrays mid-read.
            lock (srcMesh)
            {
                bool wasProcessed = srcMesh.IsDataProcessed;
                try
                {
                    if (!wasProcessed && srcMesh.assetsFile != null)
                    {
                        srcMesh.EnsureProcessed();
                    }

                    occluder = Scene3DOccluderMesh.FromUnityMesh(srcMesh, uMesh.FirstSubMesh, uMesh.SubMeshCount);
                }
                finally
                {
                    if (!wasProcessed && srcMesh.IsDataProcessed && srcMesh.CanReleaseProcessedData)
                    {
                        srcMesh.ReleaseProcessedData();
                    }
                }
            }

            if (occluder is { IsValid: true })
            {
                return CompactMeshColliderBvh.BuildFromOccluderMesh(occluder);
            }
        }

        return null;
    }

    private static void ResolveColliderLocalBounds(
        Scene3DRenderItem item,
        IReadOnlyList<Scene3DUniqueMesh> uniqueMeshes,
        ColliderMeshGeometry? geom,
        out Vector3 localMin,
        out Vector3 localMax)
    {
        if ((uint)item.MeshIndex < (uint)uniqueMeshes.Count)
        {
            var um = uniqueMeshes[item.MeshIndex];
            if ((um.LocalMax - um.LocalMin).LengthSquared() > 1e-10f)
            {
                localMin = um.LocalMin;
                localMax = um.LocalMax;
                return;
            }
        }

        if (geom != null && geom.Positions.Length > 0)
        {
            Scene3DSceneBuilder.ComputeLocalBoundsFromPoints(geom.Positions, out localMin, out localMax);
            return;
        }

        if (Matrix4x4.Invert(item.WorldMatrix, out var inv))
        {
            Scene3DSceneBuilder.TransformAabb(item.WorldMin, item.WorldMax, inv, out localMin, out localMax);
            return;
        }

        localMin = new Vector3(-0.5f);
        localMax = new Vector3(0.5f);
    }

    private void BuildBroadPhaseLbvh(int leafSize)
    {
        int count = _colliderCount;
        var minX = _minX!; var minY = _minY!; var minZ = _minZ!;
        var maxX = _maxX!; var maxY = _maxY!; var maxZ = _maxZ!;

        int[] ordered = Scene3DMemoryLessPool.Rent<int>(count);
        uint[] mortonCodes = Scene3DMemoryLessPool.Rent<uint>(count);
        uint[] scratchCodes = Scene3DMemoryLessPool.Rent<uint>(count);
        int[] scratchSlots = Scene3DMemoryLessPool.Rent<int>(count);
        try
        {
            float cMinX = float.PositiveInfinity, cMinY = float.PositiveInfinity, cMinZ = float.PositiveInfinity;
            float cMaxX = float.NegativeInfinity, cMaxY = float.NegativeInfinity, cMaxZ = float.NegativeInfinity;

            for (int i = 0; i < count; i++)
            {
                float cx = (minX[i] + maxX[i]) * 0.5f;
                float cy = (minY[i] + maxY[i]) * 0.5f;
                float cz = (minZ[i] + maxZ[i]) * 0.5f;
                if (cx < cMinX) cMinX = cx;
                if (cy < cMinY) cMinY = cy;
                if (cz < cMinZ) cMinZ = cz;
                if (cx > cMaxX) cMaxX = cx;
                if (cy > cMaxY) cMaxY = cy;
                if (cz > cMaxZ) cMaxZ = cz;
            }

            float extX = cMaxX - cMinX;
            float extY = cMaxY - cMinY;
            float extZ = cMaxZ - cMinZ;
            float invX = extX > 1e-6f ? 1023f / extX : 0f;
            float invY = extY > 1e-6f ? 1023f / extY : 0f;
            float invZ = extZ > 1e-6f ? 1023f / extZ : 0f;

            for (int i = 0; i < count; i++)
            {
                float cx = (minX[i] + maxX[i]) * 0.5f;
                float cy = (minY[i] + maxY[i]) * 0.5f;
                float cz = (minZ[i] + maxZ[i]) * 0.5f;
                uint qx = (uint)Math.Clamp((int)((cx - cMinX) * invX), 0, 1023);
                uint qy = (uint)Math.Clamp((int)((cy - cMinY) * invY), 0, 1023);
                uint qz = (uint)Math.Clamp((int)((cz - cMinZ) * invZ), 0, 1023);
                mortonCodes[i] = EncodeMorton30(qx, qy, qz);
                ordered[i] = i;
            }

            RadixSortMorton30(mortonCodes, ordered, scratchCodes, scratchSlots, count);

            _orderedSlots = ordered;
            ordered = null!;

            int maxNodes = Math.Max(4, (count / Math.Max(1, leafSize)) * 2 + 64);
            _nodes = Scene3DMemoryLessPool.Rent<Scene3DLbvhNode>(maxNodes);
            _nodeCount = 0;
            BuildBroadPhaseNodeRecursive(mortonCodes, 0, count, leafSize);
        }
        finally
        {
            if (ordered != null) Scene3DMemoryLessPool.Return(ordered);
            Scene3DMemoryLessPool.Return(mortonCodes);
            Scene3DMemoryLessPool.Return(scratchCodes);
            Scene3DMemoryLessPool.Return(scratchSlots);
        }
    }

    private int BuildBroadPhaseNodeRecursive(uint[] mortonCodes, int first, int count, int leafSize)
    {
        int nodeIdx = _nodeCount++;
        if (nodeIdx >= _nodes!.Length)
        {
            var grown = Scene3DMemoryLessPool.Rent<Scene3DLbvhNode>(_nodes.Length * 2);
            Array.Copy(_nodes, 0, grown, 0, nodeIdx);
            Scene3DMemoryLessPool.Return(_nodes);
            _nodes = grown;
        }

        if (count <= leafSize)
        {
            var minX = _minX!; var minY = _minY!; var minZ = _minZ!;
            var maxX = _maxX!; var maxY = _maxY!; var maxZ = _maxZ!;
            var ordered = _orderedSlots!;
            float mnX = float.PositiveInfinity, mnY = float.PositiveInfinity, mnZ = float.PositiveInfinity;
            float mxX = float.NegativeInfinity, mxY = float.NegativeInfinity, mxZ = float.NegativeInfinity;
            int end = first + count;
            for (int i = first; i < end; i++)
            {
                int slot = ordered[i];
                if (minX[slot] < mnX) mnX = minX[slot];
                if (minY[slot] < mnY) mnY = minY[slot];
                if (minZ[slot] < mnZ) mnZ = minZ[slot];
                if (maxX[slot] > mxX) mxX = maxX[slot];
                if (maxY[slot] > mxY) mxY = maxY[slot];
                if (maxZ[slot] > mxZ) mxZ = maxZ[slot];
            }
            _nodes[nodeIdx] = new Scene3DLbvhNode
            {
                MinX = mnX, MinY = mnY, MinZ = mnZ,
                MaxX = mxX, MaxY = mxY, MaxZ = mxZ,
                FirstOrRight = first,
                Count = count
            };
            return nodeIdx;
        }

        int split = FindMortonSplit(mortonCodes, first, first + count - 1);
        int leftIdx = BuildBroadPhaseNodeRecursive(mortonCodes, first, split - first, leafSize);
        int rightIdx = BuildBroadPhaseNodeRecursive(mortonCodes, split, first + count - split, leafSize);

        ref readonly var left = ref _nodes[leftIdx];
        ref readonly var right = ref _nodes[rightIdx];
        _nodes[nodeIdx] = new Scene3DLbvhNode
        {
            MinX = left.MinX < right.MinX ? left.MinX : right.MinX,
            MinY = left.MinY < right.MinY ? left.MinY : right.MinY,
            MinZ = left.MinZ < right.MinZ ? left.MinZ : right.MinZ,
            MaxX = left.MaxX > right.MaxX ? left.MaxX : right.MaxX,
            MaxY = left.MaxY > right.MaxY ? left.MaxY : right.MaxY,
            MaxZ = left.MaxZ > right.MaxZ ? left.MaxZ : right.MaxZ,
            FirstOrRight = rightIdx,
            Count = 0
        };
        return nodeIdx;
    }

    /// <summary>
    /// Zero-allocation AABB broad-phase query into caller-owned <paramref name="results"/> span.
    /// </summary>
    public int QueryAabb(Vector3 min, Vector3 max, Span<int> results, ColliderQueryFilter filter)
    {
        if (results.IsEmpty) return 0;
        using var read = AcquireRead(filter.IncludeVisualFallback || filter.OnlyVisualFallback);
        if (!read.IsAcquired) return 0;

        int written = QueryLocalAabb(min, max, results, filter);
        if (read.Overlay is { } overlay && written < results.Length)
        {
            int overlayWritten = overlay.QueryLocalAabb(min, max, results.Slice(written), filter);
            for (int i = 0; i < overlayWritten; i++)
                results[written + i] += _colliderCount;
            written += overlayWritten;
        }
        return written;
    }

    private int QueryLocalAabb(Vector3 min, Vector3 max, Span<int> results, ColliderQueryFilter filter)
    {
        int written = 0;
        bool queryPrimary = _nodeCount > 0 && (!filter.OnlyVisualFallback || _hasVisualFallbackEntries);
        if (queryPrimary)
        {
            var nodes = _nodes!;
            var ordered = _orderedSlots!;
            var minX = _minX!; var minY = _minY!; var minZ = _minZ!;
            var maxX = _maxX!; var maxY = _maxY!; var maxZ = _maxZ!;
            var flags = _flags!; var layers = _layers!;

            Span<int> stack = stackalloc int[128];
            int[]? pooledStack = null;
            int sp = 0;
            stack[sp++] = 0;

            try
            {
                while (sp > 0)
                {
                    int nodeIdx = stack[--sp];
                    ref readonly var node = ref nodes[nodeIdx];
                    if (node.MaxX < min.X || node.MinX > max.X
                        || node.MaxY < min.Y || node.MinY > max.Y
                        || node.MaxZ < min.Z || node.MinZ > max.Z)
                    {
                        continue;
                    }

                    if (node.Count > 0)
                    {
                        int end = node.FirstOrRight + node.Count;
                        for (int i = node.FirstOrRight; i < end; i++)
                        {
                            int slot = ordered[i];
                            if (maxX[slot] < min.X || minX[slot] > max.X
                                || maxY[slot] < min.Y || minY[slot] > max.Y
                                || maxZ[slot] < min.Z || minZ[slot] > max.Z)
                            {
                                continue;
                            }
                            if (!filter.Matches((Scene3DColliderFlags)flags[slot], layers[slot]))
                            {
                                continue;
                            }
                            results[written++] = slot;
                            if (written >= results.Length) return written;
                        }
                    }
                    else
                    {
                        if (sp + 2 > stack.Length)
                        {
                            pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                            stack = pooledStack;
                        }
                        stack[sp++] = node.FirstOrRight;
                        stack[sp++] = nodeIdx + 1;
                    }
                }
            }
            finally
            {
                if (pooledStack != null)
                {
                    ArrayPool<int>.Shared.Return(pooledStack, clearArray: false);
                }
            }
        }

        return written;
    }

    /// <summary>
    /// Zero-allocation O(1) direct terrain heightfield lookup at world XZ without mesh tessellation.
    /// </summary>
    public bool SampleTerrainHeight(
        Vector3 worldPos,
        out float terrainY,
        out Vector3 terrainNormal,
        ColliderQueryFilter filter)
    {
        using var read = AcquireRead(filter.IncludeVisualFallback || filter.OnlyVisualFallback);
        if (!read.IsAcquired)
        {
            terrainY = float.NegativeInfinity;
            terrainNormal = Vector3.UnitY;
            return false;
        }
        return SampleTerrainHeightCore(worldPos, out terrainY, out terrainNormal, filter, read.Overlay);
    }

    private bool SampleTerrainHeightCore(Vector3 worldPos, out float terrainY, out Vector3 terrainNormal,
        ColliderQueryFilter filter, Scene3DColliderIndex? overlay)
    {
        terrainY = float.NegativeInfinity;
        terrainNormal = Vector3.UnitY;

        bool hit = false;
        float bestY = float.NegativeInfinity;
        Vector3 bestNormal = Vector3.UnitY;

        bool queryPrimary = _terrainInstanceCount > 0
            && _terrainSlots != null
            && _terrainInstances != null
            && _terrainAssets != null
            && (!filter.OnlyVisualFallback || _hasVisualFallbackEntries);
        if (queryPrimary)
        {
            var terrainSlots = _terrainSlots!;
            for (int t = 0; t < _terrainInstanceCount; t++)
            {
                int i = terrainSlots[t];
                if (!filter.Matches((Scene3DColliderFlags)_flags![i], _layers![i]))
                    continue;
                if (worldPos.X < _minX![i] || worldPos.X > _maxX![i] || worldPos.Z < _minZ![i] || worldPos.Z > _maxZ![i])
                    continue;

                ref readonly var inst = ref _terrainInstances![_payloadIndices![i]];
                var asset = _terrainAssets![inst.TerrainAssetIndex];
                var localPos = Vector3.Transform(worldPos, inst.InvWorldMatrix);
                if (asset.TrySampleLocalHeight(localPos.X, localPos.Z, out float localY, out var localN))
                {
                    var worldPt = Vector3.Transform(new Vector3(localPos.X, localY, localPos.Z), inst.WorldMatrix);
                    if (worldPt.Y > bestY)
                    {
                        bestY = worldPt.Y;
                        bestNormal = TransformNormalInverseTranspose(localN, in inst.InvWorldMatrix);
                        hit = true;
                    }
                }
            }
        }

        if (overlay != null && overlay.SampleTerrainHeightCore(worldPos, out float visY, out var visN, filter, null) && visY > bestY)
        {
            bestY = visY;
            bestNormal = visN;
            hit = true;
        }

        if (hit)
        {
            terrainY = bestY;
            terrainNormal = bestNormal;
        }
        return hit;
    }

    /// <summary>
    /// Zero-allocation exact raycast against all 5 collider types (Box, Sphere, Capsule, Mesh, Terrain).
    /// </summary>
    public bool Raycast(
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out ColliderRaycastHit hit,
        ColliderQueryFilter filter)
    {
        hit = default;
        if (maxDistance <= 0f) return false;
        using var read = AcquireRead(filter.IncludeVisualFallback || filter.OnlyVisualFallback);
        return read.IsAcquired && RaycastCore(origin, direction, maxDistance, out hit, filter, read.Overlay);
    }

    private bool RaycastCore(Vector3 origin, Vector3 direction, float maxDistance, out ColliderRaycastHit hit,
        ColliderQueryFilter filter, Scene3DColliderIndex? overlay)
    {
        hit = default;
        bool hasPrimary = _nodeCount > 0 && (!filter.OnlyVisualFallback || _hasVisualFallbackEntries);
        if (!hasPrimary && (overlay == null || overlay._nodeCount <= 0))
            return false;

        float dirLenSq = direction.LengthSquared();
        if (!float.IsFinite(dirLenSq) || dirLenSq < 1e-12f)
            return false;

        var dir = direction / MathF.Sqrt(dirLenSq);
        float invDirX = MathF.Abs(dir.X) > 1e-8f ? 1f / dir.X : float.PositiveInfinity;
        float invDirY = MathF.Abs(dir.Y) > 1e-8f ? 1f / dir.Y : float.PositiveInfinity;
        float invDirZ = MathF.Abs(dir.Z) > 1e-8f ? 1f / dir.Z : float.PositiveInfinity;

        bool hitAny = false;
        float bestDist = maxDistance;
        Vector3 bestPoint = default;
        Vector3 bestNormal = Vector3.UnitY;
        int bestIdx = -1;
        Scene3DColliderShapeType bestShape = default;

        if (hasPrimary)
        {
            var nodes = _nodes!;
            var ordered = _orderedSlots!;
            var minX = _minX!; var minY = _minY!; var minZ = _minZ!;
            var maxX = _maxX!; var maxY = _maxY!; var maxZ = _maxZ!;
            var shapes = _shapeTypes!; var flags = _flags!; var layers = _layers!;
            var payloads = _payloadIndices!;

            Span<int> stack = stackalloc int[128];
            int[]? pooledStack = null;
            int sp = 0;
            stack[sp++] = 0;

            try
            {
                while (sp > 0)
                {
                    int nodeIdx = stack[--sp];
                    ref readonly var node = ref nodes[nodeIdx];
                    if (!RayIntersectsAabbFast(
                        origin, invDirX, invDirY, invDirZ,
                        node.MinX, node.MinY, node.MinZ, node.MaxX, node.MaxY, node.MaxZ,
                        bestDist, out _))
                    {
                        continue;
                    }

                    if (node.Count > 0)
                    {
                        int end = node.FirstOrRight + node.Count;
                        for (int i = node.FirstOrRight; i < end; i++)
                        {
                            int slot = ordered[i];
                            if (!filter.Matches((Scene3DColliderFlags)flags[slot], layers[slot]))
                                continue;

                            if (!RayIntersectsAabbFast(
                                origin, invDirX, invDirY, invDirZ,
                                minX[slot], minY[slot], minZ[slot], maxX[slot], maxY[slot], maxZ[slot],
                                bestDist, out _))
                            {
                                continue;
                            }

                            var shape = (Scene3DColliderShapeType)shapes[slot];
                            int payloadIdx = payloads[slot];
                            bool shapeHit = false;
                            float dist = bestDist;
                            Vector3 pt = default;
                            Vector3 nrm = Vector3.UnitY;

                            switch (shape)
                            {
                                case Scene3DColliderShapeType.Box:
                                    shapeHit = RaycastBox(origin, dir, bestDist, in _boxes![payloadIdx], out dist, out pt, out nrm);
                                    break;
                                case Scene3DColliderShapeType.Sphere:
                                    shapeHit = RaycastSphere(origin, dir, bestDist, in _spheres![payloadIdx], out dist, out pt, out nrm);
                                    break;
                                case Scene3DColliderShapeType.Capsule:
                                    shapeHit = RaycastCapsule(origin, dir, bestDist, in _capsules![payloadIdx], out dist, out pt, out nrm);
                                    break;
                                case Scene3DColliderShapeType.Mesh:
                                    shapeHit = RaycastMesh(origin, dir, bestDist, in _meshInstances![payloadIdx], out dist, out pt, out nrm);
                                    break;
                                case Scene3DColliderShapeType.Terrain:
                                    shapeHit = RaycastTerrain(origin, dir, bestDist, in _terrainInstances![payloadIdx], out dist, out pt, out nrm);
                                    break;
                            }

                            if (shapeHit && dist >= 0f && dist < bestDist)
                            {
                                bestDist = dist;
                                bestPoint = pt;
                                bestNormal = nrm;
                                bestIdx = slot;
                                bestShape = shape;
                                hitAny = true;
                            }
                        }
                    }
                    else
                    {
                        int leftIdx = nodeIdx + 1;
                        int rightIdx = node.FirstOrRight;
                        bool hitLeft = RayIntersectsAabbFast(
                            origin, invDirX, invDirY, invDirZ,
                            nodes[leftIdx].MinX, nodes[leftIdx].MinY, nodes[leftIdx].MinZ,
                            nodes[leftIdx].MaxX, nodes[leftIdx].MaxY, nodes[leftIdx].MaxZ,
                            bestDist, out float tLeft);
                        bool hitRight = RayIntersectsAabbFast(
                            origin, invDirX, invDirY, invDirZ,
                            nodes[rightIdx].MinX, nodes[rightIdx].MinY, nodes[rightIdx].MinZ,
                            nodes[rightIdx].MaxX, nodes[rightIdx].MaxY, nodes[rightIdx].MaxZ,
                            bestDist, out float tRight);

                        if (hitLeft && hitRight)
                        {
                            if (sp + 2 > stack.Length)
                            {
                                pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                                stack = pooledStack;
                            }
                            if (tLeft < tRight)
                            {
                                stack[sp++] = rightIdx;
                                stack[sp++] = leftIdx;
                            }
                            else
                            {
                                stack[sp++] = leftIdx;
                                stack[sp++] = rightIdx;
                            }
                        }
                        else if (hitLeft)
                        {
                            if (sp >= stack.Length)
                            {
                                pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                                stack = pooledStack;
                            }
                            stack[sp++] = leftIdx;
                        }
                        else if (hitRight)
                        {
                            if (sp >= stack.Length)
                            {
                                pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                                stack = pooledStack;
                            }
                            stack[sp++] = rightIdx;
                        }
                    }
                }
            }
            finally
            {
                if (pooledStack != null)
                {
                    ArrayPool<int>.Shared.Return(pooledStack, clearArray: false);
                }
            }
        }

        if (overlay != null && overlay.RaycastCore(origin, dir, bestDist, out var visHit, filter, null) && visHit.Distance < bestDist)
        {
            bestDist = visHit.Distance;
            bestPoint = visHit.Point;
            bestNormal = visHit.Normal;
            bestIdx = _colliderCount + visHit.ColliderIndex;
            bestShape = visHit.ShapeType;
            hitAny = true;
        }

        if (hitAny)
        {
            hit = new ColliderRaycastHit(bestDist, bestPoint, bestNormal, bestIdx, bestShape);
        }
        return hitAny;
    }

    /// <summary>
    /// Zero-allocation exact capsule overlap &amp; depenetration contact collector against all 5 collider types.
    /// Contacts are sorted deepest-first inside <paramref name="outContacts"/>.
    /// </summary>
    public int ComputeCapsuleContacts(
        Vector3 capsuleP0,
        Vector3 capsuleP1,
        float capsuleRadius,
        Span<ColliderContact> outContacts,
        ColliderQueryFilter filter)
    {
        if (outContacts.IsEmpty || capsuleRadius <= 0f)
            return 0;
        using var read = AcquireRead(filter.IncludeVisualFallback || filter.OnlyVisualFallback);
        if (!read.IsAcquired) return 0;

        int contactCount = 0;
        if (_nodeCount > 0 && (!filter.OnlyVisualFallback || _hasVisualFallbackEntries))
        {
            ComputeCapsuleContactsInto(capsuleP0, capsuleP1, capsuleRadius, outContacts, ref contactCount, filter, colliderIndexOffset: 0);
        }

        if (read.Overlay is { } overlay && overlay._nodeCount > 0)
        {
            overlay.ComputeCapsuleContactsInto(capsuleP0, capsuleP1, capsuleRadius, outContacts, ref contactCount, filter, colliderIndexOffset: _colliderCount);
        }

        return contactCount;
    }

    private void ComputeCapsuleContactsInto(
        Vector3 capsuleP0,
        Vector3 capsuleP1,
        float capsuleRadius,
        Span<ColliderContact> outContacts,
        ref int contactCount,
        ColliderQueryFilter filter,
        int colliderIndexOffset)
    {
        var pad = new Vector3(capsuleRadius + 1e-4f);
        var qMin = Vector3.Min(capsuleP0, capsuleP1) - pad;
        var qMax = Vector3.Max(capsuleP0, capsuleP1) + pad;

        var nodes = _nodes!;
        var ordered = _orderedSlots!;
        var minX = _minX!; var minY = _minY!; var minZ = _minZ!;
        var maxX = _maxX!; var maxY = _maxY!; var maxZ = _maxZ!;
        var shapes = _shapeTypes!; var flags = _flags!; var layers = _layers!;
        var payloads = _payloadIndices!;

        Span<int> stack = stackalloc int[128];
        int[]? pooledStack = null;
        int sp = 0;
        stack[sp++] = 0;

        try
        {
            while (sp > 0)
            {
                int nodeIdx = stack[--sp];
                ref readonly var node = ref nodes[nodeIdx];
                if (node.MaxX < qMin.X || node.MinX > qMax.X
                    || node.MaxY < qMin.Y || node.MinY > qMax.Y
                    || node.MaxZ < qMin.Z || node.MinZ > qMax.Z)
                {
                    continue;
                }

                if (node.Count > 0)
                {
                    int end = node.FirstOrRight + node.Count;
                    for (int i = node.FirstOrRight; i < end; i++)
                    {
                        int slot = ordered[i];
                        if (maxX[slot] < qMin.X || minX[slot] > qMax.X
                            || maxY[slot] < qMin.Y || minY[slot] > qMax.Y
                            || maxZ[slot] < qMin.Z || minZ[slot] > qMax.Z)
                        {
                            continue;
                        }
                        if (!filter.Matches((Scene3DColliderFlags)flags[slot], layers[slot]))
                        {
                            continue;
                        }

                        int effectiveSlot = slot + colliderIndexOffset;
                        var shape = (Scene3DColliderShapeType)shapes[slot];
                        int payloadIdx = payloads[slot];
                        switch (shape)
                        {
                            case Scene3DColliderShapeType.Box:
                                if (TestCapsuleBox(capsuleP0, capsuleP1, capsuleRadius, in _boxes![payloadIdx], out var bp, out var bn, out float bd))
                                {
                                    InsertContact(outContacts, ref contactCount, new ColliderContact(bp, bn, bd, effectiveSlot, Scene3DColliderShapeType.Box));
                                }
                                break;
                            case Scene3DColliderShapeType.Sphere:
                                if (TestCapsuleSphere(capsuleP0, capsuleP1, capsuleRadius, in _spheres![payloadIdx], out var spPt, out var spN, out float spD))
                                {
                                    InsertContact(outContacts, ref contactCount, new ColliderContact(spPt, spN, spD, effectiveSlot, Scene3DColliderShapeType.Sphere));
                                }
                                break;
                            case Scene3DColliderShapeType.Capsule:
                                if (TestCapsuleCapsule(capsuleP0, capsuleP1, capsuleRadius, in _capsules![payloadIdx], out var cpPt, out var cpN, out float cpD))
                                {
                                    InsertContact(outContacts, ref contactCount, new ColliderContact(cpPt, cpN, cpD, effectiveSlot, Scene3DColliderShapeType.Capsule));
                                }
                                break;
                            case Scene3DColliderShapeType.Mesh:
                            {
                                ref readonly var inst = ref _meshInstances![payloadIdx];
                                _meshBvhs![inst.BvhAssetIndex].CollectCapsuleContactsWorld(
                                    capsuleP0, capsuleP1, capsuleRadius,
                                    in inst.WorldMatrix, in inst.InvWorldMatrix,
                                    effectiveSlot, outContacts, ref contactCount);
                                break;
                            }
                            case Scene3DColliderShapeType.Terrain:
                                CollectCapsuleTerrainContacts(
                                    capsuleP0, capsuleP1, capsuleRadius,
                                    in _terrainInstances![payloadIdx],
                                    effectiveSlot, outContacts, ref contactCount);
                                break;
                        }
                    }
                }
                else
                {
                    if (sp + 2 > stack.Length)
                    {
                        pooledStack = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooledStack);
                        stack = pooledStack;
                    }
                    stack[sp++] = node.FirstOrRight;
                    stack[sp++] = nodeIdx + 1;
                }
            }
        }
        finally
        {
            if (pooledStack != null)
            {
                ArrayPool<int>.Shared.Return(pooledStack, clearArray: false);
            }
        }
    }

    // Narrow-phase Raycast Implementations (Zero-Allocation)

    private static bool RaycastBox(
        Vector3 worldOrigin,
        Vector3 worldDir,
        float maxDist,
        in Scene3DBoxColliderData box,
        out float hitDist,
        out Vector3 hitPoint,
        out Vector3 hitNormal)
    {
        hitDist = maxDist;
        hitPoint = default;
        hitNormal = Vector3.UnitY;

        var localOrigin = Vector3.Transform(worldOrigin, box.InvWorldMatrix) - box.LocalCenter;
        var localDirRaw = Vector3.TransformNormal(worldDir, box.InvWorldMatrix);
        float dirLenSq = localDirRaw.LengthSquared();
        if (dirLenSq < 1e-12f) return false;

        var h = box.LocalHalfExtents;
        float tMin = 0f;
        float tMax = maxDist;
        int hitAxis = -1;
        float hitSign = 1f;

        if (!SlabTestAxis(localOrigin.X, localDirRaw.X, -h.X, h.X, 0, ref tMin, ref tMax, ref hitAxis, ref hitSign)) return false;
        if (!SlabTestAxis(localOrigin.Y, localDirRaw.Y, -h.Y, h.Y, 1, ref tMin, ref tMax, ref hitAxis, ref hitSign)) return false;
        if (!SlabTestAxis(localOrigin.Z, localDirRaw.Z, -h.Z, h.Z, 2, ref tMin, ref tMax, ref hitAxis, ref hitSign)) return false;

        if (tMin < 0f || tMin >= maxDist) return false;

        var localNormal = hitAxis switch
        {
            0 => new Vector3(hitSign, 0f, 0f),
            1 => new Vector3(0f, hitSign, 0f),
            2 => new Vector3(0f, 0f, hitSign),
            _ => -Vector3.Normalize(localDirRaw)
        };

        var worldNormal = TransformNormalInverseTranspose(localNormal, in box.InvWorldMatrix);
        hitDist = tMin;
        hitPoint = worldOrigin + worldDir * tMin;
        hitNormal = worldNormal;
        return true;
    }

    private static bool RaycastSphere(
        Vector3 worldOrigin,
        Vector3 worldDir,
        float maxDist,
        in Scene3DSphereColliderData sphere,
        out float hitDist,
        out Vector3 hitPoint,
        out Vector3 hitNormal)
    {
        hitDist = maxDist;
        hitPoint = default;
        hitNormal = Vector3.UnitY;

        var localOrigin = Vector3.Transform(worldOrigin, sphere.InvWorldMatrix) - sphere.LocalCenter;
        var localDir = Vector3.TransformNormal(worldDir, sphere.InvWorldMatrix);
        float a = localDir.LengthSquared();
        if (a < 1e-12f) return false;

        float b = Vector3.Dot(localOrigin, localDir);
        float c = localOrigin.LengthSquared() - sphere.LocalRadius * sphere.LocalRadius;
        float disc = b * b - a * c;
        if (disc < 0f) return false;

        float sqrtD = MathF.Sqrt(disc);
        float t = (-b - sqrtD) / a;
        if (t < 0f)
        {
            t = (-b + sqrtD) / a;
            if (t < 0f) return false;
        }
        if (t >= maxDist) return false;

        var localHit = localOrigin + localDir * t;
        var localN = localHit.LengthSquared() > 1e-12f ? Vector3.Normalize(localHit) : Vector3.UnitY;
        hitDist = t;
        hitPoint = worldOrigin + worldDir * t;
        hitNormal = TransformNormalInverseTranspose(localN, in sphere.InvWorldMatrix);
        return true;
    }

    private static bool RaycastCapsule(
        Vector3 worldOrigin,
        Vector3 worldDir,
        float maxDist,
        in Scene3DCapsuleColliderData cap,
        out float hitDist,
        out Vector3 hitPoint,
        out Vector3 hitNormal)
    {
        hitDist = maxDist;
        hitPoint = default;
        hitNormal = Vector3.UnitY;

        var ro = Vector3.Transform(worldOrigin, cap.InvWorldMatrix);
        var rd = Vector3.TransformNormal(worldDir, cap.InvWorldMatrix);
        float rdLenSq = rd.LengthSquared();
        if (rdLenSq < 1e-12f) return false;

        var pa = cap.LocalP0;
        var pb = cap.LocalP1;
        float r = cap.LocalRadius;
        var ba = pb - pa;
        float baba = Vector3.Dot(ba, ba);

        float bestT = maxDist;
        Vector3 bestLocalN = Vector3.UnitY;
        bool hit = false;

        if (baba > 1e-8f)
        {
            var oa = ro - pa;
            float bard = Vector3.Dot(ba, rd);
            float baoa = Vector3.Dot(ba, oa);
            float rdoa = Vector3.Dot(rd, oa);
            float oaoa = Vector3.Dot(oa, oa);

            float a = baba * rdLenSq - bard * bard;
            float b = baba * rdoa - baoa * bard;
            float c = baba * oaoa - baoa * baoa - r * r * baba;
            float h = b * b - a * c;
            if (h >= 0f && a > 1e-12f)
            {
                float t = (-b - MathF.Sqrt(h)) / a;
                float y = baoa + t * bard;
                if (t >= 0f && t < bestT && y >= 0f && y <= baba)
                {
                    bestT = t;
                    var pHit = ro + rd * t;
                    var axisPt = pa + ba * (y / baba);
                    bestLocalN = Vector3.Normalize(pHit - axisPt);
                    hit = true;
                }
            }
        }

        // Test both spherical endcaps
        TestLocalSphereRay(ro, rd, pa, r, ref bestT, ref bestLocalN, ref hit);
        if (baba > 1e-8f)
        {
            TestLocalSphereRay(ro, rd, pb, r, ref bestT, ref bestLocalN, ref hit);
        }

        if (!hit) return false;
        hitDist = bestT;
        hitPoint = worldOrigin + worldDir * bestT;
        hitNormal = TransformNormalInverseTranspose(bestLocalN, in cap.InvWorldMatrix);
        return true;
    }

    private static void TestLocalSphereRay(
        Vector3 ro, Vector3 rd, Vector3 center, float r,
        ref float bestT, ref Vector3 bestN, ref bool hit)
    {
        var oc = ro - center;
        float a = rd.LengthSquared();
        float b = Vector3.Dot(oc, rd);
        float c = oc.LengthSquared() - r * r;
        float disc = b * b - a * c;
        if (disc < 0f) return;
        float t = (-b - MathF.Sqrt(disc)) / a;
        if (t >= 0f && t < bestT)
        {
            bestT = t;
            var p = ro + rd * t - center;
            bestN = p.LengthSquared() > 1e-12f ? Vector3.Normalize(p) : Vector3.UnitY;
            hit = true;
        }
    }

    private bool RaycastMesh(
        Vector3 worldOrigin,
        Vector3 worldDir,
        float maxDist,
        in Scene3DMeshColliderInstanceData inst,
        out float hitDist,
        out Vector3 hitPoint,
        out Vector3 hitNormal)
    {
        hitDist = maxDist;
        hitPoint = default;
        hitNormal = Vector3.UnitY;

        var localOrigin = Vector3.Transform(worldOrigin, inst.InvWorldMatrix);
        var localDirRaw = Vector3.TransformNormal(worldDir, inst.InvWorldMatrix);
        float dirLenSq = localDirRaw.LengthSquared();
        if (dirLenSq < 1e-12f) return false;

        float dirLen = MathF.Sqrt(dirLenSq);
        var localDir = localDirRaw / dirLen;
        float localMaxDist = maxDist * dirLen;

        var bvh = _meshBvhs![inst.BvhAssetIndex];
        if (!bvh.RaycastLocal(localOrigin, localDir, localMaxDist, out float localT, out var localN))
            return false;

        float wDist = localT / dirLen;
        if (wDist < 0f || wDist >= maxDist) return false;

        hitDist = wDist;
        hitPoint = worldOrigin + worldDir * wDist;
        hitNormal = TransformNormalInverseTranspose(localN, in inst.InvWorldMatrix);
        return true;
    }

    private bool RaycastTerrain(
        Vector3 worldOrigin,
        Vector3 worldDir,
        float maxDist,
        in Scene3DTerrainColliderInstanceData inst,
        out float hitDist,
        out Vector3 hitPoint,
        out Vector3 hitNormal)
    {
        hitDist = maxDist;
        hitPoint = default;
        hitNormal = Vector3.UnitY;

        var asset = _terrainAssets![inst.TerrainAssetIndex];
        var localOrigin = Vector3.Transform(worldOrigin, inst.InvWorldMatrix);
        var localDirRaw = Vector3.TransformNormal(worldDir, inst.InvWorldMatrix);
        float dirLenSq = localDirRaw.LengthSquared();
        if (dirLenSq < 1e-12f) return false;

        float dirLen = MathF.Sqrt(dirLenSq);
        var localDir = localDirRaw / dirLen;
        float localMax = maxDist * dirLen;

        if (!Scene3DRayPicker.TryIntersectRayAabb(localOrigin, localDir, asset.LocalMin, asset.LocalMax, out float tEnter, out float tExit))
            return false;

        float tStart = MathF.Max(0f, tEnter);
        float tEnd = MathF.Min(localMax, tExit);
        if (tStart > tEnd) return false;

        // Fast vertical probe path (e.g. ground check rays) -> O(1)!
        float horizLen = MathF.Sqrt(localDir.X * localDir.X + localDir.Z * localDir.Z);
        if (horizLen < 1e-5f)
        {
            if (asset.TrySampleLocalHeight(localOrigin.X, localOrigin.Z, out float surfY, out var surfN)
                && MathF.Abs(localDir.Y) > 1e-6f)
            {
                float t = (surfY - localOrigin.Y) / localDir.Y;
                if (t >= 0f && t < localMax)
                {
                    hitDist = t / dirLen;
                    hitPoint = worldOrigin + worldDir * hitDist;
                    hitNormal = TransformNormalInverseTranspose(surfN, in inst.InvWorldMatrix);
                    return true;
                }
            }
            return false;
        }

        // Exact 2D DDA grid traversal through heightfield cells testing the 2 exact cell triangles per cell.
        int cellsX = asset.Width - 1;
        int cellsZ = asset.Height - 1;
        float invSx = 1f / asset.ScaleX;
        float invSz = 1f / asset.ScaleZ;

        var pStart = localOrigin + localDir * tStart;
        float gxFloat = -pStart.X * invSx;
        float gzFloat = pStart.Z * invSz;
        int gx = Math.Clamp((int)MathF.Floor(gxFloat), 0, cellsX - 1);
        int gz = Math.Clamp((int)MathF.Floor(gzFloat), 0, cellsZ - 1);

        float dGx = -localDir.X * invSx;
        float dGz = localDir.Z * invSz;
        int stepX = dGx >= 0f ? 1 : -1;
        int stepZ = dGz >= 0f ? 1 : -1;
        float tDeltaX = MathF.Abs(dGx) > 1e-8f ? MathF.Abs(1f / dGx) : float.PositiveInfinity;
        float tDeltaZ = MathF.Abs(dGz) > 1e-8f ? MathF.Abs(1f / dGz) : float.PositiveInfinity;

        float nextBoundaryX = stepX > 0 ? gx + 1 : gx;
        float nextBoundaryZ = stepZ > 0 ? gz + 1 : gz;
        float tMaxX = MathF.Abs(dGx) > 1e-8f ? tStart + (nextBoundaryX - gxFloat) / dGx : float.PositiveInfinity;
        float tMaxZ = MathF.Abs(dGz) > 1e-8f ? tStart + (nextBoundaryZ - gzFloat) / dGz : float.PositiveInfinity;

        int maxSteps = cellsX + cellsZ + 4;
        float tCur = tStart;
        for (int step = 0; step < maxSteps && tCur <= tEnd; step++)
        {
            if ((uint)gx < (uint)cellsX && (uint)gz < (uint)cellsZ && !asset.IsCellHole(gx, gz))
            {
                if (TestRayTerrainCell(localOrigin, localDir, asset, gx, gz, localMax, out float hitLocalT, out var hitLocalN))
                {
                    hitDist = hitLocalT / dirLen;
                    hitPoint = worldOrigin + worldDir * hitDist;
                    hitNormal = TransformNormalInverseTranspose(hitLocalN, in inst.InvWorldMatrix);
                    return true;
                }
            }

            if (tMaxX < tMaxZ)
            {
                tCur = tMaxX;
                tMaxX += tDeltaX;
                gx += stepX;
                if ((uint)gx >= (uint)cellsX) break;
            }
            else
            {
                tCur = tMaxZ;
                tMaxZ += tDeltaZ;
                gz += stepZ;
                if ((uint)gz >= (uint)cellsZ) break;
            }
        }

        return false;
    }

    private static int RegisterTerrainTreeColliders(
        Scene3DColliderIndexBuilder builder,
        TerrainData terrainData,
        in Matrix4x4 terrainWorldMatrix,
        int layer,
        bool isActive,
        bool terrainIsTrigger,
        Func<TerrainData, int, TerrainTreePrototype, IReadOnlyList<TerrainTreePrototypeCollider>?>? resolveTreePrototypeColliders,
        ref Dictionary<object, int>? treeColliderBvhCache,
        Vector3? cullMin,
        Vector3? cullMax,
        bool isVisualFallback)
    {
        var db = terrainData.m_DetailDatabase;
        var hm = terrainData.m_Heightmap;
        if (db == null || hm == null || !hm.HasValidHeightmap || db.m_TreeInstances.Count == 0 || db.m_TreePrototypes.Count == 0)
        {
            return 0;
        }

        int protoCount = db.m_TreePrototypes.Count;
        var protoShapes = new IReadOnlyList<TerrainTreePrototypeCollider>?[protoCount];
        var resolvedProto = new bool[protoCount];
        var size = hm.TerrainSize;
        var instances = db.m_TreeInstances;
        int added = 0;
        bool hasCull = cullMin.HasValue && cullMax.HasValue;
        Vector3 cMin = cullMin ?? Vector3.Zero;
        Vector3 cMax = cullMax ?? Vector3.Zero;

        for (int i = 0; i < instances.Count; i++)
        {
            var inst = instances[i];
            if ((uint)inst.index >= (uint)protoCount) continue;
            if (Scene3DTerrainFoliageBuilder.IsNormalizedPointInHole(hm, inst.position.X, inst.position.Z, 0f)) continue;

            if (!resolvedProto[inst.index])
            {
                resolvedProto[inst.index] = true;
                var proto = db.m_TreePrototypes[inst.index];
                if (resolveTreePrototypeColliders != null)
                {
                    protoShapes[inst.index] = resolveTreePrototypeColliders(terrainData, inst.index, proto);
                }
                else if (proto.prefab != null && !proto.prefab.IsNull && proto.prefab.TryGet(out var prefabGo) && prefabGo != null)
                {
                    protoShapes[inst.index] = Scene3DTerrainFoliageBuilder.ExtractPrototypeColliders(prefabGo);
                }
            }

            var shapes = protoShapes[inst.index];
            if (shapes == null || shapes.Count == 0) continue;

            float widthScale = float.IsFinite(inst.widthScale) && inst.widthScale > 0f ? inst.widthScale : 1f;
            float heightScale = float.IsFinite(inst.heightScale) && inst.heightScale > 0f ? inst.heightScale : 1f;
            float rotation = float.IsFinite(inst.rotation) ? inst.rotation : 0f;

            var localPos = new Vector3(-inst.position.X * size.X, inst.position.Y * size.Y, inst.position.Z * size.Z);
            var instanceLocal = Matrix4x4.CreateScale(widthScale, heightScale, widthScale)
                * Matrix4x4.CreateRotationY(-rotation)
                * Matrix4x4.CreateTranslation(localPos);
            var treeWorld = instanceLocal * terrainWorldMatrix;

            for (int s = 0; s < shapes.Count; s++)
            {
                var shape = shapes[s];
                var shapeWorld = shape.LocalTransform * treeWorld;
                bool isTrigger = terrainIsTrigger || shape.IsTrigger;
                switch (shape.Kind)
                {
                    case ColliderKind.Box:
                    {
                        var half = shape.LocalSize * 0.5f;
                        if (hasCull && !ShapeIntersectsCull(shape.LocalCenter - half, shape.LocalCenter + half, in shapeWorld, cMin, cMax))
                            continue;
                        builder.AddBoxCollider(shape.LocalCenter, half, in shapeWorld, layer, isActive, isTrigger, -1, isVisualFallback);
                        added++;
                        break;
                    }
                    case ColliderKind.Sphere:
                    {
                        var r = new Vector3(MathF.Abs(shape.LocalRadius));
                        if (hasCull && !ShapeIntersectsCull(shape.LocalCenter - r, shape.LocalCenter + r, in shapeWorld, cMin, cMax))
                            continue;
                        builder.AddSphereCollider(shape.LocalCenter, shape.LocalRadius, in shapeWorld, layer, isActive, isTrigger, -1, isVisualFallback);
                        added++;
                        break;
                    }
                    case ColliderKind.Capsule:
                    {
                        float halfCyl = MathF.Max(0f, shape.LocalHeight * 0.5f - shape.LocalRadius);
                        var axis = shape.Direction switch
                        {
                            0 => Vector3.UnitX,
                            2 => Vector3.UnitZ,
                            _ => Vector3.UnitY
                        };
                        var p0 = shape.LocalCenter - axis * halfCyl;
                        var p1 = shape.LocalCenter + axis * halfCyl;
                        var pad = new Vector3(MathF.Abs(shape.LocalRadius));
                        if (hasCull && !ShapeIntersectsCull(Vector3.Min(p0, p1) - pad, Vector3.Max(p0, p1) + pad, in shapeWorld, cMin, cMax))
                            continue;
                        builder.AddCapsuleCollider(shape.LocalCenter, shape.LocalRadius, shape.LocalHeight, shape.Direction, in shapeWorld, layer, isActive, isTrigger, -1, isVisualFallback);
                        added++;
                        break;
                    }
                    case ColliderKind.Mesh:
                        if (shape.MeshGeometry != null)
                        {
                            treeColliderBvhCache ??= new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
                            if (!treeColliderBvhCache.TryGetValue(shape.MeshGeometry, out int bvhIdx))
                            {
                                var bvh = CompactMeshColliderBvh.BuildFromUnityColliderMesh(shape.MeshGeometry);
                                bvhIdx = bvh != null ? builder.RegisterMeshColliderBvh(bvh) : -1;
                                treeColliderBvhCache[shape.MeshGeometry] = bvhIdx;
                            }
                            if (bvhIdx >= 0)
                            {
                                if (hasCull)
                                {
                                    var bvh = builder.GetMeshColliderBvh(bvhIdx);
                                    if (!ShapeIntersectsCull(bvh.LocalMin, bvh.LocalMax, in shapeWorld, cMin, cMax))
                                        continue;
                                }
                                builder.AddMeshColliderInstance(bvhIdx, in shapeWorld, layer, isActive, isTrigger, isVisualFallback, -1);
                                added++;
                            }
                        }
                        break;
                }
            }
        }

        return added;

        static bool ShapeIntersectsCull(Vector3 localMin, Vector3 localMax, in Matrix4x4 world, Vector3 cullMin, Vector3 cullMax)
        {
            Scene3DSceneBuilder.TransformAabb(localMin, localMax, world, out var wMin, out var wMax);
            return wMax.X >= cullMin.X && wMin.X <= cullMax.X
                && wMax.Y >= cullMin.Y && wMin.Y <= cullMax.Y
                && wMax.Z >= cullMin.Z && wMin.Z <= cullMax.Z;
        }
    }

    private static bool TestRayTerrainCell(
        Vector3 localOrigin,
        Vector3 localDir,
        Scene3DTerrainColliderAsset asset,
        int gx,
        int gz,
        float maxT,
        out float hitT,
        out Vector3 hitNormal)
    {
        float x0 = -gx * asset.ScaleX;
        float x1 = -(gx + 1) * asset.ScaleX;
        float z0 = gz * asset.ScaleZ;
        float z1 = (gz + 1) * asset.ScaleZ;

        var v00 = new Vector3(x0, asset.GetGridHeight(gx, gz), z0);
        var v10 = new Vector3(x1, asset.GetGridHeight(gx + 1, gz), z0);
        var v01 = new Vector3(x0, asset.GetGridHeight(gx, gz + 1), z1);
        var v11 = new Vector3(x1, asset.GetGridHeight(gx + 1, gz + 1), z1);

        bool hit = false;
        float bestT = maxT;
        Vector3 bestN = Vector3.UnitY;

        // Exact 00-11 diagonal split matching visual terrain meshes (CCW +Y in RH space).
        if (Scene3DRayPicker.TryIntersectRayTriangle(localOrigin, localDir, v00, v11, v01, out float t0) && t0 >= 0f && t0 < bestT)
        {
            bestT = t0;
            var n = Vector3.Cross(v11 - v00, v01 - v00);
            if (n.Y < 0f) n = -n;
            bestN = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
            hit = true;
        }
        if (Scene3DRayPicker.TryIntersectRayTriangle(localOrigin, localDir, v00, v10, v11, out float t1) && t1 >= 0f && t1 < bestT)
        {
            bestT = t1;
            var n = Vector3.Cross(v10 - v00, v11 - v00);
            if (n.Y < 0f) n = -n;
            bestN = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
            hit = true;
        }

        hitT = bestT;
        hitNormal = bestN;
        return hit;
    }

    // Narrow-phase Capsule Contact Implementations (Zero-Allocation)

    private static bool TestCapsuleBox(
        Vector3 worldP0,
        Vector3 worldP1,
        float worldRadius,
        in Scene3DBoxColliderData box,
        out Vector3 contactPoint,
        out Vector3 contactNormal,
        out float penetrationDepth)
    {
        contactPoint = default;
        contactNormal = Vector3.UnitY;
        penetrationDepth = 0f;

        if (!box.HasValidWorldBasis) return false;

        var ax = box.WorldAxisX;
        var ay = box.WorldAxisY;
        var az = box.WorldAxisZ;
        var worldCenter = box.WorldCenter;
        var half = box.WorldHalfExtents;

        // Project capsule segment into OBB's orthonormal frame (unit scale = meters!).
        var d0 = worldP0 - worldCenter;
        var d1 = worldP1 - worldCenter;
        var lp0 = new Vector3(Vector3.Dot(d0, ax), Vector3.Dot(d0, ay), Vector3.Dot(d0, az));
        var lp1 = new Vector3(Vector3.Dot(d1, ax), Vector3.Dot(d1, ay), Vector3.Dot(d1, az));

        ClosestPointSegmentAabb(lp0, lp1, -half, half, out var segPt, out var boxPt);

        var diff = segPt - boxPt;
        float distSq = diff.LengthSquared();
        if (distSq >= worldRadius * worldRadius)
        {
            return false;
        }

        Vector3 localNormal;
        float depth;
        if (distSq > 1e-10f)
        {
            float dist = MathF.Sqrt(distSq);
            localNormal = diff / dist;
            depth = worldRadius - dist;
        }
        else
        {
            // Segment point is strictly inside the box: push out along minimum penetration axis.
            float px = half.X - MathF.Abs(segPt.X);
            float py = half.Y - MathF.Abs(segPt.Y);
            float pz = half.Z - MathF.Abs(segPt.Z);
            if (py <= px && py <= pz)
            {
                float sign = segPt.Y >= 0f ? 1f : -1f;
                localNormal = new Vector3(0f, sign, 0f);
                boxPt = new Vector3(segPt.X, sign * half.Y, segPt.Z);
                depth = py + worldRadius;
            }
            else if (px <= pz)
            {
                float sign = segPt.X >= 0f ? 1f : -1f;
                localNormal = new Vector3(sign, 0f, 0f);
                boxPt = new Vector3(sign * half.X, segPt.Y, segPt.Z);
                depth = px + worldRadius;
            }
            else
            {
                float sign = segPt.Z >= 0f ? 1f : -1f;
                localNormal = new Vector3(0f, 0f, sign);
                boxPt = new Vector3(segPt.X, segPt.Y, sign * half.Z);
                depth = pz + worldRadius;
            }
        }

        contactNormal = Vector3.Normalize(ax * localNormal.X + ay * localNormal.Y + az * localNormal.Z);
        contactPoint = worldCenter + ax * boxPt.X + ay * boxPt.Y + az * boxPt.Z;
        penetrationDepth = depth;
        return depth > 0f;
    }

    private static bool TestCapsuleSphere(
        Vector3 worldP0,
        Vector3 worldP1,
        float worldRadius,
        in Scene3DSphereColliderData sphere,
        out Vector3 contactPoint,
        out Vector3 contactNormal,
        out float penetrationDepth)
    {
        contactPoint = default;
        contactNormal = Vector3.UnitY;
        penetrationDepth = 0f;

        var closestOnSeg = ClosestPointOnSegment(worldP0, worldP1, sphere.WorldCenter);
        var diff = closestOnSeg - sphere.WorldCenter;
        float sumR = worldRadius + sphere.WorldRadius;
        float distSq = diff.LengthSquared();
        if (distSq >= sumR * sumR) return false;

        if (distSq > 1e-10f)
        {
            float dist = MathF.Sqrt(distSq);
            contactNormal = diff / dist;
            penetrationDepth = sumR - dist;
            contactPoint = sphere.WorldCenter + contactNormal * sphere.WorldRadius;
        }
        else
        {
            contactNormal = Vector3.UnitY;
            penetrationDepth = sumR;
            contactPoint = sphere.WorldCenter + Vector3.UnitY * sphere.WorldRadius;
        }
        return true;
    }

    private static bool TestCapsuleCapsule(
        Vector3 worldP0,
        Vector3 worldP1,
        float worldRadius,
        in Scene3DCapsuleColliderData cap,
        out Vector3 contactPoint,
        out Vector3 contactNormal,
        out float penetrationDepth)
    {
        contactPoint = default;
        contactNormal = Vector3.UnitY;
        penetrationDepth = 0f;

        var b0 = Vector3.Transform(cap.LocalP0, cap.WorldMatrix);
        var b1 = Vector3.Transform(cap.LocalP1, cap.WorldMatrix);
        float maxScale = ExtractMaxScale(in cap.WorldMatrix);
        float otherRadius = cap.LocalRadius * maxScale;

        ClosestPointsBetweenSegments(worldP0, worldP1, b0, b1, out var cA, out var cB);
        var diff = cA - cB;
        float sumR = worldRadius + otherRadius;
        float distSq = diff.LengthSquared();
        if (distSq >= sumR * sumR) return false;

        if (distSq > 1e-10f)
        {
            float dist = MathF.Sqrt(distSq);
            contactNormal = diff / dist;
            penetrationDepth = sumR - dist;
            contactPoint = cB + contactNormal * otherRadius;
        }
        else
        {
            contactNormal = Vector3.UnitY;
            penetrationDepth = sumR;
            contactPoint = cB + Vector3.UnitY * otherRadius;
        }
        return true;
    }

    private void CollectCapsuleTerrainContacts(
        Vector3 worldP0,
        Vector3 worldP1,
        float worldRadius,
        in Scene3DTerrainColliderInstanceData inst,
        int colliderIndex,
        Span<ColliderContact> outContacts,
        ref int contactCount)
    {
        var asset = _terrainAssets![inst.TerrainAssetIndex];
        var pad = new Vector3(worldRadius + 1e-3f);
        var wMin = Vector3.Min(worldP0, worldP1) - pad;
        var wMax = Vector3.Max(worldP0, worldP1) + pad;
        Scene3DSceneBuilder.TransformAabb(wMin, wMax, inst.InvWorldMatrix, out var lMin, out var lMax);

        int cellsX = asset.Width - 1;
        int cellsZ = asset.Height - 1;
        // localRH.X = -gx * ScaleX => gx = -localRH.X / ScaleX
        int gx0 = Math.Clamp((int)MathF.Floor(-lMax.X / asset.ScaleX), 0, cellsX - 1);
        int gx1 = Math.Clamp((int)MathF.Ceiling(-lMin.X / asset.ScaleX), 0, cellsX - 1);
        int gz0 = Math.Clamp((int)MathF.Floor(lMin.Z / asset.ScaleZ), 0, cellsZ - 1);
        int gz1 = Math.Clamp((int)MathF.Ceiling(lMax.Z / asset.ScaleZ), 0, cellsZ - 1);

        if (gx0 > gx1) (gx0, gx1) = (gx1, gx0);
        if (gz0 > gz1) (gz0, gz1) = (gz1, gz0);

        float radiusSq = worldRadius * worldRadius;
        bool anyTriContact = false;

        for (int gz = gz0; gz <= gz1; gz++)
        {
            float z0 = gz * asset.ScaleZ;
            float z1 = (gz + 1) * asset.ScaleZ;
            for (int gx = gx0; gx <= gx1; gx++)
            {
                if (asset.IsCellHole(gx, gz)) continue;

                float x0 = -gx * asset.ScaleX;
                float x1 = -(gx + 1) * asset.ScaleX;

                var v00 = Vector3.Transform(new Vector3(x0, asset.GetGridHeight(gx, gz), z0), inst.WorldMatrix);
                var v10 = Vector3.Transform(new Vector3(x1, asset.GetGridHeight(gx + 1, gz), z0), inst.WorldMatrix);
                var v01 = Vector3.Transform(new Vector3(x0, asset.GetGridHeight(gx, gz + 1), z1), inst.WorldMatrix);
                var v11 = Vector3.Transform(new Vector3(x1, asset.GetGridHeight(gx + 1, gz + 1), z1), inst.WorldMatrix);

                // Exact 00-11 diagonal split matching visual terrain meshes (CCW +Y in RH space).
                if (TestCapsuleTriangleWorld(worldP0, worldP1, worldRadius, radiusSq, v00, v11, v01, out var pt0, out var n0, out var sn0, out float d0, forceUpwardTerrainNormal: true))
                {
                    InsertContact(outContacts, ref contactCount, new ColliderContact(pt0, n0, sn0, d0, colliderIndex, Scene3DColliderShapeType.Terrain));
                    anyTriContact = true;
                }
                if (TestCapsuleTriangleWorld(worldP0, worldP1, worldRadius, radiusSq, v00, v10, v11, out var pt1, out var n1, out var sn1, out float d1, forceUpwardTerrainNormal: true))
                {
                    InsertContact(outContacts, ref contactCount, new ColliderContact(pt1, n1, sn1, d1, colliderIndex, Scene3DColliderShapeType.Terrain));
                    anyTriContact = true;
                }
            }
        }

        // Solid heightfield thickness guarantee: if capsule bottom sank below terrain surface (within Thickness), push upward!
        var bottomCenter = worldP0.Y <= worldP1.Y ? worldP0 : worldP1;
        var localBottom = Vector3.Transform(bottomCenter, inst.InvWorldMatrix);
        if (asset.TrySampleLocalHeight(localBottom.X, localBottom.Z, out float surfLocalY, out var surfLocalN))
        {
            var surfWorldPt = Vector3.Transform(new Vector3(localBottom.X, surfLocalY, localBottom.Z), inst.WorldMatrix);
            float feetY = bottomCenter.Y - worldRadius;
            float below = surfWorldPt.Y - feetY;
            if (below > 0f && below <= asset.Thickness + worldRadius * 2f)
            {
                var wn = TransformNormalInverseTranspose(surfLocalN, in inst.InvWorldMatrix);
                if (wn.Y < 0f) wn = -wn;
                if (!anyTriContact || below > 1e-4f)
                {
                    InsertContact(outContacts, ref contactCount, new ColliderContact(surfWorldPt, wn, below, colliderIndex, Scene3DColliderShapeType.Terrain));
                }
            }
        }
    }

    // Geometry & Morton Math Primitives (Zero-Allocation)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void InsertContact(Span<ColliderContact> contacts, ref int count, in ColliderContact candidate)
    {
        if (candidate.PenetrationDepth <= 1e-6f || !float.IsFinite(candidate.PenetrationDepth))
            return;

        int insertAt = count;
        if (insertAt == contacts.Length)
        {
            if (candidate.PenetrationDepth <= contacts[insertAt - 1].PenetrationDepth)
                return;
            insertAt--;
        }
        else
        {
            count++;
        }

        while (insertAt > 0 && candidate.PenetrationDepth > contacts[insertAt - 1].PenetrationDepth)
        {
            contacts[insertAt] = contacts[insertAt - 1];
            insertAt--;
        }
        contacts[insertAt] = candidate;
    }

    internal static bool TestCapsuleTriangleWorld(
        Vector3 p0,
        Vector3 p1,
        float radius,
        float radiusSq,
        Vector3 a,
        Vector3 b,
        Vector3 c,
        out Vector3 contactPoint,
        out Vector3 contactNormal,
        out Vector3 surfaceNormal,
        out float penetrationDepth,
        bool forceUpwardTerrainNormal = false)
    {
        contactPoint = default;
        contactNormal = Vector3.UnitY;
        surfaceNormal = Vector3.UnitY;
        penetrationDepth = 0f;

        // Fast triangle AABB reject
        float minX = MathF.Min(a.X, MathF.Min(b.X, c.X));
        float maxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
        if (MathF.Max(p0.X, p1.X) + radius < minX || MathF.Min(p0.X, p1.X) - radius > maxX) return false;
        float minY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
        float maxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
        if (MathF.Max(p0.Y, p1.Y) + radius < minY || MathF.Min(p0.Y, p1.Y) - radius > maxY) return false;
        float minZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
        float maxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
        if (MathF.Max(p0.Z, p1.Z) + radius < minZ || MathF.Min(p0.Z, p1.Z) - radius > maxZ) return false;

        var ab = b - a;
        var ac = c - a;
        var faceCross = Vector3.Cross(ab, ac);
        float faceLenSq = faceCross.LengthSquared();
        if (faceLenSq < 1e-12f) return false;
        var faceN = faceCross / MathF.Sqrt(faceLenSq);
        if (forceUpwardTerrainNormal && faceN.Y < 0f)
        {
            faceN = -faceN;
        }

        // Exact closest point pair between capsule segment [p0, p1] and triangle (a, b, c):
        // Check: (1) segment-plane intersection projected inside triangle,
        //        (2) p0 and p1 closest point to triangle,
        //        (3) segment vs all 3 triangle edges.
        Vector3 bestSeg = p0;
        Vector3 bestTri = ClosestPointOnTriangle(p0, a, b, c);
        float bestDistSq = Vector3.DistanceSquared(bestSeg, bestTri);

        var t1 = ClosestPointOnTriangle(p1, a, b, c);
        float d1Sq = Vector3.DistanceSquared(p1, t1);
        if (d1Sq < bestDistSq) { bestDistSq = d1Sq; bestSeg = p1; bestTri = t1; }

        var segDir = p1 - p0;
        float denom = Vector3.Dot(faceN, segDir);
        if (MathF.Abs(denom) > 1e-7f)
        {
            float tPlane = Vector3.Dot(a - p0, faceN) / denom;
            if (tPlane >= 0f && tPlane <= 1f)
            {
                var planePt = p0 + segDir * tPlane;
                var projTri = ClosestPointOnTriangle(planePt, a, b, c);
                float dPlaneSq = Vector3.DistanceSquared(planePt, projTri);
                if (dPlaneSq < bestDistSq)
                {
                    bestDistSq = dPlaneSq;
                    bestSeg = planePt;
                    bestTri = projTri;
                }
            }
        }

        // Test segment against the 3 edges (covers grazing/skew edge contacts missed by endpoints)
        ClosestPointsBetweenSegments(p0, p1, a, b, out var sE0, out var tE0);
        float dE0 = Vector3.DistanceSquared(sE0, tE0);
        if (dE0 < bestDistSq) { bestDistSq = dE0; bestSeg = sE0; bestTri = tE0; }

        ClosestPointsBetweenSegments(p0, p1, b, c, out var sE1, out var tE1);
        float dE1 = Vector3.DistanceSquared(sE1, tE1);
        if (dE1 < bestDistSq) { bestDistSq = dE1; bestSeg = sE1; bestTri = tE1; }

        ClosestPointsBetweenSegments(p0, p1, c, a, out var sE2, out var tE2);
        float dE2 = Vector3.DistanceSquared(sE2, tE2);
        if (dE2 < bestDistSq) { bestDistSq = dE2; bestSeg = sE2; bestTri = tE2; }

        if (bestDistSq >= radiusSq)
        {
            return false;
        }

        if (bestDistSq > 1e-10f)
        {
            float dist = MathF.Sqrt(bestDistSq);
            var normal = (bestSeg - bestTri) / dist;
            if (forceUpwardTerrainNormal && normal.Y < 0f)
            {
                normal = faceN;
            }
            var orientedFaceN = (!forceUpwardTerrainNormal && Vector3.Dot(faceN, normal) < 0f) ? -faceN : faceN;
            contactNormal = normal;
            surfaceNormal = orientedFaceN;
            contactPoint = bestTri;
            penetrationDepth = radius - dist;
        }
        else
        {
            // Capsule centerline touches/crosses triangle plane
            var mid = (p0 + p1) * 0.5f;
            float side = Vector3.Dot(mid - a, faceN);
            var n = (!forceUpwardTerrainNormal && side < 0f) ? -faceN : faceN;
            contactNormal = n;
            surfaceNormal = n;
            contactPoint = bestTri;
            penetrationDepth = radius;
        }

        return penetrationDepth > 0f;
    }

    /// <summary>
    /// Ericson's exact closest point on triangle (a, b, c) to point p (Voronoi regions, zero allocations).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector3 ClosestPointOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        var ab = b - a;
        var ac = c - a;
        var ap = p - a;
        float d1 = Vector3.Dot(ab, ap);
        float d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return a;

        var bp = p - b;
        float d3 = Vector3.Dot(ab, bp);
        float d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return b;

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float v = d1 / (d1 - d3);
            return a + v * ab;
        }

        var cp = p - c;
        float d5 = Vector3.Dot(ab, cp);
        float d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return c;

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float w = d2 / (d2 - d6);
            return a + w * ac;
        }

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return b + w * (c - b);
        }

        float denom = 1f / (va + vb + vc);
        float vv = vb * denom;
        float ww = vc * denom;
        return a + ab * vv + ac * ww;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector3 ClosestPointOnSegment(Vector3 a, Vector3 b, Vector3 p)
    {
        var ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-12f) return a;
        float t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
        return a + ab * t;
    }

    /// <summary>
    /// Ericson's robust closest points between 3D line segments [p1,q1] and [p2,q2].
    /// </summary>
    internal static void ClosestPointsBetweenSegments(
        Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2,
        out Vector3 c1, out Vector3 c2)
    {
        const float eps = 1e-7f;
        var d1 = q1 - p1;
        var d2 = q2 - p2;
        var r = p1 - p2;
        float a = Vector3.Dot(d1, d1);
        float e = Vector3.Dot(d2, d2);
        float f = Vector3.Dot(d2, r);
        float s, t;

        if (a <= eps && e <= eps)
        {
            c1 = p1; c2 = p2;
            return;
        }
        if (a <= eps)
        {
            s = 0f;
            t = Math.Clamp(f / e, 0f, 1f);
        }
        else
        {
            float c = Vector3.Dot(d1, r);
            if (e <= eps)
            {
                t = 0f;
                s = Math.Clamp(-c / a, 0f, 1f);
            }
            else
            {
                float b = Vector3.Dot(d1, d2);
                float denom = a * e - b * b;
                s = denom > eps ? Math.Clamp((b * f - c * e) / denom, 0f, 1f) : 0f;
                t = (b * s + f) / e;
                if (t < 0f)
                {
                    t = 0f;
                    s = Math.Clamp(-c / a, 0f, 1f);
                }
                else if (t > 1f)
                {
                    t = 1f;
                    s = Math.Clamp((b - c) / a, 0f, 1f);
                }
            }
        }

        c1 = p1 + d1 * s;
        c2 = p2 + d2 * t;
    }

    /// <summary>
    /// Exact closest point pair between a 3D segment [p0, p1] and an axis-aligned box [bMin, bMax].
    /// Uses closed-form critical parameters (axis boundary crossings + endpoints + midpoint) with golden-section refinement
    /// to guarantee exact global minimum distance with zero heap allocations.
    /// </summary>
    internal static void ClosestPointSegmentAabb(
        Vector3 p0, Vector3 p1, Vector3 bMin, Vector3 bMax,
        out Vector3 segPoint, out Vector3 boxPoint)
    {
        var d = p1 - p0;
        if (d.LengthSquared() < 1e-12f)
        {
            segPoint = p0;
            boxPoint = Vector3.Clamp(p0, bMin, bMax);
            return;
        }

        // Squared distance f(t) = ||clamp(p0 + t*d, bMin, bMax) - (p0 + t*d)||^2 is convex & piecewise quadratic
        // with breakpoints ONLY where p0 + t*d crosses any of the 6 box face planes.
        Span<float> ts = stackalloc float[8];
        int count = 0;
        ts[count++] = 0f;
        ts[count++] = 1f;
        AddCrossing(p0.X, d.X, bMin.X, bMax.X, ts, ref count);
        AddCrossing(p0.Y, d.Y, bMin.Y, bMax.Y, ts, ref count);
        AddCrossing(p0.Z, d.Z, bMin.Z, bMax.Z, ts, ref count);

        // Sort small stackalloc array (<= 8 elements)
        for (int i = 1; i < count; i++)
        {
            float key = ts[i];
            int j = i - 1;
            while (j >= 0 && ts[j] > key)
            {
                ts[j + 1] = ts[j];
                j--;
            }
            ts[j + 1] = key;
        }

        float bestT = 0f;
        float bestDistSq = float.PositiveInfinity;

        for (int i = 0; i < count; i++)
        {
            EvaluateT(ts[i], p0, d, bMin, bMax, ref bestT, ref bestDistSq);
            if (i + 1 < count && ts[i + 1] - ts[i] > 1e-6f)
            {
                // On interval (ts[i], ts[i+1]), the set of clamped axes is constant, so f(t) is a pure quadratic!
                float mid = (ts[i] + ts[i + 1]) * 0.5f;
                var pm = p0 + d * mid;
                float num = 0f;
                float den = 0f;
                if (pm.X < bMin.X) { num += (bMin.X - p0.X) * d.X; den += d.X * d.X; }
                else if (pm.X > bMax.X) { num += (bMax.X - p0.X) * d.X; den += d.X * d.X; }
                if (pm.Y < bMin.Y) { num += (bMin.Y - p0.Y) * d.Y; den += d.Y * d.Y; }
                else if (pm.Y > bMax.Y) { num += (bMax.Y - p0.Y) * d.Y; den += d.Y * d.Y; }
                if (pm.Z < bMin.Z) { num += (bMin.Z - p0.Z) * d.Z; den += d.Z * d.Z; }
                else if (pm.Z > bMax.Z) { num += (bMax.Z - p0.Z) * d.Z; den += d.Z * d.Z; }

                float tCand = den > 1e-12f ? Math.Clamp(num / den, ts[i], ts[i + 1]) : mid;
                EvaluateT(tCand, p0, d, bMin, bMax, ref bestT, ref bestDistSq);
                if (bestDistSq <= 0f) break;
            }
        }

        segPoint = p0 + d * bestT;
        boxPoint = Vector3.Clamp(segPoint, bMin, bMax);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void AddCrossing(float o, float dir, float mn, float mx, Span<float> dst, ref int n)
        {
            if (MathF.Abs(dir) <= 1e-8f) return;
            float t0 = (mn - o) / dir;
            if (t0 > 0f && t0 < 1f) dst[n++] = t0;
            float t1 = (mx - o) / dir;
            if (t1 > 0f && t1 < 1f) dst[n++] = t1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void EvaluateT(float t, Vector3 origin, Vector3 dir, Vector3 mn, Vector3 mx, ref float bestTVal, ref float bestD2)
        {
            var pt = origin + dir * t;
            var cl = Vector3.Clamp(pt, mn, mx);
            float d2 = Vector3.DistanceSquared(pt, cl);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                bestTVal = t;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SlabTestAxis(
        float origin, float dir, float min, float max, int axis,
        ref float tMin, ref float tMax, ref int hitAxis, ref float hitSign)
    {
        if (MathF.Abs(dir) < 1e-8f)
        {
            return origin >= min && origin <= max;
        }

        float invD = 1f / dir;
        float t0 = (min - origin) * invD;
        float t1 = (max - origin) * invD;
        float sign = -1f;
        if (t0 > t1)
        {
            (t0, t1) = (t1, t0);
            sign = 1f;
        }
        if (t0 > tMin)
        {
            tMin = t0;
            hitAxis = axis;
            hitSign = sign;
        }
        if (t1 < tMax)
        {
            tMax = t1;
        }
        return tMax >= tMin;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool RayIntersectsAabbFast(
        Vector3 origin, float invDirX, float invDirY, float invDirZ,
        float minX, float minY, float minZ, float maxX, float maxY, float maxZ,
        float maxDist, out float tEnter)
    {
        float t0x = (minX - origin.X) * invDirX;
        float t1x = (maxX - origin.X) * invDirX;
        if (float.IsNaN(t0x)) t0x = origin.X >= minX && origin.X <= maxX ? float.NegativeInfinity : float.PositiveInfinity;
        if (float.IsNaN(t1x)) t1x = origin.X >= minX && origin.X <= maxX ? float.PositiveInfinity : float.NegativeInfinity;
        float tMin = MathF.Min(t0x, t1x);
        float tMax = MathF.Max(t0x, t1x);

        float t0y = (minY - origin.Y) * invDirY;
        float t1y = (maxY - origin.Y) * invDirY;
        if (float.IsNaN(t0y)) t0y = origin.Y >= minY && origin.Y <= maxY ? float.NegativeInfinity : float.PositiveInfinity;
        if (float.IsNaN(t1y)) t1y = origin.Y >= minY && origin.Y <= maxY ? float.PositiveInfinity : float.NegativeInfinity;
        tMin = MathF.Max(tMin, MathF.Min(t0y, t1y));
        tMax = MathF.Min(tMax, MathF.Max(t0y, t1y));

        float t0z = (minZ - origin.Z) * invDirZ;
        float t1z = (maxZ - origin.Z) * invDirZ;
        if (float.IsNaN(t0z)) t0z = origin.Z >= minZ && origin.Z <= maxZ ? float.NegativeInfinity : float.PositiveInfinity;
        if (float.IsNaN(t1z)) t1z = origin.Z >= minZ && origin.Z <= maxZ ? float.PositiveInfinity : float.NegativeInfinity;
        tMin = MathF.Max(tMin, MathF.Min(t0z, t1z));
        tMax = MathF.Min(tMax, MathF.Max(t0z, t1z));

        tEnter = tMin;
        return tMax >= MathF.Max(tMin, 0f) && tMin <= maxDist;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 TransformNormalInverseTranspose(Vector3 localNormal, in Matrix4x4 invWorld)
    {
        // Row-vector convention: worldNormal = localNormal * transpose(invWorld)
        float x = localNormal.X * invWorld.M11 + localNormal.Y * invWorld.M12 + localNormal.Z * invWorld.M13;
        float y = localNormal.X * invWorld.M21 + localNormal.Y * invWorld.M22 + localNormal.Z * invWorld.M23;
        float z = localNormal.X * invWorld.M31 + localNormal.Y * invWorld.M32 + localNormal.Z * invWorld.M33;
        var n = new Vector3(x, y, z);
        float lenSq = n.LengthSquared();
        return lenSq > 1e-12f ? n / MathF.Sqrt(lenSq) : Vector3.UnitY;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float ExtractMaxScale(in Matrix4x4 m)
    {
        float sx = MathF.Sqrt(m.M11 * m.M11 + m.M12 * m.M12 + m.M13 * m.M13);
        float sy = MathF.Sqrt(m.M21 * m.M21 + m.M22 * m.M22 + m.M23 * m.M23);
        float sz = MathF.Sqrt(m.M31 * m.M31 + m.M32 * m.M32 + m.M33 * m.M33);
        float mx = MathF.Max(sx, MathF.Max(sy, sz));
        return float.IsFinite(mx) && mx > 1e-6f ? mx : 1f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float ExtractMinScale(in Matrix4x4 m)
    {
        float sx = MathF.Sqrt(m.M11 * m.M11 + m.M12 * m.M12 + m.M13 * m.M13);
        float sy = MathF.Sqrt(m.M21 * m.M21 + m.M22 * m.M22 + m.M23 * m.M23);
        float sz = MathF.Sqrt(m.M31 * m.M31 + m.M32 * m.M32 + m.M33 * m.M33);
        float mn = MathF.Min(sx, MathF.Min(sy, sz));
        return float.IsFinite(mn) && mn > 1e-6f ? mn : 1f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint EncodeMorton30(uint x, uint y, uint z) =>
        (ExpandBits10(x) << 2) | (ExpandBits10(y) << 1) | ExpandBits10(z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ExpandBits10(uint v)
    {
        v = (v | (v << 16)) & 0x030000FFu;
        v = (v | (v << 8)) & 0x0300F00Fu;
        v = (v | (v << 4)) & 0x030C30C3u;
        v = (v | (v << 2)) & 0x09249249u;
        return v;
    }

    internal static void RadixSortMorton30(uint[] codes, int[] slots, uint[] scratchCodes, int[] scratchSlots, int count)
    {
        Span<int> counts = stackalloc int[1024];
        uint[] srcCodes = codes;
        int[] srcSlots = slots;
        uint[] dstCodes = scratchCodes;
        int[] dstSlots = scratchSlots;

        for (int pass = 0; pass < 3; pass++)
        {
            int shift = pass * 10;
            counts.Clear();
            for (int i = 0; i < count; i++)
            {
                counts[(int)((srcCodes[i] >> shift) & 1023u)]++;
            }

            int sum = 0;
            for (int b = 0; b < 1024; b++)
            {
                int c = counts[b];
                counts[b] = sum;
                sum += c;
            }

            for (int i = 0; i < count; i++)
            {
                uint code = srcCodes[i];
                int bucket = (int)((code >> shift) & 1023u);
                int dst = counts[bucket]++;
                dstCodes[dst] = code;
                dstSlots[dst] = srcSlots[i];
            }

            (srcCodes, dstCodes) = (dstCodes, srcCodes);
            (srcSlots, dstSlots) = (dstSlots, srcSlots);
        }

        if (!ReferenceEquals(srcCodes, codes))
        {
            Array.Copy(srcCodes, 0, codes, 0, count);
            Array.Copy(srcSlots, 0, slots, 0, count);
        }
    }

    internal static int FindMortonSplit(uint[] mortonCodes, int first, int last)
    {
        uint firstCode = mortonCodes[first];
        uint lastCode = mortonCodes[last];
        if (firstCode == lastCode)
        {
            return (first + last + 1) >> 1;
        }

        int commonPrefix = BitOperations.LeadingZeroCount(firstCode ^ lastCode);
        int split = first;
        int step = last - first;
        do
        {
            step = (step + 1) >> 1;
            int newSplit = split + step;
            if (newSplit < last)
            {
                uint splitCode = mortonCodes[newSplit];
                int splitPrefix = BitOperations.LeadingZeroCount(firstCode ^ splitCode);
                if (splitPrefix > commonPrefix)
                {
                    split = newSplit;
                }
            }
        }
        while (step > 1);

        int result = split + 1;
        if (result <= first || result > last)
        {
            return (first + last + 1) >> 1;
        }
        return result;
    }

    public void Dispose()
    {
        int previous = Interlocked.Or(ref _readState, int.MinValue);
        if (previous < 0) return;

        ClearVisualMeshProximityBubble();
        lock (_bubbleSync)
        {
            _cachedSpatialSnapshotRef = null;
            _cachedSpatialIndex = null;
            _cachedOverrideSnapshotRef = null;
            _cachedOverrideListRef = null;
            _cachedOverrideItemIndices = null;
        }
        if (previous == 0)
            ReleaseBuffers();
    }

    private void ReleaseBuffers()
    {
        ReturnPool(ref _minX);
        ReturnPool(ref _minY);
        ReturnPool(ref _minZ);
        ReturnPool(ref _maxX);
        ReturnPool(ref _maxY);
        ReturnPool(ref _maxZ);
        ReturnPool(ref _shapeTypes);
        ReturnPool(ref _flags);
        ReturnPool(ref _layers);
        ReturnPool(ref _payloadIndices);
        ReturnPool(ref _sourceItemIndices);

        ReturnPool(ref _boxes);
        ReturnPool(ref _spheres);
        ReturnPool(ref _capsules);
        ReturnPool(ref _meshInstances);
        ReturnPool(ref _terrainInstances);

        if (_meshBvhs != null)
        {
            for (int i = 0; i < _meshBvhCount; i++)
            {
                _meshBvhs[i]?.ReleaseRef();
                _meshBvhs[i] = null!;
            }
            _meshBvhs = null;
        }
        _meshBvhUniqueKeys = null;

        if (_terrainAssets != null)
        {
            for (int i = 0; i < _terrainAssetCount; i++)
            {
                _terrainAssets[i]?.ReleaseRef();
                _terrainAssets[i] = null!;
            }
            _terrainAssets = null;
        }
        _terrainAssetKeys = null;

        ReturnPool(ref _nodes);
        ReturnPool(ref _orderedSlots);
        ReturnPool(ref _terrainSlots);

        _colliderCount = 0;
        _boxCount = 0;
        _sphereCount = 0;
        _capsuleCount = 0;
        _meshInstanceCount = 0;
        _terrainInstanceCount = 0;
        _meshBvhCount = 0;
        _terrainAssetCount = 0;
        _nodeCount = 0;
        _totalMeshTriangles = 0;
    }

    private static void ReturnPool<T>(ref T[]? arr) where T : unmanaged
    {
        if (arr != null)
        {
            Scene3DMemoryLessPool.Return(arr);
            arr = null;
        }
    }
}

/// <summary>
/// Reusable, zero-artificial-limit pooled buffer holding world-space triangle positions
/// [x0,y0,z0, x1,y1,z1, x2,y2,z2, ...] for depth-only occlusion pre-passes.
/// Deterministically releases pooled memory on <see cref="Dispose"/> or <see cref="Release"/>.
/// </summary>
public sealed class Scene3DDepthOcclusionTriangleBuffer : IDisposable
{
    private float[]? _positions;
    private int _floatCount;
    private bool _disposed;

    public int FloatCount => _floatCount;
    public int VertexCount => _floatCount / 3;
    public int TriangleCount => _floatCount / 9;
    public bool IsEmpty => _floatCount < 9;
    public bool IsDisposed => _disposed;

    public ReadOnlySpan<float> WorldTrianglePositions =>
        _disposed || _positions == null || _floatCount <= 0
            ? ReadOnlySpan<float>.Empty
            : _positions.AsSpan(0, _floatCount);

    public long EstimatedRetainedBytes =>
        _disposed || _positions == null
            ? 0L
            : (long)_positions.Length * sizeof(float);

    public void Clear()
    {
        _floatCount = 0;
    }

    public void Release()
    {
        if (_positions != null)
        {
            Scene3DMemoryLessPool.Return(_positions);
            _positions = null;
        }
        _floatCount = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Release();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureAdditionalFloats(int additionalFloats)
    {
        if (additionalFloats <= 0)
        {
            return;
        }

        int required = checked(_floatCount + additionalFloats);
        if (_positions != null && required <= _positions.Length)
        {
            return;
        }

        Grow(required);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AddTriangleUnchecked(Vector3 a, Vector3 b, Vector3 c)
    {
        var arr = _positions!;
        int o = _floatCount;
        arr[o + 0] = a.X; arr[o + 1] = a.Y; arr[o + 2] = a.Z;
        arr[o + 3] = b.X; arr[o + 4] = b.Y; arr[o + 5] = b.Z;
        arr[o + 6] = c.X; arr[o + 7] = c.Y; arr[o + 8] = c.Z;
        _floatCount = o + 9;
    }

    private void Grow(int required)
    {
        int currentLen = _positions?.Length ?? 0;
        long nextLen = currentLen == 0 ? 4096L : (long)currentLen * 2L;
        if (nextLen < required)
        {
            nextLen = required;
        }

        int allocLen = checked((int)nextLen);
        float[] next = Scene3DMemoryLessPool.Rent<float>(allocLen);
        if (_positions != null)
        {
            if (_floatCount > 0)
            {
                Array.Copy(_positions, 0, next, 0, _floatCount);
            }
            Scene3DMemoryLessPool.Return(_positions);
        }
        _positions = next;
    }
}

/// <summary>
/// Pooled builder for constructing a <see cref="Scene3DColliderIndex"/> with zero artificial caps.
/// Transfers pooled buffers directly to the built index; if disposed before <see cref="Build"/>,
/// all rented buffers are cleanly returned to <see cref="ArrayPool{T}.Shared"/>.
/// </summary>
public sealed class Scene3DColliderIndexBuilder : IDisposable
{
    private float[]? _minX;
    private float[]? _minY;
    private float[]? _minZ;
    private float[]? _maxX;
    private float[]? _maxY;
    private float[]? _maxZ;
    private byte[]? _shapeTypes;
    private byte[]? _flags;
    private byte[]? _layers;
    private int[]? _payloadIndices;
    private int[]? _sourceItemIndices;
    private int _count;

    private Scene3DBoxColliderData[]? _boxes;
    private int _boxCount;
    private Scene3DSphereColliderData[]? _spheres;
    private int _sphereCount;
    private Scene3DCapsuleColliderData[]? _capsules;
    private int _capsuleCount;
    private Scene3DMeshColliderInstanceData[]? _meshInstances;
    private int _meshInstanceCount;
    private Scene3DTerrainColliderInstanceData[]? _terrainInstances;
    private int _terrainInstanceCount;

    private readonly List<CompactMeshColliderBvh> _meshBvhs = new();
    private readonly List<int> _meshBvhUniqueKeys = new();
    private bool _hasAnyMeshBvhUniqueKey;
    private readonly List<Scene3DTerrainColliderAsset> _terrainAssets = new();
    private readonly List<string?> _terrainAssetKeys = new();
    private bool _hasAnyTerrainAssetKey;
    private long _totalMeshTriangles;

    private Vector3 _boundsMin = new(float.PositiveInfinity);
    private Vector3 _boundsMax = new(float.NegativeInfinity);
    private bool _built;

    public Scene3DColliderIndexBuilder(int initialCapacity = 64)
    {
        int cap = Math.Max(16, initialCapacity);
        _minX = Scene3DMemoryLessPool.Rent<float>(cap);
        _minY = Scene3DMemoryLessPool.Rent<float>(cap);
        _minZ = Scene3DMemoryLessPool.Rent<float>(cap);
        _maxX = Scene3DMemoryLessPool.Rent<float>(cap);
        _maxY = Scene3DMemoryLessPool.Rent<float>(cap);
        _maxZ = Scene3DMemoryLessPool.Rent<float>(cap);
        _shapeTypes = Scene3DMemoryLessPool.Rent<byte>(cap);
        _flags = Scene3DMemoryLessPool.Rent<byte>(cap);
        _layers = Scene3DMemoryLessPool.Rent<byte>(cap);
        _payloadIndices = Scene3DMemoryLessPool.Rent<int>(cap);
        _sourceItemIndices = Scene3DMemoryLessPool.Rent<int>(cap);
    }

    public int RegisterMeshColliderBvh(CompactMeshColliderBvh bvh)
        => RegisterMeshColliderBvh(bvh, uniqueMeshIndex: -1);

    internal int RegisterMeshColliderBvh(CompactMeshColliderBvh bvh, int uniqueMeshIndex)
    {
        ArgumentNullException.ThrowIfNull(bvh);
        int idx = _meshBvhs.Count;
        _meshBvhs.Add(bvh);
        _meshBvhUniqueKeys.Add(uniqueMeshIndex);
        if (uniqueMeshIndex >= 0) _hasAnyMeshBvhUniqueKey = true;
        _totalMeshTriangles += bvh.TriangleCount;
        return idx;
    }

    internal CompactMeshColliderBvh GetMeshColliderBvh(int bvhAssetIndex) => _meshBvhs[bvhAssetIndex];

    public int RegisterTerrainAsset(Scene3DTerrainColliderAsset asset)
        => RegisterTerrainAsset(asset, terrainDataId: null);

    internal int RegisterTerrainAsset(Scene3DTerrainColliderAsset asset, string? terrainDataId)
    {
        ArgumentNullException.ThrowIfNull(asset);
        int idx = _terrainAssets.Count;
        _terrainAssets.Add(asset);
        _terrainAssetKeys.Add(terrainDataId);
        if (!string.IsNullOrEmpty(terrainDataId)) _hasAnyTerrainAssetKey = true;
        return idx;
    }

    public void AddBoxCollider(
        Vector3 localCenter,
        Vector3 localHalfExtents,
        in Matrix4x4 worldMatrix,
        int layer = 0,
        bool isActive = true,
        bool isTrigger = false,
        int sourceItemIndex = -1,
        bool isVisualFallback = false)
    {
        if (!Matrix4x4.Invert(worldMatrix, out var invWorld))
            return;
        var half = Vector3.Max(Vector3.Abs(localHalfExtents), new Vector3(1e-4f));
        Scene3DSceneBuilder.TransformAabb(localCenter - half, localCenter + half, worldMatrix, out var wMin, out var wMax);
        if (!IsFiniteAabb(wMin, wMax)) return;

        EnsureTypedCapacity(ref _boxes, _boxCount + 1);
        int payloadIdx = _boxCount++;
        _boxes![payloadIdx] = new Scene3DBoxColliderData(localCenter, half, in worldMatrix, in invWorld);
        AddBroadPhaseEntry(wMin, wMax, Scene3DColliderShapeType.Box, BuildFlags(isActive, isTrigger, isVisualFallback), layer, payloadIdx, sourceItemIndex);
    }

    public void AddSphereCollider(
        Vector3 localCenter,
        float localRadius,
        in Matrix4x4 worldMatrix,
        int layer = 0,
        bool isActive = true,
        bool isTrigger = false,
        int sourceItemIndex = -1) =>
        AddSphereCollider(localCenter, localRadius, in worldMatrix, layer, isActive, isTrigger, sourceItemIndex, isVisualFallback: false);

    public void AddSphereCollider(
        Vector3 localCenter,
        float localRadius,
        in Matrix4x4 worldMatrix,
        int layer,
        bool isActive,
        bool isTrigger,
        int sourceItemIndex,
        bool isVisualFallback)
    {
        if (!float.IsFinite(localRadius) || localRadius <= 1e-5f || !Matrix4x4.Invert(worldMatrix, out var invWorld))
            return;
        var worldCenter = Vector3.Transform(localCenter, worldMatrix);
        float maxScale = Scene3DColliderIndex.ExtractMaxScale(in worldMatrix);
        float worldRadius = localRadius * maxScale;
        var rVec = new Vector3(worldRadius);
        var wMin = worldCenter - rVec;
        var wMax = worldCenter + rVec;
        if (!IsFiniteAabb(wMin, wMax)) return;

        EnsureTypedCapacity(ref _spheres, _sphereCount + 1);
        int payloadIdx = _sphereCount++;
        _spheres![payloadIdx] = new Scene3DSphereColliderData(localCenter, localRadius, worldCenter, worldRadius, in worldMatrix, in invWorld);
        AddBroadPhaseEntry(wMin, wMax, Scene3DColliderShapeType.Sphere, BuildFlags(isActive, isTrigger, isVisualFallback), layer, payloadIdx, sourceItemIndex);
    }

    public void AddCapsuleCollider(
        Vector3 localCenter,
        float localRadius,
        float localHeight,
        byte direction,
        in Matrix4x4 worldMatrix,
        int layer = 0,
        bool isActive = true,
        bool isTrigger = false,
        int sourceItemIndex = -1) =>
        AddCapsuleCollider(localCenter, localRadius, localHeight, direction, in worldMatrix, layer, isActive, isTrigger, sourceItemIndex, isVisualFallback: false);

    public void AddCapsuleCollider(
        Vector3 localCenter,
        float localRadius,
        float localHeight,
        byte direction,
        in Matrix4x4 worldMatrix,
        int layer,
        bool isActive,
        bool isTrigger,
        int sourceItemIndex,
        bool isVisualFallback)
    {
        if (!float.IsFinite(localRadius) || localRadius <= 1e-5f || !float.IsFinite(localHeight) || !Matrix4x4.Invert(worldMatrix, out var invWorld))
            return;

        float halfCyl = MathF.Max(0f, localHeight * 0.5f - localRadius);
        var axis = direction switch
        {
            0 => Vector3.UnitX,
            2 => Vector3.UnitZ,
            _ => Vector3.UnitY
        };
        var p0 = localCenter - axis * halfCyl;
        var p1 = localCenter + axis * halfCyl;
        var lMin = Vector3.Min(p0, p1) - new Vector3(localRadius);
        var lMax = Vector3.Max(p0, p1) + new Vector3(localRadius);
        Scene3DSceneBuilder.TransformAabb(lMin, lMax, worldMatrix, out var wMin, out var wMax);
        if (!IsFiniteAabb(wMin, wMax)) return;

        EnsureTypedCapacity(ref _capsules, _capsuleCount + 1);
        int payloadIdx = _capsuleCount++;
        _capsules![payloadIdx] = new Scene3DCapsuleColliderData(p0, p1, localRadius, direction, in worldMatrix, in invWorld);
        AddBroadPhaseEntry(wMin, wMax, Scene3DColliderShapeType.Capsule, BuildFlags(isActive, isTrigger, isVisualFallback), layer, payloadIdx, sourceItemIndex);
    }

    public void AddMeshColliderInstance(
        int bvhAssetIndex,
        in Matrix4x4 worldMatrix,
        int layer = 0,
        bool isActive = true,
        bool isTrigger = false,
        bool isVisualFallback = false,
        int sourceItemIndex = -1)
    {
        if ((uint)bvhAssetIndex >= (uint)_meshBvhs.Count || !Matrix4x4.Invert(worldMatrix, out var invWorld))
            return;
        var bvh = _meshBvhs[bvhAssetIndex];
        Scene3DSceneBuilder.TransformAabb(bvh.LocalMin, bvh.LocalMax, worldMatrix, out var wMin, out var wMax);
        if (!IsFiniteAabb(wMin, wMax)) return;

        float maxScale = Scene3DColliderIndex.ExtractMaxScale(in worldMatrix);
        float minScale = Scene3DColliderIndex.ExtractMinScale(in worldMatrix);
        EnsureTypedCapacity(ref _meshInstances, _meshInstanceCount + 1);
        int payloadIdx = _meshInstanceCount++;
        _meshInstances![payloadIdx] = new Scene3DMeshColliderInstanceData(bvhAssetIndex, maxScale, minScale, in worldMatrix, in invWorld);
        AddBroadPhaseEntry(wMin, wMax, Scene3DColliderShapeType.Mesh, BuildFlags(isActive, isTrigger, isVisualFallback), layer, payloadIdx, sourceItemIndex);
    }

    public void AddTerrainColliderInstance(
        int terrainAssetIndex,
        in Matrix4x4 worldMatrix,
        int layer = 0,
        bool isActive = true,
        bool isTrigger = false,
        int sourceItemIndex = -1,
        bool isVisualFallback = false)
    {
        if ((uint)terrainAssetIndex >= (uint)_terrainAssets.Count || !Matrix4x4.Invert(worldMatrix, out var invWorld))
            return;
        var asset = _terrainAssets[terrainAssetIndex];
        Scene3DSceneBuilder.TransformAabb(asset.LocalMin, asset.LocalMax, worldMatrix, out var wMin, out var wMax);
        if (!IsFiniteAabb(wMin, wMax)) return;

        EnsureTypedCapacity(ref _terrainInstances, _terrainInstanceCount + 1);
        int payloadIdx = _terrainInstanceCount++;
        _terrainInstances![payloadIdx] = new Scene3DTerrainColliderInstanceData(terrainAssetIndex, in worldMatrix, in invWorld);
        AddBroadPhaseEntry(wMin, wMax, Scene3DColliderShapeType.Terrain, BuildFlags(isActive, isTrigger, isVisualFallback), layer, payloadIdx, sourceItemIndex);
    }

    public Scene3DColliderIndex Build()
    {
        if (_built) throw new InvalidOperationException("Scene3DColliderIndexBuilder.Build() can only be called once.");
        _built = true;

        var bMin = _count > 0 ? _boundsMin : Vector3.Zero;
        var bMax = _count > 0 ? _boundsMax : Vector3.Zero;

        var index = new Scene3DColliderIndex(
            _minX!, _minY!, _minZ!,
            _maxX!, _maxY!, _maxZ!,
            _shapeTypes!, _flags!, _layers!,
            _payloadIndices!, _sourceItemIndices!, _count,
            _boxes, _boxCount,
            _spheres, _sphereCount,
            _capsules, _capsuleCount,
            _meshInstances, _meshInstanceCount,
            _terrainInstances, _terrainInstanceCount,
            _meshBvhs.Count > 0 ? _meshBvhs.ToArray() : null, _meshBvhs.Count, _totalMeshTriangles,
            _terrainAssets.Count > 0 ? _terrainAssets.ToArray() : null, _terrainAssets.Count,
            bMin, bMax,
            _hasAnyMeshBvhUniqueKey ? _meshBvhUniqueKeys.ToArray() : null,
            _hasAnyTerrainAssetKey ? _terrainAssetKeys.ToArray() : null);

        // Ownership transferred to Scene3DColliderIndex
        _minX = _minY = _minZ = _maxX = _maxY = _maxZ = null;
        _shapeTypes = _flags = _layers = null;
        _payloadIndices = _sourceItemIndices = null;
        _boxes = null; _spheres = null; _capsules = null; _meshInstances = null; _terrainInstances = null;
        _meshBvhs.Clear();
        _meshBvhUniqueKeys.Clear();
        _terrainAssets.Clear();
        _terrainAssetKeys.Clear();
        return index;
    }

    private void AddBroadPhaseEntry(
        Vector3 wMin, Vector3 wMax, Scene3DColliderShapeType shape,
        Scene3DColliderFlags flags, int layer, int payloadIdx, int sourceItemIndex)
    {
        EnsureBroadPhaseCapacity(_count + 1);
        int i = _count++;
        _minX![i] = wMin.X; _minY![i] = wMin.Y; _minZ![i] = wMin.Z;
        _maxX![i] = wMax.X; _maxY![i] = wMax.Y; _maxZ![i] = wMax.Z;
        _shapeTypes![i] = (byte)shape;
        _flags![i] = (byte)flags;
        _layers![i] = (byte)Math.Clamp(layer, 0, 31);
        _payloadIndices![i] = payloadIdx;
        _sourceItemIndices![i] = sourceItemIndex;
        _boundsMin = Vector3.Min(_boundsMin, wMin);
        _boundsMax = Vector3.Max(_boundsMax, wMax);
    }

    private static Scene3DColliderFlags BuildFlags(bool isActive, bool isTrigger, bool isVisualFallback)
    {
        var f = Scene3DColliderFlags.None;
        if (isActive) f |= Scene3DColliderFlags.IsActive;
        if (isTrigger) f |= Scene3DColliderFlags.IsTrigger;
        if (isVisualFallback) f |= Scene3DColliderFlags.IsVisualFallback;
        return f;
    }

    private static bool IsFiniteAabb(Vector3 min, Vector3 max) =>
        float.IsFinite(min.X) && float.IsFinite(min.Y) && float.IsFinite(min.Z)
        && float.IsFinite(max.X) && float.IsFinite(max.Y) && float.IsFinite(max.Z);

    private void EnsureBroadPhaseCapacity(int required)
    {
        if (required <= _minX!.Length) return;
        int nextCap = Math.Max(required, _minX.Length * 2);
        GrowPool(ref _minX, _count, nextCap);
        GrowPool(ref _minY, _count, nextCap);
        GrowPool(ref _minZ, _count, nextCap);
        GrowPool(ref _maxX, _count, nextCap);
        GrowPool(ref _maxY, _count, nextCap);
        GrowPool(ref _maxZ, _count, nextCap);
        GrowPool(ref _shapeTypes, _count, nextCap);
        GrowPool(ref _flags, _count, nextCap);
        GrowPool(ref _layers, _count, nextCap);
        GrowPool(ref _payloadIndices, _count, nextCap);
        GrowPool(ref _sourceItemIndices, _count, nextCap);
    }

    private static void EnsureTypedCapacity<T>(ref T[]? arr, int required) where T : unmanaged
    {
        if (arr == null)
        {
            arr = Scene3DMemoryLessPool.Rent<T>(Math.Max(16, required));
            return;
        }
        if (required <= arr.Length) return;
        int nextCap = Math.Max(required, arr.Length * 2);
        GrowPool(ref arr, required - 1, nextCap);
    }

    private static void GrowPool<T>(ref T[]? arr, int copyCount, int newCap) where T : unmanaged
    {
        var next = Scene3DMemoryLessPool.Rent<T>(newCap);
        if (arr != null)
        {
            if (copyCount > 0) Array.Copy(arr, 0, next, 0, copyCount);
            Scene3DMemoryLessPool.Return(arr);
        }
        arr = next;
    }

    public void Dispose()
    {
        if (_built) return;
        _built = true;
        ReturnPool(ref _minX); ReturnPool(ref _minY); ReturnPool(ref _minZ);
        ReturnPool(ref _maxX); ReturnPool(ref _maxY); ReturnPool(ref _maxZ);
        ReturnPool(ref _shapeTypes); ReturnPool(ref _flags); ReturnPool(ref _layers);
        ReturnPool(ref _payloadIndices); ReturnPool(ref _sourceItemIndices);
        ReturnPool(ref _boxes); ReturnPool(ref _spheres); ReturnPool(ref _capsules);
        ReturnPool(ref _meshInstances); ReturnPool(ref _terrainInstances);
        for (int i = 0; i < _meshBvhs.Count; i++) _meshBvhs[i].ReleaseRef();
        for (int i = 0; i < _terrainAssets.Count; i++) _terrainAssets[i].ReleaseRef();
        _meshBvhs.Clear();
        _meshBvhUniqueKeys.Clear();
        _terrainAssets.Clear();
        _terrainAssetKeys.Clear();
    }

    private static void ReturnPool<T>(ref T[]? arr) where T : unmanaged
    {
        if (arr != null)
        {
            Scene3DMemoryLessPool.Return(arr);
            arr = null;
        }
    }
}
