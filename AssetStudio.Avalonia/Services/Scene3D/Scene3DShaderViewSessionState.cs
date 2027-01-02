#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;

internal readonly record struct Scene3DShaderQuiescenceMetrics(
    bool IsRafActive,
    bool IsPrepRunning,
    bool IsEnvironmentLoading,
    bool IsSuspendedForHiddenTab)
{
    public bool IsQuiescent =>
        !IsRafActive
        && !IsPrepRunning
        && !IsEnvironmentLoading;
}

internal sealed class Scene3DShaderViewSessionState : IDisposable
{
    public const int ViewIntervalMs = 16;
    public const int StreamingRedrawIntervalMs = 150;
    public const int MaterialUploadBatchSize = 16;
    public const int MeshUploadBatchSize = 32;
    public const int MaxInFlightMaterialBatches = 4;
    public const int PrepWaveLimit = 24;
    public const int MeshWaveLimit = 96;
    public const int MaxMultiSliceSourceMeshesPerWave = 6;
    public const int WaveSoftSliceBudget = 512;
    public const int StatusThrottleMs = 250;
    public const int AnimatedIdleIntervalMs = 33;
    public const int MaxSilentSharedBusyFrames = 8;
    public const long DefaultPendingFastMeshSoftBudgetBytes = 64L * 1024 * 1024;
    public const long MaxPendingFastMeshBytes = DefaultPendingFastMeshSoftBudgetBytes;
    public const long WaveLohTrimAllocationIntervalBytes = 512L * 1024 * 1024;

    private readonly object _executionTokenLock = new();
    private ExecutionContextToken _activeExecutionToken = ExecutionContextToken.Empty;
    private volatile bool _isSuspendedForHiddenTab;
    private volatile bool _environmentLoading;
    private int _disposed;

    public bool IsSuspendedForHiddenTab
    {
        get => _isSuspendedForHiddenTab;
        set => _isSuspendedForHiddenTab = value;
    }

    public bool EnvironmentLoading
    {
        get => _environmentLoading;
        set => _environmentLoading = value;
    }

    public ExecutionContextToken ActiveExecutionToken
    {
        get
        {
            lock (_executionTokenLock)
            {
                return _activeExecutionToken;
            }
        }
        set
        {
            lock (_executionTokenLock)
            {
                _activeExecutionToken = value;
            }
        }
    }

    public Scene3DShaderQuiescenceMetrics CaptureQuiescenceMetrics()
    {
        var rafActive = RafActive || Volatile.Read(ref ScheduledRafGeneration) != 0;
        var envLoading = _environmentLoading || DeferredLightmapLoading;
        return new Scene3DShaderQuiescenceMetrics(
            IsRafActive: rafActive,
            IsPrepRunning: Preparing,
            IsEnvironmentLoading: envLoading,
            IsSuspendedForHiddenTab: _isSuspendedForHiddenTab);
    }

    public Scene3DShaderTransitionGate TransitionGate { get; } = new();
    public Scene3DShaderResizeDebouncer ResizeDebouncer { get; } = new();
    public long EvictionRevision { get; set; }
    public Stopwatch Clock { get; } = new();

    public bool DeferShaderViewStartDuringSceneLoad { get; set; }
    public Scene3DPreviewSnapshot? PendingTransitionSnapshot { get; set; }
    public int PendingTransitionGeneration { get; set; }
    public Scene3DShaderViewWorker? Worker { get; set; }
    public Scene3DShaderAssetSession? AssetSession { get; set; }

    public bool RafActive { get; set; }
    public long ScheduledRafGeneration;
    public long RafGeneration { get; set; }
    public int PresentedGeneration { get; set; }
    public long LatestD3D11PresentSeq;
    public long LatestVulkanPresentSeq;
    public bool DeferredPresentRetry { get; set; }
    internal (int Generation, long CoveredThrough, ulong CompletedBatch)? VulkanReadbackRecovery { get; set; }

