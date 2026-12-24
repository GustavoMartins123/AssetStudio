#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Vector3 = System.Numerics.Vector3;

internal readonly record struct SceneStreamingCameraState(
    Vector3 Position,
    Vector3 Forward,
    Vector3 Velocity,
    ViewFrustum? Frustum = null,
    IReadOnlySet<int>? SelectedItemIndices = null,
    WalkCollisionEnvelope WalkEnvelope = default,
    float RegionCellSize = SceneStreamingPriorityController.DefaultRegionCellSize,
    float LoadRadius = SceneStreamingPriorityController.DefaultLoadRadius,
    float UnloadRadius = SceneStreamingPriorityController.DefaultUnloadRadius,
    float LookAheadSeconds = SceneStreamingPriorityController.DefaultLookAheadSeconds,
    float TeleportDistanceThreshold = SceneStreamingPriorityController.DefaultTeleportDistanceThreshold,
    float VelocityReversalDotThreshold = SceneStreamingPriorityController.DefaultVelocityReversalDotThreshold,
    float MinVelocityForReversal = SceneStreamingPriorityController.DefaultMinVelocityForReversal)
{
    public float EffectiveRegionCellSize =>
        float.IsFinite(RegionCellSize) && RegionCellSize > 1f
            ? RegionCellSize
            : SceneStreamingPriorityController.DefaultRegionCellSize;

    public float EffectiveLoadRadius =>
        float.IsFinite(LoadRadius) && LoadRadius > 0f
            ? LoadRadius
            : SceneStreamingPriorityController.DefaultLoadRadius;

    public float EffectiveUnloadRadius =>
        float.IsFinite(UnloadRadius) && UnloadRadius >= EffectiveLoadRadius
            ? UnloadRadius
            : MathF.Max(EffectiveLoadRadius * 1.25f, SceneStreamingPriorityController.DefaultUnloadRadius);

    public float EffectiveLookAheadSeconds =>
        float.IsFinite(LookAheadSeconds) && LookAheadSeconds >= 0f
            ? LookAheadSeconds
            : SceneStreamingPriorityController.DefaultLookAheadSeconds;
}

internal readonly record struct SceneStreamingPriorityUpdate(
    bool Reprioritized,
    bool IsTeleport,
    bool IsVelocityReversal,
    bool RegionOrSelectionChanged,
    long PriorityEpoch);

internal readonly record struct SceneStreamingKeepSets(
    HashSet<int> KeepMeshKeys,
    HashSet<int> KeepTextureKeys,
    HashSet<string> ProtectedBundlePaths);

internal readonly record struct SceneStreamingPriorityKey(
    bool IsWalkProtected,
    bool IsVisibleInFrustum,
    bool IsSelected,
    bool IsNearOrLookAhead,
    bool IsActiveRegionResource,
    bool IsTemporaryOrCoarseFirst,
    float CameraDistanceSq)
{
    public static int CompareDescending(in SceneStreamingPriorityKey a, in SceneStreamingPriorityKey b)
    {
        if (a.IsWalkProtected != b.IsWalkProtected)
            return a.IsWalkProtected ? -1 : 1;
        if (a.IsVisibleInFrustum != b.IsVisibleInFrustum)
            return a.IsVisibleInFrustum ? -1 : 1;
        if (a.IsSelected != b.IsSelected)
            return a.IsSelected ? -1 : 1;
        if (a.IsNearOrLookAhead != b.IsNearOrLookAhead)
            return a.IsNearOrLookAhead ? -1 : 1;
        if (a.IsActiveRegionResource != b.IsActiveRegionResource)
            return a.IsActiveRegionResource ? -1 : 1;
        if (a.IsTemporaryOrCoarseFirst != b.IsTemporaryOrCoarseFirst)
            return a.IsTemporaryOrCoarseFirst ? -1 : 1;

        float distA = float.IsFinite(a.CameraDistanceSq) && a.CameraDistanceSq >= 0f ? a.CameraDistanceSq : float.PositiveInfinity;
        float distB = float.IsFinite(b.CameraDistanceSq) && b.CameraDistanceSq >= 0f ? b.CameraDistanceSq : float.PositiveInfinity;
        return distA.CompareTo(distB);
    }

    public GpuResidencySignals ToResidencySignals(int activeOperationCount = 0) => new(
        IsCurrentlyVisible: IsWalkProtected || IsVisibleInFrustum,
        IsUsedBySelectedObject: IsSelected,
        IsNeededForNextFrame: IsWalkProtected || IsVisibleInFrustum || IsNearOrLookAhead || IsActiveRegionResource,
        ActiveOperationCount: activeOperationCount + (IsWalkProtected ? 1 : 0),
        CameraDistanceSq: float.IsFinite(CameraDistanceSq) && CameraDistanceSq >= 0f ? CameraDistanceSq : float.PositiveInfinity);
}

