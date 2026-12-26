#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.AnimationPreview;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.MeshPreview;

internal enum MeshPreviewUiDispatchPriority
{
    Normal = 0,
    Render = 1
}

internal sealed class CompositePreviewMaterialPart
{
    public required Mesh Mesh { get; init; }
    public string? RendererAssetId { get; init; }
    public int ExpectedSubMeshCount { get; init; }
}

internal sealed class AvatarPartSpec
{
    public required Mesh Mesh { get; init; }
    public string? MeshAssetId { get; init; }
    public string? RendererAssetId { get; init; }
    public string? RendererType { get; init; }
    public string? GameObjectName { get; init; }
    public bool IsSkinned { get; init; }
    public int[]? BoneToSkeletonNodeMap { get; init; }
    public int RigidAttachNodeIndex { get; init; } = -1;
    public global::OpenTK.Mathematics.Matrix4 RigidLocalOffset { get; init; } = global::OpenTK.Mathematics.Matrix4.Identity;
    internal Scene3DBlendShapes? BlendShapes { get; init; }
}

internal sealed record PreparedAvatarGlInfo(
    bool HasPayload,
    bool IsAnimated,
    bool IsComposite,
    bool IsSkeletonOnly,
    int PartCount,
    IReadOnlyList<Mesh> CompositePartMeshes,
    IReadOnlyList<CompositePreviewMaterialPart> MaterialParts);

