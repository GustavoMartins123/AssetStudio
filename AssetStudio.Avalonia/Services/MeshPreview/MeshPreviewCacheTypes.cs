#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.MeshPreview;

namespace AssetStudio.Avalonia;

internal sealed class AnimationPreviewLoadCoordinator : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCts;
    private long _currentRequestId;
    private long _cancelledRequestCount;

    public long CurrentRequestId => Interlocked.Read(ref _currentRequestId);
    public long CancelledRequestCount => Interlocked.Read(ref _cancelledRequestCount);

    public CancellationToken BeginNewRequest(out long requestId)
    {
        lock (_gate)
        {
            if (_activeCts != null)
            {
                if (!_activeCts.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _cancelledRequestCount);
                    try
                    {
                        _activeCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                _activeCts.Dispose();
            }

            _activeCts = new CancellationTokenSource();
            requestId = Interlocked.Increment(ref _currentRequestId);
            return _activeCts.Token;
        }
    }

    public void CancelCurrent()
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _currentRequestId);
            if (_activeCts != null)
            {
                if (!_activeCts.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _cancelledRequestCount);
                    try
                    {
                        _activeCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                _activeCts.Dispose();
                _activeCts = null;
            }
        }
    }

    public bool IsCurrent(long requestId)
    {
        return Interlocked.Read(ref _currentRequestId) == requestId;
    }

    public async Task<(bool Applied, long RequestId, T? Result)> RunLatestAsync<T>(
        Func<long, CancellationToken, Task<T>> backgroundWork,
        Action<long, T>? onCompleted = null)
    {
        var token = BeginNewRequest(out var requestId);
        try
        {
            var result = await Task.Run(() => backgroundWork(requestId, token), token).ConfigureAwait(false);
            if (token.IsCancellationRequested || !IsCurrent(requestId))
            {
                return (false, requestId, default);
            }

            onCompleted?.Invoke(requestId, result);
            return (true, requestId, result);
        }
        catch (OperationCanceledException)
        {
            return (false, requestId, default);
        }
    }

    public void Dispose()
    {
        CancelCurrent();
    }
}

internal sealed class PreparedAnimationRigData
{
    private readonly object _meshGeometryGate = new();
    private PreviewMeshGeometry? _cachedReferenceMesh;
    private float _cachedDensityPercent = -1f;