    private readonly object _prepCtsLock = new();
    public CancellationTokenSource? PrepCts;
    public Scene3DPreviewSnapshot? Snapshot { get; set; }

    private volatile SceneMaterialVariants _variants = new();
    public SceneMaterialVariants Variants
    {
        get => _variants;
        private set => _variants = value;
    }

    public void ResetVariants(bool preserveKeyCursor = false)
    {
        Variants = preserveKeyCursor
            ? new SceneMaterialVariants(Variants.CurrentKey)
            : new SceneMaterialVariants();
    }
    public Dictionary<int, Scene3DShaderAssetState> MaterialStates { get; } = new();
    public HashSet<int> AnimatedMaterials { get; } = new();
    public HashSet<int> MaterialsRequiringFullMesh { get; } = new();

    public SceneMaterialRevisions LiveMaterials { get; } = new();
    public HashSet<int> ReadyLiveOverrideMaterials { get; } = new();

    public Dictionary<int, Scene3DShaderMeshTier> MeshTiers { get; } = new();
    public HashSet<int> DispatchedFastMeshIndices { get; } = new();
    public ConcurrentDictionary<int, byte> FastUploadedMeshIndices { get; } = new();
    public SemaphoreSlim FastMeshConvertGate { get; } = new(
        Math.Max(2, Math.Min(4, Environment.ProcessorCount)),
        Math.Max(2, Math.Min(4, Environment.ProcessorCount)));
    public Dictionary<int, SceneDynamicMeshUploader.Upload> DynamicMeshes { get; } = new();
    public HashSet<int> UploadedSessionMeshKeys { get; } = new();
    public HashSet<int> UploadedAnimatedMeshKeys { get; } = new();
    public ConcurrentDictionary<(string Key, string Reason), byte> LoggedWarnings { get; } = new();

    public object StreamCacheLock { get; } = new();
    private volatile Scene3DStreamTextureUsageMap? _streamUsageMap;
    public Scene3DStreamTextureUsageMap? StreamUsageMap
    {
        get => _streamUsageMap;
        set => _streamUsageMap = value;
    }

    public ConcurrentDictionary<int, Scene3DFallbackTextureMetadata> FallbackTextureMeta { get; } = new();
    public HashSet<int> EditTextureRequests { get; } = new();
    private volatile bool _shaderEnabledFlag;
    public bool ShaderEnabledFlag
    {
        get => _shaderEnabledFlag;
        set => _shaderEnabledFlag = value;
    }

    public Dictionary<int, Scene3DMeshGeometryPayload> PendingFastMeshes { get; } = new();
    public HashSet<int> DeferredPendingFastMeshIndices { get; } = new();
    public long PendingFastMeshBytes;
    private long _pendingFastMeshSoftBudgetBytes = ResolveDynamicPendingFastMeshSoftBudgetBytes();
    public long PendingFastMeshSoftBudgetBytes
    {
        get => Math.Max(1L, Volatile.Read(ref _pendingFastMeshSoftBudgetBytes));
        set => Volatile.Write(ref _pendingFastMeshSoftBudgetBytes, Math.Max(1L, value));
    }
    public bool IsPendingFastMeshUnderPressure => Interlocked.Read(ref PendingFastMeshBytes) >= PendingFastMeshSoftBudgetBytes;
    public int FallbackTextureSeq;

    public static long ResolveDynamicPendingFastMeshSoftBudgetBytes()
    {
        try
        {
            long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (available > 0)
            {
                long eighth = available / 8L;
                return Math.Max(DefaultPendingFastMeshSoftBudgetBytes, eighth);
            }
        }
        catch
        {
        }
        return DefaultPendingFastMeshSoftBudgetBytes;
    }

