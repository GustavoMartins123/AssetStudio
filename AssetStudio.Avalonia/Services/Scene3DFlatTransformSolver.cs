#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;

/// <summary>
/// Data-oriented flat array Transform solver for Scene 3D construction.
/// Replaces recursive per-node <c>Dictionary&lt;Transform, Matrix4x4&gt;</c>,
/// <c>Dictionary&lt;Transform, string&gt;</c>, <c>Dictionary&lt;Transform, bool&gt;</c>, and
/// per-call <c>HashSet&lt;Transform&gt;</c> traversals with a single contiguous struct array,
/// direct 1-pass TRS matrix construction, iterative cycle-safe world/active solving, and
/// zero-intermediate-string <c>HierarchyPath</c> assembly via <see cref="string.Create{TState}"/>.
/// </summary>
internal sealed class Scene3DFlatTransformSolver
{
    private const byte FlagWorldResolved = 1 << 0;
    private const byte FlagActiveResolved = 1 << 1;
    private const byte FlagEffectiveActive = 1 << 2;
    private const byte FlagSelfNameResolved = 1 << 3;
    private const byte FlagVisiting = 1 << 4;

    private struct NodeEntry
    {
        public Transform Transform;
        public int ParentIndex; // -2 = unresolved, -1 = root/no parent, >= 0 = index in _nodes
        public Matrix4x4 WorldMatrixLH;
        public string? SelfName;
        public byte Flags;
    }

    private NodeEntry[] _nodes;
    private int _count;
    private readonly Dictionary<Transform, int> _indexByTransform;
    private int[] _chainStack;
    private int[] _childOffsets = Array.Empty<int>();
    private int[] _childIndices = Array.Empty<int>();
    private int _adjacencyBuiltForCount = -1;
    private bool _adjacencyDirty = true;
    private long _dirtyInvalidationCount;
    private int _lastInvalidatedSubtreeSize;

    public Scene3DFlatTransformSolver(int initialCapacity = 256)
    {
        int cap = Math.Max(16, initialCapacity);
        _nodes = new NodeEntry[cap];
        _indexByTransform = new Dictionary<Transform, int>(cap, ReferenceEqualityComparer.Instance);
        _chainStack = new int[64];
    }

    public int TrackedNodeCount => _count;
    public long DirtyInvalidationCount => _dirtyInvalidationCount;
    public int LastInvalidatedSubtreeSize => _lastInvalidatedSubtreeSize;

    /// <summary>
    /// Computes the exact Unity left-handed local TRS matrix <c>S * R * T</c> in a single pass
    /// without constructing intermediate scale, rotation, and translation <see cref="Matrix4x4"/> instances.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Matrix4x4 BuildLocalMatrixDirect(Transform tr)
    {
        float sx = tr.m_LocalScale.X;
        float sy = tr.m_LocalScale.Y;
        float sz = tr.m_LocalScale.Z;
        float tx = tr.m_LocalPosition.X;
        float ty = tr.m_LocalPosition.Y;
        float tz = tr.m_LocalPosition.Z;

        float qx = tr.m_LocalRotation.X;
        float qy = tr.m_LocalRotation.Y;
        float qz = tr.m_LocalRotation.Z;
        float qw = tr.m_LocalRotation.W;

        // Fast path for identity rotation (very common for empty container Transforms in large scenes).
        if (qx == 0f && qy == 0f && qz == 0f)
        {
            return new Matrix4x4(
                sx, 0f, 0f, 0f,
                0f, sy, 0f, 0f,
                0f, 0f, sz, 0f,
                tx, ty, tz, 1f);
        }

        float lenSq = qx * qx + qy * qy + qz * qz + qw * qw;
        if (lenSq < 1e-8f)
        {
            return new Matrix4x4(
                sx, 0f, 0f, 0f,
                0f, sy, 0f, 0f,
                0f, 0f, sz, 0f,
                tx, ty, tz, 1f);
        }

        if (MathF.Abs(lenSq - 1f) > 1e-6f)
        {
            float invLen = 1f / MathF.Sqrt(lenSq);
            qx *= invLen;
            qy *= invLen;
            qz *= invLen;
            qw *= invLen;
        }

        float xx = qx * qx;
        float yy = qy * qy;
        float zz = qz * qz;
        float xy = qx * qy;
        float xz = qx * qz;
        float yz = qy * qz;
        float wx = qw * qx;
        float wy = qw * qy;
        float wz = qw * qz;

        return new Matrix4x4(
            sx * (1f - 2f * (yy + zz)), sx * (2f * (xy + wz)),       sx * (2f * (xz - wy)),       0f,
            sy * (2f * (xy - wz)),       sy * (1f - 2f * (xx + zz)), sy * (2f * (yz + wx)),       0f,
            sz * (2f * (xz + wy)),       sz * (2f * (yz - wx)),       sz * (1f - 2f * (xx + yy)), 0f,
            tx,                          ty,                          tz,                          1f);
    }