    public required string RigKey { get; init; }
    public Avatar? Avatar { get; init; }
    public required Mesh Mesh { get; init; }
    public required AvatarMeshSkeletonData Skeleton { get; init; }
    public required Dictionary<string, int> MeshBonePathToIdx { get; init; }
    public required Dictionary<uint, int> DirectBindingPathToMeshBoneIdx { get; init; }
    public required bool[] WeightedBoneMask { get; init; }
    public required bool[] DeformChainMask { get; init; }
    public Dictionary<string, int> AvatarNodePathToIdx { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<uint, int> DirectBindingPathToAvatarNodeIdx { get; init; } = new();
    public bool[] AvatarWeightedNodeMask { get; init; } = Array.Empty<bool>();
    public bool[] AvatarDeformChainMask { get; init; } = Array.Empty<bool>();
    public bool HasFullAvatarSkeleton => Skeleton.AvatarNodeCount > 0 && AvatarDeformChainMask.Length == Skeleton.AvatarNodeCount;
    public global::OpenTK.Mathematics.Vector3[]? SourceVertexData { get; init; }
    public global::OpenTK.Mathematics.Vector3 SourceMeshMin { get; init; }
    public global::OpenTK.Mathematics.Vector3 SourceMeshMax { get; init; }

    public bool TryResolveBindingBone(GenericBinding binding, out int meshBoneIdx)
    {
        if (DirectBindingPathToMeshBoneIdx.TryGetValue(binding.path, out meshBoneIdx))
        {
            return meshBoneIdx >= 0;
        }

        if (Avatar != null)
        {
            var path = Avatar.FindBonePath(binding.path);
            if (!string.IsNullOrEmpty(path)
                && MeshPreviewSkeletonBuilder.TryResolvePathAlias(MeshBonePathToIdx, path, out meshBoneIdx))
            {
                return true;
            }
        }

        return Skeleton.MeshBoneHashToIdx.TryGetValue(binding.path, out meshBoneIdx);
    }

    public bool TryResolveAvatarNodeBinding(GenericBinding binding, out int avatarNodeIdx)
    {
        if (DirectBindingPathToAvatarNodeIdx.TryGetValue(binding.path, out avatarNodeIdx))
        {
            return avatarNodeIdx >= 0;
        }

        if (Avatar != null)
        {
            var path = Avatar.FindBonePath(binding.path);
            if (!string.IsNullOrEmpty(path)
                && MeshPreviewSkeletonBuilder.TryResolvePathAlias(AvatarNodePathToIdx, path, out avatarNodeIdx))
            {
                return true;
            }
        }

        return Skeleton.AvatarNodeHashToIdx.TryGetValue(binding.path, out avatarNodeIdx);
    }

    public bool ShouldUseBinding(int meshBoneIdx)
    {
        return MeshPreviewSkeletonBuilder.ShouldUseAnimationBinding(
            meshBoneIdx,
            Skeleton.MeshBoneCount,
            DeformChainMask,
            WeightedBoneMask,
            Skeleton.MeshBoneNames);
    }

    public bool ShouldUseAvatarNodeBinding(int avatarNodeIdx)
    {
        return avatarNodeIdx >= 0
            && avatarNodeIdx < AvatarDeformChainMask.Length
            && AvatarDeformChainMask[avatarNodeIdx];
    }

    public long EstimateRetainedBytes()
    {
        long bytes = 1024L;
        if (SourceVertexData != null)
        {
            bytes += SourceVertexData.LongLength * 12L;
        }

        if (Mesh != null)
        {
            var meshBufferBytes = (long)Math.Max(0, Mesh.m_VertexCount) * 48L + (Mesh.m_Indices?.Count ?? 0) * 4L;
            bytes += Math.Max(Mesh.EstimateTotalRetainedByteSize(), meshBufferBytes);
        }

        if (Skeleton != null)
        {
            bytes += (Skeleton.RestBonePositions?.LongLength ?? 0L) * 12L;
            bytes += (Skeleton.BindPoseInverses?.LongLength ?? 0L) * 64L;
            bytes += (Skeleton.MeshBoneToSkelNode?.LongLength ?? 0L) * 4L;
            bytes += (Skeleton.MeshParentIndices?.LongLength ?? 0L) * 4L;
            bytes += (Skeleton.AvatarParentIndices?.LongLength ?? 0L) * 4L;
            bytes += (Skeleton.SkelNodeToMeshBone?.LongLength ?? 0L) * 4L;
            bytes += (Skeleton.MeshBoneNames?.LongLength ?? 0L) * 32L;
            bytes += (Skeleton.AvatarNodeNames?.LongLength ?? 0L) * 32L;
            bytes += (Skeleton.MeshBoneHashToIdx?.Count ?? 0) * 24L;
            bytes += (Skeleton.AvatarNodeHashToIdx?.Count ?? 0) * 24L;
        }

        bytes += (MeshBonePathToIdx?.Count ?? 0) * 48L;
        bytes += (DirectBindingPathToMeshBoneIdx?.Count ?? 0) * 24L;
        bytes += (AvatarNodePathToIdx?.Count ?? 0) * 48L;
        bytes += (DirectBindingPathToAvatarNodeIdx?.Count ?? 0) * 24L;
        bytes += WeightedBoneMask?.LongLength ?? 0L;
        bytes += DeformChainMask?.LongLength ?? 0L;
        bytes += AvatarWeightedNodeMask?.LongLength ?? 0L;
        bytes += AvatarDeformChainMask?.LongLength ?? 0L;

        lock (_meshGeometryGate)
        {
            if (_cachedReferenceMesh != null)
            {
                bytes += (_cachedReferenceMesh.Vertices?.LongLength ?? 0L) * 12L;
                bytes += (_cachedReferenceMesh.Indices?.LongLength ?? 0L) * 4L;
                bytes += (_cachedReferenceMesh.SourceVertexIndices?.LongLength ?? 0L) * 4L;
                bytes += (_cachedReferenceMesh.SubMeshIndexCounts?.LongLength ?? 0L) * 4L;
            }
        }

        return Math.Max(1024L, bytes);
    }

    public PreviewMeshGeometry? GetOrBuildReferenceMesh(float densityPercent)
    {
        if (SourceVertexData == null || SourceVertexData.Length == 0)
        {
            return null;
        }

        lock (_meshGeometryGate)
        {
            if (_cachedReferenceMesh != null && Math.Abs(_cachedDensityPercent - densityPercent) < 0.001f)
            {
                return _cachedReferenceMesh;
            }

            var subMeshCounts = MeshPreviewGeometryHelpers.BuildSubMeshIndexCounts(Mesh, Mesh.m_Indices?.Count ?? 0);
            var built = PreviewMeshSimplifier.Build(
                SourceVertexData,
                Mesh.m_Indices ?? new List<uint>(),
                SourceMeshMin,
                SourceMeshMax,
                densityPercent,
                subMeshCounts);
            _cachedReferenceMesh = built;
            _cachedDensityPercent = densityPercent;
            return built;
        }
    }

    public static PreparedAnimationRigData? TryBuild(string rigKey, Avatar avatar, Mesh mesh)
    {
        mesh.EnsureProcessed();
        if (!MeshPreviewSkeletonBuilder.TryBuildAvatarMeshSkeleton(avatar, mesh, out var skeleton))
        {
            return null;
        }

        var meshBonePathToIdx = MeshPreviewSkeletonBuilder.BuildBonePathAliasMap(skeleton.MeshBoneNames, skeleton.MeshBoneCount);
        MeshPreviewSkeletonBuilder.BuildSkinWeightMasks(
            mesh,
            skeleton.MeshBoneCount,
            skeleton.MeshParentIndices,
            out var weightedBoneMask,
            out var deformChainMask);

        var directBindingPathToMeshBoneIdx = new Dictionary<uint, int>(
            (avatar.m_TOS?.Length ?? 0) + skeleton.MeshBoneHashToIdx.Count);
        foreach (var kvp in skeleton.MeshBoneHashToIdx)
        {
            directBindingPathToMeshBoneIdx[kvp.Key] = kvp.Value;
        }

        if (avatar.m_TOS != null)
        {
            foreach (var pair in avatar.m_TOS)
            {
                if (pair.Key == 0 || string.IsNullOrEmpty(pair.Value))
                {
                    continue;
                }

                if (MeshPreviewSkeletonBuilder.TryResolvePathAlias(meshBonePathToIdx, pair.Value, out var resolvedIdx))
                {
                    directBindingPathToMeshBoneIdx[pair.Key] = resolvedIdx;
                }
            }
        }

        var avatarNodePathToIdx = MeshPreviewSkeletonBuilder.BuildBonePathAliasMap(skeleton.AvatarNodeNames, skeleton.AvatarNodeCount);
        MeshPreviewSkeletonBuilder.BuildAvatarDeformChainMasks(
            skeleton.AvatarNodeCount,
            skeleton.AvatarParentIndices,
            skeleton.SkelNodeToMeshBone,
            weightedBoneMask,
            out var avatarWeightedNodeMask,
            out var avatarDeformChainMask);

        var directBindingPathToAvatarNodeIdx = new Dictionary<uint, int>(
            (avatar.m_TOS?.Length ?? 0) + skeleton.AvatarNodeHashToIdx.Count + skeleton.MeshBoneHashToIdx.Count);
        foreach (var kvp in skeleton.AvatarNodeHashToIdx)
        {
            directBindingPathToAvatarNodeIdx[kvp.Key] = kvp.Value;
        }

        foreach (var kvp in skeleton.MeshBoneHashToIdx)
        {
            if (kvp.Value >= 0 && kvp.Value < skeleton.MeshBoneToSkelNode.Length)
            {
                var sn = skeleton.MeshBoneToSkelNode[kvp.Value];
                if (sn >= 0)
                {
                    directBindingPathToAvatarNodeIdx.TryAdd(kvp.Key, sn);
                }
            }
        }

        if (avatar.m_TOS != null)
        {
            foreach (var pair in avatar.m_TOS)
            {
                if (pair.Key == 0 || string.IsNullOrEmpty(pair.Value))
                {
                    continue;
                }

                if (MeshPreviewSkeletonBuilder.TryResolvePathAlias(avatarNodePathToIdx, pair.Value, out var resolvedNodeIdx))
                {
                    directBindingPathToAvatarNodeIdx[pair.Key] = resolvedNodeIdx;
                }
            }
        }

        global::OpenTK.Mathematics.Vector3[]? sourceVertexData = null;
        var min = global::OpenTK.Mathematics.Vector3.Zero;
        var max = global::OpenTK.Mathematics.Vector3.Zero;
        if (mesh.m_Vertices != null && mesh.m_Vertices.Length >= 3 && mesh.m_VertexCount > 0)
        {
            sourceVertexData = ExtractRigMeshVertices(mesh.m_Vertices, mesh.m_VertexCount, out min, out max);
        }

        return new PreparedAnimationRigData
        {
            RigKey = rigKey,
            Avatar = avatar,
            Mesh = mesh,
            Skeleton = skeleton,
            MeshBonePathToIdx = meshBonePathToIdx,
            DirectBindingPathToMeshBoneIdx = directBindingPathToMeshBoneIdx,
            WeightedBoneMask = weightedBoneMask,
            DeformChainMask = deformChainMask,
            AvatarNodePathToIdx = avatarNodePathToIdx,
            DirectBindingPathToAvatarNodeIdx = directBindingPathToAvatarNodeIdx,
            AvatarWeightedNodeMask = avatarWeightedNodeMask,
            AvatarDeformChainMask = avatarDeformChainMask,
            SourceVertexData = sourceVertexData,
            SourceMeshMin = min,
            SourceMeshMax = max
        };
    }

    private static global::OpenTK.Mathematics.Vector3[] ExtractRigMeshVertices(
        float[] vertices,
        int vertexCount,
        out global::OpenTK.Mathematics.Vector3 min,
        out global::OpenTK.Mathematics.Vector3 max)
    {
        var componentCount = vertices.Length == vertexCount * 4 ? 4 : 3;
        var count = Math.Min(vertexCount, vertices.Length / componentCount);
        var result = new global::OpenTK.Mathematics.Vector3[count];
        min = new global::OpenTK.Mathematics.Vector3(float.MaxValue);
        max = new global::OpenTK.Mathematics.Vector3(float.MinValue);
        for (var i = 0; i < count; i++)
        {
            var offset = i * componentCount;
            // Keep Unity +X convention matching vertex extraction, m_BindPose, and Avatar FK transforms.
            var v = new global::OpenTK.Mathematics.Vector3(vertices[offset], vertices[offset + 1], vertices[offset + 2]);
            result[i] = v;
            if (float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z))
            {
                min = global::OpenTK.Mathematics.Vector3.ComponentMin(min, v);
                max = global::OpenTK.Mathematics.Vector3.ComponentMax(max, v);
            }
        }

        if (count == 0 || !float.IsFinite(min.X))
        {
            min = global::OpenTK.Mathematics.Vector3.Zero;
            max = global::OpenTK.Mathematics.Vector3.Zero;
        }

        return result;
    }
}