internal sealed class SceneStreamingPriorityController : IDisposable
{
    public const float DefaultRegionCellSize = 64f;
    public const float DefaultLoadRadius = 192f;
    public const float DefaultUnloadRadius = 256f;
    public const float DefaultLookAheadSeconds = 1.5f;
    public const float DefaultTeleportDistanceThreshold = 96f;
    public const float DefaultVelocityReversalDotThreshold = -0.35f;
    public const float DefaultMinVelocityForReversal = 2f;
    public const float DefaultMinDisplacementForVelocityReversal = 12f;
    public const double DefaultVelocityReversalCooldownMs = 350.0;

    private sealed class SnapshotLookup
    {
        public readonly Scene3DPreviewSnapshot Snapshot;
        public readonly Dictionary<int, List<int>> ItemIndicesByMeshIndex = new();
        public readonly Dictionary<int, List<int>> ItemIndicesByTextureIndex = new();
        public readonly HashSet<int> TerrainMeshIndices = new();
        public readonly HashSet<int> TerrainTextureIndices = new();

        public SnapshotLookup(Scene3DPreviewSnapshot snapshot)
        {
            Snapshot = snapshot;
            var items = snapshot.Items;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null)
                {
                    continue;
                }

                bool isTerrainItem = !string.IsNullOrEmpty(item.TerrainDataId);
                if (item.MeshIndex >= 0)
                {
                    AddToListMap(ItemIndicesByMeshIndex, item.MeshIndex, i);
                    if (isTerrainItem)
                    {
                        TerrainMeshIndices.Add(item.MeshIndex);
                    }
                }

                AddTextureRefsForItem(item, i, isTerrainItem);
            }