    public Matrix4x4 ResolveWorldMatrixLH(Transform tr)
    {
        int startIdx = GetOrAddNode(tr);
        if ((_nodes[startIdx].Flags & FlagWorldResolved) != 0)
        {
            return _nodes[startIdx].WorldMatrixLH;
        }

        int depth = 0;
        int cur = startIdx;
        Matrix4x4 parentWorld = Matrix4x4.Identity;

        while (true)
        {
            if ((_nodes[cur].Flags & FlagWorldResolved) != 0)
            {
                parentWorld = _nodes[cur].WorldMatrixLH;
                break;
            }

            if ((_nodes[cur].Flags & FlagVisiting) != 0)
            {
                // Cycle detected: match legacy behavior (treat cyclic ancestor as Identity).
                parentWorld = Matrix4x4.Identity;
                break;
            }

            _nodes[cur].Flags |= FlagVisiting;
            PushChain(ref depth, cur);

            int parentIdx = EnsureParentResolved(cur);
            if (parentIdx < 0)
            {
                parentWorld = Matrix4x4.Identity;
                break;
            }

            cur = parentIdx;
        }

        // Solve root-to-leaf iteratively across the contiguous node array.
        bool hasParent = depth > 0 && _nodes[_chainStack[depth - 1]].ParentIndex >= 0;
        for (int i = depth - 1; i >= 0; i--)
        {
            int nodeIdx = _chainStack[i];
            ref NodeEntry node = ref _nodes[nodeIdx];
            node.Flags &= unchecked((byte)~FlagVisiting);

            Matrix4x4 local = BuildLocalMatrixDirect(node.Transform);
            Matrix4x4 world = (i == depth - 1 && !hasParent) ? local : local * parentWorld;
            node.WorldMatrixLH = world;
            node.Flags |= FlagWorldResolved;
            parentWorld = world;
        }

        return _nodes[startIdx].WorldMatrixLH;
    }

    public Matrix4x4 ResolveWorldMatrixRH(Transform tr)
        => Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(ResolveWorldMatrixLH(tr));

    public bool ResolveEffectiveActive(GameObject go, Transform tr)
    {
        int startIdx = GetOrAddNode(tr);
        if ((_nodes[startIdx].Flags & FlagActiveResolved) != 0)
        {
            return (_nodes[startIdx].Flags & FlagEffectiveActive) != 0;
        }

        if (!go.m_IsActive)
        {
            _nodes[startIdx].Flags |= FlagActiveResolved;
            return false;
        }

        int depth = 0;
        int cur = startIdx;
        bool resolvedActive = true;

        while (true)
        {
            byte flags = _nodes[cur].Flags;
            if ((flags & FlagActiveResolved) != 0)
            {
                resolvedActive = (flags & FlagEffectiveActive) != 0;
                break;
            }

            if ((flags & FlagVisiting) != 0)
            {
                // Cycle guard: stop without stack overflow.
                resolvedActive = true;
                break;
            }

            if (cur != startIdx)
            {
                var curTr = _nodes[cur].Transform;
                if (curTr.m_GameObject == null || !curTr.m_GameObject.TryGet(out var curGo) || curGo == null)
                {
                    resolvedActive = true;
                    break;
                }

                if (!curGo.m_IsActive)
                {
                    _nodes[cur].Flags |= FlagActiveResolved;
                    resolvedActive = false;
                    break;
                }
            }

            _nodes[cur].Flags |= FlagVisiting;
            PushChain(ref depth, cur);

            int parentIdx = EnsureParentResolved(cur);
            if (parentIdx < 0)
            {
                resolvedActive = true;
                break;
            }

            cur = parentIdx;
        }

        for (int i = depth - 1; i >= 0; i--)
        {
            int nodeIdx = _chainStack[i];
            ref NodeEntry node = ref _nodes[nodeIdx];
            node.Flags &= unchecked((byte)~FlagVisiting);
            node.Flags |= FlagActiveResolved;
            if (resolvedActive)
            {
                node.Flags |= FlagEffectiveActive;
            }
            else
            {
                node.Flags &= unchecked((byte)~FlagEffectiveActive);
            }
        }

        return resolvedActive;
    }