    public FrozenDictionary<int, Scene3DLightmapEntry> Lightmaps { get; set; } = FrozenDictionary<int, Scene3DLightmapEntry>.Empty;
    public HashSet<int> LoadedLightmapIndices { get; } = new();
    public HashSet<int> FailedLightmapIndices { get; } = new();
    public List<Scene3DLightmapEntry>? DeferredInactiveLightmaps { get; set; }
    public bool DeferredLightmapLoading { get; set; }
    public bool EnvironmentLoadCompleted { get; set; }
    public Scene3DReflectionProbeBounds[] ReflectionProbeBounds { get; set; } = Array.Empty<Scene3DReflectionProbeBounds>();
    public bool HasSkybox { get; set; }

    public Scene3DShaderDrawStateSnapshot DrawStateSnapshot { get; set; } = Scene3DShaderDrawStateSnapshot.Empty;
    private volatile Scene3DShaderItemDenseCache? _itemDenseCache;
    public Scene3DShaderItemDenseCache? ItemDenseCache
    {
        get => _itemDenseCache;
        set => _itemDenseCache = value;
    }
    public List<Scene3DShaderDraw>? DrawsPool;
    public bool DrawStateDirty { get; set; } = true;
    public int ConsecutiveSharedBusyCount { get; set; }
    public int ConsecutivePresentBusyCount { get; set; }
    public long NextPresentToken;
    public long ActivePresentToken;
    public bool HasDeferredRenderBehindPresent { get; set; }
    public bool HasUnconvergedTemporalState { get; set; }
    public long LastWaveLohTrimAllocatedBytes;
    public int IdleCompactedGeneration { get; set; } = -1;
    public bool Preparing { get; set; }
    public bool DeviceFailed { get; set; }
    public bool AssetsChanged { get; set; }
    public bool HasMoreToPrepare { get; set; }
    public Lazy<IReadOnlyList<Scene3DRenderItem>>? PreparationOrder { get; set; }
    public ImmutableSortedSet<int>.Builder UrgentFullMeshUpgrades { get; } = ImmutableSortedSet.CreateBuilder<int>();
    public Scene3DShaderMaterialMeshIndex? MaterialMeshIndex { get; set; }
    public int NextPrepItem { get; set; }
    public bool? PrepUses2DRenderer { get; set; }
    public string? PrepEffectivePipelineSignature { get; set; }
    public Scene3DCameraInfo? LastActiveCamera { get; set; }
    public bool? PrepShowInactive { get; set; }
    public bool HasAnimatedVisibleDraws { get; set; }
    public bool HasRenderedUnifiedFrame { get; set; }
    public bool NeedsFrameRefresh { get; set; }
    public bool PendingOccluderDirtyFromWave { get; set; }
    public bool WorkerCreatedWithSharedPresent { get; set; }
    public bool WorkerUsesVulkanZeroCopy { get; set; }
    public ShaderPreviewBackendKind? WorkerBackendKind { get; set; }
    public long? WorkerAdapterLuid { get; set; }
    private int _generation;
    public int Generation
    {
        get => Volatile.Read(ref _generation);
        set => Volatile.Write(ref _generation, value);
    }

    public bool AcceptsWave(int generation, Scene3DPreviewSnapshot snapshot, CancellationToken token) =>
        generation == Generation
        && !token.IsCancellationRequested
        && !_isSuspendedForHiddenTab
        && ReferenceEquals(Snapshot, snapshot);
    public long RenderSequence { get; set; }
    public long LastAppliedRenderSequence { get; set; }
    public long LastCapturedDirtyVersion { get; set; } = -1;
    public int LastCapturedOverrideVersion { get; set; }
    public Matrix4x4 LastCapturedView { get; set; }
    public Matrix4x4 LastCapturedProj { get; set; }
    public int LastCapturedWidth { get; set; }
    public int LastCapturedHeight { get; set; }
    public bool LastCapturedGpuOcclusion { get; set; }
    public long LastAnimatedRenderTimestamp { get; set; }
    public long LastStreamingRenderTimestamp { get; set; }
    public long LastStatusUpdateTimestamp { get; set; }
    public int LastRenderedSignature;
    public int LastRenderedCount { get; set; }
    public int LastRealDrawCount { get; set; }
    public int LastFallbackDrawCount { get; set; }
    internal SceneShaderRoutes Routes { get; private set; } = new();
    public Scene3DDisplayMode LastDisplayMode { get; set; } = Scene3DDisplayMode.LitPbr;

