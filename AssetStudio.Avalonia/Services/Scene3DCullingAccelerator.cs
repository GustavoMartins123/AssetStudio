#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// Live per-item bounds and activity override passed to <see cref="Scene3DCullingAccelerator"/>
/// so animated or gizmo-edited items always cull against their current world-space AABB.
/// </summary>
public readonly record struct Scene3DCullingDynamicOverride(
    Matrix4x4 WorldMatrix,
    Vector3 WorldMin,
    Vector3 WorldMax,
    bool IsActive);

/// <summary>
/// Compact 32-byte flat LBVH node stored in pre-order DFS layout:
/// when <see cref="Count"/> &gt; 0 the node is a leaf spanning <c>[FirstOrRight .. FirstOrRight + Count)</c>;
/// when <see cref="Count"/> == 0 the node is internal with left child at <c>nodeIndex + 1</c> and right child at <see cref="FirstOrRight"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct Scene3DLbvhNode
{
    public float MinX;
    public float MinY;
    public float MinZ;
    public float MaxX;
    public float MaxY;
    public float MaxZ;
    public int FirstOrRight;
    public int Count;
}

/// <summary>
/// Flat 30-bit Morton LBVH (<c>32 B/node</c>, leaf size 16) with zero-allocation stack-based
/// ortho-box, sphere, and frustum queries. Usable both by <see cref="Scene3DCullingAccelerator"/>
/// and directly by shadow renderers over arbitrary right-handed or left-handed AABB sets.
/// </summary>
public sealed class Scene3DFlatLbvh
{
    public const int DefaultLeafSize = 16;

    private Scene3DLbvhNode[] _nodes = Array.Empty<Scene3DLbvhNode>();
    private int[] _orderedSlots = Array.Empty<int>();
    private int[] _nonStandardSlots = Array.Empty<int>();
    private int _nodeCount;
    private int _itemCount;

    // Backing SoA arrays referenced during leaf tests (no extra copy when built from Scene3DCullingAccelerator).
    private float[] _minX = Array.Empty<float>();
    private float[] _minY = Array.Empty<float>();
    private float[] _minZ = Array.Empty<float>();
    private float[] _maxX = Array.Empty<float>();
    private float[] _maxY = Array.Empty<float>();
    private float[] _maxZ = Array.Empty<float>();
    private uint[] _flags = Array.Empty<uint>();
    private int[] _originalIndices = Array.Empty<int>();
    private int[] _lodGroupIndices = Array.Empty<int>();
    private uint[] _lodMasks = Array.Empty<uint>();

    public int NodeCount => _nodeCount;
    public int ItemCount => _itemCount;
    public int NonStandardItemCount => _nonStandardSlots.Length;
    public ReadOnlySpan<Scene3DLbvhNode> Nodes => _nodes.AsSpan(0, _nodeCount);

    /// <summary>
    /// Builds a flat LBVH over SoA slots <c>[0 .. count)</c>.
    /// </summary>
    public static Scene3DFlatLbvh BuildFromSoA(
        int count,
        float[] minX,
        float[] minY,
        float[] minZ,
        float[] maxX,
        float[] maxY,
        float[] maxZ,
        uint[] flags,
        int[] originalIndices,
        int leafSize = DefaultLeafSize,
        int[]? lodGroupIndices = null,
        uint[]? lodMasks = null)
    {
        var bvh = new Scene3DFlatLbvh();
        bvh.RebuildFromSoA(count, minX, minY, minZ, maxX, maxY, maxZ, flags, originalIndices, leafSize, lodGroupIndices, lodMasks);
        return bvh;
    }

    /// <summary>
    /// Rebuilds the LBVH in place over arbitrary <paramref name="mins"/> / <paramref name="maxs"/>
    /// (for example, per-frame shadow caster arrays in Unity left-handed world space).
    /// </summary>
    public void Rebuild(
        ReadOnlySpan<Vector3> mins,
        ReadOnlySpan<Vector3> maxs,
        int leafSize = DefaultLeafSize)
    {
        int count = Math.Min(mins.Length, maxs.Length);
        if (count <= 0)
        {
            _nodeCount = 0;
            _itemCount = 0;
            _nonStandardSlots = Array.Empty<int>();
            return;
        }

        if (_minX.Length < count)
        {
            int cap = Math.Max(count, 64);
            _minX = new float[cap];
            _minY = new float[cap];
            _minZ = new float[cap];
            _maxX = new float[cap];
            _maxY = new float[cap];
            _maxZ = new float[cap];
            _flags = new uint[cap];
            _originalIndices = new int[cap];
        }

        for (int i = 0; i < count; i++)
        {
            var mn = mins[i];
            var mx = maxs[i];
            _minX[i] = mn.X;
            _minY[i] = mn.Y;
            _minZ[i] = mn.Z;
            _maxX[i] = mx.X;
            _maxY[i] = mx.Y;
            _maxZ[i] = mx.Z;
            bool nonStd = !IsStandardFiniteAabb(mn.X, mn.Y, mn.Z, mx.X, mx.Y, mx.Z);
            _flags[i] = Scene3DCullingAccelerator.FlagIsActive
                | Scene3DCullingAccelerator.FlagCastShadows
                | Scene3DCullingAccelerator.FlagHasMesh
                | (nonStd ? Scene3DCullingAccelerator.FlagNonStandardBounds : 0u);
            _originalIndices[i] = i;
        }

        RebuildFromSoA(count, _minX, _minY, _minZ, _maxX, _maxY, _maxZ, _flags, _originalIndices, leafSize);
    }

    internal void RebuildFromSoA(
        int count,
        float[] minX,
        float[] minY,
        float[] minZ,
        float[] maxX,
        float[] maxY,
        float[] maxZ,
        uint[] flags,
        int[] originalIndices,
        int leafSize = DefaultLeafSize,
        int[]? lodGroupIndices = null,
        uint[]? lodMasks = null)
    {
        _minX = minX;
        _minY = minY;
        _minZ = minZ;
        _maxX = maxX;
        _maxY = maxY;
        _maxZ = maxZ;
        _flags = flags;
        _originalIndices = originalIndices;
        _lodGroupIndices = lodGroupIndices ?? Array.Empty<int>();
        _lodMasks = lodMasks ?? Array.Empty<uint>();
        _itemCount = count;
        _nodeCount = 0;

        if (count <= 0)
        {
            _nonStandardSlots = Array.Empty<int>();
            return;
        }

        int clampedLeaf = Math.Max(1, leafSize);

        // Separate standard finite AABBs from any non-finite or inverted AABBs so node bounds stay exact and clean.
        float cMinX = float.PositiveInfinity, cMinY = float.PositiveInfinity, cMinZ = float.PositiveInfinity;
        float cMaxX = float.NegativeInfinity, cMaxY = float.NegativeInfinity, cMaxZ = float.NegativeInfinity;
        int standardCount = 0;
        List<int>? nonStandard = null;

        for (int s = 0; s < count; s++)
        {
            if ((flags[s] & Scene3DCullingAccelerator.FlagNonStandardBounds) != 0)
            {
                nonStandard ??= new List<int>(4);
                nonStandard.Add(s);
                continue;
            }

            float cx = (minX[s] + maxX[s]) * 0.5f;
            float cy = (minY[s] + maxY[s]) * 0.5f;
            float cz = (minZ[s] + maxZ[s]) * 0.5f;
            if (!float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(cz))
            {
                nonStandard ??= new List<int>(4);
                nonStandard.Add(s);
                continue;
            }

            if (cx < cMinX) cMinX = cx;
            if (cy < cMinY) cMinY = cy;
            if (cz < cMinZ) cMinZ = cz;
            if (cx > cMaxX) cMaxX = cx;
            if (cy > cMaxY) cMaxY = cy;
            if (cz > cMaxZ) cMaxZ = cz;
            standardCount++;
        }

        _nonStandardSlots = nonStandard != null ? nonStandard.ToArray() : Array.Empty<int>();
        if (standardCount == 0)
        {
            return;
        }

        if (_orderedSlots.Length < standardCount)
        {
            _orderedSlots = new int[standardCount];
        }

        var mortonCodes = ArrayPool<uint>.Shared.Rent(standardCount);
        var scratchCodes = ArrayPool<uint>.Shared.Rent(standardCount);
        var scratchSlots = ArrayPool<int>.Shared.Rent(standardCount);
        try
        {
            float extX = cMaxX - cMinX;
            float extY = cMaxY - cMinY;
            float extZ = cMaxZ - cMinZ;
            float invX = float.IsFinite(extX) && extX > 1e-6f ? 1023f / extX : 0f;
            float invY = float.IsFinite(extY) && extY > 1e-6f ? 1023f / extY : 0f;
            float invZ = float.IsFinite(extZ) && extZ > 1e-6f ? 1023f / extZ : 0f;

            int write = 0;
            for (int s = 0; s < count; s++)
            {
                if ((flags[s] & Scene3DCullingAccelerator.FlagNonStandardBounds) != 0)
                {
                    continue;
                }

                float cx = (minX[s] + maxX[s]) * 0.5f;
                float cy = (minY[s] + maxY[s]) * 0.5f;
                float cz = (minZ[s] + maxZ[s]) * 0.5f;
                if (!float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(cz))
                {
                    continue;
                }

                uint qx = (uint)Math.Clamp((int)((cx - cMinX) * invX), 0, 1023);
                uint qy = (uint)Math.Clamp((int)((cy - cMinY) * invY), 0, 1023);
                uint qz = (uint)Math.Clamp((int)((cz - cMinZ) * invZ), 0, 1023);
                mortonCodes[write] = (ExpandBits10(qx) << 2) | (ExpandBits10(qy) << 1) | ExpandBits10(qz);
                _orderedSlots[write] = s;
                write++;
            }

            // 3-pass 10-bit LSD radix sort (30-bit Morton codes -> O(N), zero comparisons).
            RadixSortMorton30(mortonCodes, _orderedSlots, scratchCodes, scratchSlots, standardCount);

            // Max nodes for a binary tree over ceil(standardCount / leafSize) leaves is 2 * leafCount - 1 (plus headroom for uneven Morton splits).
            int maxNodes = Math.Max(4, standardCount * 2);
            if (_nodes.Length < maxNodes)
            {
                _nodes = new Scene3DLbvhNode[maxNodes];
            }

            _nodeCount = 0;
            BuildNodeRecursive(mortonCodes, 0, standardCount, clampedLeaf);
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(mortonCodes, clearArray: false);
            ArrayPool<uint>.Shared.Return(scratchCodes, clearArray: false);
            ArrayPool<int>.Shared.Return(scratchSlots, clearArray: false);
        }
    }