internal sealed class AnimationRigPreviewCache
{
    public const long DefaultMaxRigCacheBytes = 128L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly int _maxRigEntries;
    private readonly int _maxClipEntries;
    private readonly long _maxEstimatedBytes;
    private readonly Dictionary<string, LinkedListNode<(string Key, PreparedAnimationRigData Value, long EstimatedBytes)>> _rigMap;
    private readonly LinkedList<(string Key, PreparedAnimationRigData Value, long EstimatedBytes)> _rigLru = new();
    private readonly Dictionary<string, LinkedListNode<(string ClipKey, string RigKey)>> _clipTargetMap;
    private readonly LinkedList<(string ClipKey, string RigKey)> _clipTargetLru = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, AvatarDefaultSkeletonData Value, long EstimatedBytes)>> _skeletonMap;
    private readonly LinkedList<(string Key, AvatarDefaultSkeletonData Value, long EstimatedBytes)> _skeletonLru = new();
    private long _currentRigEstimatedBytes;
    private long _currentSkeletonEstimatedBytes;
    private long _hitCount;
    private long _missCount;

    public AnimationRigPreviewCache(
        int maxRigEntries = 16,
        int maxClipEntries = 64,
        long maxEstimatedBytes = DefaultMaxRigCacheBytes)
    {
        _maxRigEntries = Math.Max(1, maxRigEntries);
        _maxClipEntries = Math.Max(1, maxClipEntries);
        _maxEstimatedBytes = Math.Max(0L, maxEstimatedBytes);
        _rigMap = new Dictionary<string, LinkedListNode<(string Key, PreparedAnimationRigData Value, long EstimatedBytes)>>(StringComparer.Ordinal);
        _clipTargetMap = new Dictionary<string, LinkedListNode<(string ClipKey, string RigKey)>>(StringComparer.Ordinal);
        _skeletonMap = new Dictionary<string, LinkedListNode<(string Key, AvatarDefaultSkeletonData Value, long EstimatedBytes)>>(StringComparer.Ordinal);
    }

    public long HitCount => Interlocked.Read(ref _hitCount);
    public long MissCount => Interlocked.Read(ref _missCount);
    public long MaxEstimatedBytes => _maxEstimatedBytes;

    public long CurrentEstimatedBytes
    {
        get
        {
            lock (_gate)
            {
                return _currentRigEstimatedBytes + _currentSkeletonEstimatedBytes;
            }
        }
    }

    public int RigCount
    {
        get
        {
            lock (_gate)
            {
                return _rigMap.Count;
            }
        }
    }

    public int SkeletonCount
    {
        get
        {
            lock (_gate)
            {
                return _skeletonMap.Count;
            }
        }
    }

    internal static long EstimateDefaultSkeletonBytes(AvatarDefaultSkeletonData? skeleton)
    {
        if (skeleton == null)
        {
            return 256L;
        }

        long bytes = 512L;
        bytes += (skeleton.ParentIndices?.LongLength ?? 0L) * 4L;
        bytes += (skeleton.NodeNames?.LongLength ?? 0L) * 32L;
        bytes += (skeleton.RestLocalPositions?.LongLength ?? 0L) * 12L;
        bytes += (skeleton.RestLocalRotations?.LongLength ?? 0L) * 16L;
        bytes += (skeleton.RestLocalScales?.LongLength ?? 0L) * 12L;
        bytes += (skeleton.RestLocalMatrices?.LongLength ?? 0L) * 64L;
        bytes += (skeleton.RestWorldMatrices?.LongLength ?? 0L) * 64L;
        bytes += (skeleton.RestWorldPositions?.LongLength ?? 0L) * 12L;
        bytes += (skeleton.NodeHashToIdx?.Count ?? 0) * 24L;
        bytes += (skeleton.NodePathToIdx?.Count ?? 0) * 48L;
        bytes += (skeleton.DirectBindingPathToNodeIdx?.Count ?? 0) * 24L;
        return Math.Max(512L, bytes);
    }

    private void RefreshRigByteEstimatesUnlocked()
    {
        long total = 0L;
        var node = _rigLru.First;
        while (node != null)
        {
            var est = node.Value.Value.EstimateRetainedBytes();
            if (est != node.Value.EstimatedBytes)
            {
                node.Value = (node.Value.Key, node.Value.Value, est);
            }

            total += est;
            node = node.Next;
        }

        _currentRigEstimatedBytes = total;
    }

    private bool EvictOldestRigUnlocked()
    {
        var tail = _rigLru.Last;
        if (tail == null)
        {
            return false;
        }

        _rigLru.RemoveLast();
        _rigMap.Remove(tail.Value.Key);
        _currentRigEstimatedBytes = Math.Max(0L, _currentRigEstimatedBytes - tail.Value.EstimatedBytes);
        return true;
    }

    private bool EvictOldestSkeletonUnlocked()
    {
        var tail = _skeletonLru.Last;
        if (tail == null)
        {
            return false;
        }

        _skeletonLru.RemoveLast();
        _skeletonMap.Remove(tail.Value.Key);
        _currentSkeletonEstimatedBytes = Math.Max(0L, _currentSkeletonEstimatedBytes - tail.Value.EstimatedBytes);
        return true;
    }

    public bool TryGetRig(string rigKey, out PreparedAnimationRigData? rig)
    {
        rig = null;
        if (string.IsNullOrWhiteSpace(rigKey))
        {
            return false;
        }

        lock (_gate)
        {
            if (_rigMap.TryGetValue(rigKey, out var node))
            {
                _rigLru.Remove(node);
                _rigLru.AddFirst(node);
                rig = node.Value.Value;
                Interlocked.Increment(ref _hitCount);
                return true;
            }
        }

        Interlocked.Increment(ref _missCount);
        return false;
    }

    public AvatarDefaultSkeletonData? GetOrAddSkeleton(
        string skeletonKey,
        Func<AvatarDefaultSkeletonData?> factory,
        out bool fromCache)
    {
        fromCache = false;
        if (string.IsNullOrWhiteSpace(skeletonKey))
        {
            return factory();
        }

        lock (_gate)
        {
            if (_skeletonMap.TryGetValue(skeletonKey, out var cachedNode))
            {
                _skeletonLru.Remove(cachedNode);
                _skeletonLru.AddFirst(cachedNode);
                fromCache = true;
                return cachedNode.Value.Value;
            }
        }

        var built = factory();
        if (built == null)
        {
            return null;
        }

        var entryBytes = EstimateDefaultSkeletonBytes(built);
        lock (_gate)
        {
            if (_maxEstimatedBytes > 0)
            {
                RefreshRigByteEstimatesUnlocked();
            }

            if (_skeletonMap.Remove(skeletonKey, out var existingNode))
            {
                _skeletonLru.Remove(existingNode);
                _currentSkeletonEstimatedBytes = Math.Max(0L, _currentSkeletonEstimatedBytes - existingNode.Value.EstimatedBytes);
            }

            if (_maxEstimatedBytes > 0 && entryBytes > _maxEstimatedBytes)
            {
                return built;
            }

            while (_skeletonMap.Count >= _maxRigEntries && EvictOldestSkeletonUnlocked())
            {
            }

            while (_maxEstimatedBytes > 0
                && _currentRigEstimatedBytes + _currentSkeletonEstimatedBytes + entryBytes > _maxEstimatedBytes)
            {
                if (!EvictOldestSkeletonUnlocked() && !EvictOldestRigUnlocked())
                {
                    break;
                }
            }

            var node = new LinkedListNode<(string Key, AvatarDefaultSkeletonData Value, long EstimatedBytes)>(
                (skeletonKey, built, entryBytes));
            _skeletonLru.AddFirst(node);
            _skeletonMap[skeletonKey] = node;
            _currentSkeletonEstimatedBytes += entryBytes;
        }

        return built;
    }

    public PreparedAnimationRigData? GetOrAddRig(string rigKey, Func<PreparedAnimationRigData?> factory, out bool fromCache)
    {
        if (TryGetRig(rigKey, out var cached) && cached != null)
        {
            fromCache = true;
            return cached;
        }

        fromCache = false;
        var built = factory();
        if (built == null || string.IsNullOrWhiteSpace(rigKey))
        {
            return built;
        }

        var entryBytes = built.EstimateRetainedBytes();
        lock (_gate)
        {
            if (_maxEstimatedBytes > 0)
            {
                RefreshRigByteEstimatesUnlocked();
            }

            if (_rigMap.Remove(rigKey, out var existingNode))
            {
                _rigLru.Remove(existingNode);
                _currentRigEstimatedBytes = Math.Max(0L, _currentRigEstimatedBytes - existingNode.Value.EstimatedBytes);
            }

            if (_maxEstimatedBytes > 0 && entryBytes > _maxEstimatedBytes)
            {
                return built;
            }

            while (_rigMap.Count >= _maxRigEntries && EvictOldestRigUnlocked())
            {
            }

            while (_maxEstimatedBytes > 0
                && _currentRigEstimatedBytes + _currentSkeletonEstimatedBytes + entryBytes > _maxEstimatedBytes)
            {
                if (!EvictOldestRigUnlocked() && !EvictOldestSkeletonUnlocked())
                {
                    break;
                }
            }

            var node = new LinkedListNode<(string Key, PreparedAnimationRigData Value, long EstimatedBytes)>((rigKey, built, entryBytes));
            _rigLru.AddFirst(node);
            _rigMap[rigKey] = node;
            _currentRigEstimatedBytes += entryBytes;
        }

        return built;
    }

    public void RememberClipTarget(string clipKey, string rigKey)
    {
        if (string.IsNullOrWhiteSpace(clipKey) || string.IsNullOrWhiteSpace(rigKey))
        {
            return;
        }

        lock (_gate)
        {
            if (_clipTargetMap.TryGetValue(clipKey, out var existingNode))
            {
                _clipTargetLru.Remove(existingNode);
                existingNode.Value = (clipKey, rigKey);
                _clipTargetLru.AddFirst(existingNode);
                return;
            }

            while (_clipTargetMap.Count >= _maxClipEntries && _clipTargetLru.Last != null)
            {
                var tail = _clipTargetLru.Last;
                _clipTargetLru.RemoveLast();
                _clipTargetMap.Remove(tail.Value.ClipKey);
            }

            var node = new LinkedListNode<(string ClipKey, string RigKey)>((clipKey, rigKey));
            _clipTargetLru.AddFirst(node);
            _clipTargetMap[clipKey] = node;
        }
    }

    public bool TryGetClipTarget(string clipKey, out string rigKey)
    {
        rigKey = string.Empty;
        if (string.IsNullOrWhiteSpace(clipKey))
        {
            return false;
        }

        lock (_gate)
        {
            if (_clipTargetMap.TryGetValue(clipKey, out var node))
            {
                _clipTargetLru.Remove(node);
                _clipTargetLru.AddFirst(node);
                rigKey = node.Value.RigKey;
                return true;
            }
        }

        return false;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _rigMap.Clear();
            _rigLru.Clear();
            _clipTargetMap.Clear();
            _clipTargetLru.Clear();
            _skeletonMap.Clear();
            _skeletonLru.Clear();
            _currentRigEstimatedBytes = 0L;
            _currentSkeletonEstimatedBytes = 0L;
            Interlocked.Exchange(ref _hitCount, 0);
            Interlocked.Exchange(ref _missCount, 0);
        }
    }
}