    public bool IsRafScheduled =>
        RafActive
        && RafGeneration > 0
        && ScheduledRafGeneration == RafGeneration;

    public CancellationTokenSource? ReplacePrepCts(CancellationTokenSource? next)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? rejected = null;
        lock (_prepCtsLock)
        {
            previous = PrepCts;
            if (Volatile.Read(ref _disposed) != 0)
            {
                PrepCts = null;
                rejected = next;
            }
            else
            {
                PrepCts = next;
            }
        }

        CancelAndDisposeCtsQuietly(previous);
        if (rejected != null)
        {
            CancelAndDisposeCtsQuietly(rejected);
            return null;
        }

        return next;
    }

    public CancellationToken GetOrCreatePrepToken()
    {
        lock (_prepCtsLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new CancellationToken(canceled: true);
            }

            PrepCts ??= new CancellationTokenSource();
            return PrepCts.Token;
        }
    }

    public CancellationToken ResetPrepToken()
    {
        CancellationTokenSource? previous;
        CancellationToken token;
        lock (_prepCtsLock)
        {
            previous = PrepCts;
            if (Volatile.Read(ref _disposed) != 0)
            {
                PrepCts = null;
                token = new CancellationToken(canceled: true);
            }
            else
            {
                var next = new CancellationTokenSource();
                PrepCts = next;
                token = next.Token;
            }
        }

        CancelAndDisposeCtsQuietly(previous);
        return token;
    }

    private static void CancelAndDisposeCtsQuietly(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        try { cts.Dispose(); } catch (ObjectDisposedException) { }
    }

    public static Scene3DStreamTextureUsageMap BuildStreamTextureUsageMap(Scene3DPreviewSnapshot snapshot)
    {
        var srgb = new HashSet<int>();
        var linear = new HashSet<int>();
        var baseMaps = new HashSet<int>();
        var directTextures = snapshot.DirectTexturesByIndex;
        // Fallback PBR always shades in Linear HDR regardless of the Unity project color space,
        // so sRGB albedo/emission sampling is governed by the texture's authored m_ColorSpace.
        bool UseSrgbSlot(int textureIndex, bool slotRequestsSrgb)
        {
            if (!slotRequestsSrgb)
            {
                return false;
            }
            if (directTextures != null && directTextures.TryGetValue(textureIndex, out var tex) && tex != null)
            {
                return tex.m_ColorSpace == 1;
            }
            return true;
        }

        var items = snapshot.Items;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null) continue;
            if (item.TextureIndex >= 0)
            {
                baseMaps.Add(item.TextureIndex);
                (UseSrgbSlot(item.TextureIndex, slotRequestsSrgb: true) ? srgb : linear).Add(item.TextureIndex);
            }
            if (item.EmissionTextureIndex >= 0)
            {
                (UseSrgbSlot(item.EmissionTextureIndex, slotRequestsSrgb: true) ? srgb : linear).Add(item.EmissionTextureIndex);
            }
            if (item.DetailAlbedoTextureIndex >= 0)
            {
                (UseSrgbSlot(item.DetailAlbedoTextureIndex, slotRequestsSrgb: true) ? srgb : linear).Add(item.DetailAlbedoTextureIndex);
            }
            if (item.DetailNormalTextureIndex >= 0) linear.Add(item.DetailNormalTextureIndex);
            if (item.HeightTextureIndex >= 0) linear.Add(item.HeightTextureIndex);
            if (item.NormalTextureIndex >= 0)
            {
                linear.Add(item.NormalTextureIndex);
            }
            if (item.MaskTextureIndex >= 0)
            {
                linear.Add(item.MaskTextureIndex);
            }
            if (item.HdrpLit is { } lit)
            {
                foreach (var map in lit.Maps)
                {
                    if (map.TextureIndex < 0) continue;
                    bool isSrgb = UseSrgbSlot(map.TextureIndex, map.Srgb);
                    (isSrgb ? srgb : linear).Add(map.TextureIndex);
                    if (map.Srgb) baseMaps.Add(map.TextureIndex);
                }
            }
        }

        var preserveAlpha = new HashSet<int>();
        foreach (var texture in snapshot.UniqueTextures)
            if (texture.PreserveAlpha) preserveAlpha.Add(texture.TextureIndex);
        return new Scene3DStreamTextureUsageMap(snapshot, srgb, linear, baseMaps, preserveAlpha);
    }

    public Scene3DStreamTextureUsageMap EnsureStreamCacheBoundToSnapshot(Scene3DPreviewSnapshot snapshot)
    {
        var existing = _streamUsageMap;
        if (existing != null && ReferenceEquals(existing.Snapshot, snapshot))
        {
            return existing;
        }

        lock (StreamCacheLock)
        {
            existing = _streamUsageMap;
            if (existing != null && ReferenceEquals(existing.Snapshot, snapshot))
            {
                return existing;
            }

            var built = BuildStreamTextureUsageMap(snapshot);
            PendingFastMeshes.Clear();
            DeferredPendingFastMeshIndices.Clear();
            PendingFastMeshBytes = 0;
            _streamUsageMap = built;
            return built;
        }
    }

    public bool TryFilterAndStageStreamedMeshBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch,
        bool workerReadyForSnapshot,
        out List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> toUpload)
    {
        toUpload = new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(0);
        if (snapshot == null || batch == null || batch.Count == 0)
        {
            return false;
        }

        EnsureStreamCacheBoundToSnapshot(snapshot);
        if (!ShaderEnabledFlag)
        {
            return false;
        }

        toUpload = new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(batch.Count);
        for (int i = 0; i < batch.Count; i++)
        {
            var entry = batch[i];
            if (entry.MeshIndex >= 0 && entry.Payload != null && entry.Payload.IsValid)
            {
                toUpload.Add(entry);
            }
        }

        if (toUpload.Count == 0)
        {
            return false;
        }

        if (!workerReadyForSnapshot)
        {
            StagePendingFastMeshes(snapshot, toUpload);
        }

        return true;
    }

    public void StagePendingFastMeshes(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> entries)
    {
        long softBudget = PendingFastMeshSoftBudgetBytes;
        lock (StreamCacheLock)
        {
            if (!ReferenceEquals(_streamUsageMap?.Snapshot, snapshot))
            {
                return;
            }

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (PendingFastMeshes.ContainsKey(entry.MeshIndex))
                {
                    DeferredPendingFastMeshIndices.Remove(entry.MeshIndex);
                    continue;
                }

                long bytes = Math.Max(0L, entry.Payload.EstimatedCpuBytes);
                bool allowImmediateStage = PendingFastMeshes.Count == 0
                    || PendingFastMeshBytes + bytes <= softBudget;
                if (allowImmediateStage)
                {
                    PendingFastMeshes[entry.MeshIndex] = entry.Payload;
                    PendingFastMeshBytes += bytes;
                    DeferredPendingFastMeshIndices.Remove(entry.MeshIndex);
                }
                else
                {
                    DeferredPendingFastMeshIndices.Add(entry.MeshIndex);
                }
            }
        }
    }

    public int[] DrainDeferredPendingFastMeshIndices(Scene3DPreviewSnapshot snapshot)
    {
        lock (StreamCacheLock)
        {
            if (!ReferenceEquals(_streamUsageMap?.Snapshot, snapshot) || DeferredPendingFastMeshIndices.Count == 0)
            {
                return Array.Empty<int>();
            }

            var drained = new int[DeferredPendingFastMeshIndices.Count];
            DeferredPendingFastMeshIndices.CopyTo(drained);
            DeferredPendingFastMeshIndices.Clear();
            return drained;
        }
    }

    public bool TryGetPendingFastMesh(Scene3DPreviewSnapshot snapshot, int meshIndex, out Scene3DMeshGeometryPayload? payload)
    {
        lock (StreamCacheLock)
        {
            if (ReferenceEquals(_streamUsageMap?.Snapshot, snapshot)
                && PendingFastMeshes.TryGetValue(meshIndex, out payload))
            {
                return true;
            }
        }

        payload = null;
        return false;
    }

    public void RemovePendingFastMesh(Scene3DPreviewSnapshot snapshot, int meshIndex)
    {
        bool notifyDrained = false;
        long softBudget = PendingFastMeshSoftBudgetBytes;
        lock (StreamCacheLock)
        {
            if (ReferenceEquals(_streamUsageMap?.Snapshot, snapshot)
                && PendingFastMeshes.Remove(meshIndex, out var removedPayload))
            {
                PendingFastMeshBytes = Math.Max(0L, PendingFastMeshBytes - removedPayload.EstimatedCpuBytes);
                notifyDrained = PendingFastMeshes.Count == 0 || PendingFastMeshBytes < softBudget;
            }
        }
        if (notifyDrained)
        {
            Scene3DStreamingSceneAssembler.NotifyUploadQueueDrained();
        }
    }

    public void RemovePendingFastMeshes(
        Scene3DPreviewSnapshot? snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> entries)
    {
        if (snapshot == null || entries.Count == 0)
        {
            return;
        }

        bool notifyDrained = false;
        long softBudget = PendingFastMeshSoftBudgetBytes;
        lock (StreamCacheLock)
        {
            if (!ReferenceEquals(_streamUsageMap?.Snapshot, snapshot) || PendingFastMeshes.Count == 0)
            {
                return;
            }

            for (int i = 0; i < entries.Count; i++)
            {
                if (PendingFastMeshes.Remove(entries[i].MeshIndex, out var removedPayload))
                {
                    PendingFastMeshBytes = Math.Max(0L, PendingFastMeshBytes - removedPayload.EstimatedCpuBytes);
                }
            }
            notifyDrained = PendingFastMeshes.Count == 0 || PendingFastMeshBytes < softBudget;
        }
        if (notifyDrained)
        {
            Scene3DStreamingSceneAssembler.NotifyUploadQueueDrained();
        }
    }

    public List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> SnapshotPendingFastMeshes(Scene3DPreviewSnapshot snapshot)
    {
        lock (StreamCacheLock)
        {
            if (!ReferenceEquals(_streamUsageMap?.Snapshot, snapshot) || PendingFastMeshes.Count == 0)
            {
                return new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(0);
            }

            var list = new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(PendingFastMeshes.Count);
            foreach (var kvp in PendingFastMeshes)
            {
                list.Add((kvp.Key, kvp.Value));
            }
            return list;
        }
    }

    public void ClearSceneState(bool clearStreamCaches = true)
    {
        Snapshot = null;
        Variants = new SceneMaterialVariants();
        MaterialStates.Clear();
        AnimatedMaterials.Clear();
        MaterialsRequiringFullMesh.Clear();
        LiveMaterials.Clear();
        ReadyLiveOverrideMaterials.Clear();
        MeshTiers.Clear();
        DispatchedFastMeshIndices.Clear();
        FastUploadedMeshIndices.Clear();
        foreach (var upload in DynamicMeshes.Values) upload.Retire();
        DynamicMeshes.Clear();
        UploadedSessionMeshKeys.Clear();
        UploadedAnimatedMeshKeys.Clear();
        LoggedWarnings.Clear();
        Lightmaps = FrozenDictionary<int, Scene3DLightmapEntry>.Empty;
        LoadedLightmapIndices.Clear();
        FailedLightmapIndices.Clear();
        DeferredInactiveLightmaps = null;
        DeferredLightmapLoading = false;
        _environmentLoading = false;
        EnvironmentLoadCompleted = false;
        ReflectionProbeBounds = Array.Empty<Scene3DReflectionProbeBounds>();
        HasSkybox = false;
        FallbackTextureMeta.Clear();
        EditTextureRequests.Clear();
        Volatile.Write(ref FallbackTextureSeq, 0);

        if (clearStreamCaches)
        {
            lock (StreamCacheLock)
            {
                _streamUsageMap = null;
                PendingFastMeshes.Clear();
                DeferredPendingFastMeshIndices.Clear();
                PendingFastMeshBytes = 0;
            }
            EvictionRevision = 0;
        }

        DrawStateSnapshot = Scene3DShaderDrawStateSnapshot.Empty;
        _itemDenseCache = null;
        Interlocked.Exchange(ref DrawsPool, null);
        DrawStateDirty = true;
        ConsecutiveSharedBusyCount = 0;
        ConsecutivePresentBusyCount = 0;
        Volatile.Write(ref ActivePresentToken, 0L);
        HasDeferredRenderBehindPresent = false;
        HasUnconvergedTemporalState = false;
        Preparing = false;
        AssetsChanged = false;
        HasMoreToPrepare = false;
        PreparationOrder = null;
        UrgentFullMeshUpgrades.Clear();
        MaterialMeshIndex = null;
        NextPrepItem = 0;
        PrepUses2DRenderer = null;
        PrepEffectivePipelineSignature = null;
        LastActiveCamera = null;
        PrepShowInactive = null;
        HasAnimatedVisibleDraws = false;
        HasRenderedUnifiedFrame = false;
        NeedsFrameRefresh = false;
        PendingOccluderDirtyFromWave = false;
        RenderSequence = 0;
        LastAppliedRenderSequence = 0;
        VulkanReadbackRecovery = null;
        LastCapturedDirtyVersion = -1;
        LastCapturedOverrideVersion = 0;
        LastCapturedView = default;
        LastCapturedProj = default;
        LastCapturedWidth = 0;
        LastCapturedHeight = 0;
        LastCapturedGpuOcclusion = false;
        ResizeDebouncer.Reset();
        LastAnimatedRenderTimestamp = 0;
        LastStreamingRenderTimestamp = 0;
        LastStatusUpdateTimestamp = 0;
        Volatile.Write(ref LastRenderedSignature, 0);
        LastRenderedCount = 0;
        LastRealDrawCount = 0;
        LastFallbackDrawCount = 0;
        Routes = new();
        LastDisplayMode = Scene3DDisplayMode.LitPbr;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ReplacePrepCts(null);
        var worker = Worker;
        Worker = null;
        var session = AssetSession;
        AssetSession = null;

        worker?.ClearPendingWork();
        var currentTeardown = TransitionGate.CurrentTeardownTask;
        if (!currentTeardown.IsCompleted && SynchronizationContext.Current != null)
        {
            AsyncTaskObserver.Observe(
                DisposeAfterTeardownAsync(currentTeardown, worker, session),
                "Scene3DShaderViewSessionState.DeferredDispose");
        }
        else
        {
            TransitionGate.DrainSynchronous(TimeSpan.FromSeconds(5));
            try { worker?.Dispose(); } catch { }
            try { session?.Dispose(); } catch { }
        }

        ClearSceneState(clearStreamCaches: true);
        Clock.Reset();
        FastMeshConvertGate.Dispose();
    }

    private static async Task DisposeAfterTeardownAsync(
        Task currentTeardown,
        Scene3DShaderViewWorker? worker,
        Scene3DShaderAssetSession? session)
    {
        try
        {
            await currentTeardown.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning($"Deferred scene shader teardown wait failed: {ex.Message}");
        }

        await Task.Run(() =>
        {
            try { worker?.Dispose(); } catch { }
            try { session?.Dispose(); } catch { }
        }).ConfigureAwait(false);
    }
}
