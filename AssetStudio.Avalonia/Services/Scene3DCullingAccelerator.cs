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
/// Flat 63-bit Morton LBVH (<c>32 B/node</c>, leaf size 16) with zero-allocation stack-based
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

    // Lazily populated topology and mapping tables for incremental bottom-up refit.
    private int[] _nodeParents = Array.Empty<int>();
    private int[] _slotToLeaf = Array.Empty<int>();
    private int[] _originalToSlot = Array.Empty<int>();
    private int _originalToSlotLength;
    private Dictionary<int, int>? _originalToSlotFallback;
    private bool _refitMetadataValid;

    // Reusable scratch buffers for zero-allocation batch refit.
    private int[] _dirtySlotsScratch = Array.Empty<int>();
    private int[] _dirtyLeafBuffer = Array.Empty<int>();
    private int[] _dirtyInternalHeap = Array.Empty<int>();
    private int[] _dirtyNodeMarks = Array.Empty<int>();
    private int _dirtyMarkStamp;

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
        _refitMetadataValid = false;
        _originalToSlotLength = 0;
        _originalToSlotFallback = null;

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

        var mortonCodes = ArrayPool<ulong>.Shared.Rent(standardCount);
        var scratchCodes = ArrayPool<ulong>.Shared.Rent(standardCount);
        var scratchSlots = ArrayPool<int>.Shared.Rent(standardCount);
        try
        {
            const double MaxQuant = 2097151.0;
            const long MaxQuantLong = 2097151L;
            double extX = (double)cMaxX - (double)cMinX;
            double extY = (double)cMaxY - (double)cMinY;
            double extZ = (double)cMaxZ - (double)cMinZ;
            double invX = double.IsFinite(extX) && extX > 1e-9 ? MaxQuant / extX : 0.0;
            double invY = double.IsFinite(extY) && extY > 1e-9 ? MaxQuant / extY : 0.0;
            double invZ = double.IsFinite(extZ) && extZ > 1e-9 ? MaxQuant / extZ : 0.0;

            int write = 0;
            ulong firstCode = 0UL;
            ulong anyDiff = 0UL;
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

                ulong qx = (ulong)Math.Clamp((long)(((double)cx - cMinX) * invX), 0L, MaxQuantLong);
                ulong qy = (ulong)Math.Clamp((long)(((double)cy - cMinY) * invY), 0L, MaxQuantLong);
                ulong qz = (ulong)Math.Clamp((long)(((double)cz - cMinZ) * invZ), 0L, MaxQuantLong);
                ulong code = (ExpandBits21(qx) << 2) | (ExpandBits21(qy) << 1) | ExpandBits21(qz);
                if (write == 0)
                {
                    firstCode = code;
                }
                else
                {
                    anyDiff |= code ^ firstCode;
                }

                mortonCodes[write] = code;
                _orderedSlots[write] = s;
                write++;
            }

            // 6-pass 11-bit LSD radix sort (63-bit Morton codes, skipping constant/all-zero digits).
            RadixSortMorton63(mortonCodes, _orderedSlots, scratchCodes, scratchSlots, standardCount, anyDiff);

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
            ArrayPool<ulong>.Shared.Return(mortonCodes, clearArray: false);
            ArrayPool<ulong>.Shared.Return(scratchCodes, clearArray: false);
            ArrayPool<int>.Shared.Return(scratchSlots, clearArray: false);
        }
    }

    /// <summary>
    /// Creates a copy of this LBVH with private mutable SoA bounds and flags arrays so incremental
    /// refit updates never mutate the source snapshot's shared backing arrays.
    /// </summary>
    public Scene3DFlatLbvh CloneWithPrivateBounds()
    {
        var copy = new Scene3DFlatLbvh
        {
            _nodeCount = _nodeCount,
            _itemCount = _itemCount,
            _refitMetadataValid = _refitMetadataValid,
            _originalToSlotLength = _originalToSlotLength,
            _lodGroupIndices = _lodGroupIndices,
            _lodMasks = _lodMasks
        };

        if (_nodeCount > 0)
        {
            copy._nodes = new Scene3DLbvhNode[_nodeCount];
            Array.Copy(_nodes, copy._nodes, _nodeCount);
            if (_refitMetadataValid && _nodeParents.Length >= _nodeCount)
            {
                copy._nodeParents = new int[_nodeCount];
                Array.Copy(_nodeParents, copy._nodeParents, _nodeCount);
            }
        }

        if (_orderedSlots.Length > 0)
        {
            copy._orderedSlots = new int[_orderedSlots.Length];
            Array.Copy(_orderedSlots, copy._orderedSlots, _orderedSlots.Length);
        }

        if (_nonStandardSlots.Length > 0)
        {
            copy._nonStandardSlots = new int[_nonStandardSlots.Length];
            Array.Copy(_nonStandardSlots, copy._nonStandardSlots, _nonStandardSlots.Length);
        }

        if (_itemCount > 0)
        {
            copy._minX = new float[_itemCount];
            copy._minY = new float[_itemCount];
            copy._minZ = new float[_itemCount];
            copy._maxX = new float[_itemCount];
            copy._maxY = new float[_itemCount];
            copy._maxZ = new float[_itemCount];
            copy._flags = new uint[_itemCount];
            copy._originalIndices = new int[_itemCount];
            Array.Copy(_minX, copy._minX, _itemCount);
            Array.Copy(_minY, copy._minY, _itemCount);
            Array.Copy(_minZ, copy._minZ, _itemCount);
            Array.Copy(_maxX, copy._maxX, _itemCount);
            Array.Copy(_maxY, copy._maxY, _itemCount);
            Array.Copy(_maxZ, copy._maxZ, _itemCount);
            Array.Copy(_flags, copy._flags, _itemCount);
            Array.Copy(_originalIndices, copy._originalIndices, _itemCount);

            if (_refitMetadataValid && _slotToLeaf.Length >= _itemCount)
            {
                copy._slotToLeaf = new int[_itemCount];
                Array.Copy(_slotToLeaf, copy._slotToLeaf, _itemCount);
            }
        }

        if (_refitMetadataValid && _originalToSlotLength > 0 && _originalToSlot.Length >= _originalToSlotLength)
        {
            copy._originalToSlot = new int[_originalToSlotLength];
            Array.Copy(_originalToSlot, copy._originalToSlot, _originalToSlotLength);
        }

        if (_refitMetadataValid && _originalToSlotFallback != null)
        {
            copy._originalToSlotFallback = new Dictionary<int, int>(_originalToSlotFallback);
        }

        return copy;
    }

    private void EnsureRefitMetadata()
    {
        if (_refitMetadataValid)
        {
            return;
        }

        if (_nodeParents.Length < _nodeCount)
        {
            _nodeParents = new int[_nodeCount];
        }
        _nodeParents[0] = -1;
        for (int n = 0; n < _nodeCount; n++)
        {
            ref readonly var node = ref _nodes[n];
            if (node.Count == 0)
            {
                _nodeParents[n + 1] = n;
                _nodeParents[node.FirstOrRight] = n;
            }
        }

        if (_slotToLeaf.Length < _itemCount)
        {
            _slotToLeaf = new int[_itemCount];
        }
        Array.Fill(_slotToLeaf, -1, 0, _itemCount);
        for (int n = 0; n < _nodeCount; n++)
        {
            ref readonly var node = ref _nodes[n];
            if (node.Count > 0)
            {
                int end = node.FirstOrRight + node.Count;
                for (int i = node.FirstOrRight; i < end; i++)
                {
                    _slotToLeaf[_orderedSlots[i]] = n;
                }
            }
        }

        int minOrig = int.MaxValue;
        int maxOrig = int.MinValue;
        for (int s = 0; s < _itemCount; s++)
        {
            int orig = _originalIndices[s];
            if (orig < minOrig) minOrig = orig;
            if (orig > maxOrig) maxOrig = orig;
        }

        if (minOrig >= 0 && (long)maxOrig < (long)_itemCount * 2L + 64L)
        {
            int mapLen = maxOrig + 1;
            if (_originalToSlot.Length < mapLen)
            {
                _originalToSlot = new int[mapLen];
            }
            Array.Fill(_originalToSlot, -1, 0, mapLen);
            for (int s = 0; s < _itemCount; s++)
            {
                _originalToSlot[_originalIndices[s]] = s;
            }
            _originalToSlotLength = mapLen;
            _originalToSlotFallback = null;
        }
        else
        {
            _originalToSlotLength = 0;
            var fallback = _originalToSlotFallback ?? new Dictionary<int, int>(_itemCount);
            fallback.Clear();
            for (int s = 0; s < _itemCount; s++)
            {
                fallback[_originalIndices[s]] = s;
            }
            _originalToSlotFallback = fallback;
        }

        _refitMetadataValid = true;
    }

    /// <summary>
    /// Refits a single mapped item's bounds and propagates updated AABBs bottom-up without rebuilding
    /// Morton codes or sorting. Returns <c>false</c> when the tree is empty, unmapped, or the item
    /// transitions between standard finite and non-standard bounds.
    /// </summary>
    public bool RefitSlot(int originalIndex, Vector3 newMin, Vector3 newMax)
    {
        if (_nodeCount <= 0 || _itemCount <= 0)
        {
            return false;
        }

        EnsureRefitMetadata();
        if (!TryResolveSlot(originalIndex, out int slot))
        {
            return false;
        }

        bool isStandard = IsStandardFiniteCentroidAabb(newMin.X, newMin.Y, newMin.Z, newMax.X, newMax.Y, newMax.Z);
        int leafIdx = _slotToLeaf[slot];
        bool wasStandard = leafIdx >= 0;
        if (isStandard != wasStandard)
        {
            return false;
        }

        if (_minX[slot] == newMin.X && _minY[slot] == newMin.Y && _minZ[slot] == newMin.Z
            && _maxX[slot] == newMax.X && _maxY[slot] == newMax.Y && _maxZ[slot] == newMax.Z)
        {
            return true;
        }

        _minX[slot] = newMin.X;
        _minY[slot] = newMin.Y;
        _minZ[slot] = newMin.Z;
        _maxX[slot] = newMax.X;
        _maxY[slot] = newMax.Y;
        _maxZ[slot] = newMax.Z;

        if (!wasStandard)
        {
            return true;
        }

        if (!RecomputeLeafBounds(leafIdx))
        {
            return true;
        }

        int parent = _nodeParents[leafIdx];
        while (parent >= 0)
        {
            if (!RecomputeInternalBounds(parent))
            {
                break;
            }
            parent = _nodeParents[parent];
        }

        return true;
    }

    /// <summary>
    /// Atomically validates and refits a batch of dirty items using reusable scratch buffers and
    /// deduplicated bottom-up propagation. Returns <c>false</c> (without mutating the tree) if the
    /// tree is empty, any span is too short, any index is unmapped, or any item transitions between
    /// standard finite and non-standard bounds.
    /// </summary>
    public bool RefitDirtySlots(
        ReadOnlySpan<int> dirtyOriginalIndices,
        ReadOnlySpan<Vector3> newMins,
        ReadOnlySpan<Vector3> newMaxs)
    {
        int dirtyCount = dirtyOriginalIndices.Length;
        if (newMins.Length < dirtyCount || newMaxs.Length < dirtyCount)
        {
            return false;
        }

        if (_nodeCount <= 0 || _itemCount <= 0)
        {
            return false;
        }

        EnsureRefitMetadata();

        if (dirtyCount == 0)
        {
            return true;
        }

        if (dirtyCount == 1)
        {
            return RefitSlot(dirtyOriginalIndices[0], newMins[0], newMaxs[0]);
        }

        if (_dirtySlotsScratch.Length < dirtyCount)
        {
            _dirtySlotsScratch = new int[Math.Max(dirtyCount, Math.Max(64, _dirtySlotsScratch.Length * 2))];
        }

        for (int i = 0; i < dirtyCount; i++)
        {
            if (!TryResolveSlot(dirtyOriginalIndices[i], out int slot))
            {
                return false;
            }

            var mn = newMins[i];
            var mx = newMaxs[i];
            bool isStandard = IsStandardFiniteCentroidAabb(mn.X, mn.Y, mn.Z, mx.X, mx.Y, mx.Z);
            bool wasStandard = _slotToLeaf[slot] >= 0;
            if (isStandard != wasStandard)
            {
                return false;
            }

            _dirtySlotsScratch[i] = slot;
        }

        if (_dirtyNodeMarks.Length < _nodeCount)
        {
            _dirtyNodeMarks = new int[_nodeCount];
            _dirtyMarkStamp = 0;
        }

        int stamp = AdvanceDirtyMarkStamp();
        int touchedLeafCount = 0;

        for (int i = 0; i < dirtyCount; i++)
        {
            int slot = _dirtySlotsScratch[i];
            var mn = newMins[i];
            var mx = newMaxs[i];
            if (_minX[slot] == mn.X && _minY[slot] == mn.Y && _minZ[slot] == mn.Z
                && _maxX[slot] == mx.X && _maxY[slot] == mx.Y && _maxZ[slot] == mx.Z)
            {
                continue;
            }

            _minX[slot] = mn.X;
            _minY[slot] = mn.Y;
            _minZ[slot] = mn.Z;
            _maxX[slot] = mx.X;
            _maxY[slot] = mx.Y;
            _maxZ[slot] = mx.Z;

            int leafIdx = _slotToLeaf[slot];
            if (leafIdx >= 0 && _dirtyNodeMarks[leafIdx] != stamp)
            {
                _dirtyNodeMarks[leafIdx] = stamp;
                if (touchedLeafCount >= _dirtyLeafBuffer.Length)
                {
                    Array.Resize(ref _dirtyLeafBuffer, Math.Max(64, _dirtyLeafBuffer.Length * 2));
                }
                _dirtyLeafBuffer[touchedLeafCount++] = leafIdx;
            }
        }

        if (touchedLeafCount == 0)
        {
            return true;
        }

        if (touchedLeafCount == 1)
        {
            int onlyLeaf = _dirtyLeafBuffer[0];
            if (RecomputeLeafBounds(onlyLeaf))
            {
                int parent = _nodeParents[onlyLeaf];
                while (parent >= 0 && RecomputeInternalBounds(parent))
                {
                    parent = _nodeParents[parent];
                }
            }
            return true;
        }

        int heapCount = 0;
        for (int i = 0; i < touchedLeafCount; i++)
        {
            int leafIdx = _dirtyLeafBuffer[i];
            if (!RecomputeLeafBounds(leafIdx))
            {
                continue;
            }

            int parent = _nodeParents[leafIdx];
            if (parent >= 0 && _dirtyNodeMarks[parent] != stamp)
            {
                _dirtyNodeMarks[parent] = stamp;
                PushMaxHeap(parent, ref heapCount);
            }
        }

        // Pre-order DFS guarantees parentIndex < childIndex, so popping the largest node index
        // ensures both children are recomputed before their parent is ever visited.
        while (heapCount > 0)
        {
            int nodeIdx = PopMaxHeap(ref heapCount);
            if (!RecomputeInternalBounds(nodeIdx))
            {
                continue;
            }

            int parent = _nodeParents[nodeIdx];
            if (parent >= 0 && _dirtyNodeMarks[parent] != stamp)
            {
                _dirtyNodeMarks[parent] = stamp;
                PushMaxHeap(parent, ref heapCount);
            }
        }

        return true;
    }

    private int BuildNodeRecursive(ulong[] mortonCodes, int first, int count, int leafSize)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryResolveSlot(int originalIndex, out int slot)
    {
        if (_originalToSlotFallback != null)
        {
            return _originalToSlotFallback.TryGetValue(originalIndex, out slot);
        }

        if ((uint)originalIndex < (uint)_originalToSlotLength)
        {
            slot = _originalToSlot[originalIndex];
            return slot >= 0;
        }

        slot = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStandardFiniteCentroidAabb(float minX, float minY, float minZ, float maxX, float maxY, float maxZ)
    {
        if (!IsStandardFiniteAabb(minX, minY, minZ, maxX, maxY, maxZ))
        {
            return false;
        }

        return float.IsFinite((minX + maxX) * 0.5f)
            && float.IsFinite((minY + maxY) * 0.5f)
            && float.IsFinite((minZ + maxZ) * 0.5f);
    }

    private bool RecomputeLeafBounds(int nodeIdx)
    {
        ref var node = ref _nodes[nodeIdx];
        int first = node.FirstOrRight;
        int end = first + node.Count;
        float mnX = float.PositiveInfinity, mnY = float.PositiveInfinity, mnZ = float.PositiveInfinity;
        float mxX = float.NegativeInfinity, mxY = float.NegativeInfinity, mxZ = float.NegativeInfinity;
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

        if (node.MinX == mnX && node.MinY == mnY && node.MinZ == mnZ
            && node.MaxX == mxX && node.MaxY == mxY && node.MaxZ == mxZ)
        {
            return false;
        }

        node.MinX = mnX;
        node.MinY = mnY;
        node.MinZ = mnZ;
        node.MaxX = mxX;
        node.MaxY = mxY;
        node.MaxZ = mxZ;
        return true;
    }

    private bool RecomputeInternalBounds(int nodeIdx)
    {
        ref var node = ref _nodes[nodeIdx];
        ref readonly var left = ref _nodes[nodeIdx + 1];
        ref readonly var right = ref _nodes[node.FirstOrRight];
        float mnX = left.MinX < right.MinX ? left.MinX : right.MinX;
        float mnY = left.MinY < right.MinY ? left.MinY : right.MinY;
        float mnZ = left.MinZ < right.MinZ ? left.MinZ : right.MinZ;
        float mxX = left.MaxX > right.MaxX ? left.MaxX : right.MaxX;
        float mxY = left.MaxY > right.MaxY ? left.MaxY : right.MaxY;
        float mxZ = left.MaxZ > right.MaxZ ? left.MaxZ : right.MaxZ;

        if (node.MinX == mnX && node.MinY == mnY && node.MinZ == mnZ
            && node.MaxX == mxX && node.MaxY == mxY && node.MaxZ == mxZ)
        {
            return false;
        }

        node.MinX = mnX;
        node.MinY = mnY;
        node.MinZ = mnZ;
        node.MaxX = mxX;
        node.MaxY = mxY;
        node.MaxZ = mxZ;
        return true;
    }

    private int AdvanceDirtyMarkStamp()
    {
        _dirtyMarkStamp++;
        if (_dirtyMarkStamp == int.MaxValue)
        {
            _dirtyNodeMarks.AsSpan().Clear();
            _dirtyMarkStamp = 1;
        }
        return _dirtyMarkStamp;
    }

    private void PushMaxHeap(int value, ref int count)
    {
        if (count >= _dirtyInternalHeap.Length)
        {
            Array.Resize(ref _dirtyInternalHeap, Math.Max(64, _dirtyInternalHeap.Length * 2));
        }

        var heap = _dirtyInternalHeap;
        int i = count++;
        while (i > 0)
        {
            int parent = (i - 1) >> 1;
            if (heap[parent] >= value)
            {
                break;
            }
            heap[i] = heap[parent];
            i = parent;
        }
        heap[i] = value;
    }

    private int PopMaxHeap(ref int count)
    {
        var heap = _dirtyInternalHeap;
        int max = heap[0];
        int last = heap[--count];
        if (count == 0)
        {
            return max;
        }

        int i = 0;
        int half = count >> 1;
        while (i < half)
        {
            int child = (i << 1) + 1;
            int right = child + 1;
            if (right < count && heap[right] > heap[child])
            {
                child = right;
            }
            if (last >= heap[child])
            {
                break;
            }
            heap[i] = heap[child];
            i = child;
        }
        heap[i] = last;
        return max;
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
        ReadOnlySpan<uint> activeLodMasks = default,
        bool rejectOutOfRangeLayers = false)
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
                                if (MatchesFrustumQueryFilter(flagsArr[slot], includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask, rejectOutOfRangeLayers)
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
                                if (!MatchesFrustumQueryFilter(flagsArr[slot], includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask, rejectOutOfRangeLayers))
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
                if (!MatchesFrustumQueryFilter(_flags[slot], includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask, rejectOutOfRangeLayers))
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

    internal void QueryFrustumSlots(
        in ViewFrustum frustum,
        List<int> outSlots,
        bool includeRenderers = true,
        bool includeColliders = true,
        bool includeTriggers = true,
        bool includeShadowsOnly = false,
        ulong visibleLayerMask = ulong.MaxValue,
        ReadOnlySpan<uint> activeLodMasks = default,
        bool rejectOutOfRangeLayers = false)
    {
        ArgumentNullException.ThrowIfNull(outSlots);

        var p0 = frustum.Left;
        var p1 = frustum.Right;
        var p2 = frustum.Bottom;
        var p3 = frustum.Top;
        var p4 = frustum.Near;
        var p5 = frustum.Far;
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
                                if (MatchesFrustumQueryFilter(flagsArr[slot], includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask, rejectOutOfRangeLayers)
                                    && (!filterLod || MatchesLodFilter(slot, activeLodMasks)))
                                {
                                    outSlots.Add(slot);
                                }
                            }
                        }
                        else
                        {
                            for (int i = node.FirstOrRight; i < end; i++)
                            {
                                int slot = ordered[i];
                                if (!MatchesFrustumQueryFilter(flagsArr[slot], includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask, rejectOutOfRangeLayers))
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
                                    outSlots.Add(slot);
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
                if (!MatchesFrustumQueryFilter(_flags[slot], includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask, rejectOutOfRangeLayers))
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
                    outSlots.Add(slot);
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
        ulong visibleLayerMask,
        bool rejectOutOfRangeLayers)
    {
        if ((flags & Scene3DCullingAccelerator.FlagIsShadowsOnly) != 0 && !includeShadowsOnly)
        {
            return false;
        }

        bool isCollider = (flags & Scene3DCullingAccelerator.FlagIsCollider) != 0;
        if (isCollider)
        {
            if (!includeColliders) return false;
            if ((flags & Scene3DCullingAccelerator.FlagIsTrigger) != 0 && !includeTriggers) return false;
        }
        else if (!includeRenderers)
        {
            return false;
        }

        if ((flags & Scene3DCullingAccelerator.FlagOutOfRangeLayer) != 0)
        {
            return !rejectOutOfRangeLayers;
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
    private static ulong ExpandBits21(ulong v)
    {
        v &= 0x00000000001FFFFFul;
        v = (v | (v << 32)) & 0x001F00000000FFFFul;
        v = (v | (v << 16)) & 0x001F0000FF0000FFul;
        v = (v | (v << 8)) & 0x100F00F00F00F00Ful;
        v = (v | (v << 4)) & 0x10C30C30C30C30C3ul;
        v = (v | (v << 2)) & 0x1249249249249249ul;
        return v;
    }

    private static void RadixSortMorton63(
        ulong[] keys,
        int[] values,
        ulong[] tempKeys,
        int[] tempValues,
        int count,
        ulong anyDiff)
    {
        if (count <= 1 || anyDiff == 0UL)
        {
            return;
        }

        const int RadixBits = 11;
        const int RadixBuckets = 1 << RadixBits;
        const ulong RadixMask = RadixBuckets - 1;
        Span<int> counts = stackalloc int[RadixBuckets];

        ulong[] srcKeys = keys;
        int[] srcValues = values;
        ulong[] dstKeys = tempKeys;
        int[] dstValues = tempValues;
        bool inTemp = false;

        for (int shift = 0; shift < 63; shift += RadixBits)
        {
            if (((anyDiff >> shift) & RadixMask) == 0UL)
            {
                continue;
            }

            RadixPass11(srcKeys, srcValues, dstKeys, dstValues, count, shift, counts);
            (srcKeys, dstKeys) = (dstKeys, srcKeys);
            (srcValues, dstValues) = (dstValues, srcValues);
            inTemp = !inTemp;
        }

        if (inTemp)
        {
            Array.Copy(srcKeys, 0, keys, 0, count);
            Array.Copy(srcValues, 0, values, 0, count);
        }
    }

    private static void RadixPass11(
        ulong[] srcKeys,
        int[] srcValues,
        ulong[] dstKeys,
        int[] dstValues,
        int count,
        int shift,
        Span<int> counts)
    {
        const int RadixBuckets = 2048;
        const ulong RadixMask = 2047UL;
        counts.Clear();
        for (int i = 0; i < count; i++)
        {
            counts[(int)((srcKeys[i] >> shift) & RadixMask)]++;
        }

        int sum = 0;
        for (int b = 0; b < RadixBuckets; b++)
        {
            int c = counts[b];
            counts[b] = sum;
            sum += c;
        }

        for (int i = 0; i < count; i++)
        {
            ulong k = srcKeys[i];
            int dst = counts[(int)((k >> shift) & RadixMask)]++;
            dstKeys[dst] = k;
            dstValues[dst] = srcValues[i];
        }
    }

    private static int FindMortonSplit(ulong[] mortonCodes, int first, int last)
    {
        ulong firstCode = mortonCodes[first];
        ulong lastCode = mortonCodes[last];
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
                ulong splitCode = mortonCodes[newSplit];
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
    private readonly uint[] _lodFirstNonEmptyAllTierMask;
    private readonly bool[] _lodEnabled;
    private readonly int[] _itemLodGroupIndex;
    private readonly uint[] _itemLodMask;

    // Exact precomputed counts over [ActiveCount..TotalCount) so GL telemetry stays 100% exact without scanning inactive items
    private readonly int[] _inactiveCountByMesh;
    private readonly int _inactiveInvalidMeshRendererCount;
    private readonly int _inactiveRendererTotalCount;
    private readonly int _inactiveColliderTotalCount;
    private readonly int _uniqueMeshCount;

    internal sealed class RendererTelemetryCounts
    {
        public int ActiveNonShadowsTotal;
        public int ActiveShadowsOnlyTotal;
        public int TotalNonShadowsTotal;
        public int TotalShadowsOnlyTotal;
        public int[] ActiveNonShadowsByMesh = Array.Empty<int>();
        public int[] ActiveShadowsOnlyByMesh = Array.Empty<int>();
        public int[] TotalNonShadowsByMesh = Array.Empty<int>();
        public int[] TotalShadowsOnlyByMesh = Array.Empty<int>();
    }

    internal readonly record struct LodMaskBucket(
        uint LodMask,
        byte Layer,
        bool IsShadowsOnly,
        int ActiveAllCount,
        int TotalAllCount,
        int ActiveValidMeshCount,
        int TotalValidMeshCount);

    internal sealed class LayerAndLodTelemetry
    {
        public int[] ActiveNonShadowsByLayer = new int[65];
        public int[] ActiveShadowsOnlyByLayer = new int[65];
        public int[] TotalNonShadowsByLayer = new int[65];
        public int[] TotalShadowsOnlyByLayer = new int[65];
        public int[] ActiveNonShadowsValidMeshByLayer = new int[65];
        public int[] ActiveShadowsOnlyValidMeshByLayer = new int[65];
        public int[] TotalNonShadowsValidMeshByLayer = new int[65];
        public int[] TotalShadowsOnlyValidMeshByLayer = new int[65];
        public int[] LodGroupBucketOffsets = Array.Empty<int>();
        public LodMaskBucket[] LodBuckets = Array.Empty<LodMaskBucket>();
    }

    // Lazy O(1) lookup indexes (zero cost when unused)
    private Dictionary<long, int[]>? _slotsByGameObjectPathId;
    private Dictionary<int, int>? _slotByLogicalItemIndex;
    private RendererTelemetryCounts? _rendererTelemetryCounts;
    private LayerAndLodTelemetry? _layerAndLodTelemetry;
    private Scene3DFlatLbvh? _activeLbvh;
    private Scene3DFlatLbvh? _fullLbvh;
    private Scene3DSpatialIndex? _spatialIndex;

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
            _lodFirstNonEmptyAllTierMask = new uint[lodGroupCount];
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
                _lodFirstNonEmptyAllTierMask[g] = 1u;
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
            _lodFirstNonEmptyAllTierMask = Array.Empty<uint>();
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
                uint activePresent = activePresentByGroup![g] != 0u ? activePresentByGroup[g] : allPresentByGroup![g];
                _lodFirstNonEmptyTierMask[g] = activePresent != 0u
                    ? (1u << BitOperations.TrailingZeroCount(activePresent))
                    : 1u;
                uint allPresent = allPresentByGroup![g];
                _lodFirstNonEmptyAllTierMask[g] = allPresent != 0u
                    ? (1u << BitOperations.TrailingZeroCount(allPresent))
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
        => EvaluateActiveLodMasks(cameraPos, fovYRad, isOrtho, orthoSize, enableLodGroups, lodBias, includeInactive: false, groupActiveMask);

    /// <summary>
    /// Evaluates active LOD tier bitmasks for all scene <see cref="Scene3DLodGroupInfo"/> entries into
    /// <paramref name="groupActiveMask"/> with zero heap allocations. When <paramref name="enableLodGroups"/>
    /// is <see langword="false"/>, selects the lowest populated tier index across all items when
    /// <paramref name="includeInactive"/> is <see langword="true"/>, or across active items otherwise.
    /// </summary>
    public void EvaluateActiveLodMasks(
        Vector3 cameraPos,
        float fovYRad,
        bool isOrtho,
        float orthoSize,
        bool enableLodGroups,
        float lodBias,
        bool includeInactive,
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
            var firstNonEmptyArr = includeInactive ? _lodFirstNonEmptyAllTierMask : _lodFirstNonEmptyTierMask;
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
    internal int UniqueMeshCount => _uniqueMeshCount;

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

    public Scene3DSpatialIndex GetOrBuildSpatialIndex(float regionSize = Scene3DSpatialIndex.DefaultRegionSize)
    {
        float safeSize = float.IsFinite(regionSize) && regionSize > 0f
            ? regionSize
            : Scene3DSpatialIndex.DefaultRegionSize;

        var existing = Volatile.Read(ref _spatialIndex);
        if (existing != null && MathF.Abs(existing.RegionSize - safeSize) <= 1e-4f)
        {
            return existing;
        }

        var built = new Scene3DSpatialIndex(safeSize);
        built.BuildFromSoA(_totalCount, _minX, _minY, _minZ, _maxX, _maxY, _maxZ, _originalItemIndex);

        if (existing == null)
        {
            var winner = Interlocked.CompareExchange(ref _spatialIndex, built, null);
            if (winner == null)
            {
                return built;
            }

            return MathF.Abs(winner.RegionSize - safeSize) <= 1e-4f ? winner : built;
        }

        return built;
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
    /// Creates a refittable clone of the active or full LBVH with private mutable bounds arrays so
    /// dynamic override updates can refit incrementally without mutating snapshot baseline arrays.
    /// </summary>
    public Scene3DFlatLbvh CreateRefittableLbvh(bool includeInactive = false)
        => GetOrBuildLbvh(includeInactive).CloneWithPrivateBounds();

    /// <summary>
    /// Incrementally refits only changed, newly added, or cleared dynamic override bounds inside
    /// <paramref name="targetLbvh"/>, restoring baseline snapshot bounds when an override is removed.
    /// Returns <c>false</c> when a rebuild is required (empty tree or standard/non-standard transition).
    /// </summary>
    public bool TryRefitDynamicOverrides(
        Scene3DFlatLbvh targetLbvh,
        Dictionary<int, (Vector3 Min, Vector3 Max)> previousAppliedBounds,
        IReadOnlyDictionary<int, Scene3DCullingDynamicOverride> currentOverrides,
        List<int> dirtyOriginalIndicesScratch,
        List<Vector3> dirtyMinsScratch,
        List<Vector3> dirtyMaxsScratch)
    {
        ArgumentNullException.ThrowIfNull(targetLbvh);
        ArgumentNullException.ThrowIfNull(previousAppliedBounds);
        ArgumentNullException.ThrowIfNull(currentOverrides);
        ArgumentNullException.ThrowIfNull(dirtyOriginalIndicesScratch);
        ArgumentNullException.ThrowIfNull(dirtyMinsScratch);
        ArgumentNullException.ThrowIfNull(dirtyMaxsScratch);

        dirtyOriginalIndicesScratch.Clear();
        dirtyMinsScratch.Clear();
        dirtyMaxsScratch.Clear();

        var slotMap = EnsureLogicalIndexMap();

        foreach (var prev in previousAppliedBounds)
        {
            if (currentOverrides.ContainsKey(prev.Key))
            {
                continue;
            }
            if (!slotMap.TryGetValue(prev.Key, out int slot))
            {
                continue;
            }
            dirtyOriginalIndicesScratch.Add(_originalItemIndex[slot]);
            dirtyMinsScratch.Add(new Vector3(_minX[slot], _minY[slot], _minZ[slot]));
            dirtyMaxsScratch.Add(new Vector3(_maxX[slot], _maxY[slot], _maxZ[slot]));
        }

        foreach (var kvp in currentOverrides)
        {
            if (!slotMap.TryGetValue(kvp.Key, out int slot))
            {
                continue;
            }
            var ov = kvp.Value;
            if (previousAppliedBounds.TryGetValue(kvp.Key, out var prevBounds)
                && prevBounds.Min == ov.WorldMin
                && prevBounds.Max == ov.WorldMax)
            {
                continue;
            }
            dirtyOriginalIndicesScratch.Add(_originalItemIndex[slot]);
            dirtyMinsScratch.Add(ov.WorldMin);
            dirtyMaxsScratch.Add(ov.WorldMax);
        }

        if (dirtyOriginalIndicesScratch.Count == 0)
        {
            return targetLbvh.NodeCount > 0;
        }

        bool refitted = targetLbvh.RefitDirtySlots(
            CollectionsMarshal.AsSpan(dirtyOriginalIndicesScratch),
            CollectionsMarshal.AsSpan(dirtyMinsScratch),
            CollectionsMarshal.AsSpan(dirtyMaxsScratch));
        if (!refitted)
        {
            return false;
        }

        previousAppliedBounds.Clear();
        foreach (var kvp in currentOverrides)
        {
            if (slotMap.ContainsKey(kvp.Key))
            {
                previousAppliedBounds[kvp.Key] = (kvp.Value.WorldMin, kvp.Value.WorldMax);
            }
        }
        return true;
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
        ReadOnlySpan<uint> activeLodMasks = default,
        bool rejectOutOfRangeLayers = false)
    {
        GetOrBuildLbvh(includeInactive).QueryFrustum(
            in frustum, outIndices, includeRenderers, includeColliders, includeTriggers, includeShadowsOnly, visibleLayerMask, activeLodMasks, rejectOutOfRangeLayers);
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
                    if ((flags & (FlagIsCollider | FlagCastShadows)) == FlagCastShadows)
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
                    if ((flags & (FlagIsCollider | FlagCastShadows)) == FlagCastShadows)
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
                    if ((flags & (FlagIsCollider | FlagCastShadows)) == FlagCastShadows)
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

    internal RendererTelemetryCounts GetOrBuildRendererTelemetryCounts()
    {
        var existing = Volatile.Read(ref _rendererTelemetryCounts);
        if (existing != null)
        {
            return existing;
        }

        var built = new RendererTelemetryCounts();
        if (_uniqueMeshCount > 0)
        {
            built.ActiveNonShadowsByMesh = new int[_uniqueMeshCount];
            built.ActiveShadowsOnlyByMesh = new int[_uniqueMeshCount];
            built.TotalNonShadowsByMesh = new int[_uniqueMeshCount];
            built.TotalShadowsOnlyByMesh = new int[_uniqueMeshCount];
        }

        for (int slot = 0; slot < _totalCount; slot++)
        {
            uint flags = _packedFlagsAndLayer[slot];
            if ((flags & FlagIsCollider) != 0)
            {
                continue;
            }

            bool isActive = slot < _activeCount;
            bool isShadowsOnly = (flags & FlagIsShadowsOnly) != 0;
            int meshIdx = _meshIndex[slot];
            bool hasValidMesh = (uint)meshIdx < (uint)_uniqueMeshCount;

            if (isShadowsOnly)
            {
                built.TotalShadowsOnlyTotal++;
                if (isActive) built.ActiveShadowsOnlyTotal++;
                if (hasValidMesh)
                {
                    built.TotalShadowsOnlyByMesh[meshIdx]++;
                    if (isActive) built.ActiveShadowsOnlyByMesh[meshIdx]++;
                }
            }
            else
            {
                built.TotalNonShadowsTotal++;
                if (isActive) built.ActiveNonShadowsTotal++;
                if (hasValidMesh)
                {
                    built.TotalNonShadowsByMesh[meshIdx]++;
                    if (isActive) built.ActiveNonShadowsByMesh[meshIdx]++;
                }
            }
        }

        return Interlocked.CompareExchange(ref _rendererTelemetryCounts, built, null) ?? built;
    }

    internal LayerAndLodTelemetry GetOrBuildLayerAndLodTelemetry()
    {
        var existing = Volatile.Read(ref _layerAndLodTelemetry);
        if (existing != null)
        {
            return existing;
        }

        var built = new LayerAndLodTelemetry();
        Dictionary<(uint LodMask, byte Layer, bool IsShadowsOnly), (int ActiveAll, int TotalAll, int ActiveValid, int TotalValid)>?[]? groupMaps =
            _lodGroupCount > 0 ? new Dictionary<(uint, byte, bool), (int, int, int, int)>?[_lodGroupCount] : null;

        for (int slot = 0; slot < _totalCount; slot++)
        {
            uint flags = _packedFlagsAndLayer[slot];
            if ((flags & FlagIsCollider) != 0)
            {
                continue;
            }

            bool isActive = slot < _activeCount;
            bool isShadowsOnly = (flags & FlagIsShadowsOnly) != 0;
            byte layer = (flags & FlagOutOfRangeLayer) != 0 ? (byte)64 : (byte)(flags & LayerMask);
            bool hasValidMesh = (uint)_meshIndex[slot] < (uint)_uniqueMeshCount;

            if (isShadowsOnly)
            {
                built.TotalShadowsOnlyByLayer[layer]++;
                if (isActive) built.ActiveShadowsOnlyByLayer[layer]++;
                if (hasValidMesh)
                {
                    built.TotalShadowsOnlyValidMeshByLayer[layer]++;
                    if (isActive) built.ActiveShadowsOnlyValidMeshByLayer[layer]++;
                }
            }
            else
            {
                built.TotalNonShadowsByLayer[layer]++;
                if (isActive) built.ActiveNonShadowsByLayer[layer]++;
                if (hasValidMesh)
                {
                    built.TotalNonShadowsValidMeshByLayer[layer]++;
                    if (isActive) built.ActiveNonShadowsValidMeshByLayer[layer]++;
                }
            }

            if (groupMaps != null)
            {
                int groupIdx = _itemLodGroupIndex[slot];
                if (groupIdx >= 0)
                {
                    var map = groupMaps[groupIdx];
                    if (map == null)
                    {
                        map = new Dictionary<(uint, byte, bool), (int, int, int, int)>(4);
                        groupMaps[groupIdx] = map;
                    }

                    var key = (_itemLodMask[slot], layer, isShadowsOnly);
                    map.TryGetValue(key, out var counts);
                    counts.Item2++;
                    if (isActive) counts.Item1++;
                    if (hasValidMesh)
                    {
                        counts.Item4++;
                        if (isActive) counts.Item3++;
                    }
                    map[key] = counts;
                }
            }
        }

        if (groupMaps != null)
        {
            var offsets = new int[_lodGroupCount + 1];
            int totalBuckets = 0;
            for (int g = 0; g < _lodGroupCount; g++)
            {
                offsets[g] = totalBuckets;
                var map = groupMaps[g];
                if (map != null)
                {
                    totalBuckets += map.Count;
                }
            }
            offsets[_lodGroupCount] = totalBuckets;

            var buckets = totalBuckets > 0 ? new LodMaskBucket[totalBuckets] : Array.Empty<LodMaskBucket>();
            int cursor = 0;
            for (int g = 0; g < _lodGroupCount; g++)
            {
                var map = groupMaps[g];
                if (map == null) continue;
                foreach (var kvp in map)
                {
                    buckets[cursor++] = new LodMaskBucket(
                        kvp.Key.LodMask,
                        kvp.Key.Layer,
                        kvp.Key.IsShadowsOnly,
                        kvp.Value.ActiveAll,
                        kvp.Value.TotalAll,
                        kvp.Value.ActiveValid,
                        kvp.Value.TotalValid);
                }
            }

            built.LodGroupBucketOffsets = offsets;
            built.LodBuckets = buckets;
        }

        return Interlocked.CompareExchange(ref _layerAndLodTelemetry, built, null) ?? built;
    }
}