internal sealed class WeakPreviewTargetBox<T> where T : class
{
    public static readonly WeakPreviewTargetBox<T> ExplicitNull = new(null, isExplicitNull: true);

    private readonly WeakReference<T>? _weakRef;
    public bool IsExplicitNull { get; }

    private WeakPreviewTargetBox(T? target, bool isExplicitNull)
    {
        IsExplicitNull = isExplicitNull;
        _weakRef = target != null ? new WeakReference<T>(target) : null;
    }

    public static WeakPreviewTargetBox<T> Create(T? target)
    {
        return target == null ? ExplicitNull : new WeakPreviewTargetBox<T>(target, isExplicitNull: false);
    }

    public bool TryGetTarget(out T? target)
    {
        if (IsExplicitNull)
        {
            target = null;
            return true;
        }

        if (_weakRef != null && _weakRef.TryGetTarget(out var live))
        {
            target = live;
            return true;
        }

        target = null;
        return false;
    }
}

internal sealed class WeakPreviewValueCache<TKey, TValue>
    where TKey : class
    where TValue : class
{
    private readonly ConditionalWeakTable<TKey, TValue> _table = new();

    public bool TryGetValue(TKey key, [NotNullWhen(true)] out TValue? value)
    {
        if (key == null)
        {
            value = null;
            return false;
        }

        return _table.TryGetValue(key, out value);
    }

    public TValue this[TKey key]
    {
        set => _table.AddOrUpdate(key, value);
    }

    public bool Remove(TKey key) => key != null && _table.Remove(key);

    [return: NotNullIfNotNull(nameof(source))]
    public static implicit operator WeakPreviewValueCache<TKey, TValue>?(Dictionary<TKey, TValue>? source)
    {
        if (source == null)
        {
            return null;
        }

        var cache = new WeakPreviewValueCache<TKey, TValue>();
        foreach (var entry in source)
        {
            if (entry.Key != null && entry.Value != null)
            {
                cache._table.AddOrUpdate(entry.Key, entry.Value);
            }
        }

        return cache;
    }
}