internal class PreparedAnimationClipPreviewOutcomeData
{
    public string ClipName { get; init; } = string.Empty;
    public float SampleRate { get; init; } = 30f;
    public IReadOnlyList<PreviewCandidateItem>? Candidates { get; init; }
    public PreviewCandidateItem? SelectedCandidate { get; init; }
    public Avatar? Avatar { get; init; }
    public Mesh? Mesh { get; init; }
    public object? GlPayload { get; init; }
    public PreparedAvatarGlInfo? GlInfo { get; init; }
    public IReadOnlyList<CompositePreviewMaterialPart>? MaterialParts { get; init; }
    public int AvailableGroupPartCount { get; init; }
    public int HiddenInactivePartCount { get; init; }
    public int TotalInactivePartCount { get; init; }
    public bool IncludeInactiveParts { get; init; }
    public int FrameCount { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
    public string SummaryText { get; init; } = string.Empty;

    protected virtual PreparedAnimationClipPreviewOutcomeData CreateClone(
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem? selectedCandidate)
    {
        return new PreparedAnimationClipPreviewOutcomeData
        {
            ClipName = ClipName,
            SampleRate = SampleRate,
            Candidates = candidates,
            SelectedCandidate = selectedCandidate,
            Avatar = Avatar,
            Mesh = Mesh,
            GlPayload = GlPayload,
            GlInfo = GlInfo,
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

    private PreparedAnimationClipPreviewOutcomeData CloneWith(
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem? selectedCandidate)
    {
        if (ReferenceEquals(Candidates, candidates) && ReferenceEquals(SelectedCandidate, selectedCandidate))
        {
            return this;
        }

        return CreateClone(candidates, selectedCandidate);
    }

    public PreparedAnimationClipPreviewOutcomeData WithoutClipReferences()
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

    public PreparedAnimationClipPreviewOutcomeData WithClipReference(AnimationClip? clip)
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

    public PreparedAnimationClipPreviewOutcomeData WithCandidatesAndClip(
        IReadOnlyList<PreviewCandidateItem>? candidates,
        AnimationClip? clip)
    {
        var effectiveCandidates = candidates ?? Candidates;
        var updated = ReferenceEquals(effectiveCandidates, Candidates)
            ? this
            : CloneWith(effectiveCandidates, SelectedCandidate);
        return updated.WithClipReference(clip);
    }

    public PreparedAnimationClipPreviewOutcomeData WithCandidates(IReadOnlyList<PreviewCandidateItem>? candidates)
    {
        if (candidates == null || ReferenceEquals(Candidates, candidates))
        {
            return this;
        }

        return CloneWith(candidates, SelectedCandidate);
    }
}

internal class PreparedCompositePreviewCache
{
    public const int DefaultMaxEntries = 2;
    public const long DefaultMaxEstimatedBytes = 128L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly int _maxEntries;
    private readonly long _maxEstimatedBytes;
    private readonly Func<PreparedAnimationClipPreviewOutcomeData?, long> _sizeEstimator;
    private readonly Dictionary<string, LinkedListNode<(string Key, PreparedAnimationClipPreviewOutcomeData Value, long EstimatedBytes)>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, PreparedAnimationClipPreviewOutcomeData Value, long EstimatedBytes)> _lru = new();
    private long _currentEstimatedBytes;

    public PreparedCompositePreviewCache(
        int maxEntries = DefaultMaxEntries,
        long maxEstimatedBytes = DefaultMaxEstimatedBytes,
        Func<PreparedAnimationClipPreviewOutcomeData?, long>? sizeEstimator = null)
    {
        _maxEntries = Math.Max(1, maxEntries);
        _maxEstimatedBytes = Math.Max(0L, maxEstimatedBytes);
        _sizeEstimator = sizeEstimator ?? MeshPreviewGeometryHelpers.EstimateOutcomeFallbackBytes;
    }

    public int MaxEntries => _maxEntries;
    public long MaxEstimatedBytes => _maxEstimatedBytes;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _map.Count;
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

    public bool TryGet(string key, out PreparedAnimationClipPreviewOutcomeData? outcome)
    {
        outcome = null;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node))
            {
                return false;
            }

            _lru.Remove(node);
            _lru.AddFirst(node);
            outcome = node.Value.Value;
            return true;
        }
    }

    public bool TryRemember(string key, PreparedAnimationClipPreviewOutcomeData? outcome)
    {
        if (string.IsNullOrWhiteSpace(key) || outcome?.GlPayload == null)
        {
            return false;
        }

        var cacheableOutcome = outcome.WithoutClipReferences();
        var entryBytes = Math.Max(0L, _sizeEstimator(cacheableOutcome));

        lock (_gate)
        {
            if (_map.Remove(key, out var existingNode))
            {
                _lru.Remove(existingNode);
                _currentEstimatedBytes = Math.Max(0L, _currentEstimatedBytes - existingNode.Value.EstimatedBytes);
            }

            if (_maxEstimatedBytes > 0 && entryBytes > _maxEstimatedBytes)
            {
                return false;
            }

            while ((_map.Count >= _maxEntries
                    || (_maxEstimatedBytes > 0 && _currentEstimatedBytes + entryBytes > _maxEstimatedBytes))
                && _lru.Last != null)
            {
                var tail = _lru.Last;
                _lru.RemoveLast();
                _map.Remove(tail.Value.Key);
                _currentEstimatedBytes = Math.Max(0L, _currentEstimatedBytes - tail.Value.EstimatedBytes);
            }

            var node = new LinkedListNode<(string Key, PreparedAnimationClipPreviewOutcomeData Value, long EstimatedBytes)>(
                (key, cacheableOutcome, entryBytes));
            _lru.AddFirst(node);
            _map[key] = node;
            _currentEstimatedBytes += entryBytes;
            return true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
            _currentEstimatedBytes = 0L;
        }
    }
}

internal static class MeshPreviewGeometryHelpers
{
    public const int MaxCompositeAvatarParts = 256;
    public const int MaxCompositeAvatarVertices = 500_000;
    public const int MaxCompositeAvatarIndices = 2_000_000;
    public const int MaxPreparedCompositePreviewEntries = PreparedCompositePreviewCache.DefaultMaxEntries;
    public const long MaxPreparedCompositePreviewBytes = PreparedCompositePreviewCache.DefaultMaxEstimatedBytes;

    public static int[]? BuildSubMeshIndexCounts(Mesh mesh, int indexCount)
    {
        var subMeshes = mesh.m_SubMeshes;
        if (subMeshes == null || subMeshes.Length == 0 || indexCount <= 0)
        {
            return null;
        }

        var counts = new int[subMeshes.Length];
        long total = 0;
        for (int i = 0; i < subMeshes.Length; i++)
        {
            long count = Math.Max(0, (long)subMeshes[i].indexCount);
            if (count > int.MaxValue)
            {
                return null;
            }

            counts[i] = (int)count;
            total += count;
        }

        return total == indexCount ? counts : null;
    }

