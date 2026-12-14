using Avalonia.Threading;
using AssetStudio;
using AssetStudio.AnimationPreview;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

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

            var subMeshCounts = MeshPreviewControl.BuildSubMeshIndexCounts(Mesh, Mesh.m_Indices?.Count ?? 0);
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
            // Keep Unity +X convention matching MeshPreviewControl.ExtractMeshVertices, m_BindPose, and Avatar FK transforms.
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

public partial class MainWindow
{
    private AnimationPreviewLoadCoordinator _animationPreviewCoordinator => PreviewSession.AnimationCoordinator;
    private AnimationRigPreviewCache _animationRigPreviewCache => MeshPreview.RigCache;
    private readonly AnimationTargetPartFilterService _animationTargetPartFilterService = new();
    private readonly AnimationTargetPreviewCache<PreparedAnimationClipPreviewOutcome> _animationTargetPreviewCache = new(
        maxEntries: 24,
        maxEstimatedBytes: 128L * 1024 * 1024,
        sizeEstimator: EstimatePreparedAnimationOutcomeBytes);

    internal const int MaxPreparedCompositePreviewEntries = 2;
    internal const long MaxPreparedCompositePreviewBytes = 128L * 1024 * 1024;
    private readonly PreparedCompositePreviewCache _preparedCompositePreviewCache = new(
        MaxPreparedCompositePreviewEntries,
        MaxPreparedCompositePreviewBytes,
        EstimatePreparedAnimationOutcomeBytes);

    internal sealed class PreparedCompositePreviewCache
    {
        private readonly object _gate = new();
        private readonly int _maxEntries;
        private readonly long _maxEstimatedBytes;
        private readonly Func<PreparedAnimationClipPreviewOutcome?, long> _sizeEstimator;
        private readonly Dictionary<string, LinkedListNode<(string Key, PreparedAnimationClipPreviewOutcome Value, long EstimatedBytes)>> _preparedCompositePreviewMap = new(StringComparer.Ordinal);
        private readonly LinkedList<(string Key, PreparedAnimationClipPreviewOutcome Value, long EstimatedBytes)> _preparedCompositePreviewLru = new();
        private long _currentEstimatedBytes;

        public PreparedCompositePreviewCache(
            int maxEntries = MaxPreparedCompositePreviewEntries,
            long maxEstimatedBytes = MaxPreparedCompositePreviewBytes,
            Func<PreparedAnimationClipPreviewOutcome?, long>? sizeEstimator = null)
        {
            _maxEntries = Math.Max(1, maxEntries);
            _maxEstimatedBytes = Math.Max(0L, maxEstimatedBytes);
            _sizeEstimator = sizeEstimator ?? EstimatePreparedAnimationOutcomeBytes;
        }