    /// <summary>
    /// Builds the exact Unity <c>"Root/Child/Leaf"</c> hierarchy path for <paramref name="tr"/>
    /// in a single final <see cref="string"/> allocation (zero intermediate concatenated ancestor strings).
    /// </summary>
    public string ResolveHierarchyPath(Transform tr, Scene3DStringPool? pool = null)
    {
        int startIdx = GetOrAddNode(tr);
        int depth = 0;
        int cur = startIdx;
        int totalChars = 0;

        try
        {
            while (true)
            {
                if ((_nodes[cur].Flags & FlagVisiting) != 0)
                {
                    break;
                }

                _nodes[cur].Flags |= FlagVisiting;
                PushChain(ref depth, cur);

                string segName = ResolveSelfName(cur);
                totalChars += segName.Length;

                int parentIdx = EnsureParentResolved(cur);
                if (parentIdx < 0)
                {
                    break;
                }

                cur = parentIdx;
            }

            if (depth == 0)
            {
                return string.Empty;
            }

            if (depth == 1)
            {
                string single = _nodes[_chainStack[0]].SelfName!;
                return pool != null ? pool.Intern(single) : single;
            }

            totalChars += depth - 1; // '/' separators
            string built = string.Create(totalChars, (Solver: this, Depth: depth), static (span, state) =>
            {
                var nodes = state.Solver._nodes;
                var stack = state.Solver._chainStack;
                int pos = 0;
                for (int i = state.Depth - 1; i >= 0; i--)
                {
                    if (pos > 0)
                    {
                        span[pos++] = '/';
                    }

                    string name = nodes[stack[i]].SelfName!;
                    name.AsSpan().CopyTo(span.Slice(pos, name.Length));
                    pos += name.Length;
                }
            });

            return pool != null ? pool.Intern(built) : built;
        }
        finally
        {
            for (int i = 0; i < depth; i++)
            {
                _nodes[_chainStack[i]].Flags &= unchecked((byte)~FlagVisiting);
            }
        }
    }

    public int UpdateLocalTransform(
        Transform tr,
        AssetStudio.Vector3 localPosition,
        AssetStudio.Quaternion localRotation,
        AssetStudio.Vector3 localScale)
    {
        bool changed = tr.m_LocalPosition.X != localPosition.X
            || tr.m_LocalPosition.Y != localPosition.Y
            || tr.m_LocalPosition.Z != localPosition.Z
            || tr.m_LocalRotation.X != localRotation.X
            || tr.m_LocalRotation.Y != localRotation.Y
            || tr.m_LocalRotation.Z != localRotation.Z
            || tr.m_LocalRotation.W != localRotation.W
            || tr.m_LocalScale.X != localScale.X
            || tr.m_LocalScale.Y != localScale.Y
            || tr.m_LocalScale.Z != localScale.Z;

        tr.m_LocalPosition = localPosition;
        tr.m_LocalRotation = localRotation;
        tr.m_LocalScale = localScale;
        return changed ? MarkTransformDirty(tr) : 0;
    }

    public int MarkTransformDirty(Transform tr)
    {
        if (tr == null || !_indexByTransform.TryGetValue(tr, out int nodeIndex))
        {
            return 0;
        }

        return MarkTransformDirty(nodeIndex);
    }

    public int MarkTransformDirty(int nodeIndex)
    {
        if ((uint)nodeIndex >= (uint)_count)
        {
            return 0;
        }

        EnsureChildAdjacency();
        return InvalidateSubtree(nodeIndex, FlagWorldResolved);
    }

    public int MarkActiveDirty(Transform tr)
    {
        if (tr == null || !_indexByTransform.TryGetValue(tr, out int nodeIndex))
        {
            return 0;
        }

        return MarkActiveDirty(nodeIndex);
    }

    public int MarkActiveDirty(int nodeIndex)
    {
        if ((uint)nodeIndex >= (uint)_count)
        {
            return 0;
        }

        EnsureChildAdjacency();
        return InvalidateSubtree(nodeIndex, FlagActiveResolved | FlagEffectiveActive);
    }