    public static string GetPreviewObjectKey(AssetStudio.Object? asset)
    {
        return asset?.assetsFile != null
            ? AssetHandle.BuildUniqueID(asset.assetsFile, asset.m_PathID)
            : asset != null
                ? $"runtime:{asset.GetType().Name}:{asset.m_PathID}"
                : string.Empty;
    }

    public static bool AreSamePreviewObject(AssetStudio.Object? left, AssetStudio.Object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        var leftKey = GetPreviewObjectKey(left);
        var rightKey = GetPreviewObjectKey(right);
        return !string.IsNullOrEmpty(leftKey)
            && !string.IsNullOrEmpty(rightKey)
            && string.Equals(leftKey, rightKey, StringComparison.Ordinal);
    }

    public static HashSet<string> GetPathTokens(string path)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = path.Split(new[] { '/', '\\', '_', '.', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part.Length > 2 &&
                !string.Equals(part, "fbx", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(part, "mat", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(part, "assets", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(part, "models", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(part, "materials", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add(part);
            }
        }

        return tokens;
    }

    public static global::OpenTK.Mathematics.Vector2[]? BuildMeshPreviewUvs(Mesh mesh)
    {
        var componentCount = GetMeshPreviewUvComponentCount(mesh.m_UV0, mesh.m_VertexCount);
        if (componentCount < 2)
        {
            return null;
        }

        var uvs = new global::OpenTK.Mathematics.Vector2[mesh.m_VertexCount];
        for (int i = 0; i < mesh.m_VertexCount; i++)
        {
            var offset = i * componentCount;
            uvs[i] = new global::OpenTK.Mathematics.Vector2(mesh.m_UV0[offset], mesh.m_UV0[offset + 1]);
        }

        return uvs;
    }

    public static int GetMeshPreviewUvComponentCount(float[]? uv, int vertexCount)
    {
        if (uv == null || vertexCount <= 0 || uv.Length < vertexCount * 2 || uv.Length % vertexCount != 0)
        {
            return 0;
        }

        var componentCount = uv.Length / vertexCount;
        return componentCount is >= 2 and <= 4 ? componentCount : 0;
    }

    public static float ClampPreviewColor(float value)
    {
        return float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 1f;
    }

    public static global::OpenTK.Mathematics.Vector4 ToPreviewTint(AssetStudio.Color color)
    {
        return new global::OpenTK.Mathematics.Vector4(
            ClampPreviewColor(color.R),
            ClampPreviewColor(color.G),
            ClampPreviewColor(color.B),
            ClampPreviewColor(color.A));
    }

    public static long EstimateMeshRetainedBytes(Mesh mesh)
    {
        var bufferBytes = (long)Math.Max(0, mesh.m_VertexCount) * 48L + (mesh.m_Indices?.Count ?? 0) * 4L;
        return Math.Max(mesh.EstimateTotalRetainedByteSize(), bufferBytes);
    }

    public static long EstimateBlendShapesBytes(Scene3DBlendShapes? blendShapes, Mesh? mesh)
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

    public static long EstimateAttachedAnimationClipBytes(AnimationClip clip)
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

    public static long EstimateAttachedClipsForOutcome(PreparedAnimationClipPreviewOutcomeData outcome)
    {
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

        return attachedClipBytes;
    }

    public static long EstimateOutcomeFallbackBytes(PreparedAnimationClipPreviewOutcomeData? outcome)
    {
        if (outcome == null)
        {
            return 256L;
        }

        var attached = EstimateAttachedClipsForOutcome(outcome);
        return Math.Max(256L, 256L + attached);
    }
}

internal interface IAvatarGlDataFactory
{
    object? PrepareStaticAvatarGlData(
        Mesh mesh,
        global::OpenTK.Mathematics.Vector3[] bonePositions,
        int[] parentIndices,
        string[]? boneNames,
        float densityPercent,
        float boneScale,
        global::OpenTK.Mathematics.Vector3[]? precomputedSourceVertices = null,
        global::OpenTK.Mathematics.Vector3? precomputedMin = null,
        global::OpenTK.Mathematics.Vector3? precomputedMax = null,
        PreviewMeshGeometry? precomputedReferenceMesh = null);

    object? PrepareAnimatedAvatarGlData(
        Mesh mesh,
        global::OpenTK.Mathematics.Vector3[][] frames,
        global::OpenTK.Mathematics.Matrix4[][] boneMatrices,
        int[] parentIndices,
        float fps,
        string[]? boneNames,
        float densityPercent,
        float boneScale,
        global::OpenTK.Mathematics.Vector3[]? precomputedSourceVertices = null,
        global::OpenTK.Mathematics.Vector3? precomputedMin = null,
        global::OpenTK.Mathematics.Vector3? precomputedMax = null,
        PreviewMeshGeometry? precomputedReferenceMesh = null,
        Scene3DBlendShapes? blendShapes = null);

    object? PrepareSkeletonOnlyAvatarGlData(
        global::OpenTK.Mathematics.Vector3[] bonePositions,
        int[] parentIndices,
        string[]? boneNames,
        float boneScale);

    object? PrepareCompositeStaticAvatarGlData(
        IReadOnlyList<AvatarPartSpec> partSpecs,
        global::OpenTK.Mathematics.Vector3[] bonePositions,
        global::OpenTK.Mathematics.Matrix4[]? restSkeletonWorldMatrices,
        int[] parentIndices,
        string[]? boneNames,
        float densityPercent,
        float boneScale);

    object? PrepareCompositeAnimatedAvatarGlData(
        IReadOnlyList<AvatarPartSpec> partSpecs,
        global::OpenTK.Mathematics.Vector3[][] frames,
        global::OpenTK.Mathematics.Matrix4[][] skeletonWorldMatrices,
        int[] parentIndices,
        float fps,
        string[]? boneNames,
        float densityPercent,
        float boneScale);

    PreparedAvatarGlInfo InspectGlData(object? glPayload, Mesh? primaryMeshFallback = null);

    long EstimateGlPayloadBytes(
        object? glPayload,
        Mesh? fallbackMesh,
        IReadOnlyList<CompositePreviewMaterialPart>? materialParts);
}

internal interface IMeshPreviewHost
{
    bool IsClosingOrClosed { get; }
    bool IsRightTabPreviewSelected { get; }
    bool IsViewportAvailable { get; }
    bool IsScene3DMode { get; }
    bool DisplayInfoEnabled { get; }

    AssetsManager AssetsManager { get; }
    SQLiteProjectIndexCache SqliteCache { get; }
    ProjectScanResult? CurrentScanResult { get; }
    AppSettings AppSettings { get; }
    PreviewSessionViewModel PreviewSession { get; }
    MeshPreviewViewModel MeshPreview { get; }
    IReadOnlyList<PreviewCandidateItem> PreviewCandidateItems { get; }
    PreviewCandidateItem? SelectedPreviewCandidate { get; }
    AssetItem? SelectedAssetItem { get; }
    object? SelectedAssetListItem { get; }
    object PreloaderLock { get; }
    object PreviewCacheLock { get; }
    ConcurrentDictionary<string, string> LazySourcePathBySerializedFile { get; }
    long TexturePreviewIdCounter { get; }
    int MaxCachedPreviewTextureDimension { get; }
    int TexturePreviewThumbnailAlgorithmVersion { get; }
    int UserPreviewPriorityMilliseconds { get; }

    Mesh? CurrentPreviewMesh { get; set; }
    Avatar? CurrentPreviewAvatar { get; set; }
    AnimationClip? CurrentPreviewAnimationClip { get; set; }
    IReadOnlyList<AssetStudio.Models.Scene3DResolvedSurface>? LastPreviewMeshUnifiedSurfaces { get; set; }

    WeakPreviewNullableListCache<Mesh, Material>? MeshToMaterialsCache { get; set; }
    WeakPreviewValueCache<Mesh, List<string>>? MeshAssociatedRenderersCache { get; set; }
    WeakPreviewValueCache<Mesh, HashSet<string>>? MeshSourceTypesCache { get; set; }
    WeakPreviewObjectCache<Material, Texture2D>? MaterialMainTextureCache { get; set; }
    WeakPreviewObjectCache<Material, Material>? MaterialPreviewMaterialCache { get; set; }
    WeakPreviewTextureSlotsCache? MaterialTextureSlotsCache { get; set; }
    WeakPreviewValueCache<AssetStudio.Object, AssetItem>? ObjectToAssetItemCache { get; set; }
    WeakPreviewObjectCache<AnimationClip, Avatar>? AnimationClipAvatarCache { get; set; }
    WeakPreviewObjectCache<Avatar, Mesh>? AvatarMeshCache { get; set; }
    WeakPreviewObjectListCache<Avatar, Mesh>? AvatarMeshesCache { get; set; }
    WeakPreviewObjectCache<Mesh, Avatar>? MeshAvatarCache { get; set; }
    WeakPreviewObjectListCache<Mesh, SkinnedMeshRenderer>? MeshSkinnedRenderersCache { get; set; }
    WeakPreviewValueCache<AnimationClip, HashSet<uint>>? AnimationClipTransformBindingsCache { get; set; }

    IAvatarGlDataFactory AvatarGlFactory { get; }

    List<AssetItem> GetExportableAssetsSnapshot();
    void PostToUi(Action action, MeshPreviewUiDispatchPriority priority = MeshPreviewUiDispatchPriority.Normal);
    void LogError(string message);
    void LogWarning(string message);
    void StatusStripUpdate(string text);
    void SetPreviewInfoOverlay(string? text);
    void SetPreviewLabelVisible(bool visible);
    void ShowTextPreviewFallback(string text);
    void HideTextPreviewFallback();
    void UpdatePreviewCacheBadge(bool fromCache, string? sourceKind = null, bool materialsLoading = false);
    void ClearPreviewCacheBadge();
    void QueuePreviewAsset(AssetItem assetItem, bool immediate = false);
    CancellationToken BeginAsyncPreviewRequest(out long requestId, out long previewVersion);
    bool IsPreviewRequestCurrent(long requestId, long previewVersion, CancellationToken token);
    bool IsAsyncPreviewRequestCurrent(long requestId);
    void IncrementForegroundLazyLoad();
    void DecrementForegroundLazyLoad();
    void PrioritizeUserInteraction(int milliseconds);

    float GetPreviewMeshDensityPercent();
    float GetAvatarBoneScale();
    Task RenderNativeMeshPresentationAsync();
    void LoadUnifiedAssetScene(AssetStudio.Models.Scene3DPreviewSnapshot snapshot, bool preserveCamera = false);
    void SetViewportVisible(bool visible);
    void FocusViewport();
    void StopViewportAnimationAndClearBuffers();
    void ApplyPreparedAvatarPreview(object glPayload);
    void ApplyMeshTextures(
        Mesh? expectedPrimaryMesh,
        List<byte[]?> uniqueTextures,
        List<int> uniqueWidths,
        List<int> uniqueHeights,
        int[] subMeshToTextureIndex);
    void ApplySkinnedMeshPbrMetadata(
        Mesh? expectedPrimaryMesh,
        IReadOnlyList<AssetStudio.Models.Scene3DResolvedSurface> surfaces,
        List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>? secondaryMaps);
    void ApplySkinnedMeshExtendedMaps(
        Mesh? expectedMesh,
        IReadOnlyList<(int SlotIndex, byte[]? DetailAlbedoRgba, int DetailAlbedoW, int DetailAlbedoH, byte[]? DetailNormalRgba, int DetailNormalW, int DetailNormalH, byte[]? HeightRgba, int HeightW, int HeightH)>? extendedMaps) { }
    void AttachInteractiveBlendShapes(
        AssetStudio.Models.Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<UnifiedMeshPartInput> parts,
        bool preserveMatchingWeights = false);
    float[]? TryFindInMemoryBlendShapeWeights(Mesh mesh);
    void ShowPreviewGeometryControls(bool showBoneControls);
    void HidePreviewGeometryControls();
    void ClearPreviewCandidateControls();
    void BuildPreviewCandidateControls(
        IReadOnlyList<PreviewCandidateItem> candidates,
        PreviewCandidateItem? selectedCandidate,
        string label);
    void QueuePreviewCandidateSelection(PreviewCandidateItem candidate);
    void ClearMeshMaterialControls();
    void BuildMeshMaterialControlsFromSlotSpecs(
        IReadOnlyList<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)> slots);
    void BuildMeshMaterialControlsFromUnifiedSurfaces(
        IReadOnlyList<AssetStudio.Models.Scene3DResolvedSurface> surfaces);
    void ShowAnimationPlayback(int totalFrames);
    void HideAnimationPlayback();
    void Stop2DAnimation();
    void Preview2DAnimationClipAsync(AnimationClip clip, long requestId, long previewId, CancellationToken cancellationToken);

    string GetCurrentCacheFolderPath();
    bool CanUseLazySemanticRelationCache(string folderPath);
    bool TrySaveSemanticRelations(SemanticAssetRelations relations);
    AssetStudio.Object? ResolveSemanticRelationHandleForPreview(AssetHandle handle);
    string? ResolveLazyHandleSourcePath(AssetHandle handle);
    string? FindSourceFileByNameInProjectRoot(string? fileName);
    void RemovePendingFileFromProgressiveQueue(string diskPath);
    void UpdateLazyAssetItemHandle(AssetItem assetItem, AssetHandle handle);

    AssetStudio.Models.Scene3DResolvedSurface BuildUnifiedPbrSurfaceFromResolvedSlot(
        ResolvedMeshSubMeshMaterial slot,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null);
    AssetStudio.Models.Scene3DResolvedSurface ResolveUnifiedPbrSurfaceForMaterial(
        Material rootMat,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null);
    int StreamSnapshotTexturesToGpu(
        AssetStudio.Models.Scene3DPreviewSnapshot snapshot,
        Func<bool> shouldCancel);
}

internal interface IMeshPreviewServices
{
    MeshPreviewSessionState State { get; }
    IMeshPreviewHost Host { get; }
    MeshPreviewCoordinator Coordinator { get; }
    MeshPreviewDependencyService Dependencies { get; }
    MeshPreviewMaterialResolver Materials { get; }
    MeshPreviewRigAndAvatarService RigAndAvatar { get; }
    MeshPreviewModelGroupService ModelGroup { get; }
    MeshPreviewAnimationCoordinator Animation { get; }
}

internal sealed class MeshPreviewSessionState : IDisposable
{
    private int _disposed;
    private int _activePreviewNeedsConnectionRefresh;

    public MeshPreviewSessionState(Func<PreparedAnimationClipPreviewOutcomeData?, long>? outcomeBytesEstimator = null)
    {
        var estimator = outcomeBytesEstimator ?? MeshPreviewGeometryHelpers.EstimateOutcomeFallbackBytes;
        AnimationTargetPreviewCache = new AnimationTargetPreviewCache<PreparedAnimationClipPreviewOutcomeData>(
            maxEntries: 24,
            maxEstimatedBytes: 128L * 1024 * 1024,
            sizeEstimator: estimator);
        PreparedCompositePreviewCache = new PreparedCompositePreviewCache(
            MeshPreviewGeometryHelpers.MaxPreparedCompositePreviewEntries,
            MeshPreviewGeometryHelpers.MaxPreparedCompositePreviewBytes,
            estimator);
    }

    public long ActiveMeshBadgePreviewId { get; set; }
    public string? ActiveMeshBadgeSourceKind { get; set; }
    public bool ActiveMeshGeometryFromCache { get; set; }
    public bool ActiveMeshMaterialsLoading { get; set; }
    public HashSet<string> ActivePreviewDependencyFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool ActivePreviewNeedsConnectionRefresh
    {
        get => Volatile.Read(ref _activePreviewNeedsConnectionRefresh) != 0;
        set => Volatile.Write(ref _activePreviewNeedsConnectionRefresh, value ? 1 : 0);
    }

    public AnimationTargetPartFilterService AnimationTargetPartFilterService { get; } = new();
    public AnimationTargetPreviewCache<PreparedAnimationClipPreviewOutcomeData> AnimationTargetPreviewCache { get; }
    public PreparedCompositePreviewCache PreparedCompositePreviewCache { get; }

    public void ClearPreparedCompositePreviewCache()
    {
        PreparedCompositePreviewCache.Clear();
        AnimationTargetPreviewCache.Clear();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ClearPreparedCompositePreviewCache();
        ActivePreviewDependencyFileNames.Clear();
        ActivePreviewNeedsConnectionRefresh = false;
        ActiveMeshBadgePreviewId = 0;
        ActiveMeshBadgeSourceKind = null;
        ActiveMeshGeometryFromCache = false;
        ActiveMeshMaterialsLoading = false;
    }
}