        public int MaxEntries => _maxEntries;
        public long MaxEstimatedBytes => _maxEstimatedBytes;

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _preparedCompositePreviewMap.Count;
                }
            }
        }

        public long CurrentEstimatedBytes
        {
            get
            {
                lock (_gate)
                {
                    return _currentEstimatedBytes;
                }
            }
        }

        public bool TryGet(string key, out PreparedAnimationClipPreviewOutcome? outcome)
        {
            outcome = null;
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            lock (_gate)
            {
                if (!_preparedCompositePreviewMap.TryGetValue(key, out var node))
                {
                    return false;
                }

                _preparedCompositePreviewLru.Remove(node);
                _preparedCompositePreviewLru.AddFirst(node);
                outcome = node.Value.Value;
                return true;
            }
        }

        public bool TryRemember(string key, PreparedAnimationClipPreviewOutcome? outcome)
        {
            if (string.IsNullOrWhiteSpace(key) || outcome?.GlData == null)
            {
                return false;
            }

            var cacheableOutcome = outcome.WithoutClipReferences();
            var entryBytes = Math.Max(0L, _sizeEstimator(cacheableOutcome));

            lock (_gate)
            {
                if (_preparedCompositePreviewMap.Remove(key, out var existingNode))
                {
                    _preparedCompositePreviewLru.Remove(existingNode);
                    _currentEstimatedBytes = Math.Max(0L, _currentEstimatedBytes - existingNode.Value.EstimatedBytes);
                }

                if (_maxEstimatedBytes > 0 && entryBytes > _maxEstimatedBytes)
                {
                    return false;
                }

                while ((_preparedCompositePreviewMap.Count >= _maxEntries
                        || (_maxEstimatedBytes > 0 && _currentEstimatedBytes + entryBytes > _maxEstimatedBytes))
                    && _preparedCompositePreviewLru.Last != null)
                {
                    var tail = _preparedCompositePreviewLru.Last;
                    _preparedCompositePreviewLru.RemoveLast();
                    _preparedCompositePreviewMap.Remove(tail.Value.Key);
                    _currentEstimatedBytes = Math.Max(0L, _currentEstimatedBytes - tail.Value.EstimatedBytes);
                }

                var node = new LinkedListNode<(string Key, PreparedAnimationClipPreviewOutcome Value, long EstimatedBytes)>(
                    (key, cacheableOutcome, entryBytes));
                _preparedCompositePreviewLru.AddFirst(node);
                _preparedCompositePreviewMap[key] = node;
                _currentEstimatedBytes += entryBytes;
                return true;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _preparedCompositePreviewMap.Clear();
                _preparedCompositePreviewLru.Clear();
                _currentEstimatedBytes = 0L;
            }
        }
    }

    internal sealed class PreparedAnimationClipPreviewOutcome
    {
        public string ClipName { get; init; } = string.Empty;
        public float SampleRate { get; init; } = 30f;
        public IReadOnlyList<PreviewCandidateItem>? Candidates { get; init; }
        public PreviewCandidateItem? SelectedCandidate { get; init; }
        public Avatar? Avatar { get; init; }
        public Mesh? Mesh { get; init; }
        public MeshPreviewControl.PreparedAvatarPreviewGLData? GlData { get; init; }
        public IReadOnlyList<CompositePreviewMaterialPart>? MaterialParts { get; init; }
        public int AvailableGroupPartCount { get; init; }
        public int HiddenInactivePartCount { get; init; }
        public int TotalInactivePartCount { get; init; }
        public bool IncludeInactiveParts { get; init; }
        public int FrameCount { get; init; }
        public string StatusMessage { get; init; } = string.Empty;
        public string SummaryText { get; init; } = string.Empty;

        private static PreviewCandidateItem CloneCandidateWithClip(PreviewCandidateItem item, AnimationClip? clip)
        {
            if (ReferenceEquals(item.AnimationClip, clip))
            {
                return item;
            }

            return new PreviewCandidateItem
            {
                AnimationClip = clip,
                Avatar = item.Avatar,
                Mesh = item.Mesh,
                AvatarId = item.AvatarId,
                MeshId = item.MeshId,
                ModelGroupId = item.ModelGroupId,
                ModelGroupName = item.ModelGroupName,
                ModelGroupKind = item.ModelGroupKind,
                ModelGroupMeshIds = item.ModelGroupMeshIds,
                ModelGroupMeshInfos = item.ModelGroupMeshInfos,
                ModelGroupMeshes = item.ModelGroupMeshes,
                ModelGroupTransforms = item.ModelGroupTransforms,
                ModelGroupMeshCount = item.ModelGroupMeshCount,
                ModelGroupConfidence = item.ModelGroupConfidence,
                IsCurrentPreviewFallback = item.IsCurrentPreviewFallback,
                Label = item.Label
            };
        }

        private PreparedAnimationClipPreviewOutcome CloneWith(
            IReadOnlyList<PreviewCandidateItem>? candidates,
            PreviewCandidateItem? selectedCandidate)
        {
            if (ReferenceEquals(Candidates, candidates) && ReferenceEquals(SelectedCandidate, selectedCandidate))
            {
                return this;
            }

            return new PreparedAnimationClipPreviewOutcome
            {
                ClipName = ClipName,
                SampleRate = SampleRate,
                Candidates = candidates,
                SelectedCandidate = selectedCandidate,
                Avatar = Avatar,
                Mesh = Mesh,
                GlData = GlData,
                MaterialParts = MaterialParts,
                AvailableGroupPartCount = AvailableGroupPartCount,
                HiddenInactivePartCount = HiddenInactivePartCount,
                TotalInactivePartCount = TotalInactivePartCount,
                IncludeInactiveParts = IncludeInactiveParts,
                FrameCount = FrameCount,
                StatusMessage = StatusMessage,
                SummaryText = SummaryText
            };
        }

        public PreparedAnimationClipPreviewOutcome WithoutClipReferences()
        {
            bool anyCandidateHasClip = false;
            if (Candidates != null)
            {
                for (var i = 0; i < Candidates.Count; i++)
                {
                    if (Candidates[i]?.AnimationClip != null)
                    {
                        anyCandidateHasClip = true;
                        break;
                    }
                }
            }

            bool selectedHasClip = SelectedCandidate?.AnimationClip != null;
            if (!anyCandidateHasClip && !selectedHasClip)
            {
                return this;
            }

            PreviewCandidateItem? detachedSelected = null;
            IReadOnlyList<PreviewCandidateItem>? detachedCandidates = Candidates;
            if (Candidates != null)
            {
                var copies = new PreviewCandidateItem[Candidates.Count];
                for (var i = 0; i < Candidates.Count; i++)
                {
                    var item = Candidates[i];
                    var copy = item != null ? CloneCandidateWithClip(item, null) : item!;
                    copies[i] = copy;
                    if (SelectedCandidate != null && ReferenceEquals(item, SelectedCandidate))
                    {
                        detachedSelected = copy;
                    }
                }

                detachedCandidates = copies;
            }

            if (detachedSelected == null && SelectedCandidate != null)
            {
                detachedSelected = CloneCandidateWithClip(SelectedCandidate, null);
            }

            return CloneWith(detachedCandidates, detachedSelected);
        }

        public PreparedAnimationClipPreviewOutcome WithClipReference(AnimationClip? clip)
        {
            if (clip == null)
            {
                return this;
            }

            bool needsCandidateRebind = false;
            if (Candidates != null)
            {
                for (var i = 0; i < Candidates.Count; i++)
                {
                    if (Candidates[i] != null && !ReferenceEquals(Candidates[i].AnimationClip, clip))
                    {
                        needsCandidateRebind = true;
                        break;
                    }
                }
            }

            bool needsSelectedRebind = SelectedCandidate != null && !ReferenceEquals(SelectedCandidate.AnimationClip, clip);
            if (!needsCandidateRebind && !needsSelectedRebind)
            {
                return this;
            }

            PreviewCandidateItem? reboundSelected = null;
            IReadOnlyList<PreviewCandidateItem>? reboundCandidates = Candidates;
            if (Candidates != null && needsCandidateRebind)
            {
                var copies = new PreviewCandidateItem[Candidates.Count];
                for (var i = 0; i < Candidates.Count; i++)
                {
                    var item = Candidates[i];
                    var copy = item != null ? CloneCandidateWithClip(item, clip) : item!;
                    copies[i] = copy;
                    if (SelectedCandidate != null && ReferenceEquals(item, SelectedCandidate))
                    {
                        reboundSelected = copy;
                    }
                }

                reboundCandidates = copies;
            }

            if (reboundSelected == null && SelectedCandidate != null)
            {
                reboundSelected = needsSelectedRebind
                    ? CloneCandidateWithClip(SelectedCandidate, clip)
                    : SelectedCandidate;
            }

            return CloneWith(reboundCandidates, reboundSelected);
        }

        public PreparedAnimationClipPreviewOutcome WithCandidatesAndClip(
            IReadOnlyList<PreviewCandidateItem>? candidates,
            AnimationClip? clip)
        {
            var effectiveCandidates = candidates ?? Candidates;
            var updated = ReferenceEquals(effectiveCandidates, Candidates)
                ? this
                : CloneWith(effectiveCandidates, SelectedCandidate);
            return updated.WithClipReference(clip);
        }

        public PreparedAnimationClipPreviewOutcome WithCandidates(IReadOnlyList<PreviewCandidateItem>? candidates)
        {
            if (candidates == null || ReferenceEquals(Candidates, candidates))
            {
                return this;
            }

            return CloneWith(candidates, SelectedCandidate);
        }
    }

    private static long EstimateMeshRetainedBytes(Mesh mesh)
    {
        var bufferBytes = (long)Math.Max(0, mesh.m_VertexCount) * 48L + (mesh.m_Indices?.Count ?? 0) * 4L;
        return Math.Max(mesh.EstimateTotalRetainedByteSize(), bufferBytes);
    }

    private static long EstimateBlendShapesBytes(Scene3DBlendShapes? blendShapes, Mesh? mesh)
    {
        if (blendShapes == null)
        {
            return 0L;
        }

        long bytes = Math.Max(blendShapes.EstimateMemoryBytes(), Math.Max(1, blendShapes.ChannelCount) * 256L);
        if (mesh?.m_Shapes?.vertices != null)
        {
            bytes = Math.Max(bytes, Math.Max(1, blendShapes.ChannelCount) * 256L + mesh.m_Shapes.vertices.LongLength * 40L);
        }

        return bytes;
    }

    private static long EstimateAttachedAnimationClipBytes(AnimationClip clip)
    {
        long bytes = 512L;
        var muscleClip = clip.m_MuscleClip?.m_Clip;
        if (muscleClip != null)
        {
            long arrayBytes = 0L;
            if (muscleClip.m_StreamedClip?.data != null)
            {
                arrayBytes += muscleClip.m_StreamedClip.data.LongLength * 4L;
            }
            if (muscleClip.m_DenseClip?.m_SampleArray != null)
            {
                arrayBytes += muscleClip.m_DenseClip.m_SampleArray.LongLength * 4L;
            }
            if (muscleClip.m_ConstantClip?.data != null)
            {
                arrayBytes += muscleClip.m_ConstantClip.data.LongLength * 4L;
            }

            bytes = Math.Max(bytes, arrayBytes);
        }

        if (clip.m_PositionCurves != null)
        {
            for (var i = 0; i < clip.m_PositionCurves.Length; i++)
            {
                bytes += (clip.m_PositionCurves[i]?.curve?.m_Curve?.LongLength ?? 0L) * 40L;
            }
        }
        if (clip.m_RotationCurves != null)
        {
            for (var i = 0; i < clip.m_RotationCurves.Length; i++)
            {
                bytes += (clip.m_RotationCurves[i]?.curve?.m_Curve?.LongLength ?? 0L) * 52L;
            }
        }
        if (clip.m_EulerCurves != null)
        {
            for (var i = 0; i < clip.m_EulerCurves.Length; i++)
            {
                bytes += (clip.m_EulerCurves[i]?.curve?.m_Curve?.LongLength ?? 0L) * 40L;
            }
        }
        if (clip.m_ScaleCurves != null)
        {
            for (var i = 0; i < clip.m_ScaleCurves.Length; i++)
            {
                bytes += (clip.m_ScaleCurves[i]?.curve?.m_Curve?.LongLength ?? 0L) * 40L;
            }
        }
        if (clip.m_FloatCurves != null)
        {
            for (var i = 0; i < clip.m_FloatCurves.Length; i++)
            {
                bytes += (clip.m_FloatCurves[i]?.curve?.m_Curve?.LongLength ?? 0L) * 20L;
            }
        }

        return bytes;
    }

    internal static long EstimatePreparedAnimationOutcomeBytes(PreparedAnimationClipPreviewOutcome? outcome)
    {
        if (outcome == null)
        {
            return 256L;
        }

        long attachedClipBytes = 0L;
        HashSet<AnimationClip>? seenClips = null;
        void AccountCandidateClip(PreviewCandidateItem? item)
        {
            var clip = item?.AnimationClip;
            if (clip == null)
            {
                return;
            }

            seenClips ??= new HashSet<AnimationClip>(ReferenceEqualityComparer.Instance);
            if (seenClips.Add(clip))
            {
                attachedClipBytes += EstimateAttachedAnimationClipBytes(clip);
            }
        }

        AccountCandidateClip(outcome.SelectedCandidate);
        if (outcome.Candidates != null)
        {
            for (var i = 0; i < outcome.Candidates.Count; i++)
            {
                AccountCandidateClip(outcome.Candidates[i]);
            }
        }

        if (outcome.GlData == null)
        {
            return Math.Max(256L, 256L + attachedClipBytes);
        }

        var gl = outcome.GlData;
        long bytes = 1024L + attachedClipBytes;
        if (gl.AnimationFrames != null)
        {
            for (var i = 0; i < gl.AnimationFrames.Length; i++)
            {
                bytes += (gl.AnimationFrames[i]?.LongLength ?? 0L) * 12L;
            }
        }

        if (gl.BoneMatrices != null)
        {
            for (var i = 0; i < gl.BoneMatrices.Length; i++)
            {
                bytes += (gl.BoneMatrices[i]?.LongLength ?? 0L) * 64L;
            }
        }

        if (gl.AnimatedMeshVertices != null)
        {
            for (var i = 0; i < gl.AnimatedMeshVertices.Length; i++)
            {
                bytes += (gl.AnimatedMeshVertices[i]?.LongLength ?? 0L) * 12L;
            }
        }

        if (gl.AnimatedMeshNormals != null)
        {
            for (var i = 0; i < gl.AnimatedMeshNormals.Length; i++)
            {
                bytes += (gl.AnimatedMeshNormals[i]?.LongLength ?? 0L) * 12L;
            }
        }

        var firstAnimatedVerts = gl.AnimatedMeshVertices is { Length: > 0 } ? gl.AnimatedMeshVertices[0] : null;
        var firstAnimatedNormals = gl.AnimatedMeshNormals is { Length: > 0 } ? gl.AnimatedMeshNormals[0] : null;

        if (gl.SourceVertexData != null && !ReferenceEquals(gl.SourceVertexData, firstAnimatedVerts))
        {
            bytes += gl.SourceVertexData.LongLength * 12L;
        }

        if (gl.SourceNormals != null && !ReferenceEquals(gl.SourceNormals, firstAnimatedNormals))
        {
            bytes += gl.SourceNormals.LongLength * 12L;
        }

        if (gl.Normals != null
            && !ReferenceEquals(gl.Normals, gl.SourceNormals)
            && !ReferenceEquals(gl.Normals, firstAnimatedNormals))
        {
            bytes += gl.Normals.LongLength * 12L;
        }

        if (gl.CalculatedNormals != null)
        {
            bytes += gl.CalculatedNormals.LongLength * 12L;
        }

        if (gl.Uvs != null)
        {
            bytes += gl.Uvs.LongLength * 8L;
        }

        if (gl.Colors != null)
        {
            bytes += gl.Colors.LongLength * 16L;
        }

        if (gl.SkeletonVertices != null)
        {
            bytes += gl.SkeletonVertices.LongLength * 12L;
        }

        if (gl.StaticBonePositions != null)
        {
            bytes += gl.StaticBonePositions.LongLength * 12L;
        }

        if (gl.StaticSkeletonWorldMatrices != null)
        {
            bytes += gl.StaticSkeletonWorldMatrices.LongLength * 64L;
        }

        if (gl.SourceIndices != null)
        {
            bytes += gl.SourceIndices.Count * 4L;
        }

        if (gl.ReferenceMesh != null)
        {
            if (gl.ReferenceMesh.Vertices != null
                && !ReferenceEquals(gl.ReferenceMesh.Vertices, gl.SourceVertexData)
                && !ReferenceEquals(gl.ReferenceMesh.Vertices, firstAnimatedVerts))
            {
                bytes += gl.ReferenceMesh.Vertices.LongLength * 12L;
            }

            bytes += (gl.ReferenceMesh.Indices?.LongLength ?? 0L) * 4L;
            bytes += (gl.ReferenceMesh.SourceVertexIndices?.LongLength ?? 0L) * 4L;
            bytes += (gl.ReferenceMesh.SubMeshIndexCounts?.LongLength ?? 0L) * 4L;
        }

        bytes += EstimateBlendShapesBytes(gl.BlendShapes, gl.Mesh ?? outcome.Mesh);

        var seenMeshes = new HashSet<Mesh>(ReferenceEqualityComparer.Instance);
        if (gl.CompositeParts != null)
        {
            for (var i = 0; i < gl.CompositeParts.Count; i++)
            {
                var part = gl.CompositeParts[i];
                if (part == null)
                {
                    continue;
                }

                bytes += (part.SourceVertices?.LongLength ?? 0L) * 12L;
                bytes += (part.SourceNormals?.LongLength ?? 0L) * 12L;
                bytes += (part.BoneToSkeletonNodeMap?.LongLength ?? 0L) * 4L;
                if (part.ReferenceMesh != null)
                {
                    if (part.ReferenceMesh.Vertices != null
                        && !ReferenceEquals(part.ReferenceMesh.Vertices, part.SourceVertices))
                    {
                        bytes += part.ReferenceMesh.Vertices.LongLength * 12L;
                    }

                    bytes += (part.ReferenceMesh.Indices?.LongLength ?? 0L) * 4L;
                    bytes += (part.ReferenceMesh.SourceVertexIndices?.LongLength ?? 0L) * 4L;
                    bytes += (part.ReferenceMesh.SubMeshIndexCounts?.LongLength ?? 0L) * 4L;
                }

                if (part.Mesh != null && seenMeshes.Add(part.Mesh))
                {
                    bytes += EstimateMeshRetainedBytes(part.Mesh);
                }

                bytes += EstimateBlendShapesBytes(part.BlendShapes, part.Mesh);
            }
        }
        else if ((gl.Mesh ?? outcome.Mesh) is { } singleMesh && seenMeshes.Add(singleMesh))
        {
            bytes += EstimateMeshRetainedBytes(singleMesh);
        }

        if (outcome.MaterialParts != null)
        {
            for (var i = 0; i < outcome.MaterialParts.Count; i++)
            {
                var matPart = outcome.MaterialParts[i];
                if (matPart == null)
                {
                    continue;
                }

                bytes += 64L;
                if (matPart.Mesh != null && seenMeshes.Add(matPart.Mesh))
                {
                    bytes += EstimateMeshRetainedBytes(matPart.Mesh);
                }
            }
        }

        return Math.Max(1024L, bytes);
    }

    private AnimationTargetCacheKey BuildAnimationTargetCacheKey(
        AnimationClip clip,
        PreviewCandidateItem candidate,
        bool showFullModelGroup,
        bool includeInactiveParts,
        float densityPercent,
        float boneScale)
    {
        var clipKey = $"{GetPreviewObjectKey(clip)}|d={densityPercent.ToString("R", CultureInfo.InvariantCulture)}|b={boneScale.ToString("R", CultureInfo.InvariantCulture)}";
        var avatarKey = !string.IsNullOrWhiteSpace(candidate.AvatarId)
            ? candidate.AvatarId
            : GetPreviewObjectKey(candidate.Avatar);
        var meshKey = !string.IsNullOrWhiteSpace(candidate.MeshId)
            ? candidate.MeshId
            : GetPreviewObjectKey(candidate.Mesh);
        var candidateKey = $"full:{(showFullModelGroup ? 1 : 0)}|{candidate.ModelGroupId}|{avatarKey}|{meshKey}";
        var scopeMode = !showFullModelGroup
            ? AnimationTargetScopeMode.SingleRootActiveOnly
            : includeInactiveParts
                ? AnimationTargetScopeMode.SingleRootAllParts
                : (candidate.IsModelGroup
                    && string.Equals(candidate.ModelGroupKind, "BroadModelGroup", StringComparison.OrdinalIgnoreCase))
                    ? AnimationTargetScopeMode.BroadModelGroup
                    : AnimationTargetScopeMode.SingleRootActiveOnly;

        return new AnimationTargetCacheKey(clipKey, candidateKey, includeInactiveParts, scopeMode);
    }

    private bool TryGetCachedAnimationTargetPreview(
        AnimationClip clip,
        PreviewCandidateItem candidate,
        out PreparedAnimationClipPreviewOutcome? outcome)
    {
        var densityPercent = GLPreviewControl?.PreviewMeshDensityPercent
            ?? (float)Math.Clamp(appSettings.AvatarPreviewMeshDensityPercent, MinAvatarPreviewMeshDensityPercent, MaxAvatarPreviewMeshDensityPercent);
        var boneScale = GLPreviewControl?.BoneScale
            ?? (float)Math.Clamp(appSettings.AvatarPreviewBoneScale, MinAvatarPreviewBoneScale, MaxAvatarPreviewBoneScale);
        var showFullModelGroup = MeshPreview.ShowFullModelGroup;
        var includeInactiveParts = MeshPreview.IncludeInactiveFullObjectParts;

        var key = BuildAnimationTargetCacheKey(
            clip,
            candidate,
            showFullModelGroup,
            includeInactiveParts,
            densityPercent,
            boneScale);
        if (_animationTargetPreviewCache.TryGet(key, out var cached) && cached?.GlData != null)
        {
            outcome = cached.WithClipReference(clip);
            return true;
        }

        outcome = null;
        return false;
    }

    private bool TryGetPreparedCompositePreview(
        string key,
        out PreparedAnimationClipPreviewOutcome? outcome)
    {
        return _preparedCompositePreviewCache.TryGet(key, out outcome);
    }

    private void RememberPreparedCompositePreview(
        string key,
        PreparedAnimationClipPreviewOutcome outcome)
    {
        _preparedCompositePreviewCache.TryRemember(key, outcome);
    }

    private void ClearPreparedCompositePreviewCache()
    {
        _preparedCompositePreviewCache.Clear();
        _animationTargetPreviewCache.InvalidateProject();
    }

    private string BuildCompositePreviewCacheKey(
        AnimationClip clip,
        Avatar? avatar,
        Mesh? primaryMesh,
        PreviewCandidateItem activeCandidate,
        IReadOnlyList<MeshPreviewControl.AvatarPreviewPartSpec> partSpecs,
        float densityPercent,
        float boneScale,
        bool allowStaticBindPoseFallback,
        bool includeInactiveParts)
    {
        var builder = new StringBuilder(256);
        builder.Append(GetPreviewObjectKey(clip)).Append('|')
            .Append(GetPreviewObjectKey(avatar)).Append('|')
            .Append(GetPreviewObjectKey(primaryMesh)).Append('|')
            .Append(activeCandidate.AvatarId).Append('|')
            .Append(activeCandidate.MeshId).Append('|')
            .Append(activeCandidate.ModelGroupId).Append('|')
            .Append(densityPercent.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(boneScale.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(allowStaticBindPoseFallback ? '1' : '0').Append('|')
            .Append(includeInactiveParts ? '1' : '0');

        for (var i = 0; i < partSpecs.Count; i++)
        {
            var part = partSpecs[i];
            builder.Append('|')
                .Append(GetPreviewObjectKey(part.Mesh)).Append(':')
                .Append(part.IsSkinned ? '1' : '0').Append(':')
                .Append(part.RigidAttachNodeIndex);
        }

        return builder.ToString();
    }

    private void PreviewAnimationClip(
        AnimationClip clip,
        Avatar? preferredAvatar = null,
        Mesh? preferredMesh = null,
        string? preferredAvatarId = null,
        string? preferredMeshId = null,
        bool rebuildCandidateControls = true,
        PreviewCandidateItem? selectedCandidate = null)
    {
        QueueAnimationClipPreviewAsync(
            clip,
            preferredAvatar,
            preferredMesh,
            preferredAvatarId,
            preferredMeshId,
            rebuildCandidateControls,
            selectedCandidate);
    }

    private void QueueAnimationClipPreviewAsync(
        AnimationClip clip,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId,
        string? preferredMeshId,
        bool rebuildCandidateControls,
        PreviewCandidateItem? selectedCandidate)
    {
        var token = _animationPreviewCoordinator.BeginNewRequest(out var requestId);
        var previewId = texturePreviewIdCounter;

        if (clip.m_PPtrCurves != null && clip.m_PPtrCurves.Length > 0)
        {
            if (GLPreviewControl != null)
            {
                GLPreviewControl.StopAnimation();
                GLPreviewControl.ClearAvatarCompositeAndMediaBuffers();
                GLPreviewControl.IsVisible = false;
            }
            Preview2DAnimationClipAsync(clip, requestId, previewId, token);
            return;
        }

        Stop2DAnimation();
        var selectedAssetSnapshot = AssetListDataGrid?.SelectedItem;
        var currentAvatarSnapshot = currentPreviewAvatar;
        var currentMeshSnapshot = currentPreviewMesh;
        var densityPercentSnapshot = GLPreviewControl?.PreviewMeshDensityPercent
            ?? (float)Math.Clamp(appSettings.AvatarPreviewMeshDensityPercent, MinAvatarPreviewMeshDensityPercent, MaxAvatarPreviewMeshDensityPercent);
        var boneScaleSnapshot = GLPreviewControl?.BoneScale
            ?? (float)Math.Clamp(appSettings.AvatarPreviewBoneScale, MinAvatarPreviewBoneScale, MaxAvatarPreviewBoneScale);
        var showFullModelGroupSnapshot = MeshPreview.ShowFullModelGroup;
        var includeInactivePartsSnapshot = MeshPreview.IncludeInactiveFullObjectParts;

        if (!rebuildCandidateControls
            && selectedCandidate != null
            && TryGetCachedAnimationTargetPreview(clip, selectedCandidate, out var fastCachedOutcome)
            && fastCachedOutcome != null)
        {
            ApplyPreparedAnimationClipPreviewOnUI(clip, fastCachedOutcome, rebuildCandidateControls: false);
            return;
        }

        StatusStripUpdate($"Resolving rig & loading animation '{clip.m_Name}'...");

        _ = Task.Run(() =>
        {
            var shouldPauseIndexing = assetsManager.LazyLoading;
            if (shouldPauseIndexing)
            {
                Interlocked.Increment(ref foregroundLazyLoadCount);
            }

            try
            {
                token.ThrowIfCancellationRequested();
                PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);

                var outcome = PrepareAnimationClipPreviewBackground(
                    clip,
                    preferredAvatar,
                    preferredMesh,
                    preferredAvatarId,
                    preferredMeshId,
                    rebuildCandidateControls,
                    selectedCandidate,
                    currentAvatarSnapshot,
                    currentMeshSnapshot,
                    densityPercentSnapshot,
                    boneScaleSnapshot,
                    showFullModelGroupSnapshot,
                    includeInactivePartsSnapshot,
                    token);

                token.ThrowIfCancellationRequested();

                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested
                        || !_animationPreviewCoordinator.IsCurrent(requestId)
                        || previewId != texturePreviewIdCounter
                        || (selectedAssetSnapshot != null && !ReferenceEquals(AssetListDataGrid?.SelectedItem, selectedAssetSnapshot)))
                    {
                        return;
                    }

                    ApplyPreparedAnimationClipPreviewOnUI(clip, outcome, rebuildCandidateControls);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Error, $"Animation preview failed for {clip.m_Name}: {ex}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested
                        && _animationPreviewCoordinator.IsCurrent(requestId)
                        && previewId == texturePreviewIdCounter)
                    {
                        if (rebuildCandidateControls)
                        {
                            ClearPreviewCandidateControls();
                        }

                        StatusStripUpdate($"AnimationClip preview error: {ex.Message}");
                    }
                });
            }
            finally
            {
                if (shouldPauseIndexing)
                {
                    Interlocked.Decrement(ref foregroundLazyLoadCount);
                }
            }
        }, token);
    }

    private void ApplyPreparedAnimationClipPreviewOnUI(
        AnimationClip clip,
        PreparedAnimationClipPreviewOutcome outcome,
        bool rebuildCandidateControls)
    {
        outcome = outcome.WithClipReference(clip);
        if (rebuildCandidateControls)
        {
            if (outcome.Candidates != null && outcome.Candidates.Count > 0 && outcome.GlData != null)
            {
                BuildPreviewCandidateControls(outcome.Candidates, outcome.SelectedCandidate, "Animation Target");
            }
            else
            {
                ClearPreviewCandidateControls();
            }
        }

        if (outcome.SelectedCandidate != null)
        {
            PreviewSession.SelectedPreviewCandidate = outcome.SelectedCandidate;
        }

        if (outcome.GlData != null && GLPreviewControl != null)
        {
            UpdateModelGroupToggleContext(
                outcome.Candidates ?? previewCandidateItems,
                outcome.SelectedCandidate,
                outcome.AvailableGroupPartCount,
                outcome.HiddenInactivePartCount,
                outcome.TotalInactivePartCount);
            PreviewSession.ActivateSurface(
                PreviewSurfaceKind.Animation3D,
                AssetListDataGrid?.SelectedItem as AssetItem,
                isLoading: false);
            MeshPreview.SetMeshAndRigSummary(
                meshSummary: null,
                rigSummary: outcome.StatusMessage,
                meshName: outcome.Mesh?.m_Name,
                avatarName: outcome.Avatar?.m_Name);
            currentPreviewAvatar = outcome.Avatar;
            currentPreviewMesh = outcome.Mesh;
            currentPreviewAnimationClip = clip;
            ClearMeshMaterialControls();
            GLPreviewControl.ApplyPreparedAvatarPreview(outcome.GlData);
            GLPreviewControl.IsVisible = true;
            ShowPreviewGeometryControls(showBoneControls: true);
            GLPreviewControl.Focus();
            if (outcome.MaterialParts != null && outcome.MaterialParts.Count > 0)
            {
                QueueLoadMaterialsForUnifiedMeshPreviewAsync(
                    outcome.MaterialParts,
                    outcome.Mesh,
                    texturePreviewIdCounter,
                    AssetListDataGrid?.SelectedItem as AssetItem);
            }
            else if (outcome.Mesh != null)
            {
                QueueLoadMaterialsForUnifiedMeshPreviewAsync(
                    outcome.Mesh,
                    texturePreviewIdCounter,
                    AssetListDataGrid?.SelectedItem as AssetItem);
            }
            if (TextPreviewBox != null)
            {
                TextPreviewBox.IsVisible = false;
            }
            if (PreviewLabel != null)
            {
                PreviewLabel.IsVisible = false;
            }

            if (outcome.FrameCount > 0)
            {
                var fps = outcome.SampleRate > 0f ? outcome.SampleRate : 30f;
                MeshPreview.SetAnimationState(
                    isLoaded: true,
                    clipName: outcome.ClipName,
                    avatarName: outcome.Avatar?.m_Name ?? string.Empty,
                    durationSeconds: outcome.FrameCount / (double)fps,
                    currentTimeSeconds: 0.0,
                    isPlaying: true,
                    totalFrames: outcome.FrameCount,
                    sampleRate: fps,
                    availableAnimations: outcome.Candidates,
                    selectedAnimation: outcome.SelectedCandidate);
                ShowAnimationPlayback(outcome.FrameCount);
            }
            else
            {
                MeshPreview.SetAnimationState(isLoaded: false);
                HideAnimationPlayback();
            }
        }
        else
        {
            currentPreviewAvatar = null;
            currentPreviewMesh = null;
            currentPreviewAnimationClip = null;
            ClearMeshMaterialControls();
            if (GLPreviewControl != null)
            {
                GLPreviewControl.StopAnimation();
                GLPreviewControl.ClearAvatarCompositeAndMediaBuffers();
                GLPreviewControl.IsVisible = false;
            }
            HidePreviewGeometryControls();
            MeshPreview.SetAnimationState(isLoaded: false);
            HideAnimationPlayback();

            var summaryText = !string.IsNullOrWhiteSpace(outcome.SummaryText)
                ? outcome.SummaryText
                : outcome.StatusMessage;
            PreviewSession.ShowTextPreview(
                summaryText,
                PreviewSurfaceKind.Text,
                AssetListDataGrid?.SelectedItem as AssetItem);
            MeshPreview.SetMeshAndRigSummary(
                meshSummary: null,
                rigSummary: summaryText,
                meshName: null,
                avatarName: null);
            if (TextPreviewBox != null)
            {
                SetTextWithTruncation(TextPreviewBox, summaryText);
                TextPreviewBox.IsVisible = true;
            }
            if (PreviewLabel != null)
            {
                PreviewLabel.IsVisible = false;
            }
        }

        if (!string.IsNullOrEmpty(outcome.StatusMessage))
        {
            StatusStripUpdate(outcome.StatusMessage);
        }
    }

    private PreparedAnimationClipPreviewOutcome PrepareAnimationClipPreviewBackground(
        AnimationClip clip,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId,
        string? preferredMeshId,
        bool rebuildCandidateControls,
        PreviewCandidateItem? selectedCandidate,
        Avatar? currentAvatarSnapshot,
        Mesh? currentMeshSnapshot,
        float densityPercent,
        float boneScale,
        bool showFullModelGroup,
        bool includeInactiveParts,
        CancellationToken token)
    {
        IReadOnlyList<PreviewCandidateItem>? candidates = null;
        PreviewCandidateItem? activeCandidate = selectedCandidate;

        var explicitUserTargetRequested = preferredAvatar != null
            || preferredMesh != null
            || !string.IsNullOrWhiteSpace(preferredAvatarId)
            || !string.IsNullOrWhiteSpace(preferredMeshId);

        if (rebuildCandidateControls)
        {
            candidates = BuildAnimationClipPreviewCandidates(
                clip,
                preferredAvatar,
                preferredMesh,
                preferredAvatarId,
                preferredMeshId,
                currentAvatarSnapshot,
                currentMeshSnapshot,
                token);
            token.ThrowIfCancellationRequested();

            activeCandidate = selectedCandidate
                ?? SelectAnimationClipPreviewCandidate(
                    clip,
                    candidates,
                    preferredAvatar,
                    preferredMesh,
                    preferredAvatarId,
                    preferredMeshId);
        }
        else if (activeCandidate == null && explicitUserTargetRequested)
        {
            activeCandidate = new PreviewCandidateItem
            {
                AnimationClip = clip,
                Avatar = preferredAvatar,
                Mesh = preferredMesh,
                AvatarId = preferredAvatarId ?? string.Empty,
                MeshId = preferredMeshId ?? string.Empty
            };
        }

        token.ThrowIfCancellationRequested();

        // Build bounded ordered attempt list (primary activeCandidate + up to 5 distinct alternate (AvatarId, MeshId) pairs).
        var attempts = new List<PreviewCandidateItem>();
        var seenPairs = new HashSet<string>(StringComparer.Ordinal);
        bool IsCandidateEligibleForAttempt(PreviewCandidateItem? item)
        {
            if (item == null)
            {
                return false;
            }

            if (!item.IsCurrentPreviewFallback)
            {
                return true;
            }

            if (item.Avatar != null)
            {
                return IsAnimationClipCompatibleWithAvatar(clip, item.Avatar);
            }

            if (item.Mesh != null)
            {
                return IsAnimationClipCompatibleWithMesh(clip, item.Mesh);
            }

            return false;
        }

        void TryAddAttempt(PreviewCandidateItem? item)
        {
            if (item == null || !IsCandidateEligibleForAttempt(item))
            {
                return;
            }

            var pairKey = $"{item.AvatarId}|{item.MeshId}";
            if (seenPairs.Add(pairKey))
            {
                attempts.Add(item);
            }
        }

        TryAddAttempt(activeCandidate);
        if (rebuildCandidateControls && candidates != null)
        {
            foreach (var candidate in candidates.Where(c => !c.IsCurrentPreviewFallback))
            {
                if (attempts.Count >= 6)
                {
                    break;
                }

                TryAddAttempt(candidate);
            }

            foreach (var candidate in candidates.Where(c => c.IsCurrentPreviewFallback))
            {
                if (attempts.Count >= 6)
                {
                    break;
                }

                TryAddAttempt(candidate);
            }
        }

        if (attempts.Count == 0)
        {
            attempts.Add(new PreviewCandidateItem
            {
                AnimationClip = clip,
                Avatar = preferredAvatar,
                Mesh = preferredMesh,
                AvatarId = preferredAvatarId ?? string.Empty,
                MeshId = preferredMeshId ?? string.Empty
            });
        }

        PreparedAnimationClipPreviewOutcome? bestStaticFallback = null;
        PreparedAnimationClipPreviewOutcome? lastOutcome = null;

        for (var attemptIndex = 0; attemptIndex < attempts.Count; attemptIndex++)
        {
            token.ThrowIfCancellationRequested();
            var candidateToTry = attempts[attemptIndex];
            var outcome = PrepareSingleAnimationClipCandidateBackground(
                clip,
                candidateToTry,
                candidates,
                preferredMesh,
                preferredMeshId,
                currentMeshSnapshot,
                densityPercent,
                boneScale,
                showFullModelGroup,
                includeInactiveParts,
                allowMeshFallbackWithoutAvatar: attemptIndex == attempts.Count - 1,
                allowStaticBindPoseFallback: explicitUserTargetRequested && !candidateToTry.IsCurrentPreviewFallback,
                token);

            if (outcome.FrameCount > 0 && outcome.GlData != null)
            {
                var depAssets = new List<AssetStudio.Object?> { clip, outcome.Avatar, outcome.Mesh };
                if (outcome.GlData.CompositeParts != null)
                {
                    foreach (var p in outcome.GlData.CompositeParts)
                    {
                        depAssets.Add(p.Mesh);
                    }
                }
                SetActivePreviewDependencyFiles(depAssets.ToArray());
                _activePreviewNeedsConnectionRefresh = false;
                return outcome;
            }

            if (bestStaticFallback == null && outcome.GlData != null)
            {
                bestStaticFallback = outcome;
            }

            lastOutcome = outcome;
        }

        var fallbackStatus = lastOutcome?.StatusMessage;
        if (string.IsNullOrWhiteSpace(fallbackStatus))
        {
            fallbackStatus = $"AnimationClip: {clip.m_Name} | Non-skeletal or curve-only clip (no compatible skeletal Avatar/Mesh target matched).";
        }

        var finalOutcome = bestStaticFallback
            ?? new PreparedAnimationClipPreviewOutcome
            {
                ClipName = clip.m_Name ?? string.Empty,
                SampleRate = clip.m_SampleRate > 0f ? clip.m_SampleRate : 30f,
                Candidates = candidates,
                SelectedCandidate = activeCandidate,
                StatusMessage = fallbackStatus!,
                SummaryText = BuildAnimationClipCurveSummaryText(clip, fallbackStatus)
            };

        SetActivePreviewDependencyFiles(clip, finalOutcome.Avatar, finalOutcome.Mesh);
        _activePreviewNeedsConnectionRefresh = assetsManager.LazyLoading
            && !CanUseLazySemanticRelationCache(GetCurrentCacheFolderPath());
        return finalOutcome;
    }

    private PreparedAnimationClipPreviewOutcome PrepareSingleAnimationClipCandidateBackground(
        AnimationClip clip,
        PreviewCandidateItem activeCandidate,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        Mesh? preferredMesh,
        string? preferredMeshId,
        Mesh? currentMeshSnapshot,
        float densityPercent,
        float boneScale,
        bool showFullModelGroup,
        bool includeInactiveParts,
        bool allowMeshFallbackWithoutAvatar,
        bool allowStaticBindPoseFallback,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var targetCacheKey = BuildAnimationTargetCacheKey(
            clip,
            activeCandidate,
            showFullModelGroup,
            includeInactiveParts,
            densityPercent,
            boneScale);
        if (_animationTargetPreviewCache.TryGet(targetCacheKey, out var cachedTargetOutcome)
            && cachedTargetOutcome?.GlData != null)
        {
            return cachedTargetOutcome.WithCandidatesAndClip(candidates, clip);
        }

        var resolvedCandidate = ResolveAnimationClipPreviewCandidate(activeCandidate);
        token.ThrowIfCancellationRequested();

        var resolvedTargetCacheKey = resolvedCandidate != null
            ? BuildAnimationTargetCacheKey(
                clip,
                resolvedCandidate,
                showFullModelGroup,
                includeInactiveParts,
                densityPercent,
                boneScale)
            : targetCacheKey;
        if (!resolvedTargetCacheKey.Equals(targetCacheKey)
            && _animationTargetPreviewCache.TryGet(resolvedTargetCacheKey, out var cachedResolvedOutcome)
            && cachedResolvedOutcome?.GlData != null)
        {
            var cacheableResolved = cachedResolvedOutcome.WithoutClipReferences();
            var resolvedBytes = EstimatePreparedAnimationOutcomeBytes(cacheableResolved);
            if (_animationTargetPreviewCache.MaxEstimatedBytes <= 0
                || resolvedBytes <= _animationTargetPreviewCache.MaxEstimatedBytes)
            {
                _animationTargetPreviewCache.TrySet(targetCacheKey, cacheableResolved, resolvedBytes);
            }

            return cachedResolvedOutcome.WithCandidatesAndClip(candidates, clip);
        }

        PreparedAnimationClipPreviewOutcome CacheTargetOutcome(PreparedAnimationClipPreviewOutcome outcome)
        {
            if (outcome.GlData != null)
            {
                var cacheableOutcome = outcome.WithoutClipReferences();
                var estimatedBytes = EstimatePreparedAnimationOutcomeBytes(cacheableOutcome);
                if (_animationTargetPreviewCache.MaxEstimatedBytes <= 0
                    || estimatedBytes <= _animationTargetPreviewCache.MaxEstimatedBytes)
                {
                    _animationTargetPreviewCache.TrySet(targetCacheKey, cacheableOutcome, estimatedBytes);
                    if (!resolvedTargetCacheKey.Equals(targetCacheKey))
                    {
                        _animationTargetPreviewCache.TrySet(resolvedTargetCacheKey, cacheableOutcome, estimatedBytes);
                    }
                }
            }

            return outcome;
        }

        Avatar? avatar = resolvedCandidate?.Avatar;
        Mesh? avatarMesh = resolvedCandidate?.Mesh;

        if (avatar == null && avatarMesh != null)
        {
            if (TryPrepareAnimationClipWithRendererSkeletonBackground(
                    clip,
                    avatarMesh,
                    resolvedCandidate?.MeshId,
                    currentMeshSnapshot,
                    densityPercent,
                    boneScale,
                    showFullModelGroup,
                    includeInactiveParts,
                    allowStaticBindPoseFallback,
                    token,
                    out var fallbackOutcome,
                    candidates,
                    resolvedCandidate ?? activeCandidate))
            {
                return CacheTargetOutcome(fallbackOutcome!);
            }

            return new PreparedAnimationClipPreviewOutcome
            {
                Candidates = candidates,
                SelectedCandidate = resolvedCandidate ?? activeCandidate,
                StatusMessage = $"AnimationClip: {clip.m_Name} | Mesh target found, but no usable animation tracks matched {avatarMesh.m_Name}."
            };
        }

        if (avatar == null)
        {
            if (allowMeshFallbackWithoutAvatar
                && TryPrepareAnimationClipWithRendererSkeletonBackground(
                    clip,
                    preferredMesh,
                    preferredMeshId,
                    currentMeshSnapshot,
                    densityPercent,
                    boneScale,
                    showFullModelGroup,
                    includeInactiveParts,
                    allowStaticBindPoseFallback,
                    token,
                    out var fallbackOutcome,
                    candidates,
                    resolvedCandidate ?? activeCandidate))
            {
                return CacheTargetOutcome(fallbackOutcome!);
            }

            return new PreparedAnimationClipPreviewOutcome
            {
                Candidates = candidates,
                SelectedCandidate = resolvedCandidate ?? activeCandidate,
                StatusMessage = $"AnimationClip: {clip.m_Name} | Non-skeletal or curve-only clip (no compatible Avatar or skeletal mesh target)."
            };
        }

        if (avatar.m_Avatar?.m_AvatarSkeleton?.m_Node == null)
        {
            return new PreparedAnimationClipPreviewOutcome
            {
                Candidates = candidates,
                SelectedCandidate = resolvedCandidate ?? activeCandidate,
                StatusMessage = "AnimationClip: No Avatar found to preview animation."
            };
        }

        if (avatarMesh == null)
        {
            avatarMesh = ResolveFirstMeshForAvatar(avatar);
        }

        token.ThrowIfCancellationRequested();
        avatarMesh?.EnsureProcessed();

        var effectiveCandidate = resolvedCandidate ?? activeCandidate;
        var availableGroupPartCount = effectiveCandidate.IsModelGroup
            ? Math.Max(
                effectiveCandidate.ModelGroupMeshCount,
                Math.Max(
                    effectiveCandidate.ModelGroupMeshInfos.Count,
                    Math.Max(effectiveCandidate.ModelGroupMeshIds.Count, effectiveCandidate.ModelGroupMeshes.Count)))
            : 0;
        var meshHasBindPose = avatarMesh?.m_BindPose is { Length: > 0 }
            && avatarMesh.m_Skin is { Length: > 0 }
            && avatarMesh.m_Skin.Length >= avatarMesh.m_VertexCount;
        var shouldUseCompositePipeline = (showFullModelGroup && availableGroupPartCount > 1)
            || !meshHasBindPose
            || avatarMesh == null;

        var avatarSkeletonKey = GetPreviewObjectKey(avatar);
        var defaultSkeleton = _animationRigPreviewCache.GetOrAddSkeleton(
            avatarSkeletonKey,
            () => MeshPreviewSkeletonBuilder.TryBuildAvatarSkeletonFromDefaultPose(
                avatar,
                out var builtSkeleton)
                ? builtSkeleton
                : null,
            out _);

        if (shouldUseCompositePipeline && defaultSkeleton != null)
        {
            token.ThrowIfCancellationRequested();
            var partSpecs = BuildCompositeAvatarPartSpecsForCandidate(
                avatar,
                defaultSkeleton,
                effectiveCandidate,
                avatarMesh,
                includeAllGroupParts: showFullModelGroup && availableGroupPartCount > 1,
                includeInactiveParts: includeInactiveParts,
                token,
                out var primaryCompositeMesh,
                out var resolvedGroupPartCount,
                out var hiddenInactivePartCount,
                out var totalInactivePartCount,
                densityPercent: densityPercent);
            availableGroupPartCount = resolvedGroupPartCount > 0 ? resolvedGroupPartCount : availableGroupPartCount;
            if (primaryCompositeMesh != null)
            {
                avatarMesh = primaryCompositeMesh;
            }

            if (partSpecs.Count > 1
                || (partSpecs.Count == 1 && !partSpecs[0].IsSkinned)
                || (partSpecs.Count == 1 && hiddenInactivePartCount > 0)
                || (partSpecs.Count == 0 && defaultSkeleton.NodeCount >= 2))
            {
                var compositeCacheKey = BuildCompositePreviewCacheKey(
                    clip,
                    avatar,
                    avatarMesh,
                    effectiveCandidate,
                    partSpecs,
                    densityPercent,
                    boneScale,
                    allowStaticBindPoseFallback,
                    includeInactiveParts);
                if (TryGetPreparedCompositePreview(compositeCacheKey, out var cachedCompositeOutcome))
                {
                    return CacheTargetOutcome(cachedCompositeOutcome!.WithCandidatesAndClip(candidates, clip));
                }

                var compositeOutcome = PrepareCompositeAvatarAnimationOutcome(
                    clip,
                    avatar,
                    avatarMesh,
                    defaultSkeleton,
                    partSpecs,
                    candidates,
                    effectiveCandidate,
                    availableGroupPartCount,
                    hiddenInactivePartCount,
                    totalInactivePartCount,
                    includeInactiveParts,
                    densityPercent,
                    boneScale,
                    allowStaticBindPoseFallback,
                    token);
                if (compositeOutcome != null)
                {
                    RememberPreparedCompositePreview(compositeCacheKey, compositeOutcome);
                    return CacheTargetOutcome(compositeOutcome);
                }
            }
        }

        if (avatarMesh == null)
        {
            return new PreparedAnimationClipPreviewOutcome
            {
                Candidates = candidates,
                SelectedCandidate = effectiveCandidate,
                StatusMessage = "AnimationClip: No suitable mesh with bind poses found."
            };
        }

        var avatarKey = GetPreviewObjectKey(avatar);
        var meshKey = GetPreviewObjectKey(avatarMesh);
        var rigKey = $"{avatarKey}|{meshKey}";
        var rigData = _animationRigPreviewCache.GetOrAddRig(
            rigKey,
            () => PreparedAnimationRigData.TryBuild(rigKey, avatar, avatarMesh),
            out _);

        if (rigData == null)
        {
            return new PreparedAnimationClipPreviewOutcome
            {
                Candidates = candidates,
                SelectedCandidate = resolvedCandidate ?? activeCandidate,
                StatusMessage = "AnimationClip: No suitable mesh with bind poses found."
            };
        }

        var clipKey = GetPreviewObjectKey(clip);
        if (!string.IsNullOrEmpty(clipKey))
        {
            _animationRigPreviewCache.RememberClipTarget(clipKey, rigKey);
        }

        token.ThrowIfCancellationRequested();

        var skeleton = rigData.Skeleton;
        var defaultPose = avatar.m_Avatar.m_DefaultPose?.m_X ?? avatar.m_Avatar.m_AvatarSkeletonPose?.m_X;
        var useFullAvatarSkeleton = rigData.HasFullAvatarSkeleton && defaultPose != null && defaultPose.Length > 0;
        var muscleClip = clip.m_MuscleClip;
        var tracks = new AnimationTrackSet();

        if (muscleClip?.m_Clip != null)
        {
            var innerClip = muscleClip.m_Clip;
            var bindings = clip.m_ClipBindingConstant ?? innerClip.ConvertValueArrayToGenericBinding();
            if (bindings?.genericBindings != null)
            {
                MeshPreviewAnimationEvaluator.ExtractMuscleClipTracks(
                    innerClip,
                    bindings,
                    muscleClip.m_StopTime,
                    useFullAvatarSkeleton ? rigData.TryResolveAvatarNodeBinding : rigData.TryResolveBindingBone,
                    useFullAvatarSkeleton ? rigData.ShouldUseAvatarNodeBinding : rigData.ShouldUseBinding,
                    tracks,
                    updateMaxTimeBeforeBoundsCheck: true);
            }

            if (AssetExportHelper.IsHumanoidAvatar(avatar) && muscleClip.m_IndexArray?.Length > HumanoidMuscleDecoder.RootSlotOffset)
            {
                MeshPreviewAnimationEvaluator.ExtractHumanoidMuscleTracks(
                    clip,
                    avatar,
                    skeleton,
                    useFullAvatarSkeleton ? rigData.AvatarNodePathToIdx : rigData.MeshBonePathToIdx,
                    useFullAvatarSkeleton ? rigData.ShouldUseAvatarNodeBinding : rigData.ShouldUseBinding,
                    tracks,
                    targetAvatarNodeIndices: useFullAvatarSkeleton);
            }
        }

        if (tracks.TotalTrackCount == 0)
        {
            var pathMap = useFullAvatarSkeleton ? rigData.AvatarNodePathToIdx : rigData.MeshBonePathToIdx;
            bool TryResolveCurvePath(string? path, out int targetIdx)
            {
                return MeshPreviewSkeletonBuilder.TryResolvePathAlias(pathMap, path, out targetIdx);
            }

            MeshPreviewAnimationEvaluator.ExtractLegacyCurves(
                clip,
                TryResolveCurvePath,
                useFullAvatarSkeleton ? rigData.ShouldUseAvatarNodeBinding : rigData.ShouldUseBinding,
                tracks);
        }

        var animatedBlendShapes = Scene3DBlendShapes.ExtractFromClip(avatarMesh, clip);
        var hasAnimatedBlendShapes = animatedBlendShapes?.HasAnimatedWeights == true;

        if (tracks.TotalTrackCount == 0 && !hasAnimatedBlendShapes && muscleClip?.m_Clip == null)
        {
            return new PreparedAnimationClipPreviewOutcome
            {
                Candidates = candidates,
                SelectedCandidate = resolvedCandidate ?? activeCandidate,
                StatusMessage = "AnimationClip: No muscle clip data."
            };
        }

        tracks.SortAll();
        token.ThrowIfCancellationRequested();

        var referenceMesh = rigData.GetOrBuildReferenceMesh(densityPercent);
        if (tracks.TotalTrackCount == 0 && !hasAnimatedBlendShapes)
        {
            if (!allowStaticBindPoseFallback)
            {
                return new PreparedAnimationClipPreviewOutcome
                {
                    Candidates = candidates,
                    SelectedCandidate = resolvedCandidate ?? activeCandidate,
                    StatusMessage = $"AnimationClip: {clip.m_Name} | No animation tracks matched skeletal rig {avatar.m_Name} -> {avatarMesh.m_Name}."
                };
            }

            var staticGlData = MeshPreviewControl.PrepareStaticAvatarGLData(
                avatarMesh,
                skeleton.RestBonePositions,
                skeleton.MeshParentIndices,
                skeleton.MeshBoneNames,
                densityPercent,
                boneScale,
                rigData.SourceVertexData,
                rigData.SourceMeshMin,
                rigData.SourceMeshMax,
                referenceMesh);

            return CacheTargetOutcome(new PreparedAnimationClipPreviewOutcome
            {
                Candidates = candidates,
                SelectedCandidate = resolvedCandidate ?? activeCandidate,
                Avatar = avatar,
                Mesh = avatarMesh,
                GlData = staticGlData,
                MaterialParts = BuildCompositeMaterialPartsFromGlData(staticGlData, avatarMesh),
                AvailableGroupPartCount = availableGroupPartCount,
                IncludeInactiveParts = includeInactiveParts,
                FrameCount = 0,
                StatusMessage = $"AnimationClip: {clip.m_Name} | No animation tracks extracted, showing bind pose | Bones: {skeleton.MeshBoneCount}"
            });
        }

        var sampleRate = clip.m_SampleRate > 0 ? clip.m_SampleRate : 30f;
        var stopTime = muscleClip?.m_StopTime ?? 0f;
        var activeMaxTime = Math.Max(tracks.MaxTime, animatedBlendShapes?.EndTime ?? 0f);
        var maxTime = activeMaxTime > 0 ? activeMaxTime : stopTime > 0 ? stopTime : 1f;

        global::OpenTK.Mathematics.Vector3[][] allFrames;
        global::OpenTK.Mathematics.Matrix4[][] allBoneMatrices;
        int[] renderParentIndices;
        float resolvedSampleRate;

        if (useFullAvatarSkeleton && defaultPose != null)
        {
            MeshPreviewAnimationEvaluator.EvaluateFramesFromAvatarSkeletonTracks(
                avatarMesh,
                skeleton,
                defaultPose,
                rigData.DeformChainMask,
                rigData.WeightedBoneMask,
                tracks.PosTracks,
                tracks.RotTracks,
                tracks.ScaleTracks,
                sampleRate,
                maxTime,
                useCeilingFrameCount: false,
                failIfAllTracksFiltered: false,
                out allFrames,
                out allBoneMatrices,
                out renderParentIndices,
                out resolvedSampleRate,
                out _);
        }
        else
        {
            MeshPreviewAnimationEvaluator.EvaluateFramesFromTracks(
                avatarMesh,
                skeleton.RestBonePositions,
                skeleton.MeshParentIndices,
                skeleton.MeshBoneNames,
                skeleton.BindPoseInverses,
                rigData.DeformChainMask,
                rigData.WeightedBoneMask,
                tracks.PosTracks,
                tracks.RotTracks,
                tracks.ScaleTracks,
                sampleRate,
                maxTime,
                defaultPose,
                skeleton.MeshBoneToSkelNode,
                useCeilingFrameCount: false,
                failIfAllTracksFiltered: false,
                out allFrames,
                out allBoneMatrices,
                out renderParentIndices,
                out resolvedSampleRate,
                out _);
        }

        token.ThrowIfCancellationRequested();

        var animatedGlData = MeshPreviewControl.PrepareAnimatedAvatarGLData(
            avatarMesh,
            allFrames,
            allBoneMatrices,
            renderParentIndices,
            resolvedSampleRate,
            skeleton.MeshBoneNames,
            densityPercent,
            boneScale,
            rigData.SourceVertexData,
            rigData.SourceMeshMin,
            rigData.SourceMeshMax,
            referenceMesh,
            animatedBlendShapes);

        var targetStatus = resolvedCandidate?.IsModelGroup == true
            ? $" | Model group: {(!string.IsNullOrWhiteSpace(resolvedCandidate.ModelGroupName) ? resolvedCandidate.ModelGroupName : resolvedCandidate.ModelGroupId)} ({resolvedCandidate.ModelGroupMeshCount:N0} parts) | Representative mesh: {avatarMesh.m_Name}"
            : $" | Mesh: {avatarMesh.m_Name}";

        return CacheTargetOutcome(new PreparedAnimationClipPreviewOutcome
        {
            ClipName = clip.m_Name ?? string.Empty,
            SampleRate = resolvedSampleRate,
            Candidates = candidates,
            SelectedCandidate = resolvedCandidate ?? activeCandidate,
            Avatar = avatar,
            Mesh = avatarMesh,
            GlData = animatedGlData,
            MaterialParts = BuildCompositeMaterialPartsFromGlData(animatedGlData, avatarMesh),
            AvailableGroupPartCount = availableGroupPartCount,
            IncludeInactiveParts = includeInactiveParts,
            FrameCount = allFrames.Length,
            StatusMessage = $"Animation Preview | Clip: {clip.m_Name}{targetStatus} | Frames: {allFrames.Length} | FPS: {resolvedSampleRate} | Tracks: {tracks.TotalTrackCount}"
        });
    }

    private PreparedAnimationClipPreviewOutcome? PrepareCompositeAvatarAnimationOutcome(
        AnimationClip clip,
        Avatar? avatar,
        Mesh? primaryMesh,
        AvatarDefaultSkeletonData defaultSkeleton,
        IReadOnlyList<MeshPreviewControl.AvatarPreviewPartSpec> partSpecs,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem activeCandidate,
        int availableGroupPartCount,
        int hiddenInactivePartCount,
        int totalInactivePartCount,
        bool includeInactiveParts,
        float densityPercent,
        float boneScale,
        bool allowStaticBindPoseFallback,
        CancellationToken token)
    {
        var rigDisplayName = !string.IsNullOrWhiteSpace(avatar?.m_Name)
            ? avatar!.m_Name
            : !string.IsNullOrWhiteSpace(activeCandidate.ModelGroupName)
                ? activeCandidate.ModelGroupName
                : primaryMesh?.m_Name ?? "Rig";
        var skinnedPartPairs = new List<(Mesh Mesh, int[] BoneToNodeMap)>();
        var rigidAttachNodes = new List<int>();
        for (var i = 0; i < partSpecs.Count; i++)
        {
            var part = partSpecs[i];
            if (part.IsSkinned && part.BoneToSkeletonNodeMap != null)
            {
                skinnedPartPairs.Add((part.Mesh, part.BoneToSkeletonNodeMap));
            }
            else if (!part.IsSkinned && part.RigidAttachNodeIndex >= 0)
            {
                rigidAttachNodes.Add(part.RigidAttachNodeIndex);
            }
        }

        MeshPreviewSkeletonBuilder.BuildCompositeAvatarDeformChainMasks(
            defaultSkeleton,
            skinnedPartPairs,
            rigidAttachNodes,
            out var activeNodeMask,
            out var deformChainMask);

        bool TryResolveBindingNode(GenericBinding binding, out int nodeIdx) =>
            defaultSkeleton.TryResolveBindingNode(avatar, binding, out nodeIdx);

        bool ShouldUseNode(int nodeIdx) =>
            nodeIdx >= 0 && nodeIdx < deformChainMask.Length && deformChainMask[nodeIdx];

        var muscleClip = clip.m_MuscleClip;
        var tracks = new AnimationTrackSet();
        if (muscleClip?.m_Clip != null)
        {
            var innerClip = muscleClip.m_Clip;
            var bindings = clip.m_ClipBindingConstant ?? innerClip.ConvertValueArrayToGenericBinding();
            if (bindings?.genericBindings != null)
            {
                MeshPreviewAnimationEvaluator.ExtractMuscleClipTracks(
                    innerClip,
                    bindings,
                    muscleClip.m_StopTime,
                    TryResolveBindingNode,
                    ShouldUseNode,
                    tracks,
                    updateMaxTimeBeforeBoundsCheck: true);
            }

            if (avatar != null && AssetExportHelper.IsHumanoidAvatar(avatar) && muscleClip.m_IndexArray?.Length > HumanoidMuscleDecoder.RootSlotOffset)
            {
                MeshPreviewAnimationEvaluator.ExtractHumanoidMuscleTracksForAvatarSkeleton(
                    clip,
                    avatar,
                    defaultSkeleton,
                    ShouldUseNode,
                    tracks);
            }
        }

        if (tracks.TotalTrackCount == 0)
        {
            MeshPreviewAnimationEvaluator.ExtractLegacyCurves(
                clip,
                defaultSkeleton.TryResolvePathNode,
                ShouldUseNode,
                tracks);
        }

        bool hasAnyCompositeBlendShapes = false;
        float maxCompositeBlendShapeEndTime = 0f;
        IReadOnlyList<MeshPreviewControl.AvatarPreviewPartSpec> effectivePartSpecs = partSpecs;
        if (partSpecs.Count > 0)
        {
            var batchInputs = new (Mesh Mesh, float[]? BaseWeights, string? RendererPath)[partSpecs.Count];
            for (var i = 0; i < partSpecs.Count; i++)
            {
                var spec = partSpecs[i];
                batchInputs[i] = (spec.Mesh, null, spec.GameObjectName);
            }

            var batchBlendShapes = Scene3DBlendShapes.ExtractFromClipBatch(clip, batchInputs);
            List<MeshPreviewControl.AvatarPreviewPartSpec>? enrichedSpecs = null;
            for (var i = 0; i < partSpecs.Count; i++)
            {
                var spec = partSpecs[i];
                var partBlendShapes = i < batchBlendShapes.Length ? batchBlendShapes[i] : null;
                if (partBlendShapes != null)
                {
                    if (partBlendShapes.HasAnimatedWeights)
                    {
                        hasAnyCompositeBlendShapes = true;
                        maxCompositeBlendShapeEndTime = Math.Max(maxCompositeBlendShapeEndTime, partBlendShapes.EndTime);
                    }

                    if (enrichedSpecs == null)
                    {
                        enrichedSpecs = new List<MeshPreviewControl.AvatarPreviewPartSpec>(partSpecs.Count);
                        for (var prev = 0; prev < i; prev++)
                        {
                            enrichedSpecs.Add(partSpecs[prev]);
                        }
                    }

                    enrichedSpecs.Add(new MeshPreviewControl.AvatarPreviewPartSpec
                    {
                        Mesh = spec.Mesh,
                        MeshAssetId = spec.MeshAssetId,
                        RendererAssetId = spec.RendererAssetId,
                        RendererType = spec.RendererType,
                        GameObjectName = spec.GameObjectName,
                        IsSkinned = spec.IsSkinned,
                        BoneToSkeletonNodeMap = spec.BoneToSkeletonNodeMap,
                        RigidAttachNodeIndex = spec.RigidAttachNodeIndex,
                        RigidLocalOffset = spec.RigidLocalOffset,
                        BlendShapes = partBlendShapes
                    });
                }
                else
                {
                    enrichedSpecs?.Add(spec);
                }
            }

            if (enrichedSpecs != null)
            {
                effectivePartSpecs = enrichedSpecs;
            }
        }

        if (tracks.TotalTrackCount == 0 && !hasAnyCompositeBlendShapes && muscleClip?.m_Clip == null)
        {
            return new PreparedAnimationClipPreviewOutcome
            {
                Candidates = candidates,
                SelectedCandidate = activeCandidate,
                AvailableGroupPartCount = availableGroupPartCount,
                StatusMessage = "AnimationClip: No muscle clip data."
            };
        }

        tracks.SortAll();
        token.ThrowIfCancellationRequested();

        if (tracks.TotalTrackCount == 0 && !hasAnyCompositeBlendShapes)
        {
            if (!allowStaticBindPoseFallback)
            {
                return new PreparedAnimationClipPreviewOutcome
                {
                    Candidates = candidates,
                    SelectedCandidate = activeCandidate,
                    AvailableGroupPartCount = availableGroupPartCount,
                    StatusMessage = $"AnimationClip: {clip.m_Name} | No animation tracks matched skeletal rig {rigDisplayName}."
                };
            }

            var staticGlData = effectivePartSpecs.Count > 0
                ? MeshPreviewControl.PrepareCompositeStaticAvatarGLData(
                    effectivePartSpecs,
                    defaultSkeleton.RestWorldPositions,
                    defaultSkeleton.RestWorldMatrices,
                    defaultSkeleton.ParentIndices,
                    defaultSkeleton.NodeNames,
                    densityPercent,
                    boneScale)
                : MeshPreviewControl.PrepareSkeletonOnlyAvatarGLData(
                    defaultSkeleton.RestWorldPositions,
                    defaultSkeleton.ParentIndices,
                    defaultSkeleton.NodeNames,
                    boneScale);

            return new PreparedAnimationClipPreviewOutcome
            {
                ClipName = clip.m_Name ?? string.Empty,
                SampleRate = clip.m_SampleRate > 0 ? clip.m_SampleRate : 30f,
                Candidates = candidates,
                SelectedCandidate = activeCandidate,
                Avatar = avatar,
                Mesh = primaryMesh,
                GlData = staticGlData,
                MaterialParts = BuildCompositeMaterialPartsFromGlData(staticGlData, primaryMesh),
                AvailableGroupPartCount = availableGroupPartCount,
                HiddenInactivePartCount = hiddenInactivePartCount,
                TotalInactivePartCount = totalInactivePartCount,
                IncludeInactiveParts = includeInactiveParts,
                FrameCount = 0,
                StatusMessage = $"AnimationClip: {clip.m_Name} | No animation tracks extracted, showing rest pose | Parts: {staticGlData?.PartCount ?? 0} | Bones: {defaultSkeleton.NodeCount}"
            };
        }

        var sampleRate = clip.m_SampleRate > 0 ? clip.m_SampleRate : 30f;
        var stopTime = muscleClip?.m_StopTime ?? 0f;
        var activeMaxTime = Math.Max(tracks.MaxTime, maxCompositeBlendShapeEndTime);
        var maxTime = activeMaxTime > 0 ? activeMaxTime : stopTime > 0 ? stopTime : 1f;

        if (!MeshPreviewAnimationEvaluator.EvaluateAvatarSkeletonFrames(
                defaultSkeleton,
                activeNodeMask,
                deformChainMask,
                tracks.PosTracks,
                tracks.RotTracks,
                tracks.ScaleTracks,
                sampleRate,
                maxTime,
                useCeilingFrameCount: false,
                failIfAllTracksFiltered: false,
                out var allNodeFrames,
                out var allNodeWorldMatrices,
                out var renderParentIndices,
                out var resolvedSampleRate,
                out _))
        {
            return null;
        }

        token.ThrowIfCancellationRequested();

        var animatedGlData = MeshPreviewControl.PrepareCompositeAnimatedAvatarGLData(
            effectivePartSpecs,
            allNodeFrames,
            allNodeWorldMatrices,
            renderParentIndices,
            resolvedSampleRate,
            defaultSkeleton.NodeNames,
            densityPercent,
            boneScale);

        if (animatedGlData == null)
        {
            return null;
        }

        var renderedParts = animatedGlData.PartCount;
        var groupLabel = !string.IsNullOrWhiteSpace(activeCandidate.ModelGroupName)
            ? activeCandidate.ModelGroupName
            : rigDisplayName;
        var renderedPartWord = renderedParts == 1 ? "part" : "parts";
        var targetStatus = !includeInactiveParts && hiddenInactivePartCount > 0
            ? $" | Full Object: {groupLabel} ({renderedParts:N0} {renderedPartWord}, {hiddenInactivePartCount:N0} inactive hidden)"
            : renderedParts > 1
                ? $" | Full Object: {groupLabel} ({renderedParts:N0} parts)"
                : animatedGlData.IsSkeletonOnly
                    ? $" | Skeleton only: {rigDisplayName}"
                    : $" | Mesh: {primaryMesh?.m_Name ?? rigDisplayName}";

        return new PreparedAnimationClipPreviewOutcome
        {
            ClipName = clip.m_Name ?? string.Empty,
            SampleRate = resolvedSampleRate,
            Candidates = candidates,
            SelectedCandidate = activeCandidate,
            Avatar = avatar,
            Mesh = primaryMesh,
            GlData = animatedGlData,
            MaterialParts = BuildCompositeMaterialPartsFromGlData(animatedGlData, primaryMesh),
            AvailableGroupPartCount = availableGroupPartCount,
            HiddenInactivePartCount = hiddenInactivePartCount,
            TotalInactivePartCount = totalInactivePartCount,
            IncludeInactiveParts = includeInactiveParts,
            FrameCount = allNodeFrames.Length,
            StatusMessage = $"Animation Preview | Clip: {clip.m_Name}{targetStatus} | Frames: {allNodeFrames.Length} | FPS: {resolvedSampleRate} | Tracks: {tracks.TotalTrackCount}"
        };
    }

    private bool TryPrepareAnimationClipWithRendererSkeletonBackground(
        AnimationClip clip,
        Mesh? preferredMesh,
        string? preferredMeshId,
        Mesh? currentMeshSnapshot,
        float densityPercent,
        float boneScale,
        bool showFullModelGroup,
        bool includeInactiveParts,
        bool allowStaticBindPoseFallback,
        CancellationToken token,
        out PreparedAnimationClipPreviewOutcome? outcome,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem? selectedCandidate)
    {
        outcome = null;
        var meshes = new List<Mesh>();
        void AddMesh(Mesh? mesh)
        {
            if (mesh != null && !meshes.Any(existing => AreSamePreviewObject(existing, mesh)))
            {
                meshes.Add(mesh);
            }
        }

        AddMesh(preferredMesh);
        if (preferredMesh == null && !string.IsNullOrWhiteSpace(preferredMeshId))
        {
            AddMesh(ResolveMeshPreviewCandidate(preferredMeshId));
        }

        if (currentMeshSnapshot != null && IsAnimationClipCompatibleWithMesh(clip, currentMeshSnapshot))
        {
            AddMesh(currentMeshSnapshot);
        }

        if (meshes.Count == 0)
        {
            var firstMeshId = LoadAnimationClipMeshAssetIdsForPreview(clip).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(firstMeshId))
            {
                AddMesh(ResolveMeshPreviewCandidate(firstMeshId));
            }
        }

        Mesh? staticMesh = null;
        global::OpenTK.Mathematics.Vector3[]? staticBonePositions = null;
        int[]? staticParentIndices = null;
        string[]? staticBoneNames = null;
        string? lastReason = null;
        var clipBindingPaths = GetCachedOrExtractTransformBindingPaths(clip);

        foreach (var mesh in meshes)
        {
            token.ThrowIfCancellationRequested();
            mesh.EnsureProcessed();
            EnsureLocalHierarchyObjectsLoadedForMesh(mesh, token);
            var renderer = FindSkinnedRendererForAvatarMesh(null, mesh);
            if (renderer == null && !CanUseLazySemanticRelationCache(GetCurrentCacheFolderPath()))
            {
                EnsureMeshPreviewDependenciesLoaded(mesh, token);
                EnsureLocalHierarchyObjectsLoadedForMesh(mesh, token);
                renderer = FindSkinnedRendererForAvatarMesh(null, mesh);
            }

            if (renderer == null)
            {
                continue;
            }

            // Primary path for Avatar-less Generic Transform rigs (including rigs with zeroed Mesh.m_BoneNameHashes,
            // nested Animators, intermediate non-SMR bones, and multi-SMR character ModelGroups):
            if (TryBuildTransformHierarchySkeletonForMesh(
                    mesh,
                    renderer,
                    clipBindingPaths,
                    out var transformSkeleton,
                    out var transformPathIdToNodeIdx))
            {
                token.ThrowIfCancellationRequested();
                var effectiveCandidate = selectedCandidate ?? new PreviewCandidateItem
                {
                    AnimationClip = clip,
                    Mesh = mesh,
                    MeshId = GetPreviewObjectKey(mesh)
                };

                // If the candidate doesn't carry ModelGroup parts yet, assemble local active ModelGroup parts
                // from mesh.assetsFile so full multi-SMR characters animate together seamlessly.
                if (showFullModelGroup && !effectiveCandidate.IsModelGroup && mesh.assetsFile != null)
                {
                    var localMeshCandidates = BuildMeshPreviewCandidates(mesh, token);
                    var localGroup = localMeshCandidates.FirstOrDefault(c => c.IsModelGroup && c.ModelGroupMeshInfos.Count > 1);
                    if (localGroup != null)
                    {
                        effectiveCandidate = new PreviewCandidateItem
                        {
                            AnimationClip = clip,
                            Mesh = mesh,
                            MeshId = effectiveCandidate.MeshId,
                            ModelGroupId = localGroup.ModelGroupId,
                            ModelGroupName = localGroup.ModelGroupName,
                            ModelGroupKind = localGroup.ModelGroupKind,
                            ModelGroupMeshIds = localGroup.ModelGroupMeshIds,
                            ModelGroupMeshInfos = localGroup.ModelGroupMeshInfos,
                            ModelGroupTransforms = localGroup.ModelGroupTransforms,
                            ModelGroupMeshCount = localGroup.ModelGroupMeshCount,
                            ModelGroupConfidence = localGroup.ModelGroupConfidence,
                            Label = effectiveCandidate.Label
                        };
                    }
                }

                var availableParts = effectiveCandidate.IsModelGroup
                    ? Math.Max(effectiveCandidate.ModelGroupMeshCount, effectiveCandidate.ModelGroupMeshInfos.Count)
                    : 1;
                var partSpecs = BuildCompositeAvatarPartSpecsForCandidate(
                    avatar: null,
                    transformSkeleton,
                    effectiveCandidate,
                    mesh,
                    includeAllGroupParts: showFullModelGroup && availableParts > 1,
                    includeInactiveParts: includeInactiveParts,
                    token,
                    out var primaryCompositeMesh,
                    out var resolvedGroupPartCount,
                    out var hiddenInactivePartCount,
                    out var totalInactivePartCount,
                    transformPathIdToNodeIdx,
                    densityPercent: densityPercent);
                availableParts = resolvedGroupPartCount > 0 ? resolvedGroupPartCount : availableParts;

                if (partSpecs.Count > 0)
                {
                    var compositePrimaryMesh = primaryCompositeMesh ?? mesh;
                    var compositeCacheKey = BuildCompositePreviewCacheKey(
                        clip,
                        avatar: null,
                        compositePrimaryMesh,
                        effectiveCandidate,
                        partSpecs,
                        densityPercent,
                        boneScale,
                        allowStaticBindPoseFallback: false,
                        includeInactiveParts: includeInactiveParts);
                    if (TryGetPreparedCompositePreview(compositeCacheKey, out var cachedCompositeOutcome))
                    {
                        outcome = cachedCompositeOutcome!.WithCandidatesAndClip(candidates, clip);
                        return outcome?.FrameCount > 0 && outcome.GlData != null;
                    }

                    var compositeOutcome = PrepareCompositeAvatarAnimationOutcome(
                        clip,
                        avatar: null,
                        compositePrimaryMesh,
                        transformSkeleton,
                        partSpecs,
                        candidates,
                        effectiveCandidate,
                        availableParts,
                        hiddenInactivePartCount,
                        totalInactivePartCount,
                        includeInactiveParts,
                        densityPercent,
                        boneScale,
                        allowStaticBindPoseFallback: false,
                        token);
                    if (compositeOutcome != null && compositeOutcome.FrameCount > 0 && compositeOutcome.GlData != null)
                    {
                        RememberPreparedCompositePreview(compositeCacheKey, compositeOutcome);
                        outcome = compositeOutcome;
                        return true;
                    }
                }
            }

            if (!TryBuildSkeletonFromSkinnedRenderer(
                    null,
                    mesh,
                    renderer,
                    out var bonePositions,
                    out var parentIndices,
                    out var boneNames))
            {
                continue;
            }

            if (staticMesh == null && allowStaticBindPoseFallback && !AreSamePreviewObject(mesh, currentMeshSnapshot))
            {
                staticMesh = mesh;
                staticBonePositions = bonePositions;
                staticParentIndices = parentIndices;
                staticBoneNames = boneNames;
            }

            if (TryBuildAnimationFramesFromRendererSkeleton(
                    clip,
                    mesh,
                    renderer,
                    bonePositions,
                    parentIndices,
                    boneNames,
                    out var allFrames,
                    out var allBoneMatrices,
                    out var renderParentIndices,
                    out var sampleRate,
                    out var trackCount,
                    out lastReason))
            {
                token.ThrowIfCancellationRequested();
                var animatedGlData = MeshPreviewControl.PrepareAnimatedAvatarGLData(
                    mesh,
                    allFrames,
                    allBoneMatrices,
                    renderParentIndices,
                    sampleRate,
                    boneNames,
                    densityPercent,
                    boneScale);

                outcome = new PreparedAnimationClipPreviewOutcome
                {
                    ClipName = clip.m_Name ?? string.Empty,
                    SampleRate = sampleRate,
                    Candidates = candidates,
                    SelectedCandidate = selectedCandidate,
                    Avatar = null,
                    Mesh = mesh,
                    GlData = animatedGlData,
                    FrameCount = allFrames.Length,
                    StatusMessage = $"Animation Preview | Clip: {clip.m_Name} | Mesh target: {mesh.m_Name} | Frames: {allFrames.Length} | FPS: {sampleRate:0.##} | Tracks: {trackCount}"
                };
                return true;
            }
        }

        if (allowStaticBindPoseFallback && staticMesh != null && staticBonePositions != null && staticParentIndices != null)
        {
            token.ThrowIfCancellationRequested();
            var staticGlData = MeshPreviewControl.PrepareStaticAvatarGLData(
                staticMesh,
                staticBonePositions,
                staticParentIndices,
                staticBoneNames,
                densityPercent,
                boneScale);

            outcome = new PreparedAnimationClipPreviewOutcome
            {
                ClipName = clip.m_Name ?? string.Empty,
                SampleRate = clip.m_SampleRate > 0f ? clip.m_SampleRate : 30f,
                Candidates = candidates,
                SelectedCandidate = selectedCandidate,
                Avatar = null,
                Mesh = staticMesh,
                GlData = staticGlData,
                FrameCount = 0,
                StatusMessage = $"AnimationClip: {clip.m_Name} | No matching animation tracks for mesh {staticMesh.m_Name}; showing renderer skeleton. {lastReason}"
            };
            return true;
        }

        return false;
    }

    internal static string BuildAnimationClipCurveSummaryText(AnimationClip clip, string? statusNote = null)
    {
        var sb = new StringBuilder();
        var clipName = !string.IsNullOrWhiteSpace(clip.m_Name) ? clip.m_Name : "Unnamed AnimationClip";
        sb.AppendLine($"AnimationClip: {clipName} (PathID: {clip.m_PathID})");
        sb.AppendLine(new string('=', 50));

        var sampleRate = clip.m_SampleRate > 0f && float.IsFinite(clip.m_SampleRate) ? clip.m_SampleRate : 30f;
        var muscleClip = clip.m_MuscleClip;
        var innerClip = muscleClip?.m_Clip;
        var bindings = clip.m_ClipBindingConstant;
        if (bindings == null && innerClip?.m_Binding != null)
        {
            try
            {
                bindings = innerClip.ConvertValueArrayToGenericBinding();
            }
            catch
            {
                bindings = null;
            }
        }

        var isHumanoid = IsHumanoidMuscleClip(clip);
        var clipKind = clip.m_Legacy
            ? "Legacy"
            : isHumanoid
                ? "Humanoid"
                : "Generic / Property Curves";

        var startTime = muscleClip != null && float.IsFinite(muscleClip.m_StartTime) ? muscleClip.m_StartTime : 0f;
        var stopTime = muscleClip != null && float.IsFinite(muscleClip.m_StopTime) ? muscleClip.m_StopTime : 0f;
        var duration = stopTime > startTime ? stopTime - startTime : 0f;
        if (duration <= 0f)
        {
            foreach (var c in clip.m_PositionCurves ?? Array.Empty<Vector3Curve>())
            {
                if (c?.curve?.m_Curve is { Length: > 0 } kfs) duration = Math.Max(duration, kfs[^1].time);
            }
            foreach (var c in clip.m_RotationCurves ?? Array.Empty<QuaternionCurve>())
            {
                if (c?.curve?.m_Curve is { Length: > 0 } kfs) duration = Math.Max(duration, kfs[^1].time);
            }
            foreach (var c in clip.m_EulerCurves ?? Array.Empty<Vector3Curve>())
            {
                if (c?.curve?.m_Curve is { Length: > 0 } kfs) duration = Math.Max(duration, kfs[^1].time);
            }
            foreach (var c in clip.m_ScaleCurves ?? Array.Empty<Vector3Curve>())
            {
                if (c?.curve?.m_Curve is { Length: > 0 } kfs) duration = Math.Max(duration, kfs[^1].time);
            }
            foreach (var c in clip.m_FloatCurves ?? Array.Empty<FloatCurve>())
            {
                if (c?.curve?.m_Curve is { Length: > 0 } kfs) duration = Math.Max(duration, kfs[^1].time);
            }
        }

        sb.AppendLine($"Type: {clipKind}");
        sb.AppendLine($"Duration: {duration.ToString("0.###", CultureInfo.InvariantCulture)} s");
        sb.AppendLine($"Sample Rate: {sampleRate.ToString("0.##", CultureInfo.InvariantCulture)} FPS");
        sb.AppendLine($"Loop Time: {(muscleClip?.m_LoopTime == true ? "Yes" : "No")}");
        sb.AppendLine($"Compressed: {(clip.m_Compressed ? "Yes" : "No")}");

        var posCount = clip.m_PositionCurves?.Length ?? 0;
        var rotCount = clip.m_RotationCurves?.Length ?? 0;
        var compRotCount = clip.m_CompressedRotationCurves?.Length ?? 0;
        var eulerCount = clip.m_EulerCurves?.Length ?? 0;
        var scaleCount = clip.m_ScaleCurves?.Length ?? 0;
        var floatCount = clip.m_FloatCurves?.Length ?? 0;
        var pptrCount = clip.m_PPtrCurves?.Length ?? 0;
        var streamedCount = (int)(innerClip?.m_StreamedClip?.curveCount ?? 0);
        var denseCount = (int)(innerClip?.m_DenseClip?.m_CurveCount ?? 0);
        var denseFrames = innerClip?.m_DenseClip?.m_FrameCount ?? 0;
        var constantCount = innerClip?.m_ConstantClip?.data?.Length ?? 0;
        var totalCurves = posCount + rotCount + compRotCount + eulerCount + scaleCount + floatCount + pptrCount
            + streamedCount + denseCount + constantCount;

        sb.AppendLine();
        sb.AppendLine($"Curves Summary (Total channels: {totalCurves}):");
        if (totalCurves == 0)
        {
            sb.AppendLine("  - No animation curves or property bindings stored in this clip.");
        }
        if (streamedCount > 0 || denseCount > 0 || constantCount > 0)
        {
            sb.AppendLine($"  - Streamed Channels: {streamedCount}");
            sb.AppendLine($"  - Dense Channels: {denseCount} ({denseFrames} frames)");
            sb.AppendLine($"  - Constant Channels: {constantCount}");
        }
        if (posCount > 0 || rotCount > 0 || compRotCount > 0 || eulerCount > 0 || scaleCount > 0 || floatCount > 0 || pptrCount > 0)
        {
            if (posCount > 0) sb.AppendLine($"  - Position Curves: {posCount}");
            if (rotCount > 0) sb.AppendLine($"  - Rotation Curves: {rotCount}");
            if (compRotCount > 0) sb.AppendLine($"  - Compressed Rotation Curves: {compRotCount}");
            if (eulerCount > 0) sb.AppendLine($"  - Euler Curves: {eulerCount}");
            if (scaleCount > 0) sb.AppendLine($"  - Scale Curves: {scaleCount}");
            if (floatCount > 0) sb.AppendLine($"  - Float Curves: {floatCount}");
            if (pptrCount > 0) sb.AppendLine($"  - PPtr Curves: {pptrCount}");
        }

        if (bindings?.genericBindings is { Length: > 0 } genericBindings)
        {
            sb.AppendLine();
            sb.AppendLine($"Animated Bindings ({genericBindings.Length}):");
            foreach (var b in genericBindings.Take(48))
            {
                var target = b.path == 0 ? "<root>" : $"pathHash={b.path}";
                var prop = b.typeID == ClassIDType.Transform
                    ? b.attribute switch
                    {
                        1 => "m_LocalPosition",
                        2 => "m_LocalRotation",
                        3 => "m_LocalScale",
                        4 => "localEulerAnglesRaw",
                        _ => $"attr_{b.attribute}"
                    }
                    : b.attribute switch
                    {
                        2086281974 => "m_IsActive",
                        2015549526 => "m_Sprite",
                        _ => $"attr_{b.attribute}"
                    };
                sb.AppendLine($"  - [{b.typeID}] {target} -> {prop}");
            }

            if (genericBindings.Length > 48)
            {
                sb.AppendLine($"  ... {genericBindings.Length - 48} more bindings");
            }
        }

        if (floatCount > 0 && clip.m_FloatCurves != null)
        {
            sb.AppendLine();
            sb.AppendLine($"Float Property Curves ({floatCount}):");
            foreach (var fc in clip.m_FloatCurves.Take(32))
            {
                if (fc == null) continue;
                var target = string.IsNullOrWhiteSpace(fc.path) ? "<root>" : fc.path;
                var keyCount = fc.curve?.m_Curve?.Length ?? 0;
                sb.AppendLine($"  - [{fc.classID}] {target} -> {fc.attribute} ({keyCount} keys)");
            }
            if (floatCount > 32)
            {
                sb.AppendLine($"  ... {floatCount - 32} more float curves");
            }
        }

        if (clip.m_Events is { Length: > 0 } events)
        {
            sb.AppendLine();
            sb.AppendLine($"Animation Events ({events.Length}):");
            foreach (var ev in events.Take(16))
            {
                if (ev == null) continue;
                sb.AppendLine($"  - t={ev.time.ToString("0.###", CultureInfo.InvariantCulture)}s: {ev.functionName}({ev.data})");
            }
        }

        if (!string.IsNullOrWhiteSpace(statusNote))
        {
            sb.AppendLine();
            sb.AppendLine($"Note: {statusNote}");
        }

        return sb.ToString();
    }

    private bool TryBuildAnimationFramesFromRendererSkeleton(
        AnimationClip clip,
        Mesh mesh,
        SkinnedMeshRenderer? renderer,
        global::OpenTK.Mathematics.Vector3[] restBonePositions,
        int[] meshParentIndices,
        string[] meshBoneNames,
        out global::OpenTK.Mathematics.Vector3[][] allFrames,
        out global::OpenTK.Mathematics.Matrix4[][] allBoneMatrices,
        out int[] renderParentIndices,
        out float sampleRate,
        out int trackCount,
        out string reason)
    {
        allFrames = Array.Empty<global::OpenTK.Mathematics.Vector3[]>();
        allBoneMatrices = Array.Empty<global::OpenTK.Mathematics.Matrix4[]>();
        renderParentIndices = Array.Empty<int>();
        sampleRate = clip.m_SampleRate > 0 ? clip.m_SampleRate : 30f;
        trackCount = 0;
        reason = string.Empty;

        if (mesh.m_BindPose == null || mesh.m_BindPose.Length == 0)
        {
            reason = "Mesh has no bind poses.";
            return false;
        }

        var meshBoneCount = Math.Min(mesh.m_BindPose.Length, Math.Min(restBonePositions.Length, meshParentIndices.Length));
        if (meshBoneCount == 0)
        {
            reason = "Renderer skeleton has no bones.";
            return false;
        }

        var bindPoseInverses = MeshPreviewSkeletonBuilder.BuildBindPoseInverses(mesh.m_BindPose, meshBoneCount, out _);

        var meshBoneHashToIdx = new Dictionary<uint, int>();
        if (mesh.m_BoneNameHashes != null)
        {
            for (var i = 0; i < Math.Min(mesh.m_BoneNameHashes.Length, meshBoneCount); i++)
            {
                if (mesh.m_BoneNameHashes[i] != 0)
                {
                    meshBoneHashToIdx[mesh.m_BoneNameHashes[i]] = i;
                }
            }
        }

        if (meshBoneHashToIdx.Count == 0 && renderer?.m_Bones != null && renderer.assetsFile != null)
        {
            var animatorRoots = CollectAncestorAndFileAnimatorRoots(renderer.assetsFile, renderer);
            var animatorRootIds = new HashSet<long>(animatorRoots.Select(t => t.m_PathID));
            var pathSegments = new List<string>(24);
            var pathIds = new List<long>(24);
            var visited = new HashSet<long>();
            var limit = Math.Min(meshBoneCount, renderer.m_Bones.Length);
            for (var i = 0; i < limit; i++)
            {
                var boneTr = ResolveTransformBackground(renderer.assetsFile, renderer.m_Bones[i]);
                if (boneTr == null)
                {
                    continue;
                }

                pathSegments.Clear();
                pathIds.Clear();
                visited.Clear();
                for (var cur = boneTr; cur != null && visited.Add(cur.m_PathID) && pathSegments.Count < 64; )
                {
                    var curFile = cur.assetsFile ?? renderer.assetsFile;
                    var go = ResolveGameObjectBackground(curFile, cur.m_GameObject);
                    pathSegments.Add(go?.m_Name ?? string.Empty);
                    pathIds.Add(cur.m_PathID);
                    if (cur.m_Father == null || cur.m_Father.IsNull)
                    {
                        break;
                    }
                    cur = ResolveTransformBackground(curFile, cur.m_Father);
                }

                for (var a = 1; a < pathIds.Count; a++)
                {
                    if (!animatorRootIds.Contains(pathIds[a]))
                    {
                        continue;
                    }

                    var rel = string.Join("/", Enumerable.Range(0, a).Reverse().Select(k => pathSegments[k]));
                    var h = AssetStudio.Modding.SemanticGraphService.ComputeUnityBonePathHash(rel);
                    if (h != 0)
                    {
                        meshBoneHashToIdx.TryAdd(h, i);
                    }
                }
            }
        }

        var meshBonePathToIdx = MeshPreviewSkeletonBuilder.BuildBonePathAliasMap(meshBoneNames, meshBoneCount);
        MeshPreviewSkeletonBuilder.BuildSkinWeightMasks(
            mesh,
            meshBoneCount,
            meshParentIndices,
            out var weightedBoneMask,
            out var deformChainMask);

        bool TryResolveCurvePath(string? path, out int meshBoneIdx)
        {
            return MeshPreviewSkeletonBuilder.TryResolvePathAlias(meshBonePathToIdx, path, out meshBoneIdx);
        }

        bool TryResolveBindingBone(GenericBinding binding, out int meshBoneIdx)
        {
            return meshBoneHashToIdx.TryGetValue(binding.path, out meshBoneIdx);
        }

        bool ShouldUseBinding(int meshBoneIdx)
        {
            return MeshPreviewSkeletonBuilder.ShouldUseAnimationBinding(
                meshBoneIdx,
                meshBoneCount,
                deformChainMask,
                weightedBoneMask,
                meshBoneNames);
        }

        var tracks = new AnimationTrackSet();
        MeshPreviewAnimationEvaluator.ExtractLegacyCurves(clip, TryResolveCurvePath, ShouldUseBinding, tracks);

        var muscleClip = clip.m_MuscleClip;
        var innerClip = muscleClip?.m_Clip;
        AnimationClipBindingConstant? bindings = null;
        if (innerClip != null)
        {
            bindings = clip.m_ClipBindingConstant;
            if (bindings == null && innerClip.m_Binding != null)
            {
                bindings = innerClip.ConvertValueArrayToGenericBinding();
            }
        }

        if (innerClip != null && bindings?.genericBindings != null)
        {
            MeshPreviewAnimationEvaluator.ExtractMuscleClipTracks(
                innerClip,
                bindings,
                muscleClip?.m_StopTime,
                TryResolveBindingBone,
                ShouldUseBinding,
                tracks);
        }

        tracks.SortAll();
        trackCount = tracks.TotalTrackCount;
        if (trackCount == 0)
        {
            reason = bindings?.genericBindings != null
                ? "Clip bindings did not match renderer bone hashes/names."
                : "Clip has no readable transform binding table.";
            return false;
        }

        return BuildAnimationFramesFromTracks(
            mesh,
            restBonePositions,
            meshParentIndices,
            meshBoneNames,
            bindPoseInverses,
            deformChainMask,
            weightedBoneMask,
            tracks.PosTracks,
            tracks.RotTracks,
            tracks.ScaleTracks,
            sampleRate,
            tracks.MaxTime > 0f ? tracks.MaxTime : muscleClip?.m_StopTime ?? 1f,
            out allFrames,
            out allBoneMatrices,
            out renderParentIndices,
            out reason);
    }

    private static string NormalizePreviewAnimationPath(string? path)
    {
        return MeshPreviewSkeletonBuilder.NormalizeAnimationPath(path);
    }

    private static void AddPreviewBonePathAlias(Dictionary<string, int> bonePathToIndex, string? path, int meshBoneIdx)
    {
        MeshPreviewSkeletonBuilder.AddBonePathAlias(bonePathToIndex, path, meshBoneIdx);
    }

    private static global::OpenTK.Mathematics.Vector3 ToOtkVector3Preview(AssetStudio.Vector3 value)
    {
        return MeshPreviewSkeletonBuilder.ToOtkVector3(value);
    }

    private static global::OpenTK.Mathematics.Quaternion ToOtkQuaternionPreview(AssetStudio.Quaternion value)
    {
        return MeshPreviewSkeletonBuilder.ToOtkQuaternion(value);
    }

    private static global::OpenTK.Mathematics.Matrix4 CreatePreviewLocalMatrix(
        global::OpenTK.Mathematics.Vector3 position,
        global::OpenTK.Mathematics.Quaternion rotation,
        global::OpenTK.Mathematics.Vector3 scale)
    {
        return MeshPreviewSkeletonBuilder.CreateLocalMatrix(position, rotation, scale);
    }

    private static bool IsFinitePreviewVector(global::OpenTK.Mathematics.Vector3 value)
    {
        return MeshPreviewSkeletonBuilder.IsFiniteVector(value);
    }

    private static bool IsAuxiliaryPreviewAnimationBone(string? path)
    {
        return MeshPreviewSkeletonBuilder.IsAuxiliaryAnimationBone(path);
    }

    private static bool BuildAnimationFramesFromTracks(
        Mesh mesh,
        global::OpenTK.Mathematics.Vector3[] restBonePositions,
        int[] meshParentIndices,
        string[] meshBoneNames,
        global::OpenTK.Mathematics.Matrix4[] bindPoseInverses,
        bool[] deformChainMask,
        bool[] weightedBoneMask,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> posTracks,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Quaternion value)>> rotTracks,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> scaleTracks,
        float sampleRate,
        float maxTime,
        out global::OpenTK.Mathematics.Vector3[][] allFrames,
        out global::OpenTK.Mathematics.Matrix4[][] allBoneMatrices,
        out int[] renderParentIndices,
        out string reason)
    {
        return MeshPreviewAnimationEvaluator.EvaluateFramesFromTracks(
            mesh,
            restBonePositions,
            meshParentIndices,
            meshBoneNames,
            bindPoseInverses,
            deformChainMask,
            weightedBoneMask,
            posTracks,
            rotTracks,
            scaleTracks,
            sampleRate,
            maxTime,
            avatarDefaultPose: null,
            meshBoneToSkelNode: null,
            useCeilingFrameCount: true,
            failIfAllTracksFiltered: true,
            out allFrames,
            out allBoneMatrices,
            out renderParentIndices,
            out _,
            out reason);
    }
}