    private void EnsureChildAdjacency()
    {
        if (!_adjacencyDirty && _adjacencyBuiltForCount == _count)
        {
            return;
        }

        if (_count == 0)
        {
            _adjacencyBuiltForCount = 0;
            _adjacencyDirty = false;
            return;
        }

        // Resolve parent links for every tracked node; resolving ancestors may append to _count.
        for (int i = 0; i < _count; i++)
        {
            EnsureParentResolved(i);
        }

        int nodeCount = _count;
        if (_childOffsets.Length < nodeCount + 1)
        {
            _childOffsets = new int[nodeCount + 1];
        }
        else
        {
            Array.Clear(_childOffsets, 0, nodeCount + 1);
        }

        int totalEdges = 0;
        for (int i = 0; i < nodeCount; i++)
        {
            int parentIdx = _nodes[i].ParentIndex;
            if ((uint)parentIdx < (uint)nodeCount)
            {
                _childOffsets[parentIdx + 1]++;
                totalEdges++;
            }
        }

        for (int i = 0; i < nodeCount; i++)
        {
            _childOffsets[i + 1] += _childOffsets[i];
        }

        if (_childIndices.Length < totalEdges)
        {
            _childIndices = new int[Math.Max(totalEdges, _nodes.Length)];
        }

        int[] writeCursor = ArrayPool<int>.Shared.Rent(nodeCount);
        try
        {
            Array.Copy(_childOffsets, 0, writeCursor, 0, nodeCount);
            for (int i = 0; i < nodeCount; i++)
            {
                int parentIdx = _nodes[i].ParentIndex;
                if ((uint)parentIdx < (uint)nodeCount)
                {
                    _childIndices[writeCursor[parentIdx]++] = i;
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(writeCursor);
        }

        _adjacencyBuiltForCount = nodeCount;
        _adjacencyDirty = false;
    }

    private int InvalidateSubtree(int rootIndex, byte clearMask)
    {
        Span<int> inlineQueue = stackalloc int[128];
        int[]? rentedQueue = null;
        Span<int> queue = inlineQueue;
        int head = 0;
        int tail = 0;

        try
        {
            queue[tail++] = rootIndex;
            _nodes[rootIndex].Flags |= FlagVisiting;

            byte keepMask = unchecked((byte)~clearMask);
            while (head < tail)
            {
                int cur = queue[head++];
                _nodes[cur].Flags &= keepMask;

                int childStart = _childOffsets[cur];
                int childEnd = _childOffsets[cur + 1];
                for (int e = childStart; e < childEnd; e++)
                {
                    int child = _childIndices[e];
                    if ((_nodes[child].Flags & FlagVisiting) != 0)
                    {
                        continue;
                    }

                    if (tail == queue.Length)
                    {
                        int newCap = queue.Length * 2;
                        int[] grown = ArrayPool<int>.Shared.Rent(newCap);
                        queue.Slice(0, tail).CopyTo(grown);
                        if (rentedQueue != null)
                        {
                            ArrayPool<int>.Shared.Return(rentedQueue);
                        }
                        rentedQueue = grown;
                        queue = rentedQueue;
                    }

                    _nodes[child].Flags |= FlagVisiting;
                    queue[tail++] = child;
                }
            }

            _dirtyInvalidationCount++;
            _lastInvalidatedSubtreeSize = tail;
            return tail;
        }
        finally
        {
            for (int i = 0; i < tail; i++)
            {
                _nodes[queue[i]].Flags &= unchecked((byte)~FlagVisiting);
            }

            if (rentedQueue != null)
            {
                ArrayPool<int>.Shared.Return(rentedQueue);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetOrAddNode(Transform tr)
    {
        ref int slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_indexByTransform, tr, out bool exists);
        if (exists)
        {
            return slot;
        }

        int idx = _count++;
        if (idx >= _nodes.Length)
        {
            Array.Resize(ref _nodes, _nodes.Length * 2);
        }

        _nodes[idx] = new NodeEntry
        {
            Transform = tr,
            ParentIndex = -2,
            Flags = 0
        };
        slot = idx;
        _adjacencyDirty = true;
        return idx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int EnsureParentResolved(int idx)
    {
        int parentIdx = _nodes[idx].ParentIndex;
        if (parentIdx != -2)
        {
            return parentIdx;
        }

        var tr = _nodes[idx].Transform;
        if (tr.m_Father != null && tr.m_Father.TryGet(out var parent) && parent != null)
        {
            parentIdx = GetOrAddNode(parent);
        }
        else
        {
            parentIdx = -1;
        }

        _nodes[idx].ParentIndex = parentIdx;
        _adjacencyDirty = true;
        return parentIdx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string ResolveSelfName(int idx)
    {
        if ((_nodes[idx].Flags & FlagSelfNameResolved) != 0)
        {
            return _nodes[idx].SelfName!;
        }

        var tr = _nodes[idx].Transform;
        string name = tr.m_GameObject != null
            && tr.m_GameObject.TryGet(out var go)
            && !string.IsNullOrWhiteSpace(go?.m_Name)
            ? go!.m_Name
            : "GameObject";
        _nodes[idx].SelfName = name;
        _nodes[idx].Flags |= FlagSelfNameResolved;
        return name;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushChain(ref int depth, int nodeIdx)
    {
        if (depth >= _chainStack.Length)
        {
            Array.Resize(ref _chainStack, _chainStack.Length * 2);
        }

        _chainStack[depth++] = nodeIdx;
    }
}