    private int BuildNodeRecursive(uint[] mortonCodes, int first, int count, int leafSize)
    {
        int nodeIdx = _nodeCount++;
        if (nodeIdx >= _nodes.Length)
        {
            Array.Resize(ref _nodes, _nodes.Length * 2);
        }

        if (count <= leafSize)
        {
            float mnX = float.PositiveInfinity, mnY = float.PositiveInfinity, mnZ = float.PositiveInfinity;
            float mxX = float.NegativeInfinity, mxY = float.NegativeInfinity, mxZ = float.NegativeInfinity;
            int end = first + count;
            for (int i = first; i < end; i++)
            {
                int slot = _orderedSlots[i];
                float x0 = _minX[slot];
                float y0 = _minY[slot];
                float z0 = _minZ[slot];
                float x1 = _maxX[slot];
                float y1 = _maxY[slot];
                float z1 = _maxZ[slot];
                if (x0 < mnX) mnX = x0;
                if (y0 < mnY) mnY = y0;
                if (z0 < mnZ) mnZ = z0;
                if (x1 > mxX) mxX = x1;
                if (y1 > mxY) mxY = y1;
                if (z1 > mxZ) mxZ = z1;
            }

            _nodes[nodeIdx] = new Scene3DLbvhNode
            {
                MinX = mnX,
                MinY = mnY,
                MinZ = mnZ,
                MaxX = mxX,
                MaxY = mxY,
                MaxZ = mxZ,
                FirstOrRight = first,
                Count = count
            };
            return nodeIdx;
        }

        int split = FindMortonSplit(mortonCodes, first, first + count - 1);
        int leftCount = split - first;
        int rightCount = count - leftCount;

        // Pre-order DFS: left child is always nodeIdx + 1.
        int leftIdx = BuildNodeRecursive(mortonCodes, first, leftCount, leafSize);
        int rightIdx = BuildNodeRecursive(mortonCodes, split, rightCount, leafSize);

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
    /// Queries all items whose world AABB intersects the oriented orthographic box defined by
    /// <paramref name="lightRight"/>, <paramref name="lightUp"/>, <paramref name="lightForward"/> and
    /// <c>[minX..maxX] x [minY..maxY] x [minZ..maxZ]</c>, simultaneously computing the tight maximum Z
    /// extent (<paramref name="maxCasterZ"/>) of all matching items along <paramref name="lightForward"/>.
    /// </summary>
    public void QueryOrthoBox(
        Vector3 lightRight,
        Vector3 lightUp,
        Vector3 lightForward,
        float minX,
        float maxX,
        float minY,
        float maxY,
        float minZ,
        float maxZ,
        List<int> outIndices,
        out float maxCasterZ,
        bool shadowCastersOnly = true,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        ArgumentNullException.ThrowIfNull(outIndices);
        float rx = lightRight.X, ry = lightRight.Y, rz = lightRight.Z;
        float ux = lightUp.X, uy = lightUp.Y, uz = lightUp.Z;
        float fx = lightForward.X, fy = lightForward.Y, fz = lightForward.Z;
        float bestMaxZ = float.NegativeInfinity;
        bool filterLod = !activeLodMasks.IsEmpty && _lodGroupIndices.Length > 0;

        if (_nodeCount > 0)
        {
            Span<int> stack = stackalloc int[128];
            int[]? pooledStack = null;
            int sp = 0;
            stack[sp++] = 0;

            var nodes = _nodes;
            var ordered = _orderedSlots;
            var minXArr = _minX;
            var minYArr = _minY;
            var minZArr = _minZ;
            var maxXArr = _maxX;
            var maxYArr = _maxY;
            var maxZArr = _maxZ;
            var flagsArr = _flags;
            var origArr = _originalIndices;

            try
            {
                while (sp > 0)
                {
                    int nodeIdx = stack[--sp];
                    ref readonly var node = ref nodes[nodeIdx];
                    if (!IntersectsOrthoBox(
                        node.MinX, node.MinY, node.MinZ, node.MaxX, node.MaxY, node.MaxZ,
                        rx, ry, rz, ux, uy, uz, fx, fy, fz,
                        minX, maxX, minY, maxY, minZ, maxZ, out _))
                    {
                        continue;
                    }

                    if (node.Count > 0)
                    {
                        int end = node.FirstOrRight + node.Count;
                        for (int i = node.FirstOrRight; i < end; i++)
                        {
                            int slot = ordered[i];
                            if (!MatchesShadowQueryFilter(flagsArr[slot], shadowCastersOnly, visibleLayerMask))
                            {
                                continue;
                            }
                            if (filterLod && !MatchesLodFilter(slot, activeLodMasks))
                            {
                                continue;
                            }

                            if (IntersectsOrthoBox(
                                minXArr[slot], minYArr[slot], minZArr[slot], maxXArr[slot], maxYArr[slot], maxZArr[slot],
                                rx, ry, rz, ux, uy, uz, fx, fy, fz,
                                minX, maxX, minY, maxY, minZ, maxZ, out float itemMaxZ))
                            {
                                outIndices.Add(origArr[slot]);
                                if (itemMaxZ > bestMaxZ)
                                {
                                    bestMaxZ = itemMaxZ;
                                }
                            }
                        }
                    }
                    else
                    {
                        if (sp + 2 > stack.Length)
                        {
                            pooledStack = GrowTraversalStack(stack, sp, pooledStack);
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

        if (_nonStandardSlots.Length > 0)
        {
            for (int i = 0; i < _nonStandardSlots.Length; i++)
            {
                int slot = _nonStandardSlots[i];
                if (!MatchesShadowQueryFilter(_flags[slot], shadowCastersOnly, visibleLayerMask))
                {
                    continue;
                }
                if (filterLod && !MatchesLodFilter(slot, activeLodMasks))
                {
                    continue;
                }

                if (IntersectsOrthoBox(
                    _minX[slot], _minY[slot], _minZ[slot], _maxX[slot], _maxY[slot], _maxZ[slot],
                    rx, ry, rz, ux, uy, uz, fx, fy, fz,
                    minX, maxX, minY, maxY, minZ, maxZ, out float itemMaxZ))
                {
                    outIndices.Add(_originalIndices[slot]);
                    if (itemMaxZ > bestMaxZ)
                    {
                        bestMaxZ = itemMaxZ;
                    }
                }
            }
        }

        maxCasterZ = bestMaxZ;
    }

    /// <summary>
    /// Callback overload of <see cref="QueryOrthoBox(Vector3, Vector3, Vector3, float, float, float, float, float, float, List{int}, out float, bool, ulong, ReadOnlySpan{uint})"/>
    /// for callers that hash or draw casters directly without materializing an intermediate list.
    /// </summary>
    public void QueryOrthoBox(
        Vector3 lightRight,
        Vector3 lightUp,
        Vector3 lightForward,
        float minX,
        float maxX,
        float minY,
        float maxY,
        float minZ,
        float maxZ,
        Action<int> onIndex,
        out float maxCasterZ,
        bool shadowCastersOnly = true,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        ArgumentNullException.ThrowIfNull(onIndex);
        float rx = lightRight.X, ry = lightRight.Y, rz = lightRight.Z;
        float ux = lightUp.X, uy = lightUp.Y, uz = lightUp.Z;
        float fx = lightForward.X, fy = lightForward.Y, fz = lightForward.Z;
        float bestMaxZ = float.NegativeInfinity;
        bool filterLod = !activeLodMasks.IsEmpty && _lodGroupIndices.Length > 0;

        if (_nodeCount > 0)
        {
            Span<int> stack = stackalloc int[128];
            int[]? pooledStack = null;
            int sp = 0;
            stack[sp++] = 0;

            var nodes = _nodes;
            var ordered = _orderedSlots;
            var minXArr = _minX;
            var minYArr = _minY;
            var minZArr = _minZ;
            var maxXArr = _maxX;
            var maxYArr = _maxY;
            var maxZArr = _maxZ;
            var flagsArr = _flags;
            var origArr = _originalIndices;

            try
            {
                while (sp > 0)
                {
                    int nodeIdx = stack[--sp];
                    ref readonly var node = ref nodes[nodeIdx];
                    if (!IntersectsOrthoBox(
                        node.MinX, node.MinY, node.MinZ, node.MaxX, node.MaxY, node.MaxZ,
                        rx, ry, rz, ux, uy, uz, fx, fy, fz,
                        minX, maxX, minY, maxY, minZ, maxZ, out _))
                    {
                        continue;
                    }

                    if (node.Count > 0)
                    {
                        int end = node.FirstOrRight + node.Count;
                        for (int i = node.FirstOrRight; i < end; i++)
                        {
                            int slot = ordered[i];
                            if (!MatchesShadowQueryFilter(flagsArr[slot], shadowCastersOnly, visibleLayerMask))
                            {
                                continue;
                            }
                            if (filterLod && !MatchesLodFilter(slot, activeLodMasks))
                            {
                                continue;
                            }

                            if (IntersectsOrthoBox(
                                minXArr[slot], minYArr[slot], minZArr[slot], maxXArr[slot], maxYArr[slot], maxZArr[slot],
                                rx, ry, rz, ux, uy, uz, fx, fy, fz,
                                minX, maxX, minY, maxY, minZ, maxZ, out float itemMaxZ))
                            {
                                onIndex(origArr[slot]);
                                if (itemMaxZ > bestMaxZ)
                                {
                                    bestMaxZ = itemMaxZ;
                                }
                            }
                        }
                    }
                    else
                    {
                        if (sp + 2 > stack.Length)
                        {
                            pooledStack = GrowTraversalStack(stack, sp, pooledStack);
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

        if (_nonStandardSlots.Length > 0)
        {
            for (int i = 0; i < _nonStandardSlots.Length; i++)
            {
                int slot = _nonStandardSlots[i];
                if (!MatchesShadowQueryFilter(_flags[slot], shadowCastersOnly, visibleLayerMask))
                {
                    continue;
                }
                if (filterLod && !MatchesLodFilter(slot, activeLodMasks))
                {
                    continue;
                }

                if (IntersectsOrthoBox(
                    _minX[slot], _minY[slot], _minZ[slot], _maxX[slot], _maxY[slot], _maxZ[slot],
                    rx, ry, rz, ux, uy, uz, fx, fy, fz,
                    minX, maxX, minY, maxY, minZ, maxZ, out float itemMaxZ))
                {
                    onIndex(_originalIndices[slot]);
                    if (itemMaxZ > bestMaxZ)
                    {
                        bestMaxZ = itemMaxZ;
                    }
                }
            }
        }

        maxCasterZ = bestMaxZ;
    }

    /// <summary>
    /// Queries all items whose world AABB intersects the sphere (<paramref name="center"/>, <paramref name="radius"/>).
    /// </summary>
    public void QuerySphere(
        Vector3 center,
        float radius,
        List<int> outIndices,
        bool shadowCastersOnly = true,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        ArgumentNullException.ThrowIfNull(outIndices);
        if (radius < 0f || float.IsNaN(radius) || !float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
        {
            return;
        }

        float cx = center.X, cy = center.Y, cz = center.Z;
        float radiusSq = radius * radius;
        bool filterLod = !activeLodMasks.IsEmpty && _lodGroupIndices.Length > 0;

        if (_nodeCount > 0)
        {
            Span<int> stack = stackalloc int[128];
            int[]? pooledStack = null;
            int sp = 0;
            stack[sp++] = 0;

            var nodes = _nodes;
            var ordered = _orderedSlots;
            var minXArr = _minX;
            var minYArr = _minY;
            var minZArr = _minZ;
            var maxXArr = _maxX;
            var maxYArr = _maxY;
            var maxZArr = _maxZ;
            var flagsArr = _flags;
            var origArr = _originalIndices;

            try
            {
                while (sp > 0)
                {
                    int nodeIdx = stack[--sp];
                    ref readonly var node = ref nodes[nodeIdx];
                    if (!IntersectsSphereSq(node.MinX, node.MinY, node.MinZ, node.MaxX, node.MaxY, node.MaxZ, cx, cy, cz, radiusSq))
                    {
                        continue;
                    }

                    if (node.Count > 0)
                    {
                        int end = node.FirstOrRight + node.Count;
                        for (int i = node.FirstOrRight; i < end; i++)
                        {
                            int slot = ordered[i];
                            if (!MatchesShadowQueryFilter(flagsArr[slot], shadowCastersOnly, visibleLayerMask))
                            {
                                continue;
                            }
                            if (filterLod && !MatchesLodFilter(slot, activeLodMasks))
                            {
                                continue;
                            }

                            if (IntersectsSphereSq(minXArr[slot], minYArr[slot], minZArr[slot], maxXArr[slot], maxYArr[slot], maxZArr[slot], cx, cy, cz, radiusSq))
                            {
                                outIndices.Add(origArr[slot]);
                            }
                        }
                    }
                    else
                    {
                        if (sp + 2 > stack.Length)
                        {
                            pooledStack = GrowTraversalStack(stack, sp, pooledStack);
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

        if (_nonStandardSlots.Length > 0)
        {
            for (int i = 0; i < _nonStandardSlots.Length; i++)
            {
                int slot = _nonStandardSlots[i];
                if (!MatchesShadowQueryFilter(_flags[slot], shadowCastersOnly, visibleLayerMask))
                {
                    continue;
                }
                if (filterLod && !MatchesLodFilter(slot, activeLodMasks))
                {
                    continue;
                }

                if (IntersectsSphereSq(_minX[slot], _minY[slot], _minZ[slot], _maxX[slot], _maxY[slot], _maxZ[slot], cx, cy, cz, radiusSq))
                {
                    outIndices.Add(_originalIndices[slot]);
                }
            }
        }
    }

    /// <summary>
    /// Callback overload of <see cref="QuerySphere(Vector3, float, List{int}, bool, ulong, ReadOnlySpan{uint})"/>.
    /// </summary>
    public void QuerySphere(
        Vector3 center,
        float radius,
        Action<int> onIndex,
        bool shadowCastersOnly = true,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        ArgumentNullException.ThrowIfNull(onIndex);
        if (radius < 0f || float.IsNaN(radius) || !float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
        {
            return;
        }

        float cx = center.X, cy = center.Y, cz = center.Z;
        float radiusSq = radius * radius;
        bool filterLod = !activeLodMasks.IsEmpty && _lodGroupIndices.Length > 0;

        if (_nodeCount > 0)
        {
            Span<int> stack = stackalloc int[128];
            int[]? pooledStack = null;
            int sp = 0;
            stack[sp++] = 0;

            var nodes = _nodes;
            var ordered = _orderedSlots;
            var minXArr = _minX;
            var minYArr = _minY;
            var minZArr = _minZ;
            var maxXArr = _maxX;
            var maxYArr = _maxY;
            var maxZArr = _maxZ;
            var flagsArr = _flags;
            var origArr = _originalIndices;

            try
            {
                while (sp > 0)
                {
                    int nodeIdx = stack[--sp];
                    ref readonly var node = ref nodes[nodeIdx];
                    if (!IntersectsSphereSq(node.MinX, node.MinY, node.MinZ, node.MaxX, node.MaxY, node.MaxZ, cx, cy, cz, radiusSq))
                    {
                        continue;
                    }

                    if (node.Count > 0)
                    {
                        int end = node.FirstOrRight + node.Count;
                        for (int i = node.FirstOrRight; i < end; i++)
                        {
                            int slot = ordered[i];
                            if (!MatchesShadowQueryFilter(flagsArr[slot], shadowCastersOnly, visibleLayerMask))
                            {
                                continue;
                            }
                            if (filterLod && !MatchesLodFilter(slot, activeLodMasks))
                            {
                                continue;
                            }

                            if (IntersectsSphereSq(minXArr[slot], minYArr[slot], minZArr[slot], maxXArr[slot], maxYArr[slot], maxZArr[slot], cx, cy, cz, radiusSq))
                            {
                                onIndex(origArr[slot]);
                            }
                        }
                    }
                    else
                    {
                        if (sp + 2 > stack.Length)
                        {
                            pooledStack = GrowTraversalStack(stack, sp, pooledStack);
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

        if (_nonStandardSlots.Length > 0)
        {
            for (int i = 0; i < _nonStandardSlots.Length; i++)
            {
                int slot = _nonStandardSlots[i];
                if (!MatchesShadowQueryFilter(_flags[slot], shadowCastersOnly, visibleLayerMask))
                {
                    continue;
                }
                if (filterLod && !MatchesLodFilter(slot, activeLodMasks))
                {
                    continue;
                }

                if (IntersectsSphereSq(_minX[slot], _minY[slot], _minZ[slot], _maxX[slot], _maxY[slot], _maxZ[slot], cx, cy, cz, radiusSq))
                {
                    onIndex(_originalIndices[slot]);
                }
            }
        }
    }

    /// <summary>
    /// Queries all items intersecting <paramref name="frustum"/> with full-inside subtree fast acceptance
    /// and bit-exact leaf parity against <see cref="ViewFrustum.IntersectsAabb"/>.
    /// </summary>
    public void QueryFrustum(
        in ViewFrustum frustum,
        List<int> outIndices,
        bool includeRenderers = true,
        bool includeColliders = true,
        bool includeTriggers = true,
        bool includeShadowsOnly = false,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        ArgumentNullException.ThrowIfNull(outIndices);
        var p0 = frustum.Left;
        var p1 = frustum.Right;
        var p2 = frustum.Bottom;
        var p3 = frustum.Top;
        var p4 = frustum.Near;
        var p5 = frustum.Far;
        bool filterLod = !activeLodMasks.IsEmpty && _lodGroupIndices.Length > 0;

        if (_nodeCount > 0)
        {
            // High bit (int.MinValue) marks subtrees proven wholly inside all 6 frustum planes.
            Span<int> stack = stackalloc int[128];
            int[]? pooledStack = null;
            int sp = 0;
            stack[sp++] = 0;

            var nodes = _nodes;
            var ordered = _orderedSlots;
            var minXArr = _minX;
            var minYArr = _minY;
            var minZArr = _minZ;
            var maxXArr = _maxX;
            var maxYArr = _maxY;
            var maxZArr = _maxZ;
            var flagsArr = _flags;
            var origArr = _originalIndices;

            try
            {
                while (sp > 0)
                {
                    int entry = stack[--sp];
                    bool fullyInside = entry < 0;
                    int nodeIdx = entry & 0x7FFFFFFF;
                    ref readonly var node = ref nodes[nodeIdx];

                    if (!fullyInside)
                    {
                        int classify = ClassifyAabbFrustum(
                            node.MinX, node.MinY, node.MinZ, node.MaxX, node.MaxY, node.MaxZ,
                            p0, p1, p2, p3, p4, p5);
                        if (classify < 0)
                        {
                            continue;
                        }
                        fullyInside = classify > 0;
                    }

                    if (node.Count > 0)
                    {
                        int end = node.FirstOrRight + node.Count;
                        if (fullyInside)
                        {
                            for (int i = node.FirstOrRight; i < end; i++)
                            {
                                int slot = ordered[i];
                                if (MatchesFrustumQueryFilter(flagsArr[slot], includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask)
                                    && (!filterLod || MatchesLodFilter(slot, activeLodMasks)))
                                {
                                    outIndices.Add(origArr[slot]);
                                }
                            }
                        }
                        else
                        {
                            for (int i = node.FirstOrRight; i < end; i++)
                            {
                                int slot = ordered[i];
                                if (!MatchesFrustumQueryFilter(flagsArr[slot], includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask))
                                {
                                    continue;
                                }
                                if (filterLod && !MatchesLodFilter(slot, activeLodMasks))
                                {
                                    continue;
                                }

                                if (IntersectsFrustumScalar(
                                    minXArr[slot], minYArr[slot], minZArr[slot], maxXArr[slot], maxYArr[slot], maxZArr[slot],
                                    p0, p1, p2, p3, p4, p5))
                                {
                                    outIndices.Add(origArr[slot]);
                                }
                            }
                        }
                    }
                    else
                    {
                        if (sp + 2 > stack.Length)
                        {
                            pooledStack = GrowTraversalStack(stack, sp, pooledStack);
                            stack = pooledStack;
                        }
                        int insideBit = fullyInside ? int.MinValue : 0;
                        stack[sp++] = node.FirstOrRight | insideBit;
                        stack[sp++] = (nodeIdx + 1) | insideBit;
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

        if (_nonStandardSlots.Length > 0)
        {
            for (int i = 0; i < _nonStandardSlots.Length; i++)
            {
                int slot = _nonStandardSlots[i];
                if (!MatchesFrustumQueryFilter(_flags[slot], includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask))
                {
                    continue;
                }
                if (filterLod && !MatchesLodFilter(slot, activeLodMasks))
                {
                    continue;
                }

                if (frustum.IntersectsAabb(
                    new Vector3(_minX[slot], _minY[slot], _minZ[slot]),
                    new Vector3(_maxX[slot], _maxY[slot], _maxZ[slot])))
                {
                    outIndices.Add(_originalIndices[slot]);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int[] GrowTraversalStack(ReadOnlySpan<int> current, int count, int[]? previousPooled)
    {
        int[] next = ArrayPool<int>.Shared.Rent(current.Length * 2);
        current.Slice(0, count).CopyTo(next);
        if (previousPooled != null)
        {
            ArrayPool<int>.Shared.Return(previousPooled, clearArray: false);
        }
        return next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchesLodFilter(int slot, ReadOnlySpan<uint> activeLodMasks)
    {
        int groupIdx = _lodGroupIndices[slot];
        if (groupIdx < 0)
        {
            return true;
        }

        return (uint)groupIdx < (uint)activeLodMasks.Length
            && (_lodMasks[slot] & activeLodMasks[groupIdx]) != 0u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsStandardFiniteAabb(float minX, float minY, float minZ, float maxX, float maxY, float maxZ)
    {
        return float.IsFinite(minX) && float.IsFinite(minY) && float.IsFinite(minZ)
            && float.IsFinite(maxX) && float.IsFinite(maxY) && float.IsFinite(maxZ)
            && minX <= maxX && minY <= maxY && minZ <= maxZ;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesShadowQueryFilter(uint flags, bool shadowCastersOnly, ulong visibleLayerMask)
    {
        if (shadowCastersOnly && (flags & (Scene3DCullingAccelerator.FlagIsCollider | Scene3DCullingAccelerator.FlagCastShadows)) != Scene3DCullingAccelerator.FlagCastShadows)
        {
            return false;
        }

        if (visibleLayerMask != ulong.MaxValue)
        {
            int layer = (int)(flags & Scene3DCullingAccelerator.LayerMask);
            if (((visibleLayerMask >> layer) & 1UL) == 0)
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesFrustumQueryFilter(
        uint flags,
        bool includeRenderers,
        bool includeColliders,
        bool includeTriggers,
        bool includeShadowsOnly,
        ulong visibleLayerMask)
    {
        bool isCollider = (flags & Scene3DCullingAccelerator.FlagIsCollider) != 0;
        if (isCollider)
        {
            if (!includeColliders) return false;
            if ((flags & Scene3DCullingAccelerator.FlagIsTrigger) != 0 && !includeTriggers) return false;
        }
        else
        {
            if (!includeRenderers) return false;
            if ((flags & Scene3DCullingAccelerator.FlagIsShadowsOnly) != 0 && !includeShadowsOnly) return false;
        }

        if (visibleLayerMask != ulong.MaxValue)
        {
            int layer = (int)(flags & Scene3DCullingAccelerator.LayerMask);
            if (((visibleLayerMask >> layer) & 1UL) == 0)
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IntersectsOrthoBox(
        float bMinX, float bMinY, float bMinZ,
        float bMaxX, float bMaxY, float bMaxZ,
        float rx, float ry, float rz,
        float ux, float uy, float uz,
        float fx, float fy, float fz,
        float minX, float maxX,
        float minY, float maxY,
        float minZ, float maxZ,
        out float pMaxZ)
    {
        float pMinX = (rx >= 0f ? bMinX : bMaxX) * rx + (ry >= 0f ? bMinY : bMaxY) * ry + (rz >= 0f ? bMinZ : bMaxZ) * rz;
        float pMaxX = (rx >= 0f ? bMaxX : bMinX) * rx + (ry >= 0f ? bMaxY : bMinY) * ry + (rz >= 0f ? bMaxZ : bMinZ) * rz;
        if (!(pMaxX >= minX && pMinX <= maxX))
        {
            pMaxZ = float.NegativeInfinity;
            return false;
        }

        float pMinY = (ux >= 0f ? bMinX : bMaxX) * ux + (uy >= 0f ? bMinY : bMaxY) * uy + (uz >= 0f ? bMinZ : bMaxZ) * uz;
        float pMaxY = (ux >= 0f ? bMaxX : bMinX) * ux + (uy >= 0f ? bMaxY : bMinY) * uy + (uz >= 0f ? bMaxZ : bMinZ) * uz;
        if (!(pMaxY >= minY && pMinY <= maxY))
        {
            pMaxZ = float.NegativeInfinity;
            return false;
        }

        float pMinZ = (fx >= 0f ? bMinX : bMaxX) * fx + (fy >= 0f ? bMinY : bMaxY) * fy + (fz >= 0f ? bMinZ : bMaxZ) * fz;
        pMaxZ = (fx >= 0f ? bMaxX : bMinX) * fx + (fy >= 0f ? bMaxY : bMinY) * fy + (fz >= 0f ? bMaxZ : bMinZ) * fz;
        return pMaxZ >= minZ && pMinZ <= maxZ;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IntersectsSphereSq(
        float bMinX, float bMinY, float bMinZ,
        float bMaxX, float bMaxY, float bMaxZ,
        float cx, float cy, float cz,
        float radiusSq)
    {
        float dx = cx < bMinX ? bMinX - cx : (cx > bMaxX ? cx - bMaxX : 0f);
        float dy = cy < bMinY ? bMinY - cy : (cy > bMaxY ? cy - bMaxY : 0f);
        float dz = cz < bMinZ ? bMinZ - cz : (cz > bMaxZ ? cz - bMaxZ : 0f);
        return dx * dx + dy * dy + dz * dz <= radiusSq;
    }

    // Returns -1 (outside), 0 (intersects), +1 (wholly inside all 6 planes).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClassifyAabbFrustum(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        in Vector4 p0, in Vector4 p1, in Vector4 p2,
        in Vector4 p3, in Vector4 p4, in Vector4 p5)
    {
        bool allInside = true;
        int c = ClassifyPlane(in p0, minX, minY, minZ, maxX, maxY, maxZ);
        if (c < 0) return -1;
        if (c == 0) allInside = false;

        c = ClassifyPlane(in p1, minX, minY, minZ, maxX, maxY, maxZ);
        if (c < 0) return -1;
        if (c == 0) allInside = false;

        c = ClassifyPlane(in p2, minX, minY, minZ, maxX, maxY, maxZ);
        if (c < 0) return -1;
        if (c == 0) allInside = false;

        c = ClassifyPlane(in p3, minX, minY, minZ, maxX, maxY, maxZ);
        if (c < 0) return -1;
        if (c == 0) allInside = false;

        c = ClassifyPlane(in p4, minX, minY, minZ, maxX, maxY, maxZ);
        if (c < 0) return -1;
        if (c == 0) allInside = false;

        c = ClassifyPlane(in p5, minX, minY, minZ, maxX, maxY, maxZ);
        if (c < 0) return -1;
        if (c == 0) allInside = false;

        return allInside ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClassifyPlane(
        in Vector4 plane,
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ)
    {
        float px = plane.X >= 0f ? maxX : minX;
        float py = plane.Y >= 0f ? maxY : minY;
        float pz = plane.Z >= 0f ? maxZ : minZ;
        if (!(plane.X * px + plane.Y * py + plane.Z * pz + plane.W >= 0f))
        {
            return -1;
        }

        float nx = plane.X >= 0f ? minX : maxX;
        float ny = plane.Y >= 0f ? minY : maxY;
        float nz = plane.Z >= 0f ? minZ : maxZ;
        return plane.X * nx + plane.Y * ny + plane.Z * nz + plane.W >= 0f ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IntersectsFrustumScalar(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        in Vector4 p0, in Vector4 p1, in Vector4 p2,
        in Vector4 p3, in Vector4 p4, in Vector4 p5)
    {
        return PlaneAccepts(in p0, minX, minY, minZ, maxX, maxY, maxZ)
            && PlaneAccepts(in p1, minX, minY, minZ, maxX, maxY, maxZ)
            && PlaneAccepts(in p2, minX, minY, minZ, maxX, maxY, maxZ)
            && PlaneAccepts(in p3, minX, minY, minZ, maxX, maxY, maxZ)
            && PlaneAccepts(in p4, minX, minY, minZ, maxX, maxY, maxZ)
            && PlaneAccepts(in p5, minX, minY, minZ, maxX, maxY, maxZ);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PlaneAccepts(
        in Vector4 plane,
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ)
    {
        float px = plane.X >= 0f ? maxX : minX;
        float py = plane.Y >= 0f ? maxY : minY;
        float pz = plane.Z >= 0f ? maxZ : minZ;
        return plane.X * px + plane.Y * py + plane.Z * pz + plane.W >= 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ExpandBits10(uint v)
    {
        v = (v | (v << 16)) & 0x030000FFu;
        v = (v | (v << 8)) & 0x0300F00Fu;
        v = (v | (v << 4)) & 0x030C30C3u;
        v = (v | (v << 2)) & 0x09249249u;
        return v;
    }

    private static void RadixSortMorton30(
        uint[] keys,
        int[] values,
        uint[] tempKeys,
        int[] tempValues,
        int count)
    {
        if (count <= 1)
        {
            return;
        }

        Span<int> counts = stackalloc int[1024];

        // Pass 0: bits 0..9 (keys/values -> tempKeys/tempValues)
        RadixPass10(keys, values, tempKeys, tempValues, count, 0, counts);
        // Pass 1: bits 10..19 (tempKeys/tempValues -> keys/values)
        RadixPass10(tempKeys, tempValues, keys, values, count, 10, counts);
        // Pass 2: bits 20..29 (keys/values -> tempKeys/tempValues)
        RadixPass10(keys, values, tempKeys, tempValues, count, 20, counts);

        Array.Copy(tempKeys, 0, keys, 0, count);
        Array.Copy(tempValues, 0, values, 0, count);
    }

    private static void RadixPass10(
        uint[] srcKeys,
        int[] srcValues,
        uint[] dstKeys,
        int[] dstValues,
        int count,
        int shift,
        Span<int> counts)
    {
        counts.Clear();
        for (int i = 0; i < count; i++)
        {
            counts[(int)((srcKeys[i] >> shift) & 1023u)]++;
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
            uint k = srcKeys[i];
            int dst = counts[(int)((k >> shift) & 1023u)]++;
            dstKeys[dst] = k;
            dstValues[dst] = srcValues[i];
        }
    }

    private static int FindMortonSplit(uint[] mortonCodes, int first, int last)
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

        return split + 1;
    }
}

/// <summary>
/// Reusable per-viewport frustum-evaluation cache shared between the OpenGL viewport pass and
/// <c>CaptureScene3DShaderViewRequest</c> so matching camera frames never run frustum culling twice.
/// </summary>
public sealed class Scene3DFrustumEvaluationCache
{
    internal Scene3DPreviewSnapshot? Snapshot;
    internal Matrix4x4 ViewProj;
    internal bool IncludedInactive;
    internal bool FrustumEnabled;
    internal bool IsValid;

    internal ulong[] FrustumPassBits = Array.Empty<ulong>();
    internal int[] PassedSlots = Array.Empty<int>();
    internal int[] FailedShadowEligibleSlots = Array.Empty<int>();
    internal int ActivePassedCount;
    internal int TotalPassedCount;
    internal int ActiveFailedShadowCount;
    internal int TotalFailedShadowCount;
    internal int EvaluatedCount;

    public bool Matches(Scene3DPreviewSnapshot snapshot, in Matrix4x4 viewProj, bool requireInactive, bool frustumEnabled)
    {
        return IsValid
            && ReferenceEquals(Snapshot, snapshot)
            && FrustumEnabled == frustumEnabled
            && (!requireInactive || IncludedInactive)
            && (!frustumEnabled || ViewProj == viewProj);
    }

    public void Invalidate()
    {
        IsValid = false;
        Snapshot = null;
        ActivePassedCount = 0;
        TotalPassedCount = 0;
        ActiveFailedShadowCount = 0;
        TotalFailedShadowCount = 0;
        EvaluatedCount = 0;
    }

    public void ClearAndTrim()
    {
        Invalidate();
        FrustumPassBits = Array.Empty<ulong>();
        PassedSlots = Array.Empty<int>();
        FailedShadowEligibleSlots = Array.Empty<int>();
    }

    internal void EnsureCapacity(int totalSlots)
    {
        int wordCount = (totalSlots + 63) >> 6;
        if (FrustumPassBits.Length < wordCount)
        {
            FrustumPassBits = new ulong[Math.Max(wordCount, 64)];
        }
        if (PassedSlots.Length < totalSlots)
        {
            PassedSlots = new int[Math.Max(totalSlots, 256)];
        }
        if (FailedShadowEligibleSlots.Length < totalSlots)
        {
            FailedShadowEligibleSlots = new int[Math.Max(totalSlots, 256)];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsSlotInsideFrustum(int slot)
    {
        return ((FrustumPassBits[slot >> 6] >> (slot & 63)) & 1UL) != 0;
    }
}

/// <summary>
/// Data-oriented culling and spatial-query accelerator built lazily once per <see cref="Scene3DPreviewSnapshot"/>:
/// <list type="bullet">
///   <item>Active-partitioned <c>32 B/item</c> SoA (<c>[0..ActiveCount)</c> active, <c>[ActiveCount..TotalCount)</c> inactive), padded 8-wide for AVX2.</item>
///   <item>Branchless 8-wide AVX2 / 4-wide Vector128 SIMD frustum culling with bit-exact IEEE-754 parity to scalar <see cref="ViewFrustum.IntersectsAabb"/>.</item>
///   <item>O(overrides) live transform override exclusion + live world AABB re-evaluation (0 stale bounds, 0 skipped objects).</item>
///   <item>Lazy 32 B/node flat LBVH exposing zero-alloc <see cref="QueryOrthoBox(Vector3, Vector3, Vector3, float, float, float, float, float, float, List{int}, out float, bool, bool, ulong, ReadOnlySpan{uint})"/>, <see cref="QuerySphere(Vector3, float, List{int}, bool, bool, ulong, ReadOnlySpan{uint})"/>, and <see cref="QueryFrustum"/> for shadow and visibility passes across all pipelines.</item>
/// </list>
/// </summary>
public sealed class Scene3DCullingAccelerator
{
    public const uint LayerMask = 0x3Fu;
    public const uint FlagIsActive = 1u << 6;
    public const uint FlagIsCollider = 1u << 7;
    public const uint FlagIsTrigger = 1u << 8;
    public const uint FlagIsShadowsOnly = 1u << 9;
    public const uint FlagCastShadows = 1u << 10;
    public const uint FlagHasMesh = 1u << 11;
    public const uint FlagIsAlphaBlend = 1u << 12;
    public const uint FlagFollowsCamera = 1u << 13;
    public const uint FlagNonStandardBounds = 1u << 14;
    public const uint FlagOutOfRangeLayer = 1u << 15;

    private static readonly ConditionalWeakTable<Scene3DPreviewSnapshot, Scene3DCullingAccelerator> CacheBySnapshot = new();

    private readonly Scene3DPreviewSnapshot _snapshot;
    private readonly int _activeCount;
    private readonly int _totalCount;
    private readonly int _paddedCount;

    // 32 B/item spatial + packed-flag SoA (padded to multiple of 8 for branchless AVX2 loads)
    private readonly float[] _minX;
    private readonly float[] _minY;
    private readonly float[] _minZ;
    private readonly float[] _maxX;
    private readonly float[] _maxY;
    private readonly float[] _maxZ;
    private readonly float[] _boundingRadius;
    private readonly uint[] _packedFlagsAndLayer;

    // Compact metadata lookup arrays (indexed by partitioned SoA slot)
    private readonly int[] _originalItemIndex;
    private readonly int[] _itemLogicalIndex;
    private readonly int[] _meshIndex;
    private readonly int[] _colliderSlots;
    private readonly int[] _followsCameraSlots;

    // Compact SoA LODGroup tables (empty when snapshot has no LODGroups -> zero overhead)
    private readonly int _lodGroupCount;
    private readonly float[] _lodRefX;
    private readonly float[] _lodRefY;
    private readonly float[] _lodRefZ;
    private readonly float[] _lodWorldSize;
    private readonly float[][] _lodThresholds;
    private readonly uint[] _lodFirstNonEmptyTierMask;
    private readonly bool[] _lodEnabled;
    private readonly int[] _itemLodGroupIndex;
    private readonly uint[] _itemLodMask;

    // Exact precomputed counts over [ActiveCount..TotalCount) so GL telemetry stays 100% exact without scanning inactive items
    private readonly int[] _inactiveCountByMesh;
    private readonly int _inactiveInvalidMeshRendererCount;
    private readonly int _inactiveRendererTotalCount;
    private readonly int _inactiveColliderTotalCount;
    private readonly int _uniqueMeshCount;

    // Lazy O(1) lookup indexes (zero cost when unused)
    private Dictionary<long, int[]>? _slotsByGameObjectPathId;
    private Dictionary<int, int>? _slotByLogicalItemIndex;
    private Scene3DFlatLbvh? _activeLbvh;
    private Scene3DFlatLbvh? _fullLbvh;

    public Scene3DPreviewSnapshot Snapshot => _snapshot;
    public int ActiveCount => _activeCount;
    public int InactiveCount => _totalCount - _activeCount;
    public int TotalCount => _totalCount;
    public int PaddedCount => _paddedCount;
    public int ColliderCount => _colliderSlots.Length;
    public int LodGroupCount => _lodGroupCount;
    public bool HasLodGroups => _lodGroupCount > 0;

    internal ReadOnlySpan<int> OriginalItemIndices => _originalItemIndex;
    internal ReadOnlySpan<int> ItemLogicalIndices => _itemLogicalIndex;
    internal ReadOnlySpan<int> MeshIndices => _meshIndex;
    internal ReadOnlySpan<int> ItemLodGroupIndices => _itemLodGroupIndex;
    internal ReadOnlySpan<uint> ItemLodMasks => _itemLodMask;
    internal ReadOnlySpan<uint> PackedFlagsAndLayers => _packedFlagsAndLayer.AsSpan(0, _totalCount);
    internal ReadOnlySpan<float> BoundingRadii => _boundingRadius.AsSpan(0, _totalCount);
    internal ReadOnlySpan<float> MinX => _minX.AsSpan(0, _totalCount);
    internal ReadOnlySpan<float> MinY => _minY.AsSpan(0, _totalCount);
    internal ReadOnlySpan<float> MinZ => _minZ.AsSpan(0, _totalCount);
    internal ReadOnlySpan<float> MaxX => _maxX.AsSpan(0, _totalCount);
    internal ReadOnlySpan<float> MaxY => _maxY.AsSpan(0, _totalCount);
    internal ReadOnlySpan<float> MaxZ => _maxZ.AsSpan(0, _totalCount);
    internal ReadOnlySpan<int> ColliderSlots => _colliderSlots;
    internal ReadOnlySpan<int> FollowsCameraSlots => _followsCameraSlots;
    internal ReadOnlySpan<int> InactiveCountByMesh => _inactiveCountByMesh;
    internal int InactiveRendererTotalCount => _inactiveRendererTotalCount;
    internal int InactiveColliderTotalCount => _inactiveColliderTotalCount;

    internal bool TryGetSlotByLogicalItemIndex(int itemLogicalIndex, out int slot)
    {
        return EnsureLogicalIndexMap().TryGetValue(itemLogicalIndex, out slot);
    }

    public static Scene3DCullingAccelerator GetOrCreate(Scene3DPreviewSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return CacheBySnapshot.GetValue(snapshot, static s => new Scene3DCullingAccelerator(s));
    }

    public Scene3DCullingAccelerator(Scene3DPreviewSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;

        var items = snapshot.Items;
        int rawCount = items.Count;
        int activeCount = 0;
        int totalCount = 0;
        int colliderCount = 0;

        for (int i = 0; i < rawCount; i++)
        {
            var item = items[i];
            if (item == null) continue;
            totalCount++;
            if (item.IsActive) activeCount++;
            if (item.IsCollider) colliderCount++;
        }

        _activeCount = activeCount;
        _totalCount = totalCount;
        _paddedCount = (totalCount + 7) & ~7;
        _uniqueMeshCount = snapshot.UniqueMeshes.Count;

        var lodGroups = snapshot.LodGroups;
        int lodGroupCount = lodGroups?.Count ?? 0;
        _lodGroupCount = lodGroupCount;
        if (lodGroupCount > 0)
        {
            _lodRefX = new float[lodGroupCount];
            _lodRefY = new float[lodGroupCount];
            _lodRefZ = new float[lodGroupCount];
            _lodWorldSize = new float[lodGroupCount];
            _lodThresholds = new float[lodGroupCount][];
            _lodFirstNonEmptyTierMask = new uint[lodGroupCount];
            _lodEnabled = new bool[lodGroupCount];
            for (int g = 0; g < lodGroupCount; g++)
            {
                var lg = lodGroups![g];
                _lodRefX[g] = lg.WorldReferencePoint.X;
                _lodRefY[g] = lg.WorldReferencePoint.Y;
                _lodRefZ[g] = lg.WorldReferencePoint.Z;
                _lodWorldSize[g] = float.IsFinite(lg.WorldSize) && lg.WorldSize > 0f ? lg.WorldSize : 0f;
                _lodThresholds[g] = lg.ScreenRelativeTransitionHeights ?? Array.Empty<float>();
                _lodFirstNonEmptyTierMask[g] = 1u;
                _lodEnabled[g] = lg.Enabled;
            }
        }
        else
        {
            _lodRefX = Array.Empty<float>();
            _lodRefY = Array.Empty<float>();
            _lodRefZ = Array.Empty<float>();
            _lodWorldSize = Array.Empty<float>();
            _lodThresholds = Array.Empty<float[]>();
            _lodFirstNonEmptyTierMask = Array.Empty<uint>();
            _lodEnabled = Array.Empty<bool>();
        }

        if (_paddedCount == 0)
        {
            _minX = Array.Empty<float>();
            _minY = Array.Empty<float>();
            _minZ = Array.Empty<float>();
            _maxX = Array.Empty<float>();
            _maxY = Array.Empty<float>();
            _maxZ = Array.Empty<float>();
            _boundingRadius = Array.Empty<float>();
            _packedFlagsAndLayer = Array.Empty<uint>();
            _originalItemIndex = Array.Empty<int>();
            _itemLogicalIndex = Array.Empty<int>();
            _meshIndex = Array.Empty<int>();
            _colliderSlots = Array.Empty<int>();
            _followsCameraSlots = Array.Empty<int>();
            _inactiveCountByMesh = Array.Empty<int>();
            _itemLodGroupIndex = Array.Empty<int>();
            _itemLodMask = Array.Empty<uint>();
            return;
        }

        _minX = new float[_paddedCount];
        _minY = new float[_paddedCount];
        _minZ = new float[_paddedCount];
        _maxX = new float[_paddedCount];
        _maxY = new float[_paddedCount];
        _maxZ = new float[_paddedCount];
        _boundingRadius = new float[_paddedCount];
        _packedFlagsAndLayer = new uint[_paddedCount];
        _originalItemIndex = new int[totalCount];
        _itemLogicalIndex = new int[totalCount];
        _meshIndex = new int[totalCount];
        _colliderSlots = colliderCount > 0 ? new int[colliderCount] : Array.Empty<int>();
        _inactiveCountByMesh = _uniqueMeshCount > 0 ? new int[_uniqueMeshCount] : Array.Empty<int>();
        _itemLodGroupIndex = lodGroupCount > 0 ? new int[totalCount] : Array.Empty<int>();
        _itemLodMask = lodGroupCount > 0 ? new uint[totalCount] : Array.Empty<uint>();
        uint[]? activePresentByGroup = lodGroupCount > 0 ? new uint[lodGroupCount] : null;
        uint[]? allPresentByGroup = lodGroupCount > 0 ? new uint[lodGroupCount] : null;

        var heightFog = snapshot.Environment?.HeightFog is { CameraRelativeBasis: not null } hf ? hf : null;
        List<int>? followsCameraList = null;

        int activeCursor = 0;
        int inactiveCursor = activeCount;
        int colliderCursor = 0;
        int inactiveInvalidMeshRenderers = 0;
        int inactiveRenderers = 0;
        int inactiveColliders = 0;

        for (int i = 0; i < rawCount; i++)
        {
            var item = items[i];
            if (item == null) continue;

            int slot = item.IsActive ? activeCursor++ : inactiveCursor++;
            var min = item.WorldMin;
            var max = item.WorldMax;

            _minX[slot] = min.X;
            _minY[slot] = min.Y;
            _minZ[slot] = min.Z;
            _maxX[slot] = max.X;
            _maxY[slot] = max.Y;
            _maxZ[slot] = max.Z;

            float dx = max.X - min.X;
            float dy = max.Y - min.Y;
            float dz = max.Z - min.Z;
            _boundingRadius[slot] = MathF.Sqrt(dx * dx + dy * dy + dz * dz) * 0.5f;

            uint packed = (uint)Math.Clamp(item.Layer, 0, 63);
            if ((uint)item.Layer > 63u) packed |= FlagOutOfRangeLayer;
            if (item.IsActive) packed |= FlagIsActive;
            if (item.IsCollider) packed |= FlagIsCollider;
            if (item.IsTrigger) packed |= FlagIsTrigger;
            if (item.IsShadowsOnly) packed |= FlagIsShadowsOnly;
            if (item.CastShadows != Renderer.ShadowCastingModeOff) packed |= FlagCastShadows;
            if (item.MeshIndex >= 0) packed |= FlagHasMesh;
            if (item.AlphaMode == 2) packed |= FlagIsAlphaBlend;
            if (heightFog != null && heightFog.Owns(item))
            {
                packed |= FlagFollowsCamera;
                followsCameraList ??= new List<int>(2);
                followsCameraList.Add(slot);
            }
            if (!Scene3DFlatLbvh.IsStandardFiniteAabb(min.X, min.Y, min.Z, max.X, max.Y, max.Z))
            {
                packed |= FlagNonStandardBounds;
            }

            _packedFlagsAndLayer[slot] = packed;
            _originalItemIndex[slot] = i;
            _itemLogicalIndex[slot] = item.Index;
            _meshIndex[slot] = item.MeshIndex;

            if (lodGroupCount > 0)
            {
                int lgIdx = (uint)item.LodGroupIndex < (uint)lodGroupCount ? item.LodGroupIndex : -1;
                uint lgMask = lgIdx >= 0 ? item.LodMask : 0u;
                _itemLodGroupIndex[slot] = lgIdx;
                _itemLodMask[slot] = lgMask;
                if (lgIdx >= 0 && lgMask != 0u)
                {
                    allPresentByGroup![lgIdx] |= lgMask;
                    if (item.IsActive)
                    {
                        activePresentByGroup![lgIdx] |= lgMask;
                    }
                }
            }

            if (item.IsCollider)
            {
                _colliderSlots[colliderCursor++] = slot;
            }

            if (!item.IsActive)
            {
                if (item.IsCollider)
                {
                    inactiveColliders++;
                }
                else
                {
                    inactiveRenderers++;
                }

                if ((uint)item.MeshIndex < (uint)_uniqueMeshCount)
                {
                    _inactiveCountByMesh[item.MeshIndex]++;
                }
                else if (!item.IsCollider)
                {
                    inactiveInvalidMeshRenderers++;
                }
            }
        }

        if (lodGroupCount > 0)
        {
            for (int g = 0; g < lodGroupCount; g++)
            {
                uint present = activePresentByGroup![g] != 0u ? activePresentByGroup[g] : allPresentByGroup![g];
                _lodFirstNonEmptyTierMask[g] = present != 0u
                    ? (1u << BitOperations.TrailingZeroCount(present))
                    : 1u;
            }
        }

        _followsCameraSlots = followsCameraList != null ? followsCameraList.ToArray() : Array.Empty<int>();
        _inactiveInvalidMeshRendererCount = inactiveInvalidMeshRenderers;
        _inactiveRendererTotalCount = inactiveRenderers;
        _inactiveColliderTotalCount = inactiveColliders;
    }

    /// <summary>
    /// Extracts LOD projection parameters (<paramref name="fovYRad"/>, <paramref name="isOrtho"/>,
    /// <paramref name="orthoSize"/>) directly from an OpenGL perspective or orthographic projection matrix.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ExtractLodProjectionParameters(
        in Matrix4x4 projection,
        out float fovYRad,
        out bool isOrtho,
        out float orthoSize)
    {
        float m22 = MathF.Abs(projection.M22);
        if (!float.IsFinite(m22) || m22 < 1e-4f)
        {
            m22 = 1.7320508f; // fallback ~60 deg vertical FOV
        }

        isOrtho = float.IsFinite(projection.M44) && MathF.Abs(projection.M44) > 0.5f;
        if (isOrtho)
        {
            orthoSize = 1f / m22;
            fovYRad = MathF.PI / 3f;
        }
        else
        {
            orthoSize = 1f;
            fovYRad = 2f * MathF.Atan(1f / m22);
        }
    }

    /// <summary>
    /// Evaluates active LOD tier bitmasks for all scene <see cref="Scene3DLodGroupInfo"/> entries into
    /// <paramref name="groupActiveMask"/> with zero heap allocations.
    /// </summary>
    public void EvaluateActiveLodMasks(
        Vector3 cameraPos,
        float fovYRad,
        bool isOrtho,
        float orthoSize,
        bool enableLodGroups,
        Span<uint> groupActiveMask)
        => EvaluateActiveLodMasks(cameraPos, fovYRad, isOrtho, orthoSize, enableLodGroups, lodBias: 1f, groupActiveMask);

    /// <summary>
    /// Evaluates active LOD tier bitmasks for all scene <see cref="Scene3DLodGroupInfo"/> entries into
    /// <paramref name="groupActiveMask"/> with zero heap allocations.
    /// </summary>
    public void EvaluateActiveLodMasks(
        Vector3 cameraPos,
        float fovYRad,
        bool isOrtho,
        float orthoSize,
        bool enableLodGroups,
        float lodBias,
        Span<uint> groupActiveMask)
    {
        int count = Math.Min(_lodGroupCount, groupActiveMask.Length);
        if (count <= 0)
        {
            return;
        }

        var enabledArr = _lodEnabled;
        if (!enableLodGroups)
        {
            var firstNonEmptyArr = _lodFirstNonEmptyTierMask;
            for (int g = 0; g < count; g++)
            {
                groupActiveMask[g] = enabledArr[g] ? firstNonEmptyArr[g] : uint.MaxValue;
            }
            return;
        }

        float safeBias = float.IsFinite(lodBias) && lodBias > 0f ? lodBias : 1f;
        var worldSizeArr = _lodWorldSize;
        var thresholdsArr = _lodThresholds;

        if (isOrtho)
        {
            float safeOrtho = float.IsFinite(orthoSize) ? MathF.Max(MathF.Abs(orthoSize), 1e-4f) : 1f;
            float scale = safeBias / (2f * safeOrtho);
            for (int g = 0; g < count; g++)
            {
                if (!enabledArr[g])
                {
                    groupActiveMask[g] = uint.MaxValue;
                    continue;
                }

                float relHeight = worldSizeArr[g] * scale;
                var thresholds = thresholdsArr[g];
                uint mask = 0u;
                int limit = Math.Min(thresholds.Length, 32);
                for (int k = 0; k < limit; k++)
                {
                    if (relHeight >= thresholds[k])
                    {
                        mask = 1u << k;
                        break;
                    }
                }
                groupActiveMask[g] = mask;
            }
            return;
        }

        float halfFov = float.IsFinite(fovYRad)
            ? Math.Clamp(fovYRad * 0.5f, 0.001f, MathF.PI * 0.499f)
            : (MathF.PI / 6f);
        float tanHalfFov = MathF.Max(MathF.Tan(halfFov), 1e-4f);
        float perspScale = safeBias / (2f * tanHalfFov);
        float camX = cameraPos.X;
        float camY = cameraPos.Y;
        float camZ = cameraPos.Z;
        var refXArr = _lodRefX;
        var refYArr = _lodRefY;
        var refZArr = _lodRefZ;

        for (int g = 0; g < count; g++)
        {
            if (!enabledArr[g])
            {
                groupActiveMask[g] = uint.MaxValue;
                continue;
            }

            float dx = refXArr[g] - camX;
            float dy = refYArr[g] - camY;
            float dz = refZArr[g] - camZ;
            float dist = MathF.Max(MathF.Sqrt(dx * dx + dy * dy + dz * dz), 1e-4f);
            float relHeight = (worldSizeArr[g] * perspScale) / dist;

            var thresholds = thresholdsArr[g];
            uint mask = 0u;
            int limit = Math.Min(thresholds.Length, 32);
            for (int k = 0; k < limit; k++)
            {
                if (relHeight >= thresholds[k])
                {
                    mask = 1u << k;
                    break;
                }
            }
            groupActiveMask[g] = mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool PassesLodMask(int slot, ReadOnlySpan<uint> groupActiveMask)
    {
        if (_lodGroupCount == 0 || groupActiveMask.IsEmpty)
        {
            return true;
        }

        int groupIdx = _itemLodGroupIndex[slot];
        if (groupIdx < 0)
        {
            return true;
        }

        return (uint)groupIdx < (uint)groupActiveMask.Length
            && (_itemLodMask[slot] & groupActiveMask[groupIdx]) != 0u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool PassesLodMask(Scene3DRenderItem item, ReadOnlySpan<uint> groupActiveMask)
    {
        int groupIdx = item.LodGroupIndex;
        if (groupIdx < 0 || groupActiveMask.IsEmpty)
        {
            return true;
        }

        return (uint)groupIdx < (uint)groupActiveMask.Length
            && (item.LodMask & groupActiveMask[groupIdx]) != 0u;
    }

    /// <summary>
    /// Converts a nullable <see cref="Scene3DFilterOptions.VisibleLayers"/> set into a 64-bit mask
    /// for 1-cycle layer testing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong BuildVisibleLayerMask(IReadOnlySet<int>? visibleLayers, out bool hasOutOfRangeLayers)
    {
        hasOutOfRangeLayers = false;
        if (visibleLayers == null)
        {
            return ulong.MaxValue;
        }

        ulong mask = 0UL;
        foreach (int layer in visibleLayers)
        {
            if ((uint)layer < 64u)
            {
                mask |= 1UL << layer;
            }
            else
            {
                hasOutOfRangeLayers = true;
            }
        }
        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool MatchesLayerFilter(int slot, ulong visibleLayerMask, bool hasOutOfRangeLayers, IReadOnlySet<int>? visibleLayers)
    {
        if (visibleLayerMask == ulong.MaxValue && !hasOutOfRangeLayers)
        {
            return true;
        }

        uint flags = _packedFlagsAndLayer[slot];
        if ((flags & FlagOutOfRangeLayer) == 0)
        {
            return ((visibleLayerMask >> (int)(flags & LayerMask)) & 1UL) != 0;
        }

        return visibleLayers == null || visibleLayers.Contains(_snapshot.Items[_originalItemIndex[slot]].Layer);
    }

    /// <summary>
    /// Evaluates the frustum once across active (or all) items into <paramref name="cache"/> using
    /// 8-wide AVX2 or 4-wide Vector128 SIMD. Subsequent calls with the same camera return immediately.
    /// </summary>
    public void EvaluateFrustumIntoCache(
        in Matrix4x4 viewProj,
        in ViewFrustum frustum,
        bool includeInactive,
        Scene3DFrustumEvaluationCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (cache.Matches(_snapshot, in viewProj, includeInactive, frustumEnabled: true))
        {
            return;
        }

        int scanCount = includeInactive ? _totalCount : _activeCount;
        cache.EnsureCapacity(_totalCount);
        cache.Snapshot = _snapshot;
        cache.ViewProj = viewProj;
        cache.IncludedInactive = includeInactive;
        cache.FrustumEnabled = true;
        cache.EvaluatedCount = scanCount;

        if (scanCount == 0)
        {
            cache.ActivePassedCount = 0;
            cache.TotalPassedCount = 0;
            cache.ActiveFailedShadowCount = 0;
            cache.TotalFailedShadowCount = 0;
            cache.IsValid = true;
            return;
        }

        EvaluateFrustumRangeIntoCache(in frustum, scanCount, cache);
        cache.IsValid = true;
    }

    /// <summary>
    /// Computes exact filtered-out count for inactive items (<c>[ActiveCount..TotalCount)</c>) when
    /// <c>ShowInactiveObjects == false</c> in O(1) or O(UniqueMeshCount) without scanning inactive items.
    /// </summary>
    internal int CountEligibleInactiveItemsForGlTelemetry(
        bool unifiedPresented,
        bool waitingForShaderFrame,
        int loadedMeshSlotCount,
        Func<int, bool>? isMeshLoaded)
    {
        if (waitingForShaderFrame)
        {
            if (_inactiveColliderTotalCount == 0)
            {
                return 0;
            }

            int count = 0;
            for (int i = 0; i < _colliderSlots.Length; i++)
            {
                int slot = _colliderSlots[i];
                if (slot < _activeCount) continue;
                int meshIdx = _meshIndex[slot];
                if (isMeshLoaded != null && (uint)meshIdx < (uint)loadedMeshSlotCount && isMeshLoaded(meshIdx))
                {
                    count++;
                }
            }
            return count;
        }

        if (unifiedPresented)
        {
            int total = _inactiveRendererTotalCount;
            if (_inactiveColliderTotalCount > 0 && isMeshLoaded != null && loadedMeshSlotCount > 0)
            {
                for (int i = 0; i < _colliderSlots.Length; i++)
                {
                    int slot = _colliderSlots[i];
                    if (slot < _activeCount) continue;
                    int meshIdx = _meshIndex[slot];
                    if ((uint)meshIdx < (uint)loadedMeshSlotCount && isMeshLoaded(meshIdx))
                    {
                        total++;
                    }
                }
            }
            return total;
        }

        if (isMeshLoaded == null || loadedMeshSlotCount <= 0 || _inactiveCountByMesh.Length == 0)
        {
            return 0;
        }

        int limit = Math.Min(_inactiveCountByMesh.Length, loadedMeshSlotCount);
        int eligible = 0;
        for (int m = 0; m < limit; m++)
        {
            int c = _inactiveCountByMesh[m];
            if (c > 0 && isMeshLoaded(m))
            {
                eligible += c;
            }
        }
        return eligible;
    }

    internal int InactiveInvalidMeshRendererCount => _inactiveInvalidMeshRendererCount;

    /// <summary>
    /// Resolves active <see cref="Scene3DLiveTransformOverride"/> entries to their SoA slot indices in
    /// <c>O(overrides.Length)</c> using a lazily built <c>GameObjectPathId</c> index.
    /// Preserves exact first-match precedence of linear search across <paramref name="overrides"/>.
    /// </summary>
    internal void ResolveOverriddenSlots(
        Scene3DLiveTransformOverride[] overrides,
        List<(int Slot, Scene3DLiveTransformOverride Override)> outMatches,
        ref ulong[] overrideBitset)
    {
        outMatches.Clear();
        if (overrides.Length == 0 || _totalCount == 0)
        {
            return;
        }

        int wordCount = (_totalCount + 63) >> 6;
        if (overrideBitset.Length < wordCount)
        {
            overrideBitset = new ulong[Math.Max(wordCount, 16)];
        }

        var index = EnsureGameObjectPathIdIndex();
        var items = _snapshot.Items;
        for (int o = 0; o < overrides.Length; o++)
        {
            var ov = overrides[o];
            if (ov == null || ov.GameObjectPathId == 0)
            {
                continue;
            }

            if (!index.TryGetValue(ov.GameObjectPathId, out var slots))
            {
                continue;
            }

            for (int s = 0; s < slots.Length; s++)
            {
                int slot = slots[s];
                int word = slot >> 6;
                ulong bit = 1UL << (slot & 63);
                if ((overrideBitset[word] & bit) != 0)
                {
                    continue;
                }

                var item = items[_originalItemIndex[slot]];
                if (MeshPreviewControl.MatchesSceneItemTransformOverride(item, ov))
                {
                    overrideBitset[word] |= bit;
                    outMatches.Add((slot, ov));
                }
            }
        }
    }

    internal static void ClearOverrideBitset(
        List<(int Slot, Scene3DLiveTransformOverride Override)> matches,
        ulong[] overrideBitset)
    {
        for (int i = 0; i < matches.Count; i++)
        {
            int slot = matches[i].Slot;
            overrideBitset[slot >> 6] &= ~(1UL << (slot & 63));
        }
    }

    /// <summary>
    /// Full SIMD frustum + filter evaluation returning matching original snapshot item indices.
    /// Supports dynamic transform overrides keyed by <see cref="Scene3DRenderItem.Index"/> so live
    /// transformed objects always cull against their up-to-date world AABB with zero stale bounds.
    /// </summary>
    public void CullFrustum(
        in ViewFrustum frustum,
        Scene3DFilterOptions filters,
        List<int> outOriginalItemIndices,
        out int culledByFrustumCount,
        out int culledByFilterCount,
        IReadOnlyDictionary<int, Scene3DCullingDynamicOverride>? dynamicOverrides = null,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(outOriginalItemIndices);

        culledByFrustumCount = 0;
        culledByFilterCount = 0;
        if (_totalCount == 0)
        {
            return;
        }

        ulong visibleLayerMask = BuildVisibleLayerMask(filters.VisibleLayers, out bool hasOutOfRangeLayers);
        bool hasOverrides = dynamicOverrides != null && dynamicOverrides.Count > 0;
        bool filterLod = _lodGroupCount > 0 && !activeLodMasks.IsEmpty;
        int scanCount = filters.ShowInactiveObjects ? _totalCount : _activeCount;

        // Track overridden SoA slots so static SIMD skips them and live overrides evaluate them directly.
        ulong[]? overrideBits = null;
        int overriddenStaticInactiveCount = 0;
        Dictionary<int, int>? slotMap = null;
        var items = _snapshot.Items;
        try
        {
            if (hasOverrides)
            {
                int wordCount = (_totalCount + 63) >> 6;
                slotMap = EnsureLogicalIndexMap();
                overrideBits = ArrayPool<ulong>.Shared.Rent(wordCount);
                Array.Clear(overrideBits, 0, wordCount);
                if (dynamicOverrides is Dictionary<int, Scene3DCullingDynamicOverride> concreteMarkDict)
                {
                    foreach (var kvp in concreteMarkDict)
                    {
                        if (slotMap.TryGetValue(kvp.Key, out int slot))
                        {
                            overrideBits[slot >> 6] |= 1UL << (slot & 63);
                            if (slot >= _activeCount)
                            {
                                overriddenStaticInactiveCount++;
                            }
                        }
                    }
                }
                else
                {
                    foreach (var kvp in dynamicOverrides!)
                    {
                        if (slotMap.TryGetValue(kvp.Key, out int slot))
                        {
                            overrideBits[slot >> 6] |= 1UL << (slot & 63);
                            if (slot >= _activeCount)
                            {
                                overriddenStaticInactiveCount++;
                            }
                        }
                    }
                }
            }

            if (!filters.ShowInactiveObjects)
            {
                culledByFilterCount += (_totalCount - _activeCount) - overriddenStaticInactiveCount;
            }

            if (!filters.EnableFrustumCulling)
            {
                for (int slot = 0; slot < scanCount; slot++)
                {
                    if (overrideBits != null && ((overrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                    {
                        continue;
                    }

                    if (!PassesStaticFilter(slot, filters, visibleLayerMask, hasOutOfRangeLayers)
                        || (filterLod && !PassesLodMask(slot, activeLodMasks)))
                    {
                        culledByFilterCount++;
                        continue;
                    }

                    outOriginalItemIndices.Add(_originalItemIndex[slot]);
                }
            }
            else
            {
                CullFrustumSimdCore(
                    in frustum,
                    scanCount,
                    filters,
                    visibleLayerMask,
                    hasOutOfRangeLayers,
                    overrideBits,
                    outOriginalItemIndices,
                    ref culledByFrustumCount,
                    ref culledByFilterCount,
                    activeLodMasks);
            }
        }
        finally
        {
            if (overrideBits != null)
            {
                ArrayPool<ulong>.Shared.Return(overrideBits, clearArray: false);
            }
        }

        // Evaluate overridden items live with their current dynamic world bounds and activity.
        if (hasOverrides && slotMap != null)
        {
            if (dynamicOverrides is Dictionary<int, Scene3DCullingDynamicOverride> concreteEvalDict)
            {
                foreach (var kvp in concreteEvalDict)
                {
                    if (!slotMap.TryGetValue(kvp.Key, out int slot))
                    {
                        continue;
                    }

                    var ov = kvp.Value;
                    var item = items[_originalItemIndex[slot]];
                    if (!PassesDynamicFilter(item, filters, ov.IsActive)
                        || (filterLod && !PassesLodMask(slot, activeLodMasks)))
                    {
                        culledByFilterCount++;
                        continue;
                    }

                    if (filters.EnableFrustumCulling && !frustum.IntersectsAabb(ov.WorldMin, ov.WorldMax))
                    {
                        culledByFrustumCount++;
                        continue;
                    }

                    outOriginalItemIndices.Add(_originalItemIndex[slot]);
                }
            }
            else
            {
                foreach (var kvp in dynamicOverrides!)
                {
                    if (!slotMap.TryGetValue(kvp.Key, out int slot))
                    {
                        continue;
                    }

                    var ov = kvp.Value;
                    var item = items[_originalItemIndex[slot]];
                    if (!PassesDynamicFilter(item, filters, ov.IsActive)
                        || (filterLod && !PassesLodMask(slot, activeLodMasks)))
                    {
                        culledByFilterCount++;
                        continue;
                    }

                    if (filters.EnableFrustumCulling && !frustum.IntersectsAabb(ov.WorldMin, ov.WorldMax))
                    {
                        culledByFrustumCount++;
                        continue;
                    }

                    outOriginalItemIndices.Add(_originalItemIndex[slot]);
                }
            }
        }
    }

    /// <summary>
    /// Returns the lazily constructed flat LBVH over active items (<paramref name="includeInactive"/> == false)
    /// or over all items (<paramref name="includeInactive"/> == true).
    /// </summary>
    public Scene3DFlatLbvh GetOrBuildLbvh(bool includeInactive = false)
    {
        if (!includeInactive)
        {
            var existing = Volatile.Read(ref _activeLbvh);
            if (existing != null)
            {
                return existing;
            }

            var built = Scene3DFlatLbvh.BuildFromSoA(
                _activeCount, _minX, _minY, _minZ, _maxX, _maxY, _maxZ, _packedFlagsAndLayer, _originalItemIndex,
                lodGroupIndices: _itemLodGroupIndex, lodMasks: _itemLodMask);
            return Interlocked.CompareExchange(ref _activeLbvh, built, null) ?? built;
        }
        else
        {
            if (_activeCount == _totalCount)
            {
                return GetOrBuildLbvh(includeInactive: false);
            }

            var existing = Volatile.Read(ref _fullLbvh);
            if (existing != null)
            {
                return existing;
            }

            var built = Scene3DFlatLbvh.BuildFromSoA(
                _totalCount, _minX, _minY, _minZ, _maxX, _maxY, _maxZ, _packedFlagsAndLayer, _originalItemIndex,
                lodGroupIndices: _itemLodGroupIndex, lodMasks: _itemLodMask);
            return Interlocked.CompareExchange(ref _fullLbvh, built, null) ?? built;
        }
    }

    /// <summary>
    /// Zero-alloc LBVH orthographic-box shadow caster query (returning original snapshot item indices
    /// and tight <paramref name="maxCasterZ"/> along <paramref name="lightForward"/> in a single traversal).
    /// Coordinates are in snapshot right-handed world space.
    /// </summary>
    public void QueryOrthoBox(
        Vector3 lightRight,
        Vector3 lightUp,
        Vector3 lightForward,
        float minX,
        float maxX,
        float minY,
        float maxY,
        float minZ,
        float maxZ,
        List<int> outIndices,
        out float maxCasterZ,
        bool includeInactive = false,
        bool shadowCastersOnly = true,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        GetOrBuildLbvh(includeInactive).QueryOrthoBox(
            lightRight, lightUp, lightForward,
            minX, maxX, minY, maxY, minZ, maxZ,
            outIndices, out maxCasterZ, shadowCastersOnly, visibleLayerMask, activeLodMasks);
    }

    /// <summary>
    /// Callback overload of <see cref="QueryOrthoBox(Vector3, Vector3, Vector3, float, float, float, float, float, float, List{int}, out float, bool, bool, ulong, ReadOnlySpan{uint})"/>.
    /// </summary>
    public void QueryOrthoBox(
        Vector3 lightRight,
        Vector3 lightUp,
        Vector3 lightForward,
        float minX,
        float maxX,
        float minY,
        float maxY,
        float minZ,
        float maxZ,
        Action<int> onOriginalItemIndex,
        out float maxCasterZ,
        bool includeInactive = false,
        bool shadowCastersOnly = true,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        GetOrBuildLbvh(includeInactive).QueryOrthoBox(
            lightRight, lightUp, lightForward,
            minX, maxX, minY, maxY, minZ, maxZ,
            onOriginalItemIndex, out maxCasterZ, shadowCastersOnly, visibleLayerMask, activeLodMasks);
    }

    /// <summary>
    /// Zero-alloc LBVH sphere query for punctual Spot/Point shadow casters (snapshot right-handed world space).
    /// </summary>
    public void QuerySphere(
        Vector3 center,
        float radius,
        List<int> outIndices,
        bool includeInactive = false,
        bool shadowCastersOnly = true,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        GetOrBuildLbvh(includeInactive).QuerySphere(center, radius, outIndices, shadowCastersOnly, visibleLayerMask, activeLodMasks);
    }

    /// <summary>
    /// Callback overload of <see cref="QuerySphere(Vector3, float, List{int}, bool, bool, ulong, ReadOnlySpan{uint})"/>.
    /// </summary>
    public void QuerySphere(
        Vector3 center,
        float radius,
        Action<int> onOriginalItemIndex,
        bool includeInactive = false,
        bool shadowCastersOnly = true,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        GetOrBuildLbvh(includeInactive).QuerySphere(center, radius, onOriginalItemIndex, shadowCastersOnly, visibleLayerMask, activeLodMasks);
    }

    /// <summary>
    /// Zero-alloc LBVH frustum query with full-inside parent fast acceptance and exact leaf testing.
    /// </summary>
    public void QueryFrustum(
        in ViewFrustum frustum,
        List<int> outIndices,
        bool includeInactive = false,
        bool includeRenderers = true,
        bool includeColliders = true,
        bool includeTriggers = true,
        bool includeShadowsOnly = false,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        GetOrBuildLbvh(includeInactive).QueryFrustum(
            in frustum, outIndices, includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask, activeLodMasks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool PassesStaticFilter(int slot, Scene3DFilterOptions filters, ulong visibleLayerMask, bool hasOutOfRangeLayers)
    {
        uint flags = _packedFlagsAndLayer[slot];
        if ((flags & FlagIsShadowsOnly) != 0)
        {
            return false;
        }

        if ((flags & FlagIsActive) == 0 && !filters.ShowInactiveObjects)
        {
            return false;
        }

        if ((flags & FlagIsCollider) != 0)
        {
            if (!filters.ShowColliders) return false;
            if ((flags & FlagIsTrigger) != 0 && !filters.ShowTriggers) return false;
        }
        else if (!filters.ShowRenderers)
        {
            return false;
        }

        return MatchesLayerFilter(slot, visibleLayerMask, hasOutOfRangeLayers, filters.VisibleLayers);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PassesDynamicFilter(Scene3DRenderItem item, Scene3DFilterOptions filters, bool effectiveIsActive)
    {
        if (item.IsShadowsOnly) return false;
        if (!effectiveIsActive && !filters.ShowInactiveObjects) return false;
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

    private void EvaluateFrustumRangeIntoCache(in ViewFrustum frustum, int scanCount, Scene3DFrustumEvaluationCache cache)
    {
        var p0 = frustum.Left;
        var p1 = frustum.Right;
        var p2 = frustum.Bottom;
        var p3 = frustum.Top;
        var p4 = frustum.Near;
        var p5 = frustum.Far;

        var passBits = cache.FrustumPassBits;
        var passedSlots = cache.PassedSlots;
        var failedShadowSlots = cache.FailedShadowEligibleSlots;
        var flagsArr = _packedFlagsAndLayer;
        int activeCount = _activeCount;

        int passedCount = 0;
        int activePassedCount = 0;
        int failedShadowCount = 0;
        int activeFailedShadowCount = 0;

        int wordCount = (scanCount + 63) >> 6;
        Array.Clear(passBits, 0, wordCount);

        ref float p0x = ref MemoryMarshal.GetArrayDataReference(p0.X >= 0f ? _maxX : _minX);
        ref float p0y = ref MemoryMarshal.GetArrayDataReference(p0.Y >= 0f ? _maxY : _minY);
        ref float p0z = ref MemoryMarshal.GetArrayDataReference(p0.Z >= 0f ? _maxZ : _minZ);

        ref float p1x = ref MemoryMarshal.GetArrayDataReference(p1.X >= 0f ? _maxX : _minX);
        ref float p1y = ref MemoryMarshal.GetArrayDataReference(p1.Y >= 0f ? _maxY : _minY);
        ref float p1z = ref MemoryMarshal.GetArrayDataReference(p1.Z >= 0f ? _maxZ : _minZ);

        ref float p2x = ref MemoryMarshal.GetArrayDataReference(p2.X >= 0f ? _maxX : _minX);
        ref float p2y = ref MemoryMarshal.GetArrayDataReference(p2.Y >= 0f ? _maxY : _minY);
        ref float p2z = ref MemoryMarshal.GetArrayDataReference(p2.Z >= 0f ? _maxZ : _minZ);

        ref float p3x = ref MemoryMarshal.GetArrayDataReference(p3.X >= 0f ? _maxX : _minX);
        ref float p3y = ref MemoryMarshal.GetArrayDataReference(p3.Y >= 0f ? _maxY : _minY);
        ref float p3z = ref MemoryMarshal.GetArrayDataReference(p3.Z >= 0f ? _maxZ : _minZ);

        ref float p4x = ref MemoryMarshal.GetArrayDataReference(p4.X >= 0f ? _maxX : _minX);
        ref float p4y = ref MemoryMarshal.GetArrayDataReference(p4.Y >= 0f ? _maxY : _minY);
        ref float p4z = ref MemoryMarshal.GetArrayDataReference(p4.Z >= 0f ? _maxZ : _minZ);

        ref float p5x = ref MemoryMarshal.GetArrayDataReference(p5.X >= 0f ? _maxX : _minX);
        ref float p5y = ref MemoryMarshal.GetArrayDataReference(p5.Y >= 0f ? _maxY : _minY);
        ref float p5z = ref MemoryMarshal.GetArrayDataReference(p5.Z >= 0f ? _maxZ : _minZ);

        if (Vector256.IsHardwareAccelerated)
        {
            var zero = Vector256<float>.Zero;
            var v0x = Vector256.Create(p0.X); var v0y = Vector256.Create(p0.Y); var v0z = Vector256.Create(p0.Z); var v0w = Vector256.Create(p0.W);
            var v1x = Vector256.Create(p1.X); var v1y = Vector256.Create(p1.Y); var v1z = Vector256.Create(p1.Z); var v1w = Vector256.Create(p1.W);
            var v2x = Vector256.Create(p2.X); var v2y = Vector256.Create(p2.Y); var v2z = Vector256.Create(p2.Z); var v2w = Vector256.Create(p2.W);
            var v3x = Vector256.Create(p3.X); var v3y = Vector256.Create(p3.Y); var v3z = Vector256.Create(p3.Z); var v3w = Vector256.Create(p3.W);
            var v4x = Vector256.Create(p4.X); var v4y = Vector256.Create(p4.Y); var v4z = Vector256.Create(p4.Z); var v4w = Vector256.Create(p4.W);
            var v5x = Vector256.Create(p5.X); var v5y = Vector256.Create(p5.Y); var v5z = Vector256.Create(p5.Z); var v5w = Vector256.Create(p5.W);

            for (int i = 0; i < scanCount; i += 8)
            {
                nuint off = (nuint)i;
                var accept = Vector256.GreaterThanOrEqual(
                    (((v0x * Vector256.LoadUnsafe(ref p0x, off)) + (v0y * Vector256.LoadUnsafe(ref p0y, off)))
                    + (v0z * Vector256.LoadUnsafe(ref p0z, off))) + v0w, zero);
                accept &= Vector256.GreaterThanOrEqual(
                    (((v1x * Vector256.LoadUnsafe(ref p1x, off)) + (v1y * Vector256.LoadUnsafe(ref p1y, off)))
                    + (v1z * Vector256.LoadUnsafe(ref p1z, off))) + v1w, zero);
                accept &= Vector256.GreaterThanOrEqual(
                    (((v2x * Vector256.LoadUnsafe(ref p2x, off)) + (v2y * Vector256.LoadUnsafe(ref p2y, off)))
                    + (v2z * Vector256.LoadUnsafe(ref p2z, off))) + v2w, zero);
                accept &= Vector256.GreaterThanOrEqual(
                    (((v3x * Vector256.LoadUnsafe(ref p3x, off)) + (v3y * Vector256.LoadUnsafe(ref p3y, off)))
                    + (v3z * Vector256.LoadUnsafe(ref p3z, off))) + v3w, zero);
                accept &= Vector256.GreaterThanOrEqual(
                    (((v4x * Vector256.LoadUnsafe(ref p4x, off)) + (v4y * Vector256.LoadUnsafe(ref p4y, off)))
                    + (v4z * Vector256.LoadUnsafe(ref p4z, off))) + v4w, zero);
                accept &= Vector256.GreaterThanOrEqual(
                    (((v5x * Vector256.LoadUnsafe(ref p5x, off)) + (v5y * Vector256.LoadUnsafe(ref p5y, off)))
                    + (v5z * Vector256.LoadUnsafe(ref p5z, off))) + v5w, zero);

                uint validMask = i + 8 <= scanCount ? 0xFFu : ((1u << (scanCount - i)) - 1u);
                uint passMask = accept.ExtractMostSignificantBits() & validMask;
                passBits[i >> 6] |= (ulong)passMask << (i & 63);

                uint m = passMask;
                while (m != 0)
                {
                    int slot = i + BitOperations.TrailingZeroCount(m);
                    passedSlots[passedCount++] = slot;
                    if (slot < activeCount) activePassedCount = passedCount;
                    m &= m - 1u;
                }

                uint failMask = (~passMask) & validMask;
                while (failMask != 0)
                {
                    int slot = i + BitOperations.TrailingZeroCount(failMask);
                    uint flags = flagsArr[slot];
                    if ((flags & (FlagIsCollider | FlagCastShadows)) == FlagCastShadows
                        && ((flags & FlagIsShadowsOnly) != 0 || (flags & FlagIsAlphaBlend) == 0))
                    {
                        failedShadowSlots[failedShadowCount++] = slot;
                        if (slot < activeCount) activeFailedShadowCount = failedShadowCount;
                    }
                    failMask &= failMask - 1u;
                }
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            var zero = Vector128<float>.Zero;
            var v0x = Vector128.Create(p0.X); var v0y = Vector128.Create(p0.Y); var v0z = Vector128.Create(p0.Z); var v0w = Vector128.Create(p0.W);
            var v1x = Vector128.Create(p1.X); var v1y = Vector128.Create(p1.Y); var v1z = Vector128.Create(p1.Z); var v1w = Vector128.Create(p1.W);
            var v2x = Vector128.Create(p2.X); var v2y = Vector128.Create(p2.Y); var v2z = Vector128.Create(p2.Z); var v2w = Vector128.Create(p2.W);
            var v3x = Vector128.Create(p3.X); var v3y = Vector128.Create(p3.Y); var v3z = Vector128.Create(p3.Z); var v3w = Vector128.Create(p3.W);
            var v4x = Vector128.Create(p4.X); var v4y = Vector128.Create(p4.Y); var v4z = Vector128.Create(p4.Z); var v4w = Vector128.Create(p4.W);
            var v5x = Vector128.Create(p5.X); var v5y = Vector128.Create(p5.Y); var v5z = Vector128.Create(p5.Z); var v5w = Vector128.Create(p5.W);

            for (int i = 0; i < scanCount; i += 4)
            {
                nuint off = (nuint)i;
                var accept = Vector128.GreaterThanOrEqual(
                    (((v0x * Vector128.LoadUnsafe(ref p0x, off)) + (v0y * Vector128.LoadUnsafe(ref p0y, off)))
                    + (v0z * Vector128.LoadUnsafe(ref p0z, off))) + v0w, zero);
                accept &= Vector128.GreaterThanOrEqual(
                    (((v1x * Vector128.LoadUnsafe(ref p1x, off)) + (v1y * Vector128.LoadUnsafe(ref p1y, off)))
                    + (v1z * Vector128.LoadUnsafe(ref p1z, off))) + v1w, zero);
                accept &= Vector128.GreaterThanOrEqual(
                    (((v2x * Vector128.LoadUnsafe(ref p2x, off)) + (v2y * Vector128.LoadUnsafe(ref p2y, off)))
                    + (v2z * Vector128.LoadUnsafe(ref p2z, off))) + v2w, zero);
                accept &= Vector128.GreaterThanOrEqual(
                    (((v3x * Vector128.LoadUnsafe(ref p3x, off)) + (v3y * Vector128.LoadUnsafe(ref p3y, off)))
                    + (v3z * Vector128.LoadUnsafe(ref p3z, off))) + v3w, zero);
                accept &= Vector128.GreaterThanOrEqual(
                    (((v4x * Vector128.LoadUnsafe(ref p4x, off)) + (v4y * Vector128.LoadUnsafe(ref p4y, off)))
                    + (v4z * Vector128.LoadUnsafe(ref p4z, off))) + v4w, zero);
                accept &= Vector128.GreaterThanOrEqual(
                    (((v5x * Vector128.LoadUnsafe(ref p5x, off)) + (v5y * Vector128.LoadUnsafe(ref p5y, off)))
                    + (v5z * Vector128.LoadUnsafe(ref p5z, off))) + v5w, zero);

                uint validMask = i + 4 <= scanCount ? 0xFu : ((1u << (scanCount - i)) - 1u);
                uint passMask = accept.ExtractMostSignificantBits() & validMask;
                passBits[i >> 6] |= (ulong)passMask << (i & 63);

                uint m = passMask;
                while (m != 0)
                {
                    int slot = i + BitOperations.TrailingZeroCount(m);
                    passedSlots[passedCount++] = slot;
                    if (slot < activeCount) activePassedCount = passedCount;
                    m &= m - 1u;
                }

                uint failMask = (~passMask) & validMask;
                while (failMask != 0)
                {
                    int slot = i + BitOperations.TrailingZeroCount(failMask);
                    uint flags = flagsArr[slot];
                    if ((flags & (FlagIsCollider | FlagCastShadows)) == FlagCastShadows
                        && ((flags & FlagIsShadowsOnly) != 0 || (flags & FlagIsAlphaBlend) == 0))
                    {
                        failedShadowSlots[failedShadowCount++] = slot;
                        if (slot < activeCount) activeFailedShadowCount = failedShadowCount;
                    }
                    failMask &= failMask - 1u;
                }
            }
        }
        else
        {
            for (int slot = 0; slot < scanCount; slot++)
            {
                bool inside = Scene3DFlatLbvh.IntersectsFrustumScalar(
                    _minX[slot], _minY[slot], _minZ[slot], _maxX[slot], _maxY[slot], _maxZ[slot],
                    p0, p1, p2, p3, p4, p5);
                if (inside)
                {
                    passBits[slot >> 6] |= 1UL << (slot & 63);
                    passedSlots[passedCount++] = slot;
                    if (slot < activeCount) activePassedCount = passedCount;
                }
                else
                {
                    uint flags = flagsArr[slot];
                    if ((flags & (FlagIsCollider | FlagCastShadows)) == FlagCastShadows
                        && ((flags & FlagIsShadowsOnly) != 0 || (flags & FlagIsAlphaBlend) == 0))
                    {
                        failedShadowSlots[failedShadowCount++] = slot;
                        if (slot < activeCount) activeFailedShadowCount = failedShadowCount;
                    }
                }
            }
        }

        cache.ActivePassedCount = activePassedCount;
        cache.TotalPassedCount = passedCount;
        cache.ActiveFailedShadowCount = activeFailedShadowCount;
        cache.TotalFailedShadowCount = failedShadowCount;
    }

    private void CullFrustumSimdCore(
        in ViewFrustum frustum,
        int scanCount,
        Scene3DFilterOptions filters,
        ulong visibleLayerMask,
        bool hasOutOfRangeLayers,
        ulong[]? overrideBits,
        List<int> outOriginalItemIndices,
        ref int culledByFrustumCount,
        ref int culledByFilterCount,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            CullFrustumVector256(
                in frustum, scanCount, filters, visibleLayerMask, hasOutOfRangeLayers,
                overrideBits, outOriginalItemIndices, ref culledByFrustumCount, ref culledByFilterCount, activeLodMasks);
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            CullFrustumVector128(
                in frustum, scanCount, filters, visibleLayerMask, hasOutOfRangeLayers,
                overrideBits, outOriginalItemIndices, ref culledByFrustumCount, ref culledByFilterCount, activeLodMasks);
        }
        else
        {
            CullFrustumScalar(
                in frustum, scanCount, filters, visibleLayerMask, hasOutOfRangeLayers,
                overrideBits, outOriginalItemIndices, ref culledByFrustumCount, ref culledByFilterCount, activeLodMasks);
        }
    }

    internal void CullFrustumVector256(
        in ViewFrustum frustum,
        int scanCount,
        Scene3DFilterOptions filters,
        ulong visibleLayerMask,
        bool hasOutOfRangeLayers,
        ulong[]? overrideBits,
        List<int> outOriginalItemIndices,
        ref int culledByFrustumCount,
        ref int culledByFilterCount,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        var p0 = frustum.Left;
        var p1 = frustum.Right;
        var p2 = frustum.Bottom;
        var p3 = frustum.Top;
        var p4 = frustum.Near;
        var p5 = frustum.Far;

        ref float p0x = ref MemoryMarshal.GetArrayDataReference(p0.X >= 0f ? _maxX : _minX);
        ref float p0y = ref MemoryMarshal.GetArrayDataReference(p0.Y >= 0f ? _maxY : _minY);
        ref float p0z = ref MemoryMarshal.GetArrayDataReference(p0.Z >= 0f ? _maxZ : _minZ);
        ref float p1x = ref MemoryMarshal.GetArrayDataReference(p1.X >= 0f ? _maxX : _minX);
        ref float p1y = ref MemoryMarshal.GetArrayDataReference(p1.Y >= 0f ? _maxY : _minY);
        ref float p1z = ref MemoryMarshal.GetArrayDataReference(p1.Z >= 0f ? _maxZ : _minZ);
        ref float p2x = ref MemoryMarshal.GetArrayDataReference(p2.X >= 0f ? _maxX : _minX);
        ref float p2y = ref MemoryMarshal.GetArrayDataReference(p2.Y >= 0f ? _maxY : _minY);
        ref float p2z = ref MemoryMarshal.GetArrayDataReference(p2.Z >= 0f ? _maxZ : _minZ);
        ref float p3x = ref MemoryMarshal.GetArrayDataReference(p3.X >= 0f ? _maxX : _minX);
        ref float p3y = ref MemoryMarshal.GetArrayDataReference(p3.Y >= 0f ? _maxY : _minY);
        ref float p3z = ref MemoryMarshal.GetArrayDataReference(p3.Z >= 0f ? _maxZ : _minZ);
        ref float p4x = ref MemoryMarshal.GetArrayDataReference(p4.X >= 0f ? _maxX : _minX);
        ref float p4y = ref MemoryMarshal.GetArrayDataReference(p4.Y >= 0f ? _maxY : _minY);
        ref float p4z = ref MemoryMarshal.GetArrayDataReference(p4.Z >= 0f ? _maxZ : _minZ);
        ref float p5x = ref MemoryMarshal.GetArrayDataReference(p5.X >= 0f ? _maxX : _minX);
        ref float p5y = ref MemoryMarshal.GetArrayDataReference(p5.Y >= 0f ? _maxY : _minY);
        ref float p5z = ref MemoryMarshal.GetArrayDataReference(p5.Z >= 0f ? _maxZ : _minZ);

        var zero = Vector256<float>.Zero;
        var v0x = Vector256.Create(p0.X); var v0y = Vector256.Create(p0.Y); var v0z = Vector256.Create(p0.Z); var v0w = Vector256.Create(p0.W);
        var v1x = Vector256.Create(p1.X); var v1y = Vector256.Create(p1.Y); var v1z = Vector256.Create(p1.Z); var v1w = Vector256.Create(p1.W);
        var v2x = Vector256.Create(p2.X); var v2y = Vector256.Create(p2.Y); var v2z = Vector256.Create(p2.Z); var v2w = Vector256.Create(p2.W);
        var v3x = Vector256.Create(p3.X); var v3y = Vector256.Create(p3.Y); var v3z = Vector256.Create(p3.Z); var v3w = Vector256.Create(p3.W);
        var v4x = Vector256.Create(p4.X); var v4y = Vector256.Create(p4.Y); var v4z = Vector256.Create(p4.Z); var v4w = Vector256.Create(p4.W);
        var v5x = Vector256.Create(p5.X); var v5y = Vector256.Create(p5.Y); var v5z = Vector256.Create(p5.Z); var v5w = Vector256.Create(p5.W);

        var origArr = _originalItemIndex;
        bool filterLod = _lodGroupCount > 0 && !activeLodMasks.IsEmpty;

        for (int i = 0; i < scanCount; i += 8)
        {
            int chunkLen = Math.Min(8, scanCount - i);
            uint filterMask = 0u;
            for (int lane = 0; lane < chunkLen; lane++)
            {
                int slot = i + lane;
                if (overrideBits != null && ((overrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                {
                    continue;
                }

                if (PassesStaticFilter(slot, filters, visibleLayerMask, hasOutOfRangeLayers)
                    && (!filterLod || PassesLodMask(slot, activeLodMasks)))
                {
                    filterMask |= 1u << lane;
                }
                else
                {
                    culledByFilterCount++;
                }
            }

            if (filterMask == 0u)
            {
                continue;
            }

            nuint off = (nuint)i;
            var accept = Vector256.GreaterThanOrEqual(
                (((v0x * Vector256.LoadUnsafe(ref p0x, off)) + (v0y * Vector256.LoadUnsafe(ref p0y, off)))
                + (v0z * Vector256.LoadUnsafe(ref p0z, off))) + v0w, zero);
            accept &= Vector256.GreaterThanOrEqual(
                (((v1x * Vector256.LoadUnsafe(ref p1x, off)) + (v1y * Vector256.LoadUnsafe(ref p1y, off)))
                + (v1z * Vector256.LoadUnsafe(ref p1z, off))) + v1w, zero);
            accept &= Vector256.GreaterThanOrEqual(
                (((v2x * Vector256.LoadUnsafe(ref p2x, off)) + (v2y * Vector256.LoadUnsafe(ref p2y, off)))
                + (v2z * Vector256.LoadUnsafe(ref p2z, off))) + v2w, zero);
            accept &= Vector256.GreaterThanOrEqual(
                (((v3x * Vector256.LoadUnsafe(ref p3x, off)) + (v3y * Vector256.LoadUnsafe(ref p3y, off)))
                + (v3z * Vector256.LoadUnsafe(ref p3z, off))) + v3w, zero);
            accept &= Vector256.GreaterThanOrEqual(
                (((v4x * Vector256.LoadUnsafe(ref p4x, off)) + (v4y * Vector256.LoadUnsafe(ref p4y, off)))
                + (v4z * Vector256.LoadUnsafe(ref p4z, off))) + v4w, zero);
            accept &= Vector256.GreaterThanOrEqual(
                (((v5x * Vector256.LoadUnsafe(ref p5x, off)) + (v5y * Vector256.LoadUnsafe(ref p5y, off)))
                + (v5z * Vector256.LoadUnsafe(ref p5z, off))) + v5w, zero);

            uint frustumMask = accept.ExtractMostSignificantBits();
            uint visibleMask = filterMask & frustumMask;
            culledByFrustumCount += BitOperations.PopCount(filterMask & ~frustumMask);

            while (visibleMask != 0u)
            {
                int lane = BitOperations.TrailingZeroCount(visibleMask);
                outOriginalItemIndices.Add(origArr[i + lane]);
                visibleMask &= visibleMask - 1u;
            }
        }
    }

    internal void CullFrustumVector128(
        in ViewFrustum frustum,
        int scanCount,
        Scene3DFilterOptions filters,
        ulong visibleLayerMask,
        bool hasOutOfRangeLayers,
        ulong[]? overrideBits,
        List<int> outOriginalItemIndices,
        ref int culledByFrustumCount,
        ref int culledByFilterCount,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        var p0 = frustum.Left;
        var p1 = frustum.Right;
        var p2 = frustum.Bottom;
        var p3 = frustum.Top;
        var p4 = frustum.Near;
        var p5 = frustum.Far;

        ref float p0x = ref MemoryMarshal.GetArrayDataReference(p0.X >= 0f ? _maxX : _minX);
        ref float p0y = ref MemoryMarshal.GetArrayDataReference(p0.Y >= 0f ? _maxY : _minY);
        ref float p0z = ref MemoryMarshal.GetArrayDataReference(p0.Z >= 0f ? _maxZ : _minZ);
        ref float p1x = ref MemoryMarshal.GetArrayDataReference(p1.X >= 0f ? _maxX : _minX);
        ref float p1y = ref MemoryMarshal.GetArrayDataReference(p1.Y >= 0f ? _maxY : _minY);
        ref float p1z = ref MemoryMarshal.GetArrayDataReference(p1.Z >= 0f ? _maxZ : _minZ);
        ref float p2x = ref MemoryMarshal.GetArrayDataReference(p2.X >= 0f ? _maxX : _minX);
        ref float p2y = ref MemoryMarshal.GetArrayDataReference(p2.Y >= 0f ? _maxY : _minY);
        ref float p2z = ref MemoryMarshal.GetArrayDataReference(p2.Z >= 0f ? _maxZ : _minZ);
        ref float p3x = ref MemoryMarshal.GetArrayDataReference(p3.X >= 0f ? _maxX : _minX);
        ref float p3y = ref MemoryMarshal.GetArrayDataReference(p3.Y >= 0f ? _maxY : _minY);
        ref float p3z = ref MemoryMarshal.GetArrayDataReference(p3.Z >= 0f ? _maxZ : _minZ);
        ref float p4x = ref MemoryMarshal.GetArrayDataReference(p4.X >= 0f ? _maxX : _minX);
        ref float p4y = ref MemoryMarshal.GetArrayDataReference(p4.Y >= 0f ? _maxY : _minY);
        ref float p4z = ref MemoryMarshal.GetArrayDataReference(p4.Z >= 0f ? _maxZ : _minZ);
        ref float p5x = ref MemoryMarshal.GetArrayDataReference(p5.X >= 0f ? _maxX : _minX);
        ref float p5y = ref MemoryMarshal.GetArrayDataReference(p5.Y >= 0f ? _maxY : _minY);
        ref float p5z = ref MemoryMarshal.GetArrayDataReference(p5.Z >= 0f ? _maxZ : _minZ);

        var zero = Vector128<float>.Zero;
        var v0x = Vector128.Create(p0.X); var v0y = Vector128.Create(p0.Y); var v0z = Vector128.Create(p0.Z); var v0w = Vector128.Create(p0.W);
        var v1x = Vector128.Create(p1.X); var v1y = Vector128.Create(p1.Y); var v1z = Vector128.Create(p1.Z); var v1w = Vector128.Create(p1.W);
        var v2x = Vector128.Create(p2.X); var v2y = Vector128.Create(p2.Y); var v2z = Vector128.Create(p2.Z); var v2w = Vector128.Create(p2.W);
        var v3x = Vector128.Create(p3.X); var v3y = Vector128.Create(p3.Y); var v3z = Vector128.Create(p3.Z); var v3w = Vector128.Create(p3.W);
        var v4x = Vector128.Create(p4.X); var v4y = Vector128.Create(p4.Y); var v4z = Vector128.Create(p4.Z); var v4w = Vector128.Create(p4.W);
        var v5x = Vector128.Create(p5.X); var v5y = Vector128.Create(p5.Y); var v5z = Vector128.Create(p5.Z); var v5w = Vector128.Create(p5.W);

        var origArr = _originalItemIndex;
        bool filterLod = _lodGroupCount > 0 && !activeLodMasks.IsEmpty;

        for (int i = 0; i < scanCount; i += 4)
        {
            int chunkLen = Math.Min(4, scanCount - i);
            uint filterMask = 0u;
            for (int lane = 0; lane < chunkLen; lane++)
            {
                int slot = i + lane;
                if (overrideBits != null && ((overrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                {
                    continue;
                }

                if (PassesStaticFilter(slot, filters, visibleLayerMask, hasOutOfRangeLayers)
                    && (!filterLod || PassesLodMask(slot, activeLodMasks)))
                {
                    filterMask |= 1u << lane;
                }
                else
                {
                    culledByFilterCount++;
                }
            }

            if (filterMask == 0u)
            {
                continue;
            }

            nuint off = (nuint)i;
            var accept = Vector128.GreaterThanOrEqual(
                (((v0x * Vector128.LoadUnsafe(ref p0x, off)) + (v0y * Vector128.LoadUnsafe(ref p0y, off)))
                + (v0z * Vector128.LoadUnsafe(ref p0z, off))) + v0w, zero);
            accept &= Vector128.GreaterThanOrEqual(
                (((v1x * Vector128.LoadUnsafe(ref p1x, off)) + (v1y * Vector128.LoadUnsafe(ref p1y, off)))
                + (v1z * Vector128.LoadUnsafe(ref p1z, off))) + v1w, zero);
            accept &= Vector128.GreaterThanOrEqual(
                (((v2x * Vector128.LoadUnsafe(ref p2x, off)) + (v2y * Vector128.LoadUnsafe(ref p2y, off)))
                + (v2z * Vector128.LoadUnsafe(ref p2z, off))) + v2w, zero);
            accept &= Vector128.GreaterThanOrEqual(
                (((v3x * Vector128.LoadUnsafe(ref p3x, off)) + (v3y * Vector128.LoadUnsafe(ref p3y, off)))
                + (v3z * Vector128.LoadUnsafe(ref p3z, off))) + v3w, zero);
            accept &= Vector128.GreaterThanOrEqual(
                (((v4x * Vector128.LoadUnsafe(ref p4x, off)) + (v4y * Vector128.LoadUnsafe(ref p4y, off)))
                + (v4z * Vector128.LoadUnsafe(ref p4z, off))) + v4w, zero);
            accept &= Vector128.GreaterThanOrEqual(
                (((v5x * Vector128.LoadUnsafe(ref p5x, off)) + (v5y * Vector128.LoadUnsafe(ref p5y, off)))
                + (v5z * Vector128.LoadUnsafe(ref p5z, off))) + v5w, zero);

            uint frustumMask = accept.ExtractMostSignificantBits();
            uint visibleMask = filterMask & frustumMask;
            culledByFrustumCount += BitOperations.PopCount(filterMask & ~frustumMask);

            while (visibleMask != 0u)
            {
                int lane = BitOperations.TrailingZeroCount(visibleMask);
                outOriginalItemIndices.Add(origArr[i + lane]);
                visibleMask &= visibleMask - 1u;
            }
        }
    }

    internal void CullFrustumScalar(
        in ViewFrustum frustum,
        int scanCount,
        Scene3DFilterOptions filters,
        ulong visibleLayerMask,
        bool hasOutOfRangeLayers,
        ulong[]? overrideBits,
        List<int> outOriginalItemIndices,
        ref int culledByFrustumCount,
        ref int culledByFilterCount,
        ReadOnlySpan<uint> activeLodMasks = default)
    {
        var p0 = frustum.Left;
        var p1 = frustum.Right;
        var p2 = frustum.Bottom;
        var p3 = frustum.Top;
        var p4 = frustum.Near;
        var p5 = frustum.Far;
        bool filterLod = _lodGroupCount > 0 && !activeLodMasks.IsEmpty;

        for (int slot = 0; slot < scanCount; slot++)
        {
            if (overrideBits != null && ((overrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
            {
                continue;
            }

            if (!PassesStaticFilter(slot, filters, visibleLayerMask, hasOutOfRangeLayers)
                || (filterLod && !PassesLodMask(slot, activeLodMasks)))
            {
                culledByFilterCount++;
                continue;
            }

            if (!Scene3DFlatLbvh.IntersectsFrustumScalar(
                _minX[slot], _minY[slot], _minZ[slot], _maxX[slot], _maxY[slot], _maxZ[slot],
                p0, p1, p2, p3, p4, p5))
            {
                culledByFrustumCount++;
                continue;
            }

            outOriginalItemIndices.Add(_originalItemIndex[slot]);
        }
    }

    private Dictionary<long, int[]> EnsureGameObjectPathIdIndex()
    {
        var existing = Volatile.Read(ref _slotsByGameObjectPathId);
        if (existing != null)
        {
            return existing;
        }

        var items = _snapshot.Items;
        var temp = new Dictionary<long, List<int>>(Math.Min(_totalCount, 4096));
        for (int slot = 0; slot < _totalCount; slot++)
        {
            long goId = items[_originalItemIndex[slot]].GameObjectPathId;
            if (goId == 0) continue;
            if (!temp.TryGetValue(goId, out var list))
            {
                list = new List<int>(2);
                temp[goId] = list;
            }
            list.Add(slot);
        }

        var built = new Dictionary<long, int[]>(temp.Count);
        foreach (var kvp in temp)
        {
            built[kvp.Key] = kvp.Value.ToArray();
        }

        return Interlocked.CompareExchange(ref _slotsByGameObjectPathId, built, null) ?? built;
    }

    private Dictionary<int, int> EnsureLogicalIndexMap()
    {
        var existing = Volatile.Read(ref _slotByLogicalItemIndex);
        if (existing != null)
        {
            return existing;
        }

        var built = new Dictionary<int, int>(_totalCount);
        for (int slot = 0; slot < _totalCount; slot++)
        {
            built[_itemLogicalIndex[slot]] = slot;
        }

        return Interlocked.CompareExchange(ref _slotByLogicalItemIndex, built, null) ?? built;
    }
}