            for (int i = 0; i < snapshot.UniqueTextures.Count; i++)
            {
                var tex = snapshot.UniqueTextures[i];
                if (tex.TerrainMeshIndex >= 0)
                {
                    TerrainTextureIndices.Add(tex.TextureIndex);
                }
            }
        }

        private void AddTextureRefsForItem(Scene3DRenderItem item, int slotIndex, bool isTerrainItem)
        {
            AddTex(item.TextureIndex);
            AddTex(item.NormalTextureIndex);
            AddTex(item.MaskTextureIndex);
            AddTex(item.EmissionTextureIndex);
            if (item.HdrpLit is { } lit)
            {
                foreach (var map in lit.Maps)
                {
                    AddTex(map.TextureIndex);
                }
            }

            void AddTex(int texIndex)
            {
                if (texIndex < 0)
                {
                    return;
                }
                AddToListMap(ItemIndicesByTextureIndex, texIndex, slotIndex);
                if (isTerrainItem)
                {
                    TerrainTextureIndices.Add(texIndex);
                }
            }
        }

        private static void AddToListMap(Dictionary<int, List<int>> map, int key, int value)
        {
            if (!map.TryGetValue(key, out var list))
            {
                list = new List<int>(2);
                map[key] = list;
            }
            list.Add(value);
        }
    }

    private readonly object _sync = new();
    private CancellationTokenSource _reprioritizeCts = new();
    private SceneStreamingCameraState _state;
    private bool _hasState;
    private long _priorityEpoch = 1;
    private long _evictionRevision;
    private long _lastEvictionEpoch;
    private long _lastVelocityReversalTimestamp;
    private SnapshotLookup? _cachedLookup;
    private Vector3 _lastVelocityAnchorPos;
    private bool _hasVelocityAnchor;
    private Vector3 _lastEvictionCameraPos;
    private bool _hasLastEvictionCameraPos;
    private bool _disposed;

    public long PriorityEpoch => Volatile.Read(ref _priorityEpoch);
    public long EvictionRevision => Volatile.Read(ref _evictionRevision);

    public void NotifyResourcesEvicted() => Interlocked.Increment(ref _evictionRevision);

    public bool HasCameraState
    {
        get
        {
            lock (_sync)
            {
                return _hasState;
            }
        }
    }

    public SceneStreamingCameraState CurrentState
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    public void BindSnapshot(Scene3DPreviewSnapshot? snapshot)
    {
        CancellationTokenSource? previous = null;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (ReferenceEquals(_cachedLookup?.Snapshot, snapshot))
            {
                return;
            }

            _cachedLookup = snapshot != null ? new SnapshotLookup(snapshot) : null;
            _hasState = false;
            _state = default;
            _hasVelocityAnchor = false;
            _lastVelocityAnchorPos = default;
            _hasLastEvictionCameraPos = false;
            _lastEvictionEpoch = 0;
            _lastVelocityReversalTimestamp = 0;
            Interlocked.Increment(ref _priorityEpoch);
            previous = SwapReprioritizeCtsLocked();
        }
        DisposeCtsSafely(previous);
    }

    public SceneStreamingPriorityUpdate UpdateCameraState(SceneStreamingCameraState nextState)
    {
        CancellationTokenSource? previousCts = null;
        SceneStreamingPriorityUpdate result;

        lock (_sync)
        {
            if (_disposed)
            {
                return new SceneStreamingPriorityUpdate(
                    Reprioritized: false,
                    IsTeleport: false,
                    IsVelocityReversal: false,
                    RegionOrSelectionChanged: false,
                    PriorityEpoch: Volatile.Read(ref _priorityEpoch));
            }

            if (!IsFiniteVector(nextState.Position))
            {
                return new SceneStreamingPriorityUpdate(
                    Reprioritized: false,
                    IsTeleport: false,
                    IsVelocityReversal: false,
                    RegionOrSelectionChanged: false,
                    PriorityEpoch: Volatile.Read(ref _priorityEpoch));
            }

            if (!IsFiniteVector(nextState.Velocity))
            {
                nextState = nextState with { Velocity = Vector3.Zero };
            }

            bool isTeleport = false;
            bool isVelocityReversal = false;
            bool regionOrSelectionChanged = false;

            if (_hasState)
            {
                float teleportThreshold = float.IsFinite(nextState.TeleportDistanceThreshold) && nextState.TeleportDistanceThreshold > 0f
                    ? nextState.TeleportDistanceThreshold
                    : DefaultTeleportDistanceThreshold;
                float jumpDistSq = Vector3.DistanceSquared(_state.Position, nextState.Position);
                isTeleport = float.IsFinite(jumpDistSq) && jumpDistSq >= teleportThreshold * teleportThreshold;

                float minSpeed = float.IsFinite(nextState.MinVelocityForReversal) && nextState.MinVelocityForReversal >= 0f
                    ? nextState.MinVelocityForReversal
                    : DefaultMinVelocityForReversal;
                float minSpeedSq = minSpeed * minSpeed;
                float prevSpeedSq = _state.Velocity.LengthSquared();
                float nextSpeedSq = nextState.Velocity.LengthSquared();
                if (!_hasVelocityAnchor)
                {
                    _lastVelocityAnchorPos = _state.Position;
                    _hasVelocityAnchor = true;
                }
                float anchorDistSq = Vector3.DistanceSquared(_lastVelocityAnchorPos, nextState.Position);
                const float minDisplacementSq = DefaultMinDisplacementForVelocityReversal * DefaultMinDisplacementForVelocityReversal;
                if (float.IsFinite(anchorDistSq) && anchorDistSq >= minDisplacementSq
                    && float.IsFinite(prevSpeedSq) && float.IsFinite(nextSpeedSq)
                    && prevSpeedSq >= minSpeedSq && nextSpeedSq >= minSpeedSq)
                {
                    var prevDir = Vector3.Normalize(_state.Velocity);
                    var nextDir = Vector3.Normalize(nextState.Velocity);
                    float reversalDot = float.IsFinite(nextState.VelocityReversalDotThreshold)
                        ? nextState.VelocityReversalDotThreshold
                        : DefaultVelocityReversalDotThreshold;
                    if (IsFiniteVector(prevDir) && IsFiniteVector(nextDir) && Vector3.Dot(prevDir, nextDir) <= reversalDot)
                    {
                        long nowTs = Stopwatch.GetTimestamp();
                        double elapsedMs = _lastVelocityReversalTimestamp == 0
                            ? double.PositiveInfinity
                            : (nowTs - _lastVelocityReversalTimestamp) * 1000.0 / Stopwatch.Frequency;
                        if (elapsedMs >= DefaultVelocityReversalCooldownMs)
                        {
                            isVelocityReversal = true;
                            _lastVelocityReversalTimestamp = nowTs;
                        }
                    }
                }

                if (isTeleport || isVelocityReversal)
                {
                    _lastVelocityAnchorPos = nextState.Position;
                    _hasVelocityAnchor = true;
                }

                float cellSize = nextState.EffectiveRegionCellSize;
                regionOrSelectionChanged =
                    isTeleport
                    || HasRegionChanged(_state.Position, nextState.Position, cellSize)
                    || _state.WalkEnvelope.IsActive != nextState.WalkEnvelope.IsActive
                    || !AreSelectionSetsEqual(_state.SelectedItemIndices, nextState.SelectedItemIndices);
            }
            else
            {
                _lastVelocityAnchorPos = nextState.Position;
                _hasVelocityAnchor = true;
                regionOrSelectionChanged = true;
            }

            _state = nextState;
            _hasState = true;

            bool reprioritized = isTeleport || isVelocityReversal;
            long epoch = Volatile.Read(ref _priorityEpoch);
            if (reprioritized)
            {
                epoch = Interlocked.Increment(ref _priorityEpoch);
                previousCts = SwapReprioritizeCtsLocked();
            }
            else if (regionOrSelectionChanged)
            {
                epoch = Interlocked.Increment(ref _priorityEpoch);
            }

            result = new SceneStreamingPriorityUpdate(
                Reprioritized: reprioritized,
                IsTeleport: isTeleport,
                IsVelocityReversal: isVelocityReversal,
                RegionOrSelectionChanged: regionOrSelectionChanged,
                PriorityEpoch: epoch);
        }

        DisposeCtsSafely(previousCts);
        return result;
    }

    public CancellationTokenSource CreateLinkedBatchCts(CancellationToken sessionToken)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                var canceled = new CancellationTokenSource();
                canceled.Cancel();
                return canceled;
            }

            return CancellationTokenSource.CreateLinkedTokenSource(sessionToken, _reprioritizeCts.Token);
        }
    }

    public bool ShouldEvaluateDistantEviction(bool forceMemoryPressure)
    {
        lock (_sync)
        {
            if (_disposed || !_hasState)
            {
                return false;
            }

            long epoch = Volatile.Read(ref _priorityEpoch);
            if (forceMemoryPressure)
            {
                _lastEvictionEpoch = epoch;
                _lastEvictionCameraPos = _state.Position;
                _hasLastEvictionCameraPos = true;
                return true;
            }

            if (_lastEvictionEpoch == epoch)
            {
                return false;
            }

            float hysteresisDistance = MathF.Max(_state.EffectiveRegionCellSize * 0.5f, _state.EffectiveUnloadRadius - _state.EffectiveLoadRadius);
            if (!_hasLastEvictionCameraPos
                || Vector3.DistanceSquared(_lastEvictionCameraPos, _state.Position) >= hysteresisDistance * hysteresisDistance)
            {
                _lastEvictionEpoch = epoch;
                _lastEvictionCameraPos = _state.Position;
                _hasLastEvictionCameraPos = true;
                return true;
            }

            return false;
        }
    }

    public SceneStreamingPriorityKey EvaluateMeshPriority(
        Scene3DPreviewSnapshot snapshot,
        Scene3DUniqueMesh mesh,
        bool isTemporaryRepresentation = false)
    {
        SceneStreamingCameraState state;
        bool hasState;
        SnapshotLookup lookup;
        lock (_sync)
        {
            state = _state;
            hasState = _hasState;
            lookup = GetOrBuildLookupLocked(snapshot);
        }

        bool isWalkProtected = lookup.TerrainMeshIndices.Contains(mesh.MeshIndex);
        bool isVisible = false;
        bool isSelected = false;
        bool isNearOrLookAhead = false;
        bool isActiveRegion = false;
        float bestDistSq = float.PositiveInfinity;

        Vector3 focusCenter = hasState ? state.Position : ResolveFocusCenter(snapshot);
        float loadRadiusSq = hasState ? state.EffectiveLoadRadius * state.EffectiveLoadRadius : float.PositiveInfinity;
        ComputePredictedBounds(in state, hasState, out var sweptMin, out var sweptMax);

        if (lookup.ItemIndicesByMeshIndex.TryGetValue(mesh.MeshIndex, out var itemSlots))
        {
            var items = snapshot.Items;
            for (int i = 0; i < itemSlots.Count; i++)
            {
                var item = items[itemSlots[i]];
                if (item == null)
                {
                    continue;
                }

                EvaluateItemMembership(
                    item, in state, hasState, in focusCenter, loadRadiusSq, in sweptMin, in sweptMax,
                    ref isWalkProtected, ref isVisible, ref isSelected, ref isNearOrLookAhead, ref isActiveRegion, ref bestDistSq);
            }
        }

        bool isTemporary = isTemporaryRepresentation || mesh.IsTemporaryRepresentation;
        return new SceneStreamingPriorityKey(
            isWalkProtected,
            isVisible,
            isSelected,
            isNearOrLookAhead,
            isActiveRegion,
            isTemporary,
            bestDistSq);
    }

    public SceneStreamingPriorityKey EvaluateTexturePriority(
        Scene3DPreviewSnapshot snapshot,
        Scene3DTextureRef texRef,
        bool isTemporaryRepresentation = false)
    {
        SceneStreamingCameraState state;
        bool hasState;
        SnapshotLookup lookup;
        lock (_sync)
        {
            state = _state;
            hasState = _hasState;
            lookup = GetOrBuildLookupLocked(snapshot);
        }

        bool isWalkProtected = lookup.TerrainTextureIndices.Contains(texRef.TextureIndex);
        bool isVisible = false;
        bool isSelected = false;
        bool isNearOrLookAhead = false;
        bool isActiveRegion = false;
        float bestDistSq = float.PositiveInfinity;

        Vector3 focusCenter = hasState ? state.Position : ResolveFocusCenter(snapshot);
        float loadRadiusSq = hasState ? state.EffectiveLoadRadius * state.EffectiveLoadRadius : float.PositiveInfinity;
        ComputePredictedBounds(in state, hasState, out var sweptMin, out var sweptMax);

        if (lookup.ItemIndicesByTextureIndex.TryGetValue(texRef.TextureIndex, out var itemSlots))
        {
            var items = snapshot.Items;
            for (int i = 0; i < itemSlots.Count; i++)
            {
                var item = items[itemSlots[i]];
                if (item == null)
                {
                    continue;
                }

                EvaluateItemMembership(
                    item, in state, hasState, in focusCenter, loadRadiusSq, in sweptMin, in sweptMax,
                    ref isWalkProtected, ref isVisible, ref isSelected, ref isNearOrLookAhead, ref isActiveRegion, ref bestDistSq);
            }
        }

        bool isTemporary = isTemporaryRepresentation || texRef.IsTemporaryRepresentation;
        return new SceneStreamingPriorityKey(
            isWalkProtected,
            isVisible,
            isSelected,
            isNearOrLookAhead,
            isActiveRegion,
            isTemporary,
            bestDistSq);
    }

    public GpuResidencySignals BuildMeshResidencySignals(Scene3DPreviewSnapshot snapshot, Scene3DUniqueMesh mesh) =>
        EvaluateMeshPriority(snapshot, mesh).ToResidencySignals();

    public GpuResidencySignals BuildTextureResidencySignals(Scene3DPreviewSnapshot snapshot, Scene3DTextureRef texRef) =>
        EvaluateTexturePriority(snapshot, texRef).ToResidencySignals();

    public IReadOnlyList<Scene3DShaderViewItem> OrderVisibleShaderItems(
        IReadOnlyList<Scene3DShaderViewItem>? visibleItems)
    {
        if (visibleItems == null || visibleItems.Count <= 1)
        {
            return Scene3DShaderWavePlanner.OrderVisibleShaderItems(visibleItems);
        }

        SceneStreamingCameraState state;
        bool hasState;
        lock (_sync)
        {
            state = _state;
            hasState = _hasState;
        }

        if (!hasState)
        {
            return Scene3DShaderWavePlanner.OrderVisibleShaderItems(visibleItems);
        }

        var ordered = new Scene3DShaderViewItem[visibleItems.Count];
        for (int i = 0; i < visibleItems.Count; i++)
        {
            ordered[i] = visibleItems[i];
        }

        var focusCenter = state.Position;
        var loadRadiusSq = state.EffectiveLoadRadius * state.EffectiveLoadRadius;
        ComputePredictedBounds(in state, hasState: true, out var sweptMin, out var sweptMax);

        Array.Sort(ordered, (a, b) =>
        {
            var keyA = ComputeViewItemPriority(in a, in state, in focusCenter, loadRadiusSq, in sweptMin, in sweptMax);
            var keyB = ComputeViewItemPriority(in b, in state, in focusCenter, loadRadiusSq, in sweptMin, in sweptMax);
            int cmp = SceneStreamingPriorityKey.CompareDescending(in keyA, in keyB);
            if (cmp != 0)
            {
                return cmp;
            }
            int depth = a.ViewDepth.CompareTo(b.ViewDepth);
            return depth != 0 ? depth : (a.Item?.Index ?? -1).CompareTo(b.Item?.Index ?? -1);
        });

        return ordered;
    }

    public void SortMeshIndicesByPriority(List<int> meshIndices, Scene3DPreviewSnapshot snapshot)
    {
        if (meshIndices.Count <= 1)
        {
            return;
        }

        var uniqueMeshes = snapshot.UniqueMeshes;
        var keys = new Dictionary<int, SceneStreamingPriorityKey>(meshIndices.Count);
        for (int i = 0; i < meshIndices.Count; i++)
        {
            int idx = meshIndices[i];
            if ((uint)idx < (uint)uniqueMeshes.Count && uniqueMeshes[idx] is { } um)
            {
                keys[idx] = EvaluateMeshPriority(snapshot, um);
            }
            else
            {
                keys[idx] = new SceneStreamingPriorityKey(false, false, false, false, false, false, float.PositiveInfinity);
            }
        }

        meshIndices.Sort((a, b) =>
        {
            var ka = keys[a];
            var kb = keys[b];
            int cmp = SceneStreamingPriorityKey.CompareDescending(in ka, in kb);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });
    }

    public SceneStreamingKeepSets ComputeKeepSets(
        Scene3DPreviewSnapshot snapshot,
        Func<string, string?>? resolveDiskPathByFileName = null)
    {
        SceneStreamingCameraState state;
        bool hasState;
        lock (_sync)
        {
            state = _state;
            hasState = _hasState;
        }

        var keepMeshes = new HashSet<int>();
        var keepTextures = new HashSet<int>();
        var protectedBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!hasState)
        {
            return new SceneStreamingKeepSets(keepMeshes, keepTextures, protectedBundles);
        }

        float cellSize = state.EffectiveRegionCellSize;
        float unloadRadius = state.EffectiveUnloadRadius;

        var terrainColliders = snapshot.TerrainColliders;
        for (int i = 0; i < terrainColliders.Count; i++)
        {
            var tc = terrainColliders[i];
            if (!tc.IsActive || !tc.IsEnabled)
            {
                continue;
            }
            if (state.WalkEnvelope.IsActive
                && AabbIntersects(tc.WorldMin, tc.WorldMax, state.WalkEnvelope.BoundsMin, state.WalkEnvelope.BoundsMax))
            {
                AddProtectedBundle(protectedBundles, tc.TerrainDataOriginalPath, tc.TerrainDataSourceFileName, resolveDiskPathByFileName);
            }
        }

        var items = snapshot.Items;
        var uniqueMeshes = snapshot.UniqueMeshes;
        var candidateItemIndices = new HashSet<int>();
        var spatial = Scene3DCullingAccelerator.GetOrCreate(snapshot).GetOrBuildSpatialIndex(cellSize);
        var queryScratch = new List<int>(256);

        spatial.QuerySphere(state.Position, unloadRadius, queryScratch);
        for (int i = 0; i < queryScratch.Count; i++) candidateItemIndices.Add(queryScratch[i]);

        queryScratch.Clear();
        Vector3 sweptOrigin = state.WalkEnvelope.IsActive ? state.WalkEnvelope.Origin : state.Position;
        Vector3 sweptVelocity = state.WalkEnvelope.IsActive ? state.WalkEnvelope.Velocity : state.Velocity;
        float sweptLookAhead = state.WalkEnvelope.IsActive
            ? MathF.Max(state.EffectiveLookAheadSeconds, state.WalkEnvelope.LookAheadSeconds)
            : state.EffectiveLookAheadSeconds;
        float sweptRadius = state.WalkEnvelope.IsActive ? MathF.Max(1f, state.WalkEnvelope.CoreRadius) : 8f;
        spatial.QuerySweptEnvelope(sweptOrigin, sweptVelocity, sweptLookAhead, sweptRadius, sweptRadius, queryScratch);
        for (int i = 0; i < queryScratch.Count; i++) candidateItemIndices.Add(queryScratch[i]);

        if (state.WalkEnvelope.IsActive)
        {
            queryScratch.Clear();
            spatial.QueryBox(state.WalkEnvelope.BoundsMin, state.WalkEnvelope.BoundsMax, queryScratch);
            for (int i = 0; i < queryScratch.Count; i++) candidateItemIndices.Add(queryScratch[i]);
        }

        if (state.SelectedItemIndices is { Count: > 0 } selected)
        {
            foreach (int itemIdx in selected)
            {
                if ((uint)itemIdx < (uint)items.Count)
                {
                    candidateItemIndices.Add(itemIdx);
                }
            }
        }

        if (state.Frustum is { } frustum)
        {
            foreach (var regionKey in spatial.EnumerateRegions())
            {
                if (!spatial.GetRegionBounds(regionKey, out var regMin, out var regMax, out int regionItemCount)
                    || regionItemCount <= 0
                    || !frustum.IntersectsAabb(regMin, regMax))
                {
                    continue;
                }

                queryScratch.Clear();
                spatial.GetRegionItems(regionKey, queryScratch);
                for (int i = 0; i < queryScratch.Count; i++)
                {
                    int itemIdx = queryScratch[i];
                    if ((uint)itemIdx < (uint)items.Count
                        && items[itemIdx] is { IsCollider: false } visItem
                        && frustum.IntersectsAabb(visItem.WorldMin, visItem.WorldMax))
                    {
                        candidateItemIndices.Add(itemIdx);
                    }
                }
            }
        }

        foreach (int itemIdx in candidateItemIndices)
        {
            if ((uint)itemIdx >= (uint)items.Count)
            {
                continue;
            }
            var item = items[itemIdx];
            if (item == null)
            {
                continue;
            }

            bool isWalkProtected = (item.IsCollider || !string.IsNullOrEmpty(item.TerrainDataId))
                && state.WalkEnvelope.IsActive
                && AabbIntersects(item.WorldMin, item.WorldMax, state.WalkEnvelope.BoundsMin, state.WalkEnvelope.BoundsMax);

            if (item.MeshIndex >= 0)
            {
                keepMeshes.Add(item.MeshIndex);
                if (isWalkProtected && (uint)item.MeshIndex < (uint)uniqueMeshes.Count)
                {
                    var um = uniqueMeshes[item.MeshIndex];
                    AddProtectedBundle(protectedBundles, um.MeshOriginalPath, um.MeshSourceFileName, resolveDiskPathByFileName);
                }
            }

            if (item.TextureIndex >= 0) keepTextures.Add(item.TextureIndex);
            if (item.NormalTextureIndex >= 0) keepTextures.Add(item.NormalTextureIndex);
            if (item.MaskTextureIndex >= 0) keepTextures.Add(item.MaskTextureIndex);
            if (item.EmissionTextureIndex >= 0) keepTextures.Add(item.EmissionTextureIndex);
            if (item.HdrpLit is { } lit)
            {
                foreach (var map in lit.Maps)
                {
                    if (map.TextureIndex >= 0)
                    {
                        keepTextures.Add(map.TextureIndex);
                    }
                }
            }

            if (isWalkProtected && !string.IsNullOrWhiteSpace(item.SourceFileName))
            {
                AddProtectedBundle(protectedBundles, null, item.SourceFileName, resolveDiskPathByFileName);
            }
        }

        return new SceneStreamingKeepSets(keepMeshes, keepTextures, protectedBundles);
    }

    public static bool AabbIntersects(in Vector3 minA, in Vector3 maxA, in Vector3 minB, in Vector3 maxB) =>
        minA.X <= maxB.X && maxA.X >= minB.X
        && minA.Y <= maxB.Y && maxA.Y >= minB.Y
        && minA.Z <= maxB.Z && maxA.Z >= minB.Z;

    public static float ComputeDistanceSqToAabb(in Vector3 point, in Vector3 min, in Vector3 max)
    {
        float cx = Math.Clamp(point.X, min.X, max.X);
        float cy = Math.Clamp(point.Y, min.Y, max.Y);
        float cz = Math.Clamp(point.Z, min.Z, max.Z);
        float dx = point.X - cx;
        float dy = point.Y - cy;
        float dz = point.Z - cz;
        float distSq = dx * dx + dy * dy + dz * dz;
        return float.IsFinite(distSq) ? distSq : float.PositiveInfinity;
    }

    private SnapshotLookup GetOrBuildLookupLocked(Scene3DPreviewSnapshot snapshot)
    {
        if (_cachedLookup != null && ReferenceEquals(_cachedLookup.Snapshot, snapshot))
        {
            return _cachedLookup;
        }

        _cachedLookup = new SnapshotLookup(snapshot);
        return _cachedLookup;
    }

    private static SceneStreamingPriorityKey ComputeViewItemPriority(
        in Scene3DShaderViewItem viewItem,
        in SceneStreamingCameraState state,
        in Vector3 focusCenter,
        float loadRadiusSq,
        in Vector3 sweptMin,
        in Vector3 sweptMax)
    {
        var item = viewItem.Item;
        if (item == null)
        {
            return new SceneStreamingPriorityKey(false, false, false, false, false, false, float.PositiveInfinity);
        }

        bool isWalkProtected = !string.IsNullOrEmpty(item.TerrainDataId)
            || (state.WalkEnvelope.IsActive
                && AabbIntersects(item.WorldMin, item.WorldMax, state.WalkEnvelope.BoundsMin, state.WalkEnvelope.BoundsMax));
        bool isVisible = !viewItem.IsShadowOnlyCapture && item.IsActive && !item.IsCollider;
        bool isSelected = state.SelectedItemIndices != null && state.SelectedItemIndices.Contains(item.Index);
        float distSq = ComputeDistanceSqToAabb(in focusCenter, item.WorldMin, item.WorldMax);
        bool isNearOrLookAhead = distSq <= loadRadiusSq || AabbIntersects(item.WorldMin, item.WorldMax, sweptMin, sweptMax);
        bool isActiveRegion = isNearOrLookAhead || isVisible;
        bool isTemporary = item.IsTemporaryRepresentation;
        return new SceneStreamingPriorityKey(isWalkProtected, isVisible, isSelected, isNearOrLookAhead, isActiveRegion, isTemporary, distSq);
    }

    private static void EvaluateItemMembership(
        Scene3DRenderItem item,
        in SceneStreamingCameraState state,
        bool hasState,
        in Vector3 focusCenter,
        float loadRadiusSq,
        in Vector3 sweptMin,
        in Vector3 sweptMax,
        ref bool isWalkProtected,
        ref bool isVisible,
        ref bool isSelected,
        ref bool isNearOrLookAhead,
        ref bool isActiveRegion,
        ref float bestDistSq)
    {
        float distSq = ComputeDistanceSqToAabb(in focusCenter, item.WorldMin, item.WorldMax);
        if (distSq < bestDistSq)
        {
            bestDistSq = distSq;
        }

        if (item.IsActive && !item.IsCollider)
        {
            if (hasState && state.Frustum is { } frustum)
            {
                if (frustum.IntersectsAabb(item.WorldMin, item.WorldMax))
                {
                    isVisible = true;
                }
            }
            else
            {
                isVisible = true;
            }
        }

        if (hasState)
        {
            if (state.SelectedItemIndices != null && state.SelectedItemIndices.Contains(item.Index))
            {
                isSelected = true;
            }

            if (state.WalkEnvelope.IsActive
                && (item.IsCollider || !string.IsNullOrEmpty(item.TerrainDataId))
                && AabbIntersects(item.WorldMin, item.WorldMax, state.WalkEnvelope.BoundsMin, state.WalkEnvelope.BoundsMax))
            {
                isWalkProtected = true;
            }

            if (distSq <= loadRadiusSq || AabbIntersects(item.WorldMin, item.WorldMax, sweptMin, sweptMax))
            {
                isNearOrLookAhead = true;
                isActiveRegion = true;
            }
            else if (isVisible || isSelected)
            {
                isActiveRegion = true;
            }
        }
        else if (isVisible)
        {
            isActiveRegion = true;
        }
    }

    private static void ComputePredictedBounds(
        in SceneStreamingCameraState state,
        bool hasState,
        out Vector3 min,
        out Vector3 max)
    {
        if (!hasState)
        {
            min = new Vector3(float.PositiveInfinity);
            max = new Vector3(float.NegativeInfinity);
            return;
        }

        Vector3 origin = state.WalkEnvelope.IsActive && IsFiniteVector(state.WalkEnvelope.Origin)
            ? state.WalkEnvelope.Origin
            : state.Position;
        Vector3 velocity = state.WalkEnvelope.IsActive && IsFiniteVector(state.WalkEnvelope.Velocity)
            ? state.WalkEnvelope.Velocity
            : state.Velocity;
        if (!IsFiniteVector(origin))
        {
            min = new Vector3(float.PositiveInfinity);
            max = new Vector3(float.NegativeInfinity);
            return;
        }
        if (!IsFiniteVector(velocity))
        {
            velocity = Vector3.Zero;
        }

        float lookAhead = state.WalkEnvelope.IsActive
            ? MathF.Max(state.EffectiveLookAheadSeconds, float.IsFinite(state.WalkEnvelope.LookAheadSeconds) ? MathF.Max(0f, state.WalkEnvelope.LookAheadSeconds) : 0f)
            : state.EffectiveLookAheadSeconds;
        Vector3 predicted = origin + velocity * lookAhead;
        if (!IsFiniteVector(predicted))
        {
            predicted = origin;
        }
        float coreRadius = state.WalkEnvelope.IsActive && float.IsFinite(state.WalkEnvelope.CoreRadius)
            ? MathF.Max(1f, state.WalkEnvelope.CoreRadius)
            : 8f;
        Vector3 pad = new(coreRadius);

        min = Vector3.Min(origin, predicted) - pad;
        max = Vector3.Max(origin, predicted) + pad;
        if (state.WalkEnvelope.IsActive && IsFiniteVector(state.WalkEnvelope.BoundsMin) && IsFiniteVector(state.WalkEnvelope.BoundsMax))
        {
            min = Vector3.Min(min, state.WalkEnvelope.BoundsMin);
            max = Vector3.Max(max, state.WalkEnvelope.BoundsMax);
        }
    }

    private static bool IsFiniteVector(in Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static long QuantizeRegionCoord(float value, double invCellSize)
    {
        if (!float.IsFinite(value))
        {
            return 0L;
        }
        double scaled = Math.Floor(value * invCellSize);
        if (!double.IsFinite(scaled))
        {
            return 0L;
        }
        if (scaled <= long.MinValue) return long.MinValue;
        if (scaled >= long.MaxValue) return long.MaxValue;
        return (long)scaled;
    }

    private static bool HasRegionChanged(in Vector3 a, in Vector3 b, float cellSize)
    {
        if (!IsFiniteVector(a) || !IsFiniteVector(b) || !float.IsFinite(cellSize) || cellSize <= 0f)
        {
            return false;
        }
        double inv = 1.0 / cellSize;
        return QuantizeRegionCoord(a.X, inv) != QuantizeRegionCoord(b.X, inv)
            || QuantizeRegionCoord(a.Z, inv) != QuantizeRegionCoord(b.Z, inv);
    }

    private static bool AreSelectionSetsEqual(IReadOnlySet<int>? a, IReadOnlySet<int>? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB)
        {
            return false;
        }
        if (countA == 0)
        {
            return true;
        }
        foreach (int id in a!)
        {
            if (!b!.Contains(id))
            {
                return false;
            }
        }
        return true;
    }

    private static void AddProtectedBundle(
        HashSet<string> target,
        string? originalPath,
        string? sourceFileName,
        Func<string, string?>? resolveDiskPathByFileName)
    {
        if (!string.IsNullOrWhiteSpace(originalPath) && File.Exists(originalPath))
        {
            target.Add(originalPath);
            return;
        }

        if (!string.IsNullOrWhiteSpace(sourceFileName) && resolveDiskPathByFileName != null)
        {
            var resolved = resolveDiskPathByFileName(sourceFileName);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                target.Add(resolved);
            }
        }
    }

    private static Vector3 ResolveFocusCenter(Scene3DPreviewSnapshot snapshot)
    {
        var min = snapshot.FocusBoundsMin;
        var max = snapshot.FocusBoundsMax;
        if (min == max)
        {
            min = snapshot.BoundsMin;
            max = snapshot.BoundsMax;
        }
        return (min + max) * 0.5f;
    }

    private CancellationTokenSource SwapReprioritizeCtsLocked()
    {
        var previous = _reprioritizeCts;
        _reprioritizeCts = new CancellationTokenSource();
        return previous;
    }

    private static void DisposeCtsSafely(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    public void Dispose()
    {
        CancellationTokenSource? toDispose;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _cachedLookup = null;
            toDispose = _reprioritizeCts;
        }
        DisposeCtsSafely(toDispose);
    }
}