internal sealed class WeakPreviewObjectCache<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue?>>
    where TKey : class
    where TValue : class
{
    private readonly ConditionalWeakTable<TKey, WeakPreviewTargetBox<TValue>> _table = new();

    public bool TryGetValue(TKey key, out TValue? value)
    {
        if (key == null || !_table.TryGetValue(key, out var box))
        {
            value = null;
            return false;
        }

        if (box.TryGetTarget(out value))
        {
            return true;
        }

        _table.Remove(key);
        value = null;
        return false;
    }

    public TValue? this[TKey key]
    {
        get => TryGetValue(key, out var value) ? value : null;
        set
        {
            if (key != null)
            {
                _table.AddOrUpdate(key, WeakPreviewTargetBox<TValue>.Create(value));
            }
        }
    }

    public bool TryAdd(TKey key, TValue? value)
    {
        if (key == null || TryGetValue(key, out _))
        {
            return false;
        }

        _table.AddOrUpdate(key, WeakPreviewTargetBox<TValue>.Create(value));
        return true;
    }

    public bool Remove(TKey key) => key != null && _table.Remove(key);

    public int Count
    {
        get
        {
            int count = 0;
            foreach (var entry in _table)
            {
                if (entry.Value.TryGetTarget(out _))
                {
                    count++;
                }
            }

            return count;
        }
    }

    public IEnumerator<KeyValuePair<TKey, TValue?>> GetEnumerator()
    {
        foreach (var entry in _table)
        {
            if (entry.Value.TryGetTarget(out var target))
            {
                yield return new KeyValuePair<TKey, TValue?>(entry.Key, target);
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    [return: NotNullIfNotNull(nameof(source))]
    public static implicit operator WeakPreviewObjectCache<TKey, TValue>?(Dictionary<TKey, TValue?>? source)
    {
        if (source == null)
        {
            return null;
        }

        var cache = new WeakPreviewObjectCache<TKey, TValue>();
        foreach (var entry in source)
        {
            if (entry.Key != null)
            {
                cache._table.AddOrUpdate(entry.Key, WeakPreviewTargetBox<TValue>.Create(entry.Value));
            }
        }

        return cache;
    }
}

internal sealed class WeakPreviewNullableListCache<TKey, TItem>
    where TKey : class
    where TItem : class
{
    private readonly ConditionalWeakTable<TKey, WeakReference<TItem>?[]> _table = new();

    public bool TryGetValue(TKey key, [NotNullWhen(true)] out List<TItem?>? value)
    {
        if (key == null || !_table.TryGetValue(key, out var weakItems))
        {
            value = null;
            return false;
        }

        var list = new List<TItem?>(weakItems.Length);
        for (int i = 0; i < weakItems.Length; i++)
        {
            var weakRef = weakItems[i];
            if (weakRef == null)
            {
                list.Add(null);
            }
            else if (weakRef.TryGetTarget(out var target))
            {
                list.Add(target);
            }
            else
            {
                _table.Remove(key);
                value = null;
                return false;
            }
        }

        value = list;
        return true;
    }

    public List<TItem?> this[TKey key]
    {
        set
        {
            if (key == null)
            {
                return;
            }

            if (value == null || value.Count == 0)
            {
                _table.AddOrUpdate(key, Array.Empty<WeakReference<TItem>?>());
                return;
            }

            var weakItems = new WeakReference<TItem>?[value.Count];
            for (int i = 0; i < value.Count; i++)
            {
                var item = value[i];
                weakItems[i] = item != null ? new WeakReference<TItem>(item) : null;
            }

            _table.AddOrUpdate(key, weakItems);
        }
    }

    public bool Remove(TKey key) => key != null && _table.Remove(key);

    [return: NotNullIfNotNull(nameof(source))]
    public static implicit operator WeakPreviewNullableListCache<TKey, TItem>?(Dictionary<TKey, List<TItem?>>? source)
    {
        if (source == null)
        {
            return null;
        }

        var cache = new WeakPreviewNullableListCache<TKey, TItem>();
        foreach (var entry in source)
        {
            if (entry.Key != null && entry.Value != null)
            {
                cache[entry.Key] = entry.Value;
            }
        }

        return cache;
    }
}

internal sealed class WeakPreviewObjectListCache<TKey, TItem>
    where TKey : class
    where TItem : class
{
    private readonly ConditionalWeakTable<TKey, List<WeakReference<TItem>>> _table = new();

    public bool TryGetValue(TKey key, [NotNullWhen(true)] out List<TItem>? value)
    {
        if (key == null || !_table.TryGetValue(key, out var weakList))
        {
            value = null;
            return false;
        }

        if (weakList.Count == 0)
        {
            value = new List<TItem>();
            return true;
        }

        var result = new List<TItem>(weakList.Count);
        for (int i = 0; i < weakList.Count; i++)
        {
            if (weakList[i].TryGetTarget(out var target))
            {
                result.Add(target);
            }
            else
            {
                _table.Remove(key);
                value = null;
                return false;
            }
        }

        value = result;
        return true;
    }

    public List<TItem> this[TKey key]
    {
        set
        {
            if (key == null)
            {
                return;
            }

            var weakList = new List<WeakReference<TItem>>(value?.Count ?? 0);
            if (value != null)
            {
                for (int i = 0; i < value.Count; i++)
                {
                    if (value[i] != null)
                    {
                        weakList.Add(new WeakReference<TItem>(value[i]));
                    }
                }
            }

            _table.AddOrUpdate(key, weakList);
        }
    }

    public void AddUnique(TKey key, TItem item, Func<TItem, TItem, bool> equals)
    {
        if (key == null || item == null)
        {
            return;
        }

        if (TryGetValue(key, out var existing))
        {
            for (int i = 0; i < existing.Count; i++)
            {
                if (equals(existing[i], item))
                {
                    return;
                }
            }

            existing.Add(item);
            this[key] = existing;
            return;
        }

        this[key] = new List<TItem> { item };
    }

    public bool Remove(TKey key) => key != null && _table.Remove(key);
}

internal sealed class WeakPreviewTextureSlotsCache
{
    private readonly ConditionalWeakTable<Material, Dictionary<string, WeakPreviewTargetBox<Texture2D>>> _table = new();

    public bool ContainsKey(Material material) => material != null && _table.TryGetValue(material, out _);

    public bool TryGetSlot(Material material, string slotName, out Texture2D? texture, out bool slotExists)
    {
        texture = null;
        slotExists = false;
        if (material == null || string.IsNullOrEmpty(slotName) || !_table.TryGetValue(material, out var slots))
        {
            return false;
        }

        lock (slots)
        {
            if (!slots.TryGetValue(slotName, out var box))
            {
                return false;
            }

            if (box.TryGetTarget(out texture))
            {
                slotExists = true;
                return true;
            }

            slots.Remove(slotName);
            return false;
        }
    }

    public void SetSlot(Material material, string slotName, Texture2D? texture)
    {
        if (material == null || string.IsNullOrEmpty(slotName))
        {
            return;
        }

        var slots = _table.GetValue(
            material,
            static _ => new Dictionary<string, WeakPreviewTargetBox<Texture2D>>(StringComparer.OrdinalIgnoreCase));
        lock (slots)
        {
            slots[slotName] = WeakPreviewTargetBox<Texture2D>.Create(texture);
        }
    }

    public bool TryGetLiveSlots(Material material, [NotNullWhen(true)] out Dictionary<string, Texture2D?>? result)
    {
        result = null;
        if (material == null || !_table.TryGetValue(material, out var slots))
        {
            return false;
        }

        var snapshot = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase);
        lock (slots)
        {
            List<string>? deadKeys = null;
            foreach (var entry in slots)
            {
                if (entry.Value.TryGetTarget(out var target))
                {
                    snapshot[entry.Key] = target;
                }
                else
                {
                    (deadKeys ??= new List<string>()).Add(entry.Key);
                }
            }

            if (deadKeys != null)
            {
                for (int i = 0; i < deadKeys.Count; i++)
                {
                    slots.Remove(deadKeys[i]);
                }
            }
        }

        result = snapshot;
        return true;
    }

    public void SetSlots(Material material, Dictionary<string, Texture2D?> slots)
    {
        if (material == null)
        {
            return;
        }

        var mapped = new Dictionary<string, WeakPreviewTargetBox<Texture2D>>(slots?.Count ?? 0, StringComparer.OrdinalIgnoreCase);
        if (slots != null)
        {
            foreach (var entry in slots)
            {
                mapped[entry.Key] = WeakPreviewTargetBox<Texture2D>.Create(entry.Value);
            }
        }

        _table.AddOrUpdate(material, mapped);
    }

    public void CopySlots(Material source, Material target)
    {
        if (source == null || target == null || ReferenceEquals(source, target))
        {
            return;
        }

        if (!_table.TryGetValue(source, out var sourceSlots))
        {
            return;
        }

        Dictionary<string, WeakPreviewTargetBox<Texture2D>> clone;
        lock (sourceSlots)
        {
            clone = new Dictionary<string, WeakPreviewTargetBox<Texture2D>>(sourceSlots, StringComparer.OrdinalIgnoreCase);
        }

        _table.AddOrUpdate(target, clone);
    }

    [return: NotNullIfNotNull(nameof(source))]
    public static implicit operator WeakPreviewTextureSlotsCache?(Dictionary<Material, Dictionary<string, Texture2D?>>? source)
    {
        if (source == null)
        {
            return null;
        }

        var cache = new WeakPreviewTextureSlotsCache();
        foreach (var entry in source)
        {
            if (entry.Key != null && entry.Value != null)
            {
                cache.SetSlots(entry.Key, entry.Value);
            }
        }

        return cache;
    }
}
